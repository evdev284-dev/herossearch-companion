using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BDraftCompanion;

/// <summary>
/// 추천 페이지(밴픽 도우미 HTML)를 담는 창. 게임에서 포커스를 뺏지 않게 활성화 없이 띄운다.
/// 페이지 ↔ 프로그램: 프로그램은 판 상태 · 안내 글 · 번역한 채팅 · 중국어로 옮긴 말을 보내고, 페이지는 준비됨 · 사용 메모 · 중국어로 옮길 한국어를 보낸다.
/// 닫기 = 숨김(트레이 메뉴로 다시 연다). 창 위치 · 크기는 설정에 남긴다.
/// </summary>
internal sealed class RecommenderWindow : Form
{
    private const string Host = "bdt.local";
    /// <summary>페이지가 닿을 수 있는 바깥 주소 — 사이트 API(내 기록 · 건의함)만. 그 밖의 요청은 앱이 막는다(유출 · 채굴 통신 차단).</summary>
    private const string SiteHost = "hots.herossearch.com";
    private const int MaxNoteBytes = 2048;
    private const int MaxOverlayBytes = 8192;
    private const int MaxNotesPerMinute = 30;

    private readonly Home _home;
    private readonly Settings _settings;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private string? _lastBoard;
    private string? _lastStatus;
    private LText? _status;
    private LText? _chatStatus;
    private string? _lastPostGame;
    private string? _lastRanks;
    private string? _lastEnv;
    private readonly List<string> _chat = new();
    private bool _ready;
    private bool _initStarted;
    private string? _notice;
    private readonly Queue<DateTime> _noteTimes = new();

    public event Action<JsonElement>? NoteReceived;

    /// <summary>페이지가 보낸 게임 화면 위 요약 카드 내용(JSON 그대로).</summary>
    public event Action<string>? OverlayReceived;

    /// <summary>페이지의 '한국어 → 중국어' 입력 줄(요청 번호, 한국어).</summary>
    public event Action<int, string>? ChineseRequested;

    /// <summary>페이지의 '로딩 화면 랭크 보내기' 단추 — 트레이 메뉴와 같은 동의 창을 연다.</summary>
    public event Action? RankConsentRequested;

    /// <summary>페이지의 KO/EN 버튼으로 앱의 언어가 바뀌었다 — 트레이 메뉴 · 안내 글을 새 언어로 다시 만들 때.</summary>
    public event Action? LanguageChanged;

    private static string TitleText => "HerosSearch Companion — " + Lang.T("밴픽 도우미", "Draft Helper");

    public void PostChinese(int id, string zh, string back, string? error, bool copied)
    {
        Post(JsonSerializer.Serialize(new { type = "ko2zh", id, zh, back, error, copied }, Json.Options));
    }

    /// <summary>창 맨 위 자료 안내를 바꾼다(켜 둔 동안 새 앱이 나왔을 때 등). 페이지가 아직 안 열렸으면 열릴 때 보낸다.</summary>
    public void SetNotice(string? notice)
    {
        _notice = notice;
        if (_ready)
        {
            PostContent();
        }
    }

    private void PostContent() =>
        Post(JsonSerializer.Serialize(new { type = "content", notice = _notice, version = _home.ContentVersion, app = ContentStore.AppVersion, contract = ContentStore.AppContract }, Json.Options));

    public RecommenderWindow(Home home, Settings settings, Icon icon, string? notice = null)
    {
        _home = home;
        _settings = settings;
        _notice = notice;
        Text = TitleText;
        Icon = icon;
        StartPosition = FormStartPosition.Manual;
        Bounds = InitialBounds();
        Controls.Add(_web);
        FormClosing += OnClosing;
        Shown += async (_, _) => await InitAsync();
    }

    protected override bool ShowWithoutActivation => true;

    /// <summary>창을 보이게 하고 맨 위로 올리되 활성화하지 않는다(게임 포커스 유지). 최소화돼 있으면 되살린다.</summary>
    public void ShowPassive()
    {
        if (!Visible)
        {
            Show();
        }
        if (WindowState == FormWindowState.Minimized)
        {
            Native.ShowNoActivate(Handle);
        }
        Native.RaiseNoActivate(Handle);
    }

