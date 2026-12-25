using System.Text.Json;
using System.Text.Json.Serialization;

namespace BDraftCompanion;

/// <summary>
/// 폴더 둘: 설치 폴더(exe와 함께 깔린 자료 — 추천 페이지 · 초상 틀 · 칸 배치)와 사용자 자료 폴더(설정 · 기록 · 저장 화면 · 받은 원격 자료 · WebView).
/// 사용자 자료 폴더 = exe 옆에 settings.json이 있거나 --home을 주면 그 폴더(휴대용 — 시제품 · 운영자 본인판), 아니면 %LOCALAPPDATA%\HerosSearchCompanion
/// (Program Files처럼 쓸 수 없는 곳에 깔아도 되게).
/// </summary>
internal sealed class Home
{
    public const string AppFolder = "HerosSearchCompanion";

    /// <summary>사용자 자료 폴더.</summary>
    public string Dir { get; }
    /// <summary>exe와 함께 깔린 자료 폴더(원격 자료가 없거나 확인에 실패하면 이것을 쓴다).</summary>
    public string InstallDir { get; }
    /// <summary>받은 원격 자료 폴더(서명 · 해시 확인을 통과했을 때만 씀) — 아니면 exe 옆에 함께 깔린 자료(Dir).</summary>
    public string ContentDir => Path.Combine(Dir, "content");
    public string ContentRoot { get; }
    /// <summary>쓰고 있는 원격 자료 판 번호(0 = 함께 깔린 자료).</summary>
    public long ContentVersion { get; }
    public string PageDir => Path.Combine(ContentRoot, "page");
    public string PortraitDir => Path.Combine(ContentRoot, "portraits");
    public string AssetDir => Path.Combine(ContentRoot, "assets");
    public string LogDir => Path.Combine(Dir, "logs");
    public string CaptureDir => Path.Combine(Dir, "captures");
    public string WebViewDataDir => Path.Combine(Dir, "webview2");
    /// <summary>내 이름 그림 틀(SeatName) — 내 자리 찾기용, 이 PC에만 둔다.</summary>
    public string MyNamePath => Path.Combine(Dir, "my-name.bin");
    public string SettingsPath => Path.Combine(Dir, "settings.json");

    /// <summary>초상 파일 이름(hero_info.hero_id) → 페이지 영웅 키(영문 이름).</summary>
    public IReadOnlyDictionary<string, string> HeroIdToEn { get; }

    /// <summary>영웅(영문 키, 한글 화면 이름) — 로딩 화면 이름 읽기용.</summary>
    public IReadOnlyList<HeroName> Heroes { get; }

    /// <summary>맵(영문 키, 한글 화면 이름) — 페이지 자료와 같은 목록.</summary>
    public IReadOnlyList<MapName> Maps { get; }

    private Home(string dir, string installDir)
    {
        Dir = dir;
        InstallDir = installDir;
        Directory.CreateDirectory(LogDir);
        var remote = Settings.Load(SettingsPath).RemoteContent ? ContentStore.Installed(ContentDir, ManifestKey.SpkiBase64) : null;
        ContentRoot = remote is null ? InstallDir : ContentDir;
        ContentVersion = remote?.Version ?? 0;
        // heroes_extra.json = 추천에는 없고 판독에만 쓰는 영웅(초 · 갈). 한 글자 이름을 안전하게 견주는 앱부터 읽도록 heroes.json과 따로 온다.
        var heroes = ReadList<HeroName>(Path.Combine(AssetDir, "heroes.json"));
        var known = heroes.Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        heroes.AddRange(ReadList<HeroName>(Path.Combine(AssetDir, "heroes_extra.json")).Where(h => known.Add(h.Id)));
        HeroIdToEn = heroes.ToDictionary(h => h.Id, h => h.En, StringComparer.OrdinalIgnoreCase);
        Heroes = heroes;
        Maps = ReadList<MapName>(Path.Combine(AssetDir, "maps.json"));
    }

    /// <summary>--home DIR(휴대용 — 설치 자료도 그 폴더) 또는 기본 자리.</summary>
    public static Home Load(string? dir = null)
    {
        if (dir is not null)
        {
            var full = Path.GetFullPath(dir);
            return new Home(full, full);
        }
        var install = Path.GetFullPath(AppContext.BaseDirectory);
        return new Home(ResolveDataDir(install), install);
    }

