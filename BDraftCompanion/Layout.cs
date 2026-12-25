using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 밴픽 화면의 칸 배치와 판정 문턱(layout.json). 좌표 · 길이는 기준 화면(RefWidth × RefHeight) 픽셀이고
/// 화면 높이에 비례해 늘인다(u = 높이 / RefHeight). 우리 칸은 왼쪽 끝, 상대 칸은 오른쪽 끝, 맵 이름 · 고정 조각은 가운데 기준.
/// 칸 번호는 화면 위치 순서다(픽 = 위 → 아래, 밴 = 왼 → 오).
/// </summary>
internal sealed class Layout
{
    public double RefWidth { get; set; } = 1920;
    public double RefHeight { get; set; } = 1080;

    /// <summary>육각형(꼭짓점이 위아래) — 테두리 선 중심 기준 (반폭, 세로 변 반길이, 반높이).</summary>
    public double[] PickHex { get; set; } = { 79.0, 50.5, 91.5 };
    public double[] BanHex { get; set; } = { 40.0, 22.0, 43.0 };
    public double PickInset { get; set; } = 7.0;
    public double BanInset { get; set; } = 5.0;

    /// <summary>이름 띠에 수직인 단위 방향(우리 칸은 x 부호 반대) · 칸 중심에서 띠 윗변까지 · 영웅 이름 줄 거리 · 띠 방향 반길이.</summary>
    public double[] BandPerp { get; set; } = { 0.605, 0.796 };
    public double BandEdge { get; set; } = 42.0;
    public double[] BandStrip { get; set; } = { 52.0, 72.0 };
    public double BandLat { get; set; } = 30.0;

    /// <summary>밴 칸은 중심 아래 이 거리부터(자물쇠 · 아래 꼭짓점) 뺀다.</summary>
    public double BanLockCut { get; set; } = 18.0;

    public List<SlotSpec> Slots { get; set; } = new();

    /// <summary>초상 틀(128px)을 칸에 놓는 변환 (배율, dx, dy) — 영웅마다 구도가 달라 작은 격자로 찾는다.</summary>
    public Dictionary<string, GridSpec> Grid { get; set; } = new();
    public Dictionary<string, double[]> Fixed { get; set; } = new();
    public int FastK { get; set; } = 12;
    public int Res { get; set; } = 32;

    public double HeroMin { get; set; } = 0.63;
    /// <summary>칸 안쪽 밝기가 이보다 어두우면 영웅이 아니다(빈 상대 칸 바탕이 어두운 초상과 0.64로 닮는다 · 실제 영웅 칸은 가픽도 36 이상).</summary>
    public double HeroMinLum { get; set; } = 20.0;

    /// <summary>
    /// 칸이 HeroMinLum보다 어두워도 대조 점수가 이 이상이면 영웅이다(밝기 HeroDarkLum 이상일 때) — 초상 자체가 어두운 영웅.
    /// 저장 화면 2,167장(10-21~12-02): 아바투르 · 그레이메인 · 데스윙 · 메디브 칸이 밝기 12.7~19.9 · 점수 0.73~0.99로 버려졌다(확정 그레이메인 포함, 건의 #24).
    /// 빈칸의 헛대조(카라짐)는 밝기 11.3~12.2 · 점수 0.66 이하.
    /// </summary>
    public double HeroDarkMin { get; set; } = 0.70;
    public double HeroDarkLum { get; set; } = 12.5;
    public double NoBanLum { get; set; } = 20.0;
    public double SelectRed { get; set; } = 0.10;
    public double BandLocked { get; set; } = 90.0;

    public RegionSpec? MapName { get; set; }
    /// <summary>채팅 줄이 뜨는 자리 — 밴픽 화면(아래 가운데 오른쪽) · 게임 중(가운데 오른쪽, 아래에서 위로 쌓임).</summary>
    public RegionSpec? ChatDraft { get; set; }
    public RegionSpec? ChatGame { get; set; }
    public List<AnchorSpec> Anchors { get; set; } = new();

    /// <summary>영웅 창을 펼쳐도 제자리에 남는 조각(없으면 영웅 줄 조각 Anchors만으로 판정).</summary>
    public FrameAnchorSpec? FrameAnchors { get; set; }

    /// <summary>고정 화면 조각들의 평균 상관이 이 값 이상이면 밴픽 화면으로 본다.</summary>
    public double DraftMin { get; set; } = 0.8;

    /// <summary>밴픽 화면 위 요약 카드 자리(가운데 기준 · 기준 px) — 없으면 카드를 띄우지 않는다.</summary>
    public RegionSpec? OverlayDraft { get; set; }

