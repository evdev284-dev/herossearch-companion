using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BDraftCompanion;

/// <summary>
/// 원격 자료(추천 페이지 · 값 표 · 판독 자료)를 서버에서 받아 <c>content/</c>에 둔다 — 값이나 계산식이 바뀌어도 앱을 다시 받지 않게.
/// 받은 목록은 앱에 박힌 공개 키(<see cref="ManifestKey"/>)로 서명을 확인하고, 파일마다 SHA-256을 확인한 뒤에만 쓴다.
/// 판 번호는 늘기만 한다(예전 판으로 되돌리는 목록은 거부). 무엇이든 실패하면 지금 쓰던 자료를 그대로 쓴다.
/// </summary>
internal static class ContentStore
{
    /// <summary>앱 ↔ 페이지 메시지 약속 판. 목록의 contract가 이보다 크면 받지 않고 '새 버전 필요'.</summary>
    public const int AppContract = 1;
    public const int Format = 1;
    public const string DefaultUrl = "https://hots.herossearch.com/companion/v1/";
    /// <summary>새 앱을 받는 사이트 페이지 — 목록에서 받지 않고 앱에 고정(서명된 목록이라도 주소는 바꿀 수 없게).</summary>
    public const string DownloadPage = "https://hots.herossearch.com/companion";
    public static readonly string AppVersion = typeof(ContentStore).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public static string UserAgent => $"HerosSearchCompanion/{AppVersion}";

