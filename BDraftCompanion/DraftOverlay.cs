using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>게임 화면 위 요약 카드의 내용 — 추천 페이지가 추천 카드와 같은 계산에서 뽑아 보낸다(type = "overlay").</summary>
internal sealed class OverlaySummary
{
    /// <summary>"draft" = 밴픽 요약, 그 밖 = 띄울 것 없음.</summary>
    public string? Screen { get; set; }
    public string? DraftId { get; set; }
    /// <summary>지금 차례인 쪽("us" · "them") — 테두리 색.</summary>
    public string? Side { get; set; }
    public string? Head { get; set; }
    public string? Kind { get; set; }
    /// <summary>영웅 대신 큰 숫자 하나(밴픽 끝의 예상 승률).</summary>
    public string? Big { get; set; }
    public OverlayHero? Top { get; set; }
    public List<OverlayRow> Rows { get; set; } = new();
    public List<string> Lines { get; set; } = new();
}

/// <summary>영웅 하나: 영문 키(초상) · 한글 이름 · 앞에 붙일 말(역할) · 넣었을 때 우리 승률 · 지금 대비 %p · 덧붙임(내 판 수 · 승률).</summary>
internal sealed class OverlayHero
{
    public string? En { get; set; }
    public string? Ko { get; set; }
    public string? Tag { get; set; }
    public string? P { get; set; }
    public string? D { get; set; }
    public string? Note { get; set; }
}

/// <summary>한 줄: 머리말 + 영웅 몇. Show = "p"(승률) · "d"(%p 차) — 영웅 옆에 적을 숫자.</summary>
internal sealed class OverlayRow
{
    public string? Label { get; set; }
    public string? Show { get; set; }
    public List<OverlayHero> Items { get; set; } = new();
}

/// <summary>
/// 밴픽 화면 위 요약 카드(사용자 11-14 "밴픽 요약부터 만들자"): 채팅 번역 겹침과 같은 창 방식 —
/// 투명 · 클릭 통과 · 포커스 안 뺏음 · 맨 위 · 화면 캡처에서 빠짐(밴픽 판독이 우리 카드를 읽지 않게, 안 되면 그리지 않는다).
/// 밴픽 화면이 보이고 게임(또는 이 앱)이 앞에 있을 때만, 칸 배치의 overlayDraft 자리에 그린다
/// (왼쪽 아래 칸 — 저장 화면 403장에서 고정 UI 겹침 1% · 다른 것에 가려지는 때 0%).
/// 내용 계산은 페이지가 한다(B-0.1 계산은 한 곳) — 여기서는 받은 글 · 숫자를 그리기만 한다.
/// </summary>
internal sealed class DraftOverlay : Form
{
    private readonly JsonlLog _log;
    private readonly Settings _settings;
    private readonly Layout _layout;
    private readonly Func<string, Image?> _portrait;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private OverlaySummary? _summary;
    private string _summaryJson = "";
    private Rectangle _game;
    private IntPtr _hwnd;
    private bool _isDraft;
    private string _drawn = "";
    private bool _shown;

    /// <summary>캡처에서 빼기가 됐는가 — false면 카드를 그리지 않는다.</summary>
    public bool Excluded { get; private set; }

    /// <summary>자체 시험용 — 캡처 빼기 · 앞 창 조건 없이 그린다.</summary>
    private bool _test;

    public DraftOverlay(JsonlLog log, Settings settings, Layout layout, Func<string, Image?> portrait)
    {
        _log = log;
        _settings = settings;
        _layout = layout;
        _portrait = portrait;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = new Rectangle(0, 0, 1, 1);
        Text = Lang.T("밴픽 도우미 요약 겹침", "Draft helper summary overlay");
        _timer.Tick += (_, _) => Sync();
        _ = Handle;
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
        _log.Write("draft-overlay", new { excluded = Excluded, zone = _layout.OverlayDraft is not null });
    }

    /// <summary>페이지가 보낸 요약(JSON) — 못 읽으면 지운다.</summary>
    public void SetSummary(string json)
    {
        if (json == _summaryJson)
        {
            return;
        }
        _summaryJson = json;
        try
        {
            _summary = JsonSerializer.Deserialize<OverlaySummary>(json, Json.Options);
        }
        catch (JsonException)
        {
            _summary = null;
        }
        Sync();
    }

    /// <summary>화면 감시가 한 장 읽을 때마다: 게임 창 그림 영역(화면 좌표) · 게임 창 · 밴픽 화면인가.</summary>
    public void SetScreen(Rectangle game, IntPtr hwnd, bool isDraft)
    {
        _game = game;
        _hwnd = hwnd;
        _isDraft = isDraft;
        Sync();
    }

