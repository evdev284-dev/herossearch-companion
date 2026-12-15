using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BDraftCompanion;

/// <summary>
/// 밴픽 화면 위 가운데의 맵 이름을 Windows 내장 문자 인식(한국어)으로 읽어 맵 목록과 맞춘다.
/// 인식기가 없으면(한국어 OCR 미설치) 늘 null — 페이지에서 맵을 고르면 된다.
/// </summary>
internal sealed class MapOcr
{
    private readonly OcrEngine? _engine;
    private readonly IReadOnlyList<MapName> _maps;

    public MapOcr(IReadOnlyList<MapName> maps)
    {
        _maps = maps;
        try
        {
            _engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("ko"));
        }
        catch (Exception)
        {
            _engine = null;
        }
    }

    public bool Available => _engine is not null;

    /// <summary>(맞춘 맵 영문 키 · 읽은 글자 · 닮음 0~1). 0.6 미만이면 맵은 null.</summary>
    public (string? Map, string Text, double Score) Read(Frame f, Rectangle region)
    {
        if (_engine is null || region.Width < 8 || region.Height < 8)
        {
            return (null, "", 0);
        }
        var text = Recognize(Upscale(f.Crop(region), 2));
        var (map, score) = Best(text, _maps);
        return (score >= 0.6 ? map : null, text, score);
    }

    /// <summary>그림 한 장의 글자(인식기가 없으면 빈 문자열).</summary>
    public string Recognize(Frame crop)
    {
        if (_engine is null || crop.Width < 8 || crop.Height < 8)
        {
            return "";
        }
        var writer = new DataWriter();
        writer.WriteBytes(crop.Bgra);
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, crop.Width, crop.Height, BitmapAlphaMode.Ignore);
        return _engine.RecognizeAsync(bmp).AsTask().GetAwaiter().GetResult().Text ?? "";
    }

    internal static (string? Map, double Score) Best(string text, IReadOnlyList<MapName> maps) =>
        BestName(text, maps.Select(m => (m.En, m.Ko)));

    /// <summary>
    /// 읽은 글자와 가장 닮은 이름(영문 키, 닮음 0~1). 글자가 이름과 같으면 1, 이름을 품으면 1(더 긴 이름이 이김 — '줄진'이 '줄'을 품음),
    /// 아니면 1 − 편집 거리 / 긴 쪽 길이. 한 글자 이름(초 · 갈)은 품는 것으로 치지 않는다 — 잘못 읽은 글자에 그 글자가 섞여 있기 쉽다.
    /// </summary>
    internal static (string? En, double Score) BestName(string text, IEnumerable<(string En, string Ko)> names)
    {
        var t = Squash(text);
        string? best = null;
        var bestScore = 0.0;
        var bestLen = 0;
        foreach (var (en, ko) in names)
        {
            var k = Squash(ko);
            if (k.Length == 0 || t.Length == 0)
            {
                continue;
            }
            var score = Score(t, k);
            if (score > bestScore || (score == bestScore && score >= 1.0 && k.Length > bestLen))
            {
                bestScore = score;
                best = en;
                bestLen = k.Length;
            }
        }
        return (best, bestScore);
    }

    /// <summary>읽은 글자와 이름 하나의 닮음(0~1) — <see cref="BestName"/>과 같은 셈.</summary>
    internal static double NameScore(string text, string name)
    {
        var (t, k) = (Squash(text), Squash(name));
        return t.Length == 0 || k.Length == 0 ? 0 : Score(t, k);
    }

    private static double Score(string t, string k) => k.Length >= 2 && t.Contains(k, StringComparison.Ordinal) ? 1.0 : Similar(t, k);

    private static string Squash(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>글자 단위와 자모 단위 닮음 중 큰 쪽 — 한 글자 안의 한 획 틀림(캘 → 갤, 레 → 래)은 자모로 보면 작다.</summary>
    internal static double Similar(string t, string k)
    {
        var bySyl = 1.0 - (double)Levenshtein(t, k) / Math.Max(t.Length, k.Length);
        var (jt, jk) = (Jamo(Latin(t)), Jamo(k));
        var byJamo = 1.0 - (double)Levenshtein(jt, jk) / Math.Max(jt.Length, jk.Length);
        return Math.Max(bySyl, byJamo);
    }

    /// <summary>인식기가 '이'를 영문 OI · Ol로 읽는 일이 잦다.</summary>
    private static string Latin(string s) =>
        s.Replace("OI", "이", StringComparison.Ordinal).Replace("Ol", "이", StringComparison.Ordinal)
         .Replace("0I", "이", StringComparison.Ordinal).Replace("ol", "이", StringComparison.Ordinal);

    /// <summary>한글 음절을 초성 · 중성 · 종성 코드로 푼다(다른 글자는 그대로).</summary>
    internal static string Jamo(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length * 3);
        foreach (var c in s)
        {
            if (c is >= (char)0xAC00 and <= (char)0xD7A3)
            {
                var v = c - 0xAC00;
                sb.Append((char)(0x1100 + v / 588));
                sb.Append((char)(0x1161 + v % 588 / 28));
                if (v % 28 != 0)
                {
                    sb.Append((char)(0x11A7 + v % 28));
                }
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>쌍선형으로 k배 키운다(작은 글자를 인식기가 더 잘 읽음).</summary>
    internal static Frame Upscale(Frame f, int k)
    {
        var w = f.Width * k;
        var h = f.Height * k;
        var buf = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                f.Sample((x + 0.5) / k - 0.5, (y + 0.5) / k - 0.5, out var b, out var g, out var r);
                var i = (y * w + x) * 4;
                buf[i] = (byte)b;
                buf[i + 1] = (byte)g;
                buf[i + 2] = (byte)r;
                buf[i + 3] = 255;
            }
        }
        return new Frame(w, h, buf);
    }
}
