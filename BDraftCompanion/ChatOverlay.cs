using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BDraftCompanion;

/// <summary>채팅 칸을 잘라 보낸 자리 — 게임 창 그림 영역(화면 좌표) · 게임 창 · 잘라낸 장의 왼쪽 위(그림 영역 안 좌표).</summary>
internal sealed record ChatPlace(Rectangle Game, IntPtr Hwnd, Point Origin);

/// <summary>한 장에 보인 번역 줄 하나 — box는 잘라낸 장 안 좌표(원문 줄 전체를 감싼 상자).</summary>
internal sealed record OverlayLine(string Ko, Rectangle Box);

/// <summary>
/// 게임 화면 위 채팅 번역 겹침 창: 투명 · 클릭 통과 · 포커스 안 뺏음 · 작업 표시줄에 안 뜸 · 맨 위.
/// 게임 프로그램에는 끼어들지 않고(그 위에 따로 그린 창), 화면 캡처에서는 빠진다(WDA_EXCLUDEFROMCAPTURE —
/// 앱이 CopyFromScreen으로 채팅을 읽으므로 이게 안 되면 우리 글자를 다시 읽게 돼 겹침을 아예 쓰지 않는다).
/// 원문 줄이 화면에 보이는 동안만 그 줄 바로 오른쪽(자리가 모자라면 왼쪽)에 노란 글씨 알약을 띄운다.
/// </summary>
internal sealed class ChatOverlay : Form
{
    private readonly JsonlLog _log;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly LineHold _hold = new();
    private ChatPlace? _place;
    private string _drawn = "";
    private bool _shown;

    /// <summary>캡처에서 빼기가 됐는가 — false면 겹침을 그리지 않는다.</summary>
    public bool Excluded { get; private set; }

    /// <summary>자체 시험용 — 캡처 빼기 · 앞 창 조건 없이 그린다.</summary>
    private bool _test;

    public ChatOverlay(JsonlLog log)
    {
        _log = log;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = new Rectangle(0, 0, 1, 1);
        Text = Lang.T("밴픽 도우미 채팅 겹침", "Draft helper chat overlay");
        _timer.Tick += (_, _) => Sync(DateTime.Now);
        _ = Handle; // 창 손잡이를 바로 만들어 캡처 빼기를 건다(보이기 전)
        _timer.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WsExLayered = 0x80000, WsExTransparent = 0x20, WsExNoActivate = 0x8000000, WsExToolWindow = 0x80, WsExTopMost = 0x8;
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTransparent | WsExNoActivate | WsExToolWindow | WsExTopMost;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const uint WdaExcludeFromCapture = 0x11;
        Excluded = OverlayNative.SetWindowDisplayAffinity(Handle, WdaExcludeFromCapture);
        _log.Write("overlay", new { excluded = Excluded, error = Excluded ? 0 : Marshal.GetLastWin32Error() });
    }

    /// <summary>새로 읽은 장의 보이는 줄들(빈 목록 = 지금 보이는 번역 줄 없음).</summary>
    public void SetLines(ChatPlace place, IReadOnlyList<OverlayLine> lines)
    {
        var now = DateTime.Now;
        if (_place is { } old && (old.Game != place.Game || old.Origin != place.Origin))
        {
            _hold.Drop(); // 창이 옮겨졌거나 밴픽 ↔ 게임 칸이 바뀜 — 앞 좌표는 버린다
        }
        _place = place;
        _hold.Seen(lines, now);
        Sync(now);
    }

    public void Clear()
    {
        _hold.Clear();
        Sync(DateTime.Now);
    }