    private void Sync()
    {
        // 캡처 빼기(Excluded)가 안 되는 Windows에서도 띄운다 — 카드 자리는 앱이 읽는 칸과 겹치지 않는다(OverlayZoneTests)
        var on = _settings.DraftOverlay && _isDraft && _summary is { Screen: "draft" } && _layout.OverlayDraft is not null
            && _game.Width > 0 && (_test || ChatOverlay.GameInFront(_hwnd));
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
        var key = _game + "|" + _summaryJson;
        if (key != _drawn)
        {
            _drawn = key;
            var rect = _layout.OverlayDraft!.ToRect(_layout, _game.Width, _game.Height);
            using var bmp = new Bitmap(Math.Max(1, rect.Width), Math.Max(1, rect.Height), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                DrawCard(g, bmp.Size, _summary!, _game.Height / (float)_layout.RefHeight, _portrait);
            }
            OverlayNative.Blit(Handle, bmp, new Point(_game.X + rect.X, _game.Y + rect.Y));
        }
        if (!_shown)
        {
            OverlayNative.ShowNoActivateTopMost(Handle);
            _shown = true;
        }
    }

    // 카드 안 자리(기준 px — 카드 440×150): 머리줄 · 종류 · 이름 줄 · 덧붙임 · 아래 두 줄
    private const float Pad = 12, HeadY = 7, KindY = 27, NameY = 42, NoteY = 71, Row1Y = 95, Row2Y = 119, FaceW = 46, FaceH = 54;

    /// <summary>카드 한 장을 (0, 0)–size에 그린다. u = 화면 높이 / 1080. portrait = 영문 키 → 초상(없으면 null).</summary>
    internal static void DrawCard(Graphics g, Size size, OverlaySummary s, float u, Func<string, Image?> portrait)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var them = s.Side == "them";
        var accent = them ? Color.FromArgb(255, 255, 138, 138) : Color.FromArgb(255, 132, 178, 255);
        var card = new RectangleF(1, 1, size.Width - 2, size.Height - 2);
        using (var path = ChatOverlay.Rounded(card, 10 * u))
        using (var fill = new SolidBrush(Color.FromArgb(214, 12, 15, 28)))
        using (var edge = new Pen(Color.FromArgb(190, accent), Math.Max(1f, 1.5f * u)))
        {
            g.FillPath(fill, path);
            g.DrawPath(edge, path);
        }
        using var fHead = Px(14, false, u);
        using var fKind = Px(12, true, u);
        using var fName = Px(23, true, u);
        using var fDelta = Px(16, true, u);
        using var fNote = Px(13, false, u);
        using var fRow = Px(14, false, u);
        using var fLabel = Px(12, true, u);
        using var white = new SolidBrush(Color.White);
        using var muted = new SolidBrush(Color.FromArgb(255, 176, 184, 208));
        using var tint = new SolidBrush(accent);
        using var good = new SolidBrush(Color.FromArgb(255, 122, 222, 142));
        using var bad = new SolidBrush(Color.FromArgb(255, 255, 132, 132));
        var fmt = StringFormat.GenericTypographic;
        var right = size.Width - Pad * u;
        var left = Pad * u;

        Put(g,s.Head, fHead, muted, left, HeadY * u, right - left, fmt);

        var x = left;
        if (s.Top is { } top)
        {
            var face = top.En is null ? null : portrait(top.En);
            if (face is not null)
            {
                // 초상 틀(128×128) 가운데 108×127에 그림이 있다(build.py TEMPLATE_K 0.6)
                g.DrawImage(face, new RectangleF(left, (KindY + 2) * u, FaceW * u, FaceH * u), new RectangleF(10, 0, 108, 128), GraphicsUnit.Pixel);
                x = left + (FaceW + 9) * u;
            }
            Put(g,s.Kind, fKind, tint, x, KindY * u, right - x, fmt);
            var p = top.P ?? "";
            var d = top.D ?? "";
            var wp = g.MeasureString(p, fName, PointF.Empty, fmt).Width;
            var wd = d.Length == 0 ? 0 : g.MeasureString(d, fDelta, PointF.Empty, fmt).Width + 7 * u;
            var nameMax = right - x - wp - wd - 10 * u;
            var name = Fit(g, top.Ko ?? "", fName, nameMax, fmt);
            g.DrawString(name, fName, white, x, NameY * u, fmt);
            var nx = x + g.MeasureString(name, fName, PointF.Empty, fmt).Width + 10 * u;
            g.DrawString(p, fName, white, nx, NameY * u, fmt);
            if (d.Length > 0)
            {
                g.DrawString(d, fDelta, d.StartsWith('+') ? good : d.StartsWith('−') || d.StartsWith('-') ? bad : muted, nx + wp + 7 * u, (NameY + 6) * u, fmt);
            }
            var note = string.Join(" · ", new[] { top.Tag, top.Note }.Where(t => !string.IsNullOrEmpty(t)));
            Put(g,note, fNote, muted, x, NoteY * u, right - x, fmt);
        }
        else
        {
            Put(g,s.Kind, fKind, tint, left, KindY * u, right - left, fmt);
            Put(g,s.Big, fName, white, left, NameY * u, right - left, fmt);
        }

