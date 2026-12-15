using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 채팅 번역 곁 프로그램(translator/chat_translate.py, 127.0.0.1:8793)을 띄우고 채팅 칸 화소를 넘긴다.
/// 문자 인식 · 번역은 곁 프로그램이 이 PC 안에서 한다(밖으로 보내는 것 없음). 곁 프로그램이 없거나 준비 전이면 조용히 건너뛴다.
/// 한 번에 한 장만 보낸다 — 앞 요청이 안 끝났으면 이번 장은 버린다(게임 화면 읽기를 붙잡지 않음).
/// </summary>
internal sealed class ChatTranslator : IDisposable
{
    private static readonly Uri Base = new("http://127.0.0.1:8793/");
    private static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(5);

    private readonly Home _home;
    private readonly Settings _settings;
    private readonly JsonlLog _log;
    private readonly HttpClient _http = new() { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(20) };
    private Process? _proc;
    private int _busy;
    private DateTime _nextHealth = DateTime.MinValue;
    private volatile bool _ready;
    private LText _status = LText.Empty;

    public event Action<string>? Lines;
    /// <summary>읽은 장마다 — 그 장에 보이는 번역 줄들(겹침 창용, 빈 목록이면 보이는 줄 없음).</summary>
    public event Action<ChatPlace, IReadOnlyList<OverlayLine>>? Visible;
    public event Action<LText>? Status;

    public ChatTranslator(Home home, Settings settings, JsonlLog log)
    {
        _home = home;
        _settings = settings;
        _log = log;
    }

    private string Script => Path.Combine(_home.Dir, "translator", "chat_translate.py");

    public bool Installed => File.Exists(Script);

