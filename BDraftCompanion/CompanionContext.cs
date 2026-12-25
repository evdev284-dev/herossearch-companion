using System.Diagnostics;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 트레이 껍데기: 아이콘 · 메뉴, 추천 창, 화면 감시 묶기.
/// 새 판의 밴픽 화면을 처음 보면 추천 창을 (포커스를 뺏지 않고) 띄운다. 번역한 채팅이 오면 같은 방식으로 띄운다.
/// </summary>
internal sealed class CompanionContext : ApplicationContext
{
    private const string AppTitle = "HerosSearch Companion";

    private readonly Home _home;
    private readonly Settings _settings;
    private readonly JsonlLog _log;
    private readonly NotifyIcon _tray;
    private readonly RecommenderWindow _window;
    private readonly GameWatcher _watcher;
    private readonly ChatTranslator _chat;
    private readonly ChatOverlay _overlay;
    private readonly DraftOverlay _draftOverlay;
    private readonly PortraitFaces _faces;
    private readonly SynchronizationContext _ui;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _saveItem;
    private string? _shownDraft;
    private readonly FileSystemWatcher? _replays;
    private readonly PostGameRunner _postGame;
    private DateTime _chatReset = DateTime.MinValue;
    private readonly RankOutbox _outbox = new(RankOutbox.DefaultPath);
    private readonly UploaderProbe _uploader = new();
    private readonly ToolStripMenuItem _rankItem;
    private readonly System.Windows.Forms.Timer _rankTimer;
    private readonly Icon _icon;
    private bool _consentOpen;
    private DateTime _nextEnv = DateTime.MinValue;
    /// <summary>켜 둔 동안 자료 확인 간격 — 새 판이 있으면 게임이 꺼져 있을 때 앱을 다시 켜서 받는다(받기는 켤 때만 — 쓰고 있는 파일을 바꾸지 않게).</summary>
    private static readonly TimeSpan ContentCheckEvery = TimeSpan.FromHours(6);
    private readonly System.Windows.Forms.Timer _contentTimer;
    private readonly ToolStripMenuItem _newAppItem;
    private readonly ContentStore.Result? _update;
    private string _latestApp;
    private bool _restartPending;
    /// <summary>트레이 메뉴 항목과 그 글자(두 언어) — 언어가 바뀌면 다시 적는다.</summary>
    private readonly List<(ToolStripMenuItem Item, LText Text)> _labels = new();

