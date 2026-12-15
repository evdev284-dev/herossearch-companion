namespace BDraftCompanion;

/// <summary>
/// 평소 = 트레이 앱(히오스 밴픽 화면을 알아채 추천 창을 띄움).
/// <c>--image &lt;jpg&gt; [--image …] --out &lt;json&gt;</c> = 저장한 스크린샷을 읽어 결과만 쓴다(창 없음, 칸 위치 · 대조 점검용).
/// </summary>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--overlay-test")
        {
            ApplicationConfiguration.Initialize();
            return ChatOverlay.SelfTest(args[1]);
        }
        if (args.Length == 4 && args[0] == "--overlay-preview")
        {
            return ChatOverlay.Preview(args[1], args[2], args[3]);
        }
        if (args.Length == 5 && args[0] == "--draft-overlay-preview")
        {
            // --draft-overlay-preview HOME SHOT.jpg SUMMARY.json OUT.png
            return DraftOverlay.Preview(Home.Load(args[1]), args[2], args[3], args[4]);
        }
        if (args.Length == 4 && args[0] == "--draft-overlay-test")
        {
            // --draft-overlay-test HOME SUMMARY.json OUT.json
            ApplicationConfiguration.Initialize();
            return DraftOverlay.SelfTest(Home.Load(args[1]), args[2], args[3]);
        }
        if (args.Length == 2 && args[0] == "--seed-content")
        {
            // --seed-content HOME — exe에 넣은 첫 자료만 깔아 보고 결과를 쓴다(점검용, 실행 중인 앱과 겹쳐도 됨)
            var dir = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(Path.Combine(dir, "logs"));
            var s = ContentStore.SeedIfNeeded(Path.Combine(dir, "content"), ManifestKey.SpkiBase64);
            var m = ContentStore.Installed(Path.Combine(dir, "content"), ManifestKey.SpkiBase64);
            File.WriteAllText(Path.Combine(dir, "logs", "seed-content.json"), System.Text.Json.JsonSerializer.Serialize(
                new { status = s, version = m?.Version, files = m?.Files.Count, latestApp = m?.LatestApp, app = ContentStore.AppVersion }));
            return m is null ? 1 : 0;
        }
        if (args.Length == 2 && args[0] == "--update-content")
        {
            // --update-content HOME — 트레이 없이 원격 자료만 받아 보고 결과를 쓴다(점검용, 실행 중인 앱과 겹쳐도 됨)
            var dir = Path.GetFullPath(args[1]);
            var r = UpdateContent(dir);
            var h = Home.Load(dir);
            File.WriteAllText(Path.Combine(h.LogDir, "update-content.json"), System.Text.Json.JsonSerializer.Serialize(
                new { status = r?.Status, version = r?.Version, needsNewApp = r?.NeedsNewApp, used = h.ContentVersion, root = h.ContentRoot, app = ContentStore.AppVersion }));
            return r is null || r.Status is "받음" or "최신" ? 0 : 1;
        }
        if (args.Length >= 4 && args[0] == "--ranks")
        {
            // --ranks HOME OUT.json IMG… — 저장 화면에서 로딩 화면 랭크만 읽어 결과를 쓴다(점검용)
            var lr = new LoadingRanks(Home.Load(args[1]).AssetDir);
            var res = Images(args.Skip(3)).Select(img => new { img, ranks = lr.Read(Frame.Load(img)) }).ToList();
            File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(res, Json.Options));
            return 0;
        }
        if (args.Length >= 4 && args[0] == "--loading")
        {
            // --loading HOME OUT.json IMG… — 저장 화면에서 로딩 화면 영웅 이름 · 내 카드만 읽어 결과를 쓴다(점검용)
            var home = Home.Load(args[1]);
            var lr = new LoadingRanks(home.AssetDir);
            var ocr = new MapOcr(home.Maps);
            var lh = new LoadingHeroes(ocr, home.Heroes);
            var res = Images(args.Skip(3)).Select(img =>
            {
                var fr = Frame.Load(img);
                var loading = lr.IsLoading(fr);
                var map = loading ? ocr.Read(fr, GameWatcher.LoadingMap(fr)) : default;
                return new
                {
                    img,
                    title = Math.Round(lr.TitleScore(fr), 3),
                    shape = Math.Round(lr.TitleShape(fr), 3),
                    cards = Math.Round(LoadingRanks.CardScore(fr), 1),
                    loading,
                    map = map.Map,
                    mapText = map.Text,
                    heroes = loading ? lh.Read(fr, LoadingRanks.UsLeft(fr)) : null,
                };
            }).ToList();
            File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(res, Json.Options));
            return 0;
        }
        var opts = Options.Parse(args);
        if (opts.Images.Count > 0)
        {
            var h = Home.Load(opts.HomeDir);
            return OfflineCheck.Run(h, opts.Images, opts.OutPath ?? Path.Combine(h.LogDir, "offline-check.json"));
        }

        // 이미 떠 있으면 그 앱을 끝내고 이어받는다(새 exe로 바꿔 켤 때 · 같은 exe를 다시 눌렀을 때 · 새 자료를 받으려 스스로 다시 켤 때)
        ApplicationConfiguration.Initialize();
        Lang.Init(Settings.Load(Path.Combine(DataDir(opts), "settings.json")).Lang);
        var restarted = args.Contains(RestartedFlag);
        var mutex = SingleInstance.Acquire(TimeSpan.FromSeconds(15)) ?? (restarted ? null : AskToReplaceOlder());
        if (mutex is null)
        {
            return 0;
        }
        try
        {
            if (!WebView2Ready())
            {
                return 1;
            }
            var dataDir = DataDir(opts);
            Directory.CreateDirectory(dataDir);
            var seed = SeedContent(dataDir);
            var update = UpdateContent(dataDir);
            var home = Home.Load(opts.HomeDir);
            using var context = new CompanionContext(home, update, seed, quiet: restarted);
            var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            using var quit = SingleInstance.ListenForQuit(() => ui.Post(_ => context.ExitThread(), null));
            Application.Run(context);
            return 0;
        }
        finally
        {
            SingleInstance.Release(mutex);
        }
    }

    private static string DataDir(Options opts) =>
        opts.HomeDir is null ? Home.ResolveDataDir(Path.GetFullPath(AppContext.BaseDirectory)) : Path.GetFullPath(opts.HomeDir);

    /// <summary>점검용 그림 목록 — '@파일'은 한 줄에 경로 하나인 목록 파일.</summary>
    internal static IEnumerable<string> Images(IEnumerable<string> args) =>
        args.SelectMany(a => a.StartsWith('@') ? File.ReadAllLines(a[1..]).Where(l => l.Trim().Length > 0).Select(l => l.Trim()) : new[] { a });

    /// <summary>떠 있는 앱이 '끝내 달라'를 듣지 못하는 예전 판일 때 — 한 번 묻고, 그렇다고 하면 그 프로세스를 닫는다.</summary>
    private static Mutex? AskToReplaceOlder()
    {
        var r = MessageBox.Show(Lang.T("이전 버전의 HerosSearch Companion이 실행 중입니다. 이전 버전을 끝내고 이 버전으로 바꿀까요?",
                "An earlier version of HerosSearch Companion is running. Close it and switch to this version?"),
            "HerosSearch Companion", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes)
        {
            return null;
        }
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id != self.Id && p.SessionId == self.SessionId
                        && p.ProcessName.StartsWith("HerosSearchCompanion", StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }
        return SingleInstance.Acquire(TimeSpan.FromSeconds(10));
    }

    /// <summary>스스로 다시 켤 때 붙이는 표시 — '켜졌습니다' 풍선을 띄우지 않는다.</summary>
    public const string RestartedFlag = "--restarted";

    /// <summary>새 자료를 쓰려고 앱을 다시 켠다 — 새 프로세스가 이 앱에 '끝내 달라'고 알리고 잠금을 넘겨받는다(<see cref="SingleInstance"/>).</summary>
    public static bool Restart()
    {
        if (Environment.ProcessPath is not { } exe)
        {
            return false;
        }
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in Environment.GetCommandLineArgs().Skip(1).Where(a => a != RestartedFlag))
            {
                psi.ArgumentList.Add(a);
            }
            psi.ArgumentList.Add(RestartedFlag);
            System.Diagnostics.Process.Start(psi)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>추천 창(WebView2) 런타임이 있는가 — 없으면 받는 곳을 안내하고 끝낸다(Windows 11 · 대부분의 Windows 10에는 깔려 있다).</summary>
    private static bool WebView2Ready()
    {
        try
        {
            if (!string.IsNullOrEmpty(Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString()))
            {
                return true;
            }
        }
        catch (Exception e) when (e is Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException or DllNotFoundException or BadImageFormatException)
        {
        }
        var r = MessageBox.Show(
            Lang.T("HerosSearch Companion의 추천 창에는 Microsoft Edge WebView2 런타임이 필요합니다.\n이 PC에서 찾지 못했습니다.\n\n" +
                "Microsoft의 받는 곳을 열까요? 설치한 뒤 이 앱을 다시 켜 주십시오.",
                "The HerosSearch Companion window needs the Microsoft Edge WebView2 Runtime.\nIt was not found on this PC.\n\n" +
                "Open Microsoft's download page? Start this app again after installing it."),
            "HerosSearch Companion", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (r == DialogResult.Yes)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true })?.Dispose();
            }
            catch (Exception)
            {
            }
        }
        return false;
    }

    /// <summary>exe에 함께 넣은 첫 자료를 깐다(받은 자료가 없거나 더 낮은 판일 때만). 원격 자료를 끈 운영자 본인판은 건너뛴다.</summary>
    private static string? SeedContent(string dir)
    {
        var settings = Settings.Load(Path.Combine(dir, "settings.json"));
        return settings.RemoteContent ? ContentStore.SeedIfNeeded(Path.Combine(dir, "content"), ManifestKey.SpkiBase64) : null;
    }

    /// <summary>시작할 때 한 번 — 서버의 자료가 새 판이면 받는다(최대 20초, 실패하면 지금 자료로). 다른 인스턴스가 없을 때만 부른다.</summary>
    private static ContentStore.Result? UpdateContent(string dir)
    {
        var settings = Settings.Load(Path.Combine(dir, "settings.json"));
        if (!settings.RemoteContent)
        {
            return null;
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(ContentStore.UserAgent);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var url = settings.ContentUrl.EndsWith('/') ? settings.ContentUrl : settings.ContentUrl + "/";
            return Task.Run(() => ContentStore.UpdateAsync(http, url, Path.Combine(dir, "content"), ManifestKey.SpkiBase64, cts.Token)).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UriFormatException or InvalidOperationException)
        {
            return new ContentStore.Result("받기 실패(" + e.GetType().Name + ")", 0, false);
        }
    }
}

/// <summary>명령줄: <c>[--home DIR] [--image JPG]… [--out JSON]</c>.</summary>
internal sealed class Options
{
    /// <summary>null = 기본 자리(Home.Load).</summary>
    public string? HomeDir { get; private set; }
    public List<string> Images { get; } = new();
    public string? OutPath { get; private set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var next = i + 1 < args.Length ? args[i + 1] : null;
            if (next is null)
            {
                break;
            }
            switch (args[i])
            {
                case "--home": o.HomeDir = next; i++; break;
                case "--image": o.Images.AddRange(Program.Images(new[] { next })); i++; break;
                case "--out": o.OutPath = next; i++; break;
            }
        }
        return o;
    }
}