    /// <summary>켜져 있고 설치돼 있으면 곁 프로그램을 띄운다(이미 떠 있는 것이 응답하면 그대로 쓴다).</summary>
    public void Start()
    {
        if (!_settings.ChatTranslate || !Installed || _proc is { HasExited: false })
        {
            return;
        }
        if (Health().GetAwaiter().GetResult() is not null)
        {
            return;
        }
        try
        {
            _proc = Process.Start(new ProcessStartInfo(_settings.PythonPath, $"\"{Script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(Script)!,
                Environment = { ["PYTHONUTF8"] = "1" },
            });
            if (_proc is not null)
            {
                _proc.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            _log.Write("chat-start", new { python = _settings.PythonPath, pid = _proc?.Id });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.Error(e);
            SetStatus(new LText("채팅 번역을 켜지 못했습니다(파이썬 실행 실패)", "Could not start chat translation (Python failed to run)"));
        }
    }

    public void Stop()
    {
        _ready = false;
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        _proc?.Dispose();
        _proc = null;
        SetStatus(LText.Empty);
    }

    /// <summary>채팅 칸 하나를 보낸다(감시 줄에서 부름 — 기다리지 않음). place.Origin = f의 왼쪽 위가 게임 그림 영역에서 놓인 자리.</summary>
    public void Offer(Frame f, Rectangle region, string kind, ChatPlace place)
    {
        if (!_settings.ChatTranslate || !Installed)
        {
            return;
        }
        var now = DateTime.Now;
        if (!_ready)
        {
            if (now >= _nextHealth)
            {
                _nextHealth = now + HealthEvery;
                _ = Task.Run(CheckReady);
            }
            return;
        }
        region.Intersect(new Rectangle(0, 0, f.Width, f.Height));
        if (region.Width < 16 || region.Height < 16 || Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }
        var crop = f.Crop(region);
        var at = place with { Origin = new Point(place.Origin.X + region.X, place.Origin.Y + region.Y) };
        _ = Task.Run(async () =>
        {
            try
            {
                await Send(crop, kind, at).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    private async Task CheckReady()
    {
        if (_proc is { HasExited: true })
        {
            _log.Write("chat-exit", new { code = _proc.ExitCode });
            _proc.Dispose();
            _proc = null;
            Start();
        }
        var h = await Health().ConfigureAwait(false);
        if (h is null)
        {
            SetStatus(new LText("채팅 번역 준비 중", "Chat translation is starting"));
            return;
        }
        var root = h.Value;
        if (root.TryGetProperty("ready", out var r) && r.GetBoolean())
        {
            _ready = true;
            SetStatus(new LText("채팅 번역 켜짐", "Chat translation is on"));
        }
        else if (root.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } err)
        {
            SetStatus(new LText("채팅 번역을 쓸 수 없습니다 — " + err, "Chat translation is unavailable — " + err));
        }
        else
        {
            SetStatus(new LText("채팅 번역 모델을 불러오는 중", "Loading the chat translation model"));
        }
    }

    private async Task<JsonElement?> Health()
    {
        try
        {
            using var res = await _http.GetAsync("health").ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false));
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task Send(Frame crop, string kind, ChatPlace place)
    {
        try
        {
            using var body = new ByteArrayContent(crop.Bgra);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var req = new HttpRequestMessage(HttpMethod.Post, "read") { Content = body };
            req.Headers.Add("X-W", crop.Width.ToString());
            req.Headers.Add("X-H", crop.Height.ToString());
            req.Headers.Add("X-Kind", kind);
            using var res = await _http.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _ready = false;
                return;
            }
            var json = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("lines", out var lines) && lines.GetArrayLength() > 0)
            {
                Lines?.Invoke(JsonSerializer.Serialize(new { type = "chat", kind, time = DateTime.Now.ToString("HH:mm:ss"), lines }, Json.Options));
            }
            Visible?.Invoke(place, ParseVisible(doc.RootElement));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            _ready = false;
        }
    }

    /// <summary>곁 프로그램 답의 visible — [{ko, x, y, w, h}](잘라 보낸 장 안 좌표). 옛 곁 프로그램이면 빈 목록.</summary>
    internal static IReadOnlyList<OverlayLine> ParseVisible(JsonElement root)
    {
        if (!root.TryGetProperty("visible", out var vis) || vis.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<OverlayLine>();
        }
        var list = new List<OverlayLine>();
        foreach (var v in vis.EnumerateArray())
        {
            var ko = v.TryGetProperty("ko", out var k) ? k.GetString() ?? "" : "";
            if (ko.Length == 0)
            {
                continue;
            }
            int N(string name) => v.TryGetProperty(name, out var e) && e.TryGetInt32(out var n) ? n : 0;
            list.Add(new OverlayLine(ko, new Rectangle(N("x"), N("y"), N("w"), N("h"))));
        }
        return list;
    }

    /// <summary>한국어 한 줄 → 중국어(간체). 돌려주는 back은 그 중국어를 다시 한국어로 옮긴 것(뜻 확인용).</summary>
    public async Task<(string Zh, string Back, string? Error)> ToChinese(string text)
    {
        if (!_settings.ChatTranslate || !Installed)
        {
            return ("", "", Lang.T("채팅 번역이 꺼져 있습니다(트레이 메뉴에서 켭니다)", "Chat translation is off (turn it on from the tray menu)"));
        }
        try
        {
            using var body = new StringContent(JsonSerializer.Serialize(new { text }), System.Text.Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync("ko2zh", body).ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                return ("", "", Lang.T("번역 모델을 불러오는 중입니다 — 잠시 뒤 다시 보내 주십시오", "The translation model is still loading — send it again in a moment"));
            }
            if (!res.IsSuccessStatusCode)
            {
                return ("", "", Lang.T($"번역하지 못했습니다({(int)res.StatusCode})", $"Could not translate ({(int)res.StatusCode})"));
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false));
            var root = doc.RootElement;
            var zh = root.TryGetProperty("zh", out var z) ? z.GetString() ?? "" : "";
            var back = root.TryGetProperty("back", out var b) ? b.GetString() ?? "" : "";
            return zh.Length > 0 ? (zh, back, null) : ("", "", Lang.T("번역 결과가 비었습니다", "The translation came back empty"));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return ("", "", Lang.T("번역 프로그램에 닿지 못했습니다", "Could not reach the translation program"));
        }
    }

    private void SetStatus(LText text)
    {
        if (text == _status)
        {
            return;
        }
        _status = text;
        Status?.Invoke(text);
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
    }
}