    public static string ResolveDataDir(string installDir) =>
        File.Exists(Path.Combine(installDir, "settings.json")) ? installDir : DefaultDataDir;

    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolder);

    /// <summary>휴대용(exe 옆 settings.json · --home) — 시제품 · 운영자 본인판. 저장 화면을 판독 자료로 모으므로 오래된 것을 지우지 않는다.</summary>
    public bool Portable => !string.Equals(Path.GetFullPath(Dir).TrimEnd('\\'), Path.GetFullPath(DefaultDataDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>저장 화면 폴더(captures/판 번호) 중 <paramref name="keep"/>보다 오래된 것을 지운다. 지운 폴더 수.</summary>
    public static int PruneCaptures(string captureDir, TimeSpan keep, DateTime nowUtc)
    {
        if (!Directory.Exists(captureDir))
        {
            return 0;
        }
        var n = 0;
        foreach (var d in Directory.EnumerateDirectories(captureDir))
        {
            try
            {
                if (nowUtc - Directory.GetLastWriteTimeUtc(d) > keep)
                {
                    Directory.Delete(d, true);
                    n++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        return n;
    }

    private static List<T> ReadList<T>(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), Json.Options) ?? new List<T>();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new List<T>();
        }
    }
}

internal sealed record HeroName(string Id, string En, string Ko);

internal sealed record MapName(string En, string Ko);

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>사용자 설정(settings.json) — 읽기 실패는 기본값으로.</summary>
internal sealed class Settings
{
    public bool Paused { get; set; }
    /// <summary>밴픽 화면을 captures/에 남긴다(판독 정확도 대조용, 한 판 10~20MB) — 새로 깔면 꺼짐. 공개 설치는 14일 지난 것을 지운다.</summary>
    public bool SaveFrames { get; set; }
    /// <summary>중국어 채팅을 한국어로(translator/ 곁 프로그램) — 설치돼 있을 때만 돈다.</summary>
    public bool ChatTranslate { get; set; } = true;
    /// <summary>번역한 채팅을 게임 화면 위(원문 줄 옆)에도 띄운다 — 게임 중에는 채팅 칸만 0.5초마다 읽는다.</summary>
    public bool ChatOverlay { get; set; } = true;
    /// <summary>밴픽 요약 카드를 게임의 밴픽 화면 위에 띄운다(클릭은 게임으로 통과).</summary>
    public bool DraftOverlay { get; set; } = true;
    public string PythonPath { get; set; } = "pythonw";
    public int[]? WindowBounds { get; set; }
    /// <summary>추천 페이지 · 값 표 · 판독 자료를 서버에서 받아 쓴다(서명 확인). 끄면 exe 옆에 깔린 자료만 — 운영자 본인판(내 기록 · HP 포함)은 끈다.</summary>
    public bool RemoteContent { get; set; } = true;
    public string ContentUrl { get; set; } = ContentStore.DefaultUrl;
    /// <summary>내가 밴픽 화면에 걸어 둔 희망 역할(왼쪽 · 오른쪽 아이콘 순, 예: 전사 · 치유사) — 같은 희망을 건 자리를 내 자리로 본다.
    /// 판 뒤 평가가 내 영웅을 알려 주면 그 자리의 희망으로 스스로 고친다(GameWatcher.LearnMyWish).</summary>
    public string[]? MyWish { get; set; }
    /// <summary>로딩 화면 랭크를 보낼 칸(outbox)에 남길지 — null = 아직 묻지 않음. 동의 창 · 트레이 메뉴로만 바꾼다.</summary>
    public bool? RankShare { get; set; }
    /// <summary>등급전 로딩 화면 랭크를 읽었는데 아직 묻지 않았다 — 게임이 꺼져 있을 때 동의 창을 띄운다.</summary>
    public bool RankAskPending { get; set; }
    /// <summary>첫 실행 때 추천 창과 함께 동의 창을 띄웠다 — 한 번만(그 뒤에는 등급전 뒤 · 트레이 메뉴로만 묻는다).</summary>
    public bool RankFirstAsked { get; set; }
    /// <summary>'새 버전 있음' 풍선을 띄운 마지막 앱 버전 — 버전마다 한 번만 알린다.</summary>
    public string? NotifiedApp { get; set; }
    /// <summary>앱 글자의 언어(ko · en) — 추천 페이지의 KO/EN 버튼을 따라 저장한다. null = 아직 고른 적 없음(Windows 표시 언어를 따른다).</summary>
    public string? Lang { get; set; }

    [JsonIgnore]
    public string Path { get; private set; } = "";

    public static Settings Load(string path)
    {
        Settings s;
        try
        {
            s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json.Options) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            s = new Settings();
        }
        s.Path = path;
        return s;
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(Path, JsonSerializer.Serialize(this, Json.Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