    private void Sync(DateTime now)
    {
        var place = _place;
        var lines = _hold.Current(now);
        var on = (Excluded || _test) && place is not null && lines.Count > 0 && (_test || GameInFront(place.Hwnd));
        if (!on)
        {
            if (_shown)
            {
                OverlayNative.HideWindow(Handle);
                _shown = false;
                _drawn = "";
            }
            return;
        }
        var key = place!.Game + "|" + place.Origin + "|" + string.Join("\n", lines.Select(l => l.Ko + "@" + l.Box));
        if (key != _drawn)
        {
            _drawn = key;
            Render(place, lines);
            // 알약 자리가 바뀔 때마다 남긴다 — 떨림 · 엉뚱한 자리 신고를 기록으로 되짚기 위함(바뀔 때만이라 양이 적다)
            _log.Write("overlay-draw", new { lines = lines.Select(l => new { l.Ko, l.Box.X, l.Box.Y, l.Box.Width, l.Box.Height }) });
        }
        if (!_shown)
        {
            OverlayNative.ShowNoActivateTopMost(Handle);
            _shown = true;
        }
    }

    /// <summary>앞에 있는 창이 게임이거나 이 앱(추천 창에서 중국어 입력 중)일 때만 띄운다 — 다른 프로그램 위에는 안 그린다.</summary>
    internal static bool GameInFront(IntPtr game)
    {
        var fg = OverlayNative.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return false;
        }
        if (fg == game)
        {
            return true;
        }
        OverlayNative.GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private void Render(ChatPlace place, IReadOnlyList<OverlayLine> lines)
    {
        using var bmp = new Bitmap(place.Game.Width, place.Game.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            DrawLines(g, place.Game.Size, place.Origin, lines);
        }
        OverlayNative.Blit(Handle, bmp, place.Game.Location);
    }