    /// <summary>우리 픽 칸 옆 희망 역할 아이콘(없으면 읽지 않는다).</summary>
    public WishSpec? Wish { get; set; }

    public static Layout Load(string path) =>
        JsonSerializer.Deserialize<Layout>(File.ReadAllText(path), Json.Options) ?? new Layout();

    public double U(Frame f) => f.Height / RefHeight;

    /// <summary>기준 좌표 x → 화면 x. side = us(왼쪽 끝) · them(오른쪽 끝) · 그 밖(가운데).</summary>
    public double X(string side, double x, int width, double u) => side switch
    {
        "us" => x * u,
        "them" => width - (RefWidth - x) * u,
        _ => width / 2.0 + (x - RefWidth / 2) * u,
    };
}

internal sealed class SlotSpec
{
    public string Row { get; set; } = "";
    public int I { get; set; }
    public double X { get; set; }
    public double Y { get; set; }

    public bool IsBan => Row.EndsWith("Ban", StringComparison.Ordinal);
    public bool IsOurs => Row.StartsWith("us", StringComparison.Ordinal);
    public string Side => IsOurs ? "us" : "them";
    public string Key => Row + ":" + I;
}

internal sealed class GridSpec
{
    public double[] S { get; set; } = Array.Empty<double>();
    public double[] Dx { get; set; } = Array.Empty<double>();
    public double[] Dy { get; set; } = Array.Empty<double>();
}

/// <summary>가운데 (X, Y) · 폭 W · 높이 H인 직사각형(기준 좌표, 가운데 기준).</summary>
internal sealed class RegionSpec
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }

    public Rectangle ToRect(Layout l, Frame f) => ToRect(l, f.Width, f.Height);

    public Rectangle ToRect(Layout l, int width, int height)
    {
        var u = height / l.RefHeight;
        var cx = l.X("center", X, width, u);
        return Rectangle.Round(new RectangleF((float)(cx - W * u / 2), (float)(Y * u - H * u / 2), (float)(W * u), (float)(H * u)));
    }
}

/// <summary>
/// 희망 역할 아이콘 자리: 우리 픽 칸 중심에서 (Dx + Step·k, Dy) — k = 0(왼쪽) · 1(오른쪽), 기준 px.
/// Min = 역할 틀과의 상관 하한, Icons = 역할 틀(24×24 PNG)과 역할 이름(페이지 자료의 역할 이름 + '아무거나').
/// </summary>
internal sealed class WishSpec
{
    public double Dx { get; set; } = 147.5;
    public double Step { get; set; } = 59.0;
    public double Dy { get; set; } = 4.0;
    public double Min { get; set; } = 0.6;
    public List<WishIcon> Icons { get; set; } = new();
}

internal sealed class WishIcon
{
    public string File { get; set; } = "";
    public string Role { get; set; } = "";
}

/// <summary>
/// 밴픽 내내 남는 고정 조각 두 묶음 — 아래 영웅 줄이 접혔는지 펼쳤는지와 무관하다.
/// Bars = 오른쪽 아래 채팅 막대(로비 · 점수 화면에도 있다), Locks = 위쪽 밴 칸의 자물쇠 줄 좌우(밴픽 화면에만 있다).
/// 따로 둔 까닭: 옛 앱은 Anchors를 모두 평균 내므로 거기 더하면 옛 앱의 판정이 깨진다(묶음은 모든 앱 버전이 같이 받는다).
/// </summary>
internal sealed class FrameAnchorSpec
{
    public List<AnchorSpec> Bars { get; set; } = new();
    public List<AnchorSpec> Locks { get; set; } = new();

    /// <summary>
    /// 자물쇠 줄 좌우 중 낮은 쪽도 이만큼은 맞아야 한다 — 다른 창이 한쪽 밴 칸을 덮으면(0.25 이하) 빈 밴 칸이 '밴 없음'으로 굳는다.
    /// 밴 차례 · 밴 연출로 빛나는 쪽은 0.49까지 내려간다.
    /// </summary>
    public double LockMin { get; set; } = 0.45;

    /// <summary>
    /// 채팅 막대의 명암이 틀의 이 비율 이상이어야 한다 — 선수 정보 창이 뜨면 화면 전체가 어두워져(0.49~0.75) 영웅 칸이 빈칸으로 읽힌다.
    /// </summary>
    public double ContrastMin { get; set; } = 0.9;
}

/// <summary>밴픽 화면에만 있는 고정 조각(기준 해상도로 잘라 둔 PNG)과 그 자리.</summary>
internal sealed class AnchorSpec
{
    public string File { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}