    public void PostBoard(string json)
    {
        _lastBoard = json;
        Post(json);
    }

    public void PostStatus(LText text)
    {
        _status = text;
        var json = StatusJson("status", text);
        if (json == _lastStatus)
        {
            return;
        }
        _lastStatus = json;
        Post(json);
    }

    /// <summary>페이지로 보내는 상태 글자 — 보내는 때의 언어로.</summary>
    private static string StatusJson(string type, LText text) => JsonSerializer.Serialize(new { type, text = text.ToString() }, Json.Options);

    /// <summary>번역한 채팅 묶음 — 페이지가 늦게 준비돼도 보이게 최근 20묶음을 남긴다.</summary>
    public void PostChat(string json)
    {
        _chat.Add(json);
        if (_chat.Count > 20)
        {
            _chat.RemoveAt(0);
        }
        Post(json);
    }

    /// <summary>판이 끝나면 번역한 채팅 · 중국어로 옮긴 말 목록을 비운다(남겨 둔 묶음도 버린다).</summary>
    public void ResetChat()
    {
        _chat.Clear();
        Post("{\"type\":\"chat-reset\"}");
    }

    /// <summary>판 뒤 평가 — 페이지가 늦게 준비돼도 보이게 마지막 것을 남긴다(페이지가 파일 이름으로 중복을 거른다).</summary>
    public void PostGame(string resultJson)
    {
        _lastPostGame = "{\"type\":\"postgame\",\"data\":" + resultJson.Trim() + "}";
        Post(_lastPostGame);
    }

    /// <summary>로딩 화면 랭크 — 페이지가 늦게 준비돼도 보이게 마지막 것을 남긴다.</summary>
    public void PostRanks(string json)
    {
        _lastRanks = json;
        Post(json);
    }

    /// <summary>이 PC 환경 — 업로더 설치 여부 · 최근 30일 리플레이 수(공개판 내 계정 카드의 업로더 안내) ·
    /// 로딩 화면 랭크 보내기 동의(true · false · null = 아직 안 물음). 같은 값이면 다시 보내지 않는다.</summary>
    public void PostEnv(bool uploader, int local30, bool? rankShare, string? diag = null)
    {
        var json = JsonSerializer.Serialize(new { type = "env", uploader, local30 = Math.Clamp(local30, 0, 100000), rankShare, diag }, Json.Options);
        if (json == _lastEnv)
        {
            return;
        }
        _lastEnv = json;
        Post(json);
    }

    public void PostChatStatus(LText text)
    {
        _chatStatus = text;
        Post(StatusJson("chat-status", text));
    }

    private void Post(string json)
    {
        if (_ready)
        {
            try
            {
                _web.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private async Task InitAsync()
    {
        if (_initStarted)
        {
            return;
        }
        _initStarted = true;
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, _home.WebViewDataDir);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            Harden(core, env);
            core.SetVirtualHostNameToFolderMapping(Host, _home.PageDir, CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived += OnMessage;
            core.Navigate($"https://{Host}/index.html");
        }
        catch (Exception e)
        {
            Controls.Clear();
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = Lang.T("추천 페이지를 열지 못했습니다(WebView2).", "Could not open the recommendation page (WebView2).") + "\n" + e.Message,
            });
        }
    }