    public CompanionContext(Home home, ContentStore.Result? update = null, string? seed = null, bool quiet = false)
    {
        _home = home;
        _update = update;
        _settings = Settings.Load(home.SettingsPath);
        _log = new JsonlLog(home.LogDir);
        _latestApp = update?.LatestApp ?? "0.0.0";
        _log.Write("content", new { remote = _settings.RemoteContent, seed, update = update?.Status, used = home.ContentVersion, needsNewApp = update?.NeedsNewApp, app = ContentStore.AppVersion, latestApp = _latestApp, restarted = quiet });
        Autostart.Refresh();
        if (!home.Portable)
        {
            var pruned = Home.PruneCaptures(home.CaptureDir, TimeSpan.FromDays(14), DateTime.UtcNow);
            if (pruned > 0)
            {
                _log.Write("captures-pruned", new { pruned });
            }
        }
        var icon = LoadAppIcon();
        _icon = icon;
        if (_settings.RankShare == true)
        {
            _outbox.Prune(DateTimeOffset.Now);
        }
        else
        {
            _outbox.Delete();
        }

        _window = new RecommenderWindow(home, _settings, icon, ContentNotice(home, update, _latestApp));
        _window.NoteReceived += note => _log.Note(note);
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _newAppItem = new ToolStripMenuItem { Visible = false };
        _newAppItem.Click += (_, _) => OpenSite(ContentStore.DownloadPage);
        var openItem = MenuItem("추천 창 열기", "Open the recommendation window");
        openItem.Click += (_, _) => OpenWindow();
        _pauseItem = MenuItem("읽기 멈춤", "Pause reading", check: _settings.Paused);
        _pauseItem.Click += (_, _) => { _settings.Paused = _pauseItem.Checked; _settings.Save(); };
        _saveItem = MenuItem("밴픽 화면 저장(정확도 대조용)", "Save draft screens (for accuracy checks)", check: _settings.SaveFrames);
        _saveItem.Click += (_, _) => { _settings.SaveFrames = _saveItem.Checked; _settings.Save(); };
        _chat = new ChatTranslator(home, _settings, _log);
        var chatItem = MenuItem("채팅 번역(중국어 → 한국어)", "Chat translation (Chinese → Korean)", check: _settings.ChatTranslate);
        chatItem.Visible = _chat.Installed;
        chatItem.Click += (_, _) =>
        {
            _settings.ChatTranslate = chatItem.Checked;
            _settings.Save();
            if (chatItem.Checked)
            {
                _chat.Start();
            }
            else
            {
                _chat.Stop();
            }
        };
        _overlay = new ChatOverlay(_log);
        var overlayItem = MenuItem("번역을 게임 화면 위에도 띄우기", "Also show translations over the game screen", check: _settings.ChatOverlay);
        overlayItem.Visible = _chat.Installed;
        overlayItem.Enabled = _overlay.Excluded;
        overlayItem.Click += (_, _) =>
        {
            _settings.ChatOverlay = overlayItem.Checked;
            _settings.Save();
            if (!overlayItem.Checked)
            {
                _overlay.Clear();
            }
        };
        var draftOverlayItem = MenuItem("밴픽 요약을 게임 화면 위에 띄우기", "Show the draft summary over the game screen", check: _settings.DraftOverlay);
        draftOverlayItem.Click += (_, _) => { _settings.DraftOverlay = draftOverlayItem.Checked; _settings.Save(); };
        var autoItem = MenuItem("Windows 시작 시 자동 실행", "Start with Windows", check: Autostart.IsEnabled());
        autoItem.Click += (_, _) => Autostart.Set(autoItem.Checked);
        _rankItem = MenuItem("로딩 화면 랭크 보내기…", "Send loading-screen ranks…");
        _rankItem.Checked = _settings.RankShare == true;
        _rankItem.Click += (_, _) => ShowRankConsent();
        var folderItem = MenuItem("기록 폴더 열기", "Open the log folder");
        folderItem.Click += (_, _) => OpenFolder(home.Dir);
        var exitItem = MenuItem("종료", "Exit");
        exitItem.Click += (_, _) => ExitThread();

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { _newAppItem, openItem, _pauseItem, _saveItem, chatItem, overlayItem, draftOverlayItem, _rankItem, autoItem, folderItem, new ToolStripSeparator(), exitItem });
        _tray = new NotifyIcon { Icon = icon, Visible = true, Text = AppTitle, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => OpenWindow();

        _chat.Lines += json => _ui.Post(_ => { _window.PostChat(json); _window.ShowPassive(); }, null);
        _chat.Visible += (place, lines) => _ui.Post(_ =>
        {
            if (_settings.ChatOverlay && _settings.ChatTranslate)
            {
                _overlay.SetLines(place, lines);
            }
        }, null);
        _chat.Status += text => _ui.Post(_ => _window.PostChatStatus(text), null);
        _window.ChineseRequested += (id, text) => _ = SendChinese(id, text);
        _window.RankConsentRequested += () => _ui.Post(_ => ShowRankConsent(), null);   // 메시지 처리 밖에서 모달을 띄운다
        _window.LanguageChanged += ApplyLang;
        var watcher = new GameWatcher(home, _settings, _log, _chat, _outbox);
        _watcher = watcher;
        _watcher.Board += json => _ui.Post(_ => OnBoard(json), null);
        _watcher.Status += text => _ui.Post(_ => _window.PostStatus(text), null);
        _watcher.Ranks += json => _ui.Post(_ => _window.PostRanks(json), null);
        _watcher.RankConsentNeeded += () => _ui.Post(_ =>
        {
            if (_settings.RankShare is null && !_settings.RankAskPending)
            {
                _settings.RankAskPending = true;
                _settings.Save();
                _log.Write("rank-consent", new { pending = true });
            }
        }, null);
        // 판이 시작되는 순간에는 묻지 않는다 — 게임이 꺼져 있을 때(앱 시작 직후 · 게임을 끈 뒤) 동의 창을 띄운다
        _rankTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _rankTimer.Tick += (_, _) => OnRankTimer();
        _rankTimer.Start();
        // 밴픽 요약 카드: 내용은 페이지가, 띄울 때(밴픽 화면이 보이는 동안)는 화면 감시가 알려 준다
        _faces = new PortraitFaces(home);
        _draftOverlay = new DraftOverlay(_log, _settings, Layout.Load(Path.Combine(home.AssetDir, "layout.json")), _faces.Get);
        _window.OverlayReceived += json => _draftOverlay.SetSummary(json);
        _watcher.Screen += (rect, hwnd, isDraft) => _ui.Post(_ => _draftOverlay.SetScreen(rect, hwnd, isDraft), null);
        _postGame = new PostGameRunner(home, _settings, _log);
        _postGame.Result += json => _ui.Post(_ => { watcher.LearnMyWish(json); _window.PostGame(json); _window.ShowPassive(); }, null);
        _replays = WatchReplays();
        _chat.Start();
        _watcher.Start();

        _contentTimer = new System.Windows.Forms.Timer { Interval = (int)ContentCheckEvery.TotalMilliseconds };
        _contentTimer.Tick += (_, _) => _ = CheckContentAsync();
        if (_settings.RemoteContent)
        {
            _contentTimer.Start();
        }
        if (!quiet)
        {
            Balloon(NoOverlayMatters
                ? Lang.T("켜졌습니다. ", "The app is running. ") + NoOverlayNotice
                : Lang.T("켜졌습니다. 밴픽 화면이 나오면 추천 창이 뜹니다.", "The app is running. The recommendation window opens when the draft screen appears."));
        }
        _log.Write("overlay-support", new { supported = OverlaySupported, os = Environment.OSVersion.Version.ToString() });
        if (NoOverlayMatters)
        {
            _window.SetNotice(Notice());
        }
        ShowNewApp();
        if (!quiet && _settings.RankShare is null && !_settings.RankFirstAsked)
        {
            _ui.Post(_ => AskRankOnFirstRun(), null);
        }
    }