    internal static void DrawLines(Graphics g, Size size, Point origin, IReadOnlyList<OverlayLine> lines)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var u = size.Height / 1080f;
        foreach (var line in lines)
        {
            DrawPill(g, size, origin, line, u);
        }
    }

    /// <summary><c>--overlay-preview SHOT.jpg VISIBLE.json OUT.png</c>: 게임 스크린샷 위에 겹침을 그려 본다(시안 · 위치 확인용).
    /// VISIBLE.json = {"origin": [x, y], "visible": [{ko, x, y, w, h}]} — 곁 프로그램 답 그대로 + 잘라낸 칸 자리.</summary>
    internal static int Preview(string shot, string json, string outPath)
    {
        using var bmp = new Bitmap(shot);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
        var o = doc.RootElement.GetProperty("origin");
        var origin = new Point(o[0].GetInt32(), o[1].GetInt32());
        using (var g = Graphics.FromImage(bmp))
        {
            DrawLines(g, bmp.Size, origin, ChatTranslator.ParseVisible(doc.RootElement));
        }
        bmp.Save(outPath, ImageFormat.Png);
        return 0;
    }

    /// <summary>알약 하나 — 원문 줄 높이에 맞춘 글씨, 줄 오른쪽 6px(기준 화면) 뒤. 화면 밖으로 나가면 줄 왼쪽에 붙인다.</summary>
    internal static RectangleF PillRect(Size screen, Point origin, Rectangle box, SizeF text, float u)
    {
        var padX = 6 * u;
        var padY = 2 * u;
        var gap = 6 * u;
        var w = text.Width + padX * 2;
        var h = text.Height + padY * 2;
        var cy = origin.Y + box.Y + box.Height / 2f;
        var x = origin.X + box.Right + gap;
        if (x + w > screen.Width - 4)
        {
            x = Math.Max(4, origin.X + box.X - gap - w);
        }
        var y = Math.Clamp(cy - h / 2, 0, Math.Max(0, screen.Height - h));
        return new RectangleF(x, y, w, h);
    }

    private static void DrawPill(Graphics g, Size screen, Point origin, OverlayLine line, float u)
    {
        var px = Math.Clamp(line.Box.Height * 0.54f, 12 * u, 20 * u);
        using var font = new Font("Malgun Gothic", px, FontStyle.Bold, GraphicsUnit.Pixel);
        var text = g.MeasureString(line.Ko, font, PointF.Empty, StringFormat.GenericTypographic);
        var r = PillRect(screen, origin, line.Box, text, u);
        using (var path = Rounded(r, r.Height / 2))
        using (var fill = new SolidBrush(Color.FromArgb(205, 18, 18, 22)))
        using (var edge = new Pen(Color.FromArgb(150, 255, 214, 70), Math.Max(1, u)))
        {
            g.FillPath(fill, path);
            g.DrawPath(edge, path);
        }
        using var ink = new SolidBrush(Color.FromArgb(255, 255, 226, 92));
        g.DrawString(line.Ko, font, ink, r.X + (r.Width - text.Width) / 2, r.Y + (r.Height - text.Height) / 2, StringFormat.GenericTypographic);
    }

    /// <summary>
    /// <c>--overlay-test OUT.json</c>: 주 화면 왼쪽 위에 시험 알약을 잠깐 띄우고 CopyFromScreen으로 찍어,
    /// 캡처 빼기를 건 때(알약 자리 화소가 안 바뀌어야 함)와 푼 때(바뀌어야 함 = 실제로 그려짐)를 견준다.
    /// </summary>
    internal static int SelfTest(string outPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
        var log = new JsonlLog(dir);
        var screen = Screen.PrimaryScreen!.Bounds;
        var game = new Rectangle(screen.X, screen.Y, Math.Min(900, screen.Width), Math.Min(240, screen.Height));
        var line = new OverlayLine("겹침 시험 — 캡처에 안 잡혀야 합니다", new Rectangle(20, 100, 160, 26));
        using var o = new ChatOverlay(log) { _test = true };
        var excluded = o.Excluded;
        var pill = game; // 알약 자리를 포함한 시험 영역 전체를 견준다
        static Bitmap Grab(Rectangle r)
        {
            var b = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(b);
            g.CopyFromScreen(r.Left, r.Top, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
            return b;
        }
        static void Pump(int ms)
        {
            var end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
        }
        static int Changed(Bitmap a, Bitmap b)
        {
            var n = 0;
            for (var y = 0; y < a.Height; y += 2)
            {
                for (var x = 0; x < a.Width; x += 2)
                {
                    var p = a.GetPixel(x, y);
                    var q = b.GetPixel(x, y);
                    if (Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) > 60)
                    {
                        n++;
                    }
                }
            }
            return n;
        }
        using var before = Grab(pill);
        o.SetLines(new ChatPlace(game, IntPtr.Zero, Point.Empty), new[] { line });
        Pump(400);
        using var hidden = Grab(pill);
        OverlayNative.SetWindowDisplayAffinity(o.Handle, 0);
        Pump(400);
        using var shown = Grab(pill);
        o.Clear();
        Pump(100);
        var total = (pill.Width / 2 + pill.Width % 2) * (pill.Height / 2 + pill.Height % 2);
        var result = new { excluded, pill = new[] { pill.X, pill.Y, pill.Width, pill.Height }, sampled = total, changedWhileExcluded = Changed(before, hidden), changedWhileIncluded = Changed(before, shown) };
        File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(result));
        return result.excluded && result.changedWhileExcluded * 20 < Math.Max(1, result.changedWhileIncluded) ? 0 : 1;
    }

    internal static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// 겹침에 띄울 줄 고르기(창과 떼어 시험할 수 있게). 번역 글자가 같으면 같은 줄로 본다(위로 밀리면 상자만 새로).
/// </summary>
internal sealed class LineHold
{
    /// <summary>한 장에서 안 읽힌 줄도 이만큼은 남긴다 — 사라지는 중인 줄이 한 장 걸러 읽혀 깜빡이는 것을 막는다(지우는 늦음 ≤ 1.2초 + 읽기 주기).</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(1.2);