        // 아래 두 줄: 첫 줄 = 첫 줄 묶음, 둘째 줄 = 한 줄 문장이 있으면 그것, 없으면 둘째 줄 묶음
        var rows = s.Rows.Where(r => r.Items.Count > 0).ToList();
        var line = s.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        var y = Row1Y * u;
        if (rows.Count > 0)
        {
            DrawRow(g, rows[0], fLabel, fRow, tint, white, muted, left, y, right, u, fmt);
            y = Row2Y * u;
        }
        if (line is not null)
        {
            Put(g,line, fRow, white, left, y, right - left, fmt);
        }
        else if (rows.Count > 1)
        {
            DrawRow(g, rows[1], fLabel, fRow, tint, white, muted, left, y, right, u, fmt);
        }
    }

    /// <summary>머리말 + "말 이름 숫자" 들을 한 줄에 — 자리가 모자라면 뒤 영웅부터 뺀다.</summary>
    private static void DrawRow(Graphics g, OverlayRow row, Font fLabel, Font fRow, Brush tint, Brush white, Brush muted, float left, float y, float right, float u, StringFormat fmt)
    {
        var x = left;
        if (!string.IsNullOrEmpty(row.Label))
        {
            g.DrawString(row.Label, fLabel, tint, x, y + 1.5f * u, fmt);
            x += g.MeasureString(row.Label, fLabel, PointF.Empty, fmt).Width + 9 * u;
        }
        var first = true;
        foreach (var it in row.Items)
        {
            var num = row.Show == "d" ? it.D : it.P;
            var lead = (first ? "" : " · ") + (string.IsNullOrEmpty(it.Tag) ? "" : it.Tag + " ");
            var name = it.Ko ?? "";
            var tail = string.IsNullOrEmpty(num) ? "" : " " + num;
            var w = g.MeasureString(lead + name + tail, fRow, PointF.Empty, fmt).Width;
            if (x + w > right)
            {
                break;
            }
            g.DrawString(lead, fRow, muted, x, y, fmt);
            x += Span(g,lead, fRow, fmt);
            g.DrawString(name, fRow, white, x, y, fmt);
            x += Span(g,name, fRow, fmt);
            g.DrawString(tail, fRow, muted, x, y, fmt);
            x += Span(g,tail, fRow, fmt);
            first = false;
        }
    }

    /// <summary>앞뒤 빈칸까지 잰 글자 폭(GenericTypographic은 뒤 빈칸을 안 재므로 표시를 붙여 잰다).</summary>
    private static float Span(Graphics g, string text, Font font, StringFormat fmt)
    {
        if (text.Length == 0)
        {
            return 0;
        }
        return g.MeasureString(text + "|", font, PointF.Empty, fmt).Width - g.MeasureString("|", font, PointF.Empty, fmt).Width;
    }

    private static Font Px(float px, bool bold, float u) => new("Malgun Gothic", Math.Max(8f, px * u), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);

    private static void Put(Graphics g, string? text, Font font, Brush brush, float x, float y, float maxWidth, StringFormat fmt)
    {
        if (!string.IsNullOrEmpty(text))
        {
            g.DrawString(Fit(g, text, font, maxWidth, fmt), font, brush, x, y, fmt);
        }
    }

    /// <summary>폭에 안 들어가면 뒤를 잘라 …을 붙인다.</summary>
    internal static string Fit(Graphics g, string text, Font font, float maxWidth, StringFormat fmt)
    {
        if (maxWidth <= 0 || g.MeasureString(text, font, PointF.Empty, fmt).Width <= maxWidth)
        {
            return maxWidth <= 0 ? "" : text;
        }
        for (var n = text.Length - 1; n > 0; n--)
        {
            var cut = text[..n].TrimEnd() + "…";
            if (g.MeasureString(cut, font, PointF.Empty, fmt).Width <= maxWidth)
            {
                return cut;
            }
        }
        return "…";
    }

    /// <summary><c>--draft-overlay-preview SHOT.jpg SUMMARY.json OUT.png</c>: 밴픽 스크린샷 위에 요약 카드를 그려 본다(자리 · 글씨 확인용).</summary>
    internal static int Preview(Home home, string shot, string summaryJson, string outPath)
    {
        var layout = BDraftCompanion.Layout.Load(Path.Combine(home.AssetDir, "layout.json"));
        if (layout.OverlayDraft is null)
        {
            return 2;
        }
        var s = JsonSerializer.Deserialize<OverlaySummary>(File.ReadAllText(summaryJson), Json.Options);
        if (s is null)
        {
            return 2;
        }
        using var faces = new PortraitFaces(home);
        using var bmp = new Bitmap(shot);
        var rect = layout.OverlayDraft.ToRect(layout, bmp.Width, bmp.Height);
        using var card = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var cg = Graphics.FromImage(card))
        {
            cg.Clear(Color.Transparent);
            DrawCard(cg, card.Size, s, bmp.Height / (float)layout.RefHeight, faces.Get);
        }
        using (var g = Graphics.FromImage(bmp))
        {
            g.DrawImage(card, rect.Location);
        }
        bmp.Save(outPath, ImageFormat.Png);
        return 0;
    }

    /// <summary>
    /// <c>--draft-overlay-test HOME SUMMARY.json OUT.json</c>: 주 화면의 카드 자리에 요약 카드를 잠깐 띄우고 CopyFromScreen으로 찍어,
    /// 캡처 빼기를 건 때(화소가 안 바뀌어야 함)와 푼 때(바뀌어야 함 = 실제로 그려짐)를 견준다. 푼 때의 장면은 OUT.json 옆 PNG로 남긴다.
    /// </summary>
    internal static int SelfTest(Home home, string summaryJson, string outPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
        var layout = BDraftCompanion.Layout.Load(Path.Combine(home.AssetDir, "layout.json"));
        if (layout.OverlayDraft is null)
        {
            return 2;
        }
        using var faces = new PortraitFaces(home);
        using var o = new DraftOverlay(new JsonlLog(dir), new Settings(), layout, faces.Get) { _test = true };
        var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var zone = layout.OverlayDraft.ToRect(layout, screen.Width, screen.Height);
        zone.Offset(screen.Location);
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
        using var before = Grab(zone);
        o.SetSummary(File.ReadAllText(summaryJson));
        o.SetScreen(screen, IntPtr.Zero, true);
        Pump(400);
        using var hidden = Grab(zone);
        OverlayNative.SetWindowDisplayAffinity(o.Handle, 0);
        Pump(400);
        using var shown = Grab(zone);
        shown.Save(Path.ChangeExtension(outPath, ".png"), ImageFormat.Png);
        o.SetScreen(screen, IntPtr.Zero, false);
        Pump(100);
        var result = new { excluded = o.Excluded, zone = new[] { zone.X, zone.Y, zone.Width, zone.Height }, sampled = (zone.Width / 2) * (zone.Height / 2), changedWhileExcluded = Changed(before, hidden), changedWhileIncluded = Changed(before, shown) };
        File.WriteAllText(outPath, JsonSerializer.Serialize(result));
        return result.excluded && result.changedWhileExcluded * 20 < Math.Max(1, result.changedWhileIncluded) ? 0 : 1;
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

/// <summary>카드에 그릴 초상 — portraits/의 틀(영웅 id.png)을 영문 키로 찾아 한 번만 읽어 둔다.</summary>
internal sealed class PortraitFaces : IDisposable
{
    private readonly string _dir;
    private readonly Dictionary<string, string> _idOf;
    private readonly Dictionary<string, Image?> _cache = new(StringComparer.Ordinal);

    public PortraitFaces(Home home)
    {
        _dir = home.PortraitDir;
        _idOf = home.HeroIdToEn.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal);
    }

    public Image? Get(string en)
    {
        if (_cache.TryGetValue(en, out var hit))
        {
            return hit;
        }
        Image? img = null;
        if (_idOf.TryGetValue(en, out var id))
        {
            var path = Path.Combine(_dir, id + ".png");
            try
            {
                if (File.Exists(path))
                {
                    using var raw = new Bitmap(path);
                    img = new Bitmap(raw);
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException)
            {
            }
        }
        _cache[en] = img;
        return img;
    }

    public void Dispose()
    {
        foreach (var img in _cache.Values)
        {
            img?.Dispose();
        }
        _cache.Clear();
    }
}