    private static readonly Regex RelPath = new(@"^(page|assets|portraits)/[A-Za-z0-9_.\-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex AppVer = new(@"^\d{1,4}\.\d{1,4}\.\d{1,4}$", RegexOptions.CultureInvariant);
    private const long MaxFile = 16L << 20;
    private const long MaxTotal = 64L << 20;

    internal sealed record Entry(string Path, string Sha256, long Size);

    /// <summary><paramref name="LatestApp"/> = 사이트에서 받을 수 있는 가장 새 앱 버전(없으면 "0.0.0") — 이 앱보다 높으면 '새 버전 있음'.</summary>
    internal sealed record Manifest(int Format, int Contract, long Version, string MinApp, IReadOnlyList<Entry> Files, string LatestApp = "0.0.0");

    /// <summary>서명이 맞고 형식이 올바른 목록만 돌려준다(아니면 null, 이유는 error).</summary>
    public static Manifest? Verify(byte[] body, string sigBase64, string spkiBase64, out string error)
    {
        error = "";
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spkiBase64), out _);
            if (!ec.VerifyData(body, Convert.FromBase64String(sigBase64.Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                error = "서명 불일치";
                return null;
            }
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            error = "서명 형식 오류";
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var files = new List<Entry>();
            long total = 0;
            foreach (var f in r.GetProperty("files").EnumerateArray())
            {
                var e = new Entry(f.GetProperty("path").GetString() ?? "", f.GetProperty("sha256").GetString() ?? "", f.GetProperty("size").GetInt64());
                if (!RelPath.IsMatch(e.Path) || e.Sha256.Length != 64 || e.Size < 0 || e.Size > MaxFile)
                {
                    error = "목록 항목 형식 오류: " + e.Path;
                    return null;
                }
                total += e.Size;
                files.Add(e);
            }
            if (total > MaxTotal || !files.Any(f => f.Path == "page/index.html"))
            {
                error = "목록 크기 · 구성 오류";
                return null;
            }
            var latest = r.TryGetProperty("latestApp", out var la) ? la.GetString() ?? "0.0.0" : "0.0.0";
            return new Manifest(r.GetProperty("format").GetInt32(), r.GetProperty("contract").GetInt32(), r.GetProperty("version").GetInt64(),
                r.TryGetProperty("minApp", out var m) ? m.GetString() ?? "0.0.0" : "0.0.0", files, AppVer.IsMatch(latest) ? latest : "0.0.0");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            error = "목록 형식 오류";
            return null;
        }
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>폴더의 자료가 서명된 목록과 파일 해시 모두 맞으면 그 목록(아니면 null). 앱이 시작할 때마다 다시 확인한다.</summary>
    public static Manifest? Installed(string dir, string spki)
    {
        try
        {
            var body = File.ReadAllBytes(Path.Combine(dir, "manifest.json"));
            var sig = File.ReadAllText(Path.Combine(dir, "manifest.sig"));
            var m = Verify(body, sig, spki, out _);
            if (m is null || m.Format != Format || m.Contract > AppContract)
            {
                return null;
            }
            foreach (var f in m.Files)
            {
                var p = Path.Combine(dir, f.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(p) || new FileInfo(p).Length != f.Size || Sha256Hex(File.ReadAllBytes(p)) != f.Sha256)
                {
                    return null;
                }
            }
            return m;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>앱 버전 a가 b보다 낮은가(점 세 칸 숫자).</summary>
    public static bool Older(string a, string b)
    {
        static int[] P(string s) => s.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).Concat(new[] { 0, 0, 0 }).Take(3).ToArray();
        var (x, y) = (P(a), P(b));
        for (var i = 0; i < 3; i++)
        {
            if (x[i] != y[i])
            {
                return x[i] < y[i];
            }
        }
        return false;
    }

    /// <summary><paramref name="LatestApp"/> = 서명된 목록(못 받았으면 지금 깔린 목록)의 최신 앱 버전.</summary>
    internal sealed record Result(string Status, long Version, bool NeedsNewApp, string LatestApp = "0.0.0");

    /// <summary>목록만 받아 서명을 확인한다(파일은 받지 않음) — 켜 둔 동안 새 판 · 새 앱이 나왔는지 볼 때. 실패하면 null.</summary>
    public static async Task<Manifest?> PeekAsync(HttpClient http, string baseUrl, string spki, CancellationToken ct)
    {
        try
        {
            var body = await http.GetByteArrayAsync(baseUrl + "manifest.json", ct);
            var sig = await http.GetStringAsync(baseUrl + "manifest.sig", ct);
            var m = Verify(body, sig, spki, out _);
            return m is null || m.Format != Format ? null : m;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 서버의 목록이 지금 자료보다 새 판이면 받아서 <paramref name="contentDir"/>를 통째로 바꾼다(바뀐 파일만 받고, 같은 해시는 지금 것을 복사).
    /// 받는 중 하나라도 틀리면 아무것도 바꾸지 않는다.
    /// </summary>
    public static async Task<Result> UpdateAsync(HttpClient http, string baseUrl, string contentDir, string spki, CancellationToken ct)
    {
        var current = Installed(contentDir, spki);
        var had = current?.Version ?? 0;
        var latest = current?.LatestApp ?? "0.0.0";
        byte[] body;
        string sig;
        try
        {
            body = await http.GetByteArrayAsync(baseUrl + "manifest.json", ct);
            sig = await http.GetStringAsync(baseUrl + "manifest.sig", ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new Result("받기 실패(" + e.GetType().Name + ")", had, false, latest);
        }
        var m = Verify(body, sig, spki, out var err);
        if (m is null || m.Format != Format)
        {
            return new Result("거부: " + (m is null ? err : "형식 판 " + m.Format), had, false, latest);
        }
        var needsApp = m.Contract > AppContract || Older(AppVersion, m.MinApp);
        if (m.Contract > AppContract)
        {
            return new Result("새 앱 버전 필요(약속 판 " + m.Contract + ")", had, true, m.LatestApp);
        }
        if (current is not null && m.Version <= current.Version)
        {
            return new Result("최신", current.Version, needsApp, m.LatestApp);
        }

        var have = current?.Files.ToDictionary(f => f.Path, f => f.Sha256) ?? new Dictionary<string, string>();
        try
        {
            var bad = await WriteBundle(contentDir + ".new", contentDir, m, body, sig, async f =>
                have.TryGetValue(f.Path, out var h) && h == f.Sha256
                    ? await File.ReadAllBytesAsync(Path.Combine(contentDir, f.Path.Replace('/', Path.DirectorySeparatorChar)), ct)
                    : await http.GetByteArrayAsync(baseUrl + "files/" + f.Path, ct), ct);
            return bad is null
                ? new Result("받음", m.Version, needsApp, m.LatestApp)
                : new Result("거부: 파일 해시 불일치 " + bad, had, needsApp, latest);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            return new Result("받기 실패(" + e.GetType().Name + ")", had, needsApp, latest);
        }
    }

    /// <summary>exe에 함께 넣은 첫 자료의 리소스 이름(build.py가 publish.py seed로 만든 zip — 서명된 묶음 그대로).</summary>
    public const string SeedResource = "seed.zip";

    /// <summary>
    /// exe에 함께 넣은 첫 자료를 깐다 — 받은 자료가 없거나(처음 켬) 더 낮은 판일 때만. 첫 실행에 서버가 안 돼도 추천이 돌게.
    /// 받은 자료와 같은 확인(앱 공개 키 서명 · 파일마다 해시)을 거친다. 앱에 리소스가 없으면(개발 빌드) 아무것도 안 한다.
    /// </summary>
    public static string SeedIfNeeded(string contentDir, string spki)
    {
        using var s = typeof(ContentStore).Assembly.GetManifestResourceStream(SeedResource);
        return s is null ? "씨앗 없음" : SeedFrom(s, contentDir, spki);
    }

    public static string SeedFrom(Stream zipStream, string contentDir, string spki)
    {
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read);
            byte[] Read(string name, long max)
            {
                var e = zip.GetEntry(name) ?? throw new InvalidDataException("없음: " + name);
                if (e.Length > max)
                {
                    throw new InvalidDataException("너무 큼: " + name);
                }
                using var es = e.Open();
                using var ms = new MemoryStream();
                es.CopyTo(ms);
                return ms.ToArray();
            }
            var body = Read("manifest.json", 1L << 20);
            var sig = Encoding.ASCII.GetString(Read("manifest.sig", 4096));
            var m = Verify(body, sig, spki, out var err);
            if (m is null || m.Format != Format || m.Contract > AppContract)
            {
                return "씨앗 거부: " + (m is null ? err : "형식 · 약속 판");
            }
            var current = Installed(contentDir, spki);
            if (current is not null && current.Version >= m.Version)
            {
                return "씨앗 불필요";
            }
            var bad = WriteBundle(contentDir + ".seed", contentDir, m, body, sig, f => Task.FromResult(Read(f.Path, MaxFile)), CancellationToken.None)
                .GetAwaiter().GetResult();
            return bad is null ? "씨앗 깖(" + m.Version + ")" : "씨앗 거부: 파일 해시 불일치 " + bad;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return "씨앗 실패(" + e.GetType().Name + ")";
        }
    }

    /// <summary>파일을 동시에 받는 수 — 하나씩 받으면 처음 받을 때(파일 110개 × 약 0.3초) 시작 상한 20초를 넘는다.</summary>
    private const int Parallel = 8;

    /// <summary>목록의 파일을 <paramref name="staging"/>에 쓰고 전부 맞으면 <paramref name="contentDir"/>와 바꾼다. 틀린 파일이 있으면 그 경로(아무것도 안 바뀜).</summary>
    private static async Task<string?> WriteBundle(string staging, string contentDir, Manifest m, byte[] body, string sig, Func<Entry, Task<byte[]>> fetch, CancellationToken ct)
    {
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, true);
            }
            var got = new byte[m.Files.Count][];
            using (var gate = new SemaphoreSlim(Parallel))
            {
                await Task.WhenAll(m.Files.Select(async (f, i) =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        got[i] = await fetch(f);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }
            for (var i = 0; i < m.Files.Count; i++)
            {
                var f = m.Files[i];
                var data = got[i];
                if (data.LongLength != f.Size || Sha256Hex(data) != f.Sha256)
                {
                    if (Directory.Exists(staging))
                    {
                        Directory.Delete(staging, true);
                    }
                    return f.Path;
                }
                var dst = Path.Combine(staging, f.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                await File.WriteAllBytesAsync(dst, data, ct);
            }
            await File.WriteAllBytesAsync(Path.Combine(staging, "manifest.json"), body, ct);
            await File.WriteAllTextAsync(Path.Combine(staging, "manifest.sig"), sig, Encoding.ASCII, ct);
            var old = contentDir + ".old";
            if (Directory.Exists(old))
            {
                Directory.Delete(old, true);
            }
            if (Directory.Exists(contentDir))
            {
                Directory.Move(contentDir, old);
            }
            Directory.Move(staging, contentDir);
            if (Directory.Exists(old))
            {
                Directory.Delete(old, true);
            }
            return null;
        }
        catch
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }
            }
            catch (IOException)
            {
            }
            throw;
        }
    }
}