    /// <summary>두 언어 글자를 가진 트레이 메뉴 항목. check를 주면 누를 때마다 켜고 끄는 항목.</summary>
    private ToolStripMenuItem MenuItem(string ko, string en, bool? check = null)
    {
        var text = new LText(ko, en);
        var item = new ToolStripMenuItem(text.ToString());
        if (check is { } on)
        {
            item.CheckOnClick = true;
            item.Checked = on;
        }
        _labels.Add((item, text));
        return item;
    }

    /// <summary>앱의 언어가 바뀌었다(페이지의 KO/EN 버튼) — 트레이 메뉴와 추천 창 맨 위 안내를 새 언어로 다시 적는다.</summary>
    private void ApplyLang()
    {
        foreach (var (item, text) in _labels)
        {
            item.Text = text.ToString();
        }
        if (_newAppItem.Visible)
        {
            _newAppItem.Text = NewAppText;
        }
        _window.SetNotice(Notice());
        _log.Write("lang", new { lang = Lang.Code });
    }

    private string NewAppText => Lang.T($"새 버전 받기({_latestApp})…", $"Get the new version ({_latestApp})…");

    /// <summary>첫 실행: 랭크 보내기를 아직 고르지 않았으면 추천 창을 열고 그 위에 동의 창을 바로 띄운다
    /// (등급전 로딩 화면을 읽은 뒤에만 묻던 때는 동의 창까지 닿는 사람이 거의 없었다). 게임 중이면 게임을 끈 뒤로 미룬다.</summary>
    private void AskRankOnFirstRun()
    {
        _settings.RankFirstAsked = true;
        if (GameRunning())
        {
            _settings.RankAskPending = true;
            _settings.Save();
            return;
        }
        _settings.Save();
        OpenWindow();
        ShowRankConsent();
    }