    /// <summary>
    /// 받은 페이지가 앱 안에서 할 수 있는 일을 줄인다 — 서명을 통과한 페이지에 구멍(XSS 등)이 있어도 피해가 창 안 글자에 그치게.
    /// 앱 주소 밖으로 이동 · 새 창 · 다운로드 · 권한 요청은 막고, 사이트 주소는 기본 브라우저로 연다. 네트워크는 앱 주소와 사이트만.
    /// </summary>
    private static void Harden(CoreWebView2 core, CoreWebView2Environment env)
    {
        var s = core.Settings;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.AreDevToolsEnabled = false;
        s.AreHostObjectsAllowed = false;
        s.IsStatusBarEnabled = false;
        s.UserAgent = ContentStore.UserAgent + " " + s.UserAgent;
        core.NavigationStarting += (_, e) =>
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == Host)
            {
                return;
            }
            e.Cancel = true;
            OpenSite(e.Uri);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenSite(e.Uri);
        };
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!AllowedRequest(e.Request.Uri, e.ResourceContext))
            {
                e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
            }
        };
    }

    /// <summary>앱 주소 · 사이트는 무엇이든, 웹폰트는 글꼴 정의(스타일)와 글꼴 파일만.</summary>
    internal static bool AllowedRequest(string uri, CoreWebView2WebResourceContext context = CoreWebView2WebResourceContext.Fetch)
    {
        if (uri.StartsWith("data:", StringComparison.Ordinal) || uri.StartsWith("blob:https://" + Host + "/", StringComparison.Ordinal))
        {
            return true;
        }
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.IsDefaultPort || !string.IsNullOrEmpty(u.UserInfo))
        {
            return false;
        }
        return u.Host == Host || u.Host == SiteHost
            || (u.Host == "fonts.googleapis.com" && context == CoreWebView2WebResourceContext.Stylesheet)
            || (u.Host == "fonts.gstatic.com" && context == CoreWebView2WebResourceContext.Font);
    }

    /// <summary>사이트 주소(https://hots.herossearch.com/…)만 기본 브라우저로 연다. 그 밖은 아무 일도 하지 않는다.</summary>
    internal static bool IsSiteLink(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == SiteHost && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo);

    private static void OpenSite(string uri)
    {
        if (!IsSiteLink(uri))
        {
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(new Uri(uri).AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    private bool NoteAllowed()
    {
        var now = DateTime.UtcNow;
        while (_noteTimes.Count > 0 && now - _noteTimes.Peek() > TimeSpan.FromMinutes(1))
        {
            _noteTimes.Dequeue();
        }
        if (_noteTimes.Count >= MaxNotesPerMinute)
        {
            return false;
        }
        _noteTimes.Enqueue(now);
        return true;
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.WebMessageAsJson;
            if (raw.Length > MaxOverlayBytes)
            {
                return;
            }
            using var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "ready")
            {
                _ready = true;
                if (Lang.Adopt(doc.RootElement, _settings))
                {
                    Text = TitleText;
                    LanguageChanged?.Invoke();
                }
                PostContent();
                if (_lastBoard is not null)
                {
                    Post(_lastBoard);
                }
                if (_status is { } status)
                {
                    _lastStatus = StatusJson("status", status);
                    Post(_lastStatus);
                }
                if (_chatStatus is { } chatStatus)
                {
                    Post(StatusJson("chat-status", chatStatus));
                }
                foreach (var c in _chat)
                {
                    Post(c);
                }
                if (_lastPostGame is not null)
                {
                    Post(_lastPostGame);
                }
                if (_lastRanks is not null)
                {
                    Post(_lastRanks);
                }
                if (_lastEnv is not null)
                {
                    Post(_lastEnv);
                }
            }
            else if (type == "overlay")
            {
                OverlayReceived?.Invoke(e.WebMessageAsJson);
            }
            else if (type == "rank-consent")
            {
                RankConsentRequested?.Invoke();
            }
            else if (type == "note" && raw.Length <= MaxNoteBytes && NoteAllowed())
            {
                NoteReceived?.Invoke(doc.RootElement.Clone());
            }
            else if (type == "ko2zh"
                && doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && doc.RootElement.TryGetProperty("text", out var text) && text.GetString() is { Length: > 0 and <= 500 } s)
            {
                ChineseRequested?.Invoke(id.GetInt32(), s);
            }
        }
        catch (JsonException)
        {
        }
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        SaveBounds();
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void SaveBounds()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.WindowBounds = new[] { b.X, b.Y, b.Width, b.Height };
        _settings.Save();
    }

    /// <summary>저장한 자리가 화면 안이면 그대로, 아니면 주 모니터가 아닌 화면(없으면 주 화면)의 작업 영역.</summary>
    private Rectangle InitialBounds()
    {
        if (_settings.WindowBounds is { Length: 4 } wb)
        {
            var r = new Rectangle(wb[0], wb[1], wb[2], wb[3]);
            if (r.Width >= 320 && r.Height >= 240 && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r)))
            {
                return r;
            }
        }
        var screen = Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
        return screen.WorkingArea;
    }
}