    /// <summary>한 번 지운 번역은 이만큼 다시 띄우지 않는다 — 희미해지는 원문이 지운 뒤 한두 장 다시 읽혀
    /// 알약이 잠깐 되살아나던 것(사용 메모 11-11 "사라지기 전에 잠깐 다시 밝아지는") 막기. 채팅 한 줄이 떠 있는 시간보다 길게.</summary>
    public static readonly TimeSpan Retire = TimeSpan.FromSeconds(20);

    private readonly Dictionary<string, (OverlayLine Line, DateTime Seen)> _held = new();
    private readonly Dictionary<string, DateTime> _retired = new();

    public void Seen(IEnumerable<OverlayLine> lines, DateTime now)
    {
        Prune(now); // 오래 안 읽힌 줄이 이번 장에서 되살아나지 않게 먼저 지운다
        foreach (var l in lines)
        {
            if (_retired.TryGetValue(l.Ko, out var gone) && now - gone < Retire)
            {
                continue;
            }
            // 같은 줄이 거의 같은 자리에서 다시 읽히면 앞 상자를 그대로 쓴다 — 인식 상자가 장마다 몇 화소씩 달라
            // 알약이 떨리던 것(사용 메모 11-12 "번역 창이 계속 움직이는") 막기. 줄이 위로 밀리면(줄 높이의 절반 넘게) 새 상자.
            var box = _held.TryGetValue(l.Ko, out var old) && SameSpot(old.Line.Box, l.Box) ? old.Line.Box : l.Box;
            _held[l.Ko] = (l with { Box = box }, now);
        }
    }

    /// <summary>같은 자리인가 — 세로 중심이 줄 높이의 절반 안, 왼쪽 끝이 줄 높이 안. 오른쪽 끝(글자 수 인식 차)은 보지 않는다.</summary>
    internal static bool SameSpot(Rectangle a, Rectangle b)
    {
        var h = Math.Max(1, Math.Min(a.Height, b.Height));
        return Math.Abs((a.Y + a.Height / 2f) - (b.Y + b.Height / 2f)) <= h * 0.5f && Math.Abs(a.X - b.X) <= h;
    }

    /// <summary>지금 띄울 줄(위 → 아래). 오래 안 읽힌 줄은 여기서 지우고 '지운 줄'로 넘긴다.</summary>
    public List<OverlayLine> Current(DateTime now)
    {
        Prune(now);
        return _held.Values.Select(v => v.Line).OrderBy(l => l.Box.Y).ToList();
    }

    private void Prune(DateTime now)
    {
        foreach (var k in _held.Where(kv => now - kv.Value.Seen > Hold).Select(kv => kv.Key).ToList())
        {
            _held.Remove(k);
            _retired[k] = now;
        }
        foreach (var k in _retired.Where(kv => now - kv.Value >= Retire).Select(kv => kv.Key).ToList())
        {
            _retired.Remove(k);
        }
    }

    /// <summary>자리만 바뀜 — 띄운 줄은 버리되 지운 줄 기억은 남긴다.</summary>
    public void Drop() => _held.Clear();

    /// <summary>판이 바뀜 — 모두 잊는다.</summary>
    public void Clear()
    {
        _held.Clear();
        _retired.Clear();
    }
}

internal static class OverlayNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Cx, Cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private static readonly IntPtr TopMost = new(-1);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    public static void HideWindow(IntPtr hwnd) => ShowWindow(hwnd, 0);

    /// <summary>활성화 없이 맨 위로 보이기(SWP_NOACTIVATE | SWP_SHOWWINDOW | 크기 · 자리 그대로).</summary>
    public static void ShowNoActivateTopMost(IntPtr hwnd) => SetWindowPos(hwnd, TopMost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);

    /// <summary>화소별 투명도로 창 내용을 통째로 바꾼다(창 자리 · 크기도 함께).</summary>
    public static void Blit(IntPtr hwnd, Bitmap bmp, Point at)
    {
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(mem, hbmp);
        try
        {
            var dst = new POINT { X = at.X, Y = at.Y };
            var size = new SIZE { Cx = bmp.Width, Cy = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