    private void Balloon(string text)
    {
        try
        {
            _tray.BalloonTipTitle = AppTitle;
            _tray.BalloonTipText = text;
            _tray.ShowBalloonTip(4000);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>서명된 목록의 최신 앱 버전이 이 앱보다 높으면 트레이 메뉴 맨 위 '새 버전 받기'를 보이고, 버전마다 한 번 풍선으로 알린다.</summary>
    private void ShowNewApp()
    {
        var newer = ContentStore.Older(ContentStore.AppVersion, _latestApp);
        _newAppItem.Visible = newer;
        if (!newer)
        {
            return;
        }
        _newAppItem.Text = NewAppText;
        if (_settings.NotifiedApp != _latestApp)
        {
            _settings.NotifiedApp = _latestApp;
            _settings.Save();
            Balloon(Lang.T($"새 버전 {_latestApp}이 나왔습니다. 트레이 메뉴의 '새 버전 받기'에서 받을 수 있습니다.",
                $"Version {_latestApp} is out. Get it from 'Get the new version' in the tray menu."));
        }
    }

    /// <summary>켜 둔 동안 6시간마다 목록만 받아 본다 — 새 자료 판이면 다시 켤 준비(게임이 꺼졌을 때 OnRankTimer가 다시 켬), 새 앱이면 알림.</summary>
    private async Task CheckContentAsync()
    {
        ContentStore.Manifest? m;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(ContentStore.UserAgent);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var url = _settings.ContentUrl.EndsWith('/') ? _settings.ContentUrl : _settings.ContentUrl + "/";
            m = await ContentStore.PeekAsync(http, url, ManifestKey.SpkiBase64, cts.Token);
        }
        catch (Exception e) when (e is UriFormatException or InvalidOperationException or HttpRequestException)
        {
            m = null;
        }
        _log.Write("content-check", new { version = m?.Version, used = _home.ContentVersion, latestApp = m?.LatestApp });
        if (m is null)
        {
            return;
        }
        if (m.LatestApp != _latestApp)
        {
            _latestApp = m.LatestApp;
            _window.SetNotice(Notice());
            ShowNewApp();
        }
        if (m.Version > _home.ContentVersion && m.Contract <= ContentStore.AppContract)
        {
            _restartPending = true;
        }
    }

    /// <summary>새 자료를 쓰려고 다시 켜도 되는 때 — 게임이 꺼져 있고, 추천 창을 쓰는 중(포커스)이 아니고, 동의 창도 없을 때.</summary>
    private void RestartIfIdle()
    {
        if (!_restartPending || _consentOpen || GameRunning() || (_window.Visible && _window.ContainsFocus))
        {
            return;
        }
        _restartPending = false;
        _log.Write("content-restart", new { used = _home.ContentVersion });
        Program.Restart();   // 새 프로세스가 '끝내 달라'고 알려 오면 그때 끝난다(SingleInstance)
    }

    /// <summary>추천 창 맨 위에 늘 보일 자료 안내(새 앱 필요 · 새 앱 있음 · 받기 실패). 문제없으면 null.</summary>
    internal static string NoOverlayNotice => Lang.T(
        "이 PC의 Windows는 채팅 번역을 게임 화면 위에 띄우지 못합니다(Windows 10 2004 이상 필요). 번역은 추천 창에서 확인해 주십시오.",
        "Windows on this PC cannot show chat translations over the game screen (Windows 10 version 2004 or later is required). Read the translations in the recommendation window.");

    /// <summary>캡처에서 빠지는 창을 이 Windows가 지원하는가 — 안 되면 채팅 번역 겹침이 꺼진다(밴픽 요약 카드는 읽는 칸과 겹치지 않아 그대로 뜬다).</summary>
    private bool OverlaySupported => _overlay.Excluded && _draftOverlay.Excluded;

    /// <summary>알릴 일인가 — 채팅 번역이 깔려 있고 겹침을 켜 둔 사람에게만.</summary>
    private bool NoOverlayMatters => !OverlaySupported && _chat.Installed && _settings.ChatOverlay;

    private string? Notice()
    {
        var content = ContentNotice(_home, _update, _latestApp);
        if (!NoOverlayMatters)
        {
            return content;
        }
        return content is null ? NoOverlayNotice : content + " " + NoOverlayNotice;
    }

    /// <summary>건의에 붙이는 앱 환경 한 줄(개인 정보 없음).</summary>
    private string Diag()
    {
        var (size, black) = _watcher.Seen();
        var blackText = black is { } b && DateTime.Now - b < TimeSpan.FromHours(2) ? "최근 있음" : "없음";
        return $"앱 {ContentStore.AppVersion} · Windows {Environment.OSVersion.Version} · 캡처 빼기 {(OverlaySupported ? "지원" : "미지원")} · 게임 화면 {size} · 검은 화면 {blackText}";
    }

    private static string? ContentNotice(Home home, ContentStore.Result? update, string latestApp)
    {
        if (update?.NeedsNewApp == true)
        {
            return Lang.T("새 버전의 HerosSearch Companion이 필요합니다. 트레이 메뉴의 '새 버전 받기' 또는 hots.herossearch.com/companion에서 받아 주십시오.",
                "A newer version of HerosSearch Companion is required. Get it from 'Get the new version' in the tray menu or at hots.herossearch.com/companion.");
        }
        var notes = new List<string>();
        if (ContentStore.Older(ContentStore.AppVersion, latestApp))
        {
            notes.Add(Lang.T($"새 버전 {latestApp}이 나왔습니다(지금 {ContentStore.AppVersion}). 트레이 메뉴의 '새 버전 받기'에서 받을 수 있습니다.",
                $"Version {latestApp} is out (this is {ContentStore.AppVersion}). Get it from 'Get the new version' in the tray menu."));
        }
        if (update is not null && (update.Status.StartsWith("받기 실패") || update.Status.StartsWith("거부")))
        {
            var day = $"{home.ContentVersion / 100000000}-{home.ContentVersion / 1000000 % 100:00}-{home.ContentVersion / 10000 % 100:00}";
            notes.Add(home.ContentVersion > 0
                ? Lang.T($"최신 추천 자료를 받지 못해 {day} 판으로 추천합니다.", $"The latest recommendation data could not be downloaded, so the {day} data is used.")
                : Lang.T("추천 자료를 받지 못해 설치 때의 자료로 추천합니다.", "The recommendation data could not be downloaded, so the data installed with the app is used."));
        }
        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    private void OnBoard(string json)
    {
        _window.PostBoard(json);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var phase = root.TryGetProperty("phase", out var p) ? p.GetString() : null;
            var draft = root.TryGetProperty("draftId", out var d) ? d.GetString() : null;
            if (phase == "draft" && draft is not null && draft != _shownDraft)
            {
                _shownDraft = draft;
                ResetChat("draft");
                _window.ShowPassive();
            }
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>판 끝 = 히오스가 리플레이 파일(*.StormReplay)을 쓴 때 — 채팅 목록을 비우고 판 뒤 평가를 돌린다.
    /// 밴픽에서 나간 판처럼 리플레이가 없으면 다음 밴픽 시작 때 비운다.</summary>
    private FileSystemWatcher? WatchReplays()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Heroes of the Storm", "Accounts");
        if (!Directory.Exists(dir))
        {
            return null;
        }
        try
        {
            var w = new FileSystemWatcher(dir, "*.StormReplay") { IncludeSubdirectories = true };
            FileSystemEventHandler onFile = (_, e) =>
            {
                _ui.Post(_ => ResetChat("replay", e.Name), null);
                _watcher.OnReplay();
                _nextEnv = DateTime.MinValue;
                _postGame.OnReplay(e.FullPath);
            };
            w.Created += onFile;
            w.Renamed += (_, e) => onFile(w, e);
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            _log.Error(e);
            return null;
        }
    }

    private void OnRankTimer()
    {
        _rankTimer.Interval = 30000;
        var now = DateTime.Now;
        if (now >= _nextEnv)
        {
            _nextEnv = now + TimeSpan.FromMinutes(10);
            PostEnv();
        }
        if (_settings.RankAskPending && _settings.RankShare is null && !_consentOpen && !GameRunning())
        {
            ShowRankConsent();
        }
        RestartIfIdle();
    }

    private static bool GameRunning()
    {
        foreach (var name in new[] { "HeroesOfTheStorm_x64", "HeroesOfTheStorm" })
        {
            var ps = Process.GetProcessesByName(name);
            foreach (var p in ps)
            {
                p.Dispose();
            }
            if (ps.Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>동의 창(앱 창 위, 모달). 동의 = 보낼 칸에 남기기 시작, 끄기 = 보낼 칸 삭제, 그냥 닫기 = 그대로(아직 안 물음이면 다음 등급전에 다시 묻는다).</summary>
    private void ShowRankConsent()
    {
        if (_consentOpen)
        {
            return;
        }
        _consentOpen = true;
        try
        {
            using var form = new RankConsentForm(_uploader, _icon);
            if (_window.Visible)
            {
                form.StartPosition = FormStartPosition.CenterParent;
                form.ShowDialog(_window);
            }
            else
            {
                form.TopMost = true;
                form.ShowDialog();
            }
            if (form.Choice is { } on)
            {
                _settings.RankShare = on;
                if (!on)
                {
                    _outbox.Delete();
                }
            }
            _settings.RankAskPending = false;
            _settings.Save();
            _rankItem.Checked = _settings.RankShare == true;
            _log.Write("rank-consent", new { choice = form.Choice, share = _settings.RankShare });
        }
        finally
        {
            _consentOpen = false;
        }
        PostEnv();
    }

    /// <summary>페이지에 업로더 유무 · 이 PC 최근 30일 리플레이 수를 알린다(내 계정 카드의 업로더 안내). 파일 세기는 UI 밖에서.</summary>
    private void PostEnv()
    {
        Task.Run(() =>
        {
            var up = _uploader.Present();
            var n = LocalReplays.CountRecent(LocalReplays.DefaultAccountsDir, DateTime.UtcNow, TimeSpan.FromDays(30));
            _ui.Post(_ => _window.PostEnv(up, n, _settings.RankShare, Diag()), null);
        });
    }

    private void ResetChat(string reason, string? file = null)
    {
        var now = DateTime.Now;
        if (now - _chatReset < TimeSpan.FromSeconds(30))
        {
            return;
        }
        _chatReset = now;
        _window.ResetChat();
        _overlay.Clear();
        _log.Write("chat-reset", new { reason, file });
    }

    /// <summary>한국어 → 중국어로 옮겨 클립보드에 넣는다(게임 채팅에 Ctrl+V로 붙여 넣게).</summary>
    private async Task SendChinese(int id, string text)
    {
        var (zh, back, error) = await _chat.ToChinese(text).ConfigureAwait(false);
        _ui.Post(_ =>
        {
            var copied = false;
            if (error is null)
            {
                try
                {
                    Clipboard.SetText(zh);
                    copied = true;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                }
            }
            _window.PostChinese(id, zh, back, error, copied);
        }, null);
    }

    private void OpenWindow()
    {
        _window.ShowPassive();
        _window.Activate();
    }

    /// <summary>exe에 박힌 app.ico — 단일 파일 publish에서도 ExecutablePath가 exe 자신이다.</summary>
    private static Icon LoadAppIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch (Exception)
        {
            return SystemIcons.Application;
        }
    }

    private static void OpenFolder(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    /// <summary>사이트 주소(고정 상수만 넘긴다)를 기본 브라우저로.</summary>
    private static void OpenSite(string uri) => OpenFolder(uri);

    protected override void ExitThreadCore()
    {
        _rankTimer.Dispose();
        _contentTimer.Dispose();
        _watcher.Dispose();
        _replays?.Dispose();
        _chat.Dispose();
        _overlay.Dispose();
        _draftOverlay.Dispose();
        _faces.Dispose();
        _tray.Visible = false;
        _window.Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Windows 로그인 때 자동 실행(HKCU Run) — 기본은 꺼짐, 트레이 메뉴로만 켠다.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "HerosSearchCompanion";

    public static bool IsEnabled()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string;
    }

    public static void Set(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (on && Environment.ProcessPath is { } exe)
            {
                k.SetValue(Name, $"\"{exe}\"");
            }
            else
            {
                k.DeleteValue(Name, throwOnMissingValue: false);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
        }
    }

    /// <summary>켜져 있으면 지금 exe를 가리키게 고친다 — 새 exe를 다른 폴더(다운로드 폴더의 '(1)' 사본 등)에서 켜도 다음 로그인 때 새 것이 뜨게.
    /// 꺼져 있으면 건드리지 않는다.</summary>
    public static void Refresh() => Refresh(RunKey, Name, Environment.ProcessPath);

    internal static bool Refresh(string keyPath, string name, string? exe)
    {
        if (string.IsNullOrEmpty(exe))
        {
            return false;
        }
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
            var want = $"\"{exe}\"";
            if (k?.GetValue(name) is string have && !string.Equals(have, want, StringComparison.OrdinalIgnoreCase))
            {
                k.SetValue(name, want);
                return true;
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
        }
        return false;
    }
}
