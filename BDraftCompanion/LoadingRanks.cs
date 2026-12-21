namespace BDraftCompanion;

/// <summary>
/// 로딩 화면에서 10명의 등급전 랭크(리그 테두리 색 · 단계 숫자)를 읽는다. 계산 · 좌표 · 틀은 tools/b_draft_companion/make_rank_assets.py와 같다
/// (저장된 밴픽 뒤 장면 11판 110칸: 판 단위로 빼고 만든 틀로 110/110).
/// 리플레이에는 랭크가 없다(2026-11-23 파일 12개 전수 확인) — 이 화면이 유일한 출처다.
/// </summary>
internal sealed class LoadingRanks
{
    private const double RefW = 1920, RefH = 1080;
    internal static readonly int[] Ys = { 190, 322, 455, 587, 720 };
    private static readonly int[] X0 = { 12, 1803 };
    private static readonly (int X0, int Y0, int X1, int Y1) TitleBox = (915, 28, 1000, 62);
    private const double TitleMin = 0.6;
    private const double LeagueMax = 45;
    private static readonly (string Name, float R, float G, float B)[] LeagueColors =
    {
        ("bronze", 157, 103, 77), ("bronze", 173, 119, 93), ("silver", 208, 215, 232), ("gold", 239, 219, 124), ("unranked", 160, 105, 211),
        // 플래티넘 = 라벤더 테두리(2026-12-13, 사용자가 플래티넘이 있었다고 한 12-12 파멸의 탑 판 + 같은 색의 11-21 · 12-11 판). 화면이 밝아지는 중의 값과 다 밝아진 값.
        ("platinum", 244, 233, 250), ("platinum", 214, 203, 225), ("platinum", 202, 191, 213), ("platinum", 177, 166, 194),
    };
    /// <summary>실버(푸른 회색, 초록 ≥ 빨강)와 플래티넘(라벤더, 초록 &lt; 빨강)은 밝기가 겹쳐 색 거리로는 갈리지 않는다 — 둘 중 하나로 붙으면 색조로 가른다.
    /// 저장된 로딩 화면 73판: 실버 181칸은 초록 − 빨강이 약 +8, 플래티넘 6칸은 약 −11.</summary>
    private const float PlatinumMaxGreenMinusRed = -2;

    /// <summary>머리 윤곽 닮음(<see cref="TitleShape"/>) · 카드 열 닮음(<see cref="CardScore"/>)의 문턱 — 둘 다 넘어야 로딩 화면.</summary>
    internal const double ShapeMin = 0.6, CardMin = 15;
    /// <summary>머리 윤곽을 찾아 볼 범위(위 · 아래 · 좌우, 1920×1080 픽셀) — 알터랙 고개는 머리가 6픽셀 위에 있다.</summary>
    private const int ShapeUp = 10, ShapeDown = 4, ShapeSide = 3;
    private const int EdgeTrim = 2;

    private readonly float[,]? _title;
    private readonly float[,]? _titleEdges;
    private readonly float[][,] _digits;

    public bool Ready => _title is not null && _digits.Length == 5;

    public LoadingRanks(string assetDir)
    {
        _title = LoadGray(Path.Combine(assetDir, "rank_title.png"));
        _titleEdges = _title is null ? null : Edges(_title);
        var d = new List<float[,]>();
        for (var k = 1; k <= 5; k++)
        {
            if (LoadGray(Path.Combine(assetDir, $"rank_digit_{k}.png")) is { } t)
            {
                d.Add(t);
            }
        }
        _digits = d.ToArray();
    }

    internal sealed record Slot(string League, int? Division, double LeagueDist, double? DigitScore, int[] Rgb);

    internal sealed record Result(bool UsLeft, Slot[] Left, Slot[] Right, double TitleScore)
    {
        public Slot[] Us => UsLeft ? Left : Right;
        public Slot[] Them => UsLeft ? Right : Left;
        /// <summary>10칸 모두 리그를 알아본 판독.</summary>
        public bool Complete => Left.Concat(Right).All(s => s.League != "?");
    }

    /// <summary>로딩 화면이 아니면(또는 16:9가 아니면) null.</summary>
    public Result? Read(Frame f)
    {
        var ts = TitleScore(f);
        if (ts < TitleMin && !LooksLikeLoading(f))
        {
            return null;
        }
        var s = f.Width / RefW;
        var sides = new Slot[2][];
        for (var side = 0; side < 2; side++)
        {
            sides[side] = new Slot[5];
            for (var r = 0; r < 5; r++)
            {
                double ox = X0[side], oy = Ys[r] + 5;
                var (cr, cg, cb) = MeanRgb(f, s, ox + 25, oy + 11, 55, 4);
                var (league, dist) = NearestLeague(cr, cg, cb);
                int? div = null;
                double? score = null;
                if (league != "unranked")   // 모르는 리그(?)도 숫자는 읽는다 — 보라 테두리(아직 티어 없음, 사용자 확인 11-23)만 숫자가 없다
                {
                    var patch = Gray(f, s, ox + 12, oy + 62, 24, 28);
                    var best = double.NegativeInfinity;
                    for (var k = 0; k < _digits.Length; k++)
                    {
                        var sc = NccShift(patch, _digits[k]);
                        if (sc > best)
                        {
                            best = sc;
                            div = k + 1;
                        }
                    }
                    score = Math.Round(best, 3);
                }
                sides[side][r] = new Slot(league, div, Math.Round(dist, 1), score, new[] { (int)MathF.Round(cr), (int)MathF.Round(cg), (int)MathF.Round(cb) });
            }
        }
        return new Result(UsLeft(f), sides[0], sides[1], Math.Round(ts, 3));
    }

    /// <summary>로딩 화면 머리('전장:') 닮음 — 16:9가 아니거나 틀이 없으면 0. 모든 모드의 로딩 화면에 있다.</summary>
    public double TitleScore(Frame f)
    {
        if (_title is null || !Wide(f))
        {
            return 0;
        }
        var s = f.Width / RefW;
        return Ncc(Gray(f, s, TitleBox.X0, TitleBox.Y0, TitleBox.X1 - TitleBox.X0, TitleBox.Y1 - TitleBox.Y0), _title);
    }

    /// <summary>
    /// 로딩 화면인가. 머리 틀(밝기 그대로)이 맞으면 로딩 화면이다. 머리 글자 색 · 바탕 · 높이는 맵마다 달라 틀이 안 맞는 맵이 있다
    /// (알터랙 고개 — 옅은 보라 글자 · 밝은 하늘 · 6픽셀 위, 닮음 0.08) — 그때는 글자 윤곽과 카드 열로 가린다.
    /// </summary>
    public bool IsLoading(Frame f) => TitleScore(f) >= TitleMin || LooksLikeLoading(f);

    private bool LooksLikeLoading(Frame f) => CardScore(f) >= CardMin && TitleShape(f) >= ShapeMin;

    private static bool Wide(Frame f) => Math.Abs(f.Width * 9.0 / f.Height - 16) <= 0.2;

    /// <summary>
    /// 머리('전장:') 글자 윤곽 닮음: 밝기 기울기 크기끼리의 상관을 머리 자리 둘레에서 옮겨 가며 잰 가장 높은 값. 글자 색 · 바탕 밝기와 무관하다.
    /// 저장 화면 8,927장: 로딩 화면 0.97 이상(알터랙 고개 0.79) · 그 밖은 0.3 아래.
    /// </summary>
    public double TitleShape(Frame f)
    {
        if (_titleEdges is null || !Wide(f))
        {
            return 0;
        }
        var s = f.Width / RefW;
        int tw = TitleBox.X1 - TitleBox.X0, th = TitleBox.Y1 - TitleBox.Y0;
        var area = Edges(Gray(f, s, TitleBox.X0 - ShapeSide, TitleBox.Y0 - ShapeUp, tw + 2 * ShapeSide, th + ShapeUp + ShapeDown));
        var best = 0.0;
        for (var dy = 0; dy <= ShapeUp + ShapeDown; dy++)
        {
            for (var dx = 0; dx <= 2 * ShapeSide; dx++)
            {
                best = Math.Max(best, Ncc(area, _titleEdges, dy + EdgeTrim, dx + EdgeTrim, EdgeTrim, EdgeTrim, th - 2 * EdgeTrim, tw - 2 * EdgeTrim));
            }
        }
        return best;
    }

    /// <summary>
    /// 카드 열 닮음: 양쪽 다섯 줄의 카드 아래 경계가 한쪽은 모두 파랑, 반대쪽은 모두 빨강일 때 그 치우침(빨강 − 파랑)의 가장 작은 값. 16:9가 아니면 0.
    /// 저장 화면 8,927장: 로딩 화면 20.8 이상 · 그 밖은 '대전 시작' 초읽기 화면(왼쪽 파랑 · 오른쪽 빨강 띠)이 18.0까지 — 이것만으로는 가르지 않는다.
    /// </summary>
    public static double CardScore(Frame f)
    {
        if (!Wide(f))
        {
            return 0;
        }
        var s = f.Width / RefW;
        double usLeft = double.MaxValue, usRight = double.MaxValue;
        foreach (var y in Ys)
        {
            var (lr, _, lb) = MeanRgb(f, s, 20, y + 108, 280, 6);
            var (rr, _, rb) = MeanRgb(f, s, 1620, y + 108, 280, 6);
            usLeft = Math.Min(usLeft, Math.Min(lb - lr, rr - rb));
            usRight = Math.Min(usRight, Math.Min(lr - lb, rb - rr));
        }
        return Math.Max(usLeft, usRight);
    }

    /// <summary>우리 팀이 왼쪽인가 — 우리 팀 카드 테두리는 파랑, 상대는 빨강.</summary>
    public static bool UsLeft(Frame f)
    {
        var s = f.Width / RefW;
        var (lr, _, lb) = MeanRgb(f, s, 20, Ys[0] + 108, 280, 6);
        var (rr, _, rb) = MeanRgb(f, s, 1620, Ys[0] + 108, 280, 6);
        return lb - lr > rb - rr;
    }

    internal static (string, double) NearestLeague(float r, float g, float b)
    {
        var best = ("?", double.MaxValue);
        foreach (var c in LeagueColors)
        {
            var d = Math.Sqrt((r - c.R) * (r - c.R) + (g - c.G) * (g - c.G) + (b - c.B) * (b - c.B));
            if (d < best.Item2)
            {
                best = (c.Name, d);
            }
        }
        if (best.Item1 is "silver" or "platinum")
        {
            best = (g - r < PlatinumMaxGreenMinusRed ? "platinum" : "silver", best.Item2);
        }
        return best.Item2 <= LeagueMax ? best : ("?", best.Item2);
    }

    private static (float R, float G, float B) MeanRgb(Frame f, double s, double x, double y, int w, int h)
    {
        double sr = 0, sg = 0, sb = 0;
        for (var j = 0; j < h; j++)
        {
            for (var i = 0; i < w; i++)
            {
                f.Sample((x + i) * s, (y + j) * s, out var b, out var g, out var r);
                sr += r;
                sg += g;
                sb += b;
            }
        }
        var n = w * h;
        return ((float)(sr / n), (float)(sg / n), (float)(sb / n));
    }

    internal static float[,] Gray(Frame f, double s, double x, double y, int w, int h)
    {
        var o = new float[h, w];
        for (var j = 0; j < h; j++)
        {
            for (var i = 0; i < w; i++)
            {
                f.Sample((x + i) * s, (y + j) * s, out var b, out var g, out var r);
                o[j, i] = r * 0.299f + g * 0.587f + b * 0.114f;
            }
        }
        return o;
    }

    /// <summary>밝기 기울기 크기(가운데 차분, 가장자리 한 줄은 0).</summary>
    private static float[,] Edges(float[,] g)
    {
        int h = g.GetLength(0), w = g.GetLength(1);
        var o = new float[h, w];
        for (var j = 1; j < h - 1; j++)
        {
            for (var i = 1; i < w - 1; i++)
            {
                o[j, i] = MathF.Sqrt(MathF.Pow(g[j, i + 1] - g[j, i - 1], 2) + MathF.Pow(g[j + 1, i] - g[j - 1, i], 2));
            }
        }
        return o;
    }

    private static double Ncc(float[,] a, float[,] b, int ay = 0, int ax = 0, int by = 0, int bx = 0, int h = -1, int w = -1)
    {
        if (h < 0)
        {
            h = Math.Min(a.GetLength(0), b.GetLength(0));
            w = Math.Min(a.GetLength(1), b.GetLength(1));
        }
        double ma = 0, mb = 0;
        for (var j = 0; j < h; j++)
        {
            for (var i = 0; i < w; i++)
            {
                ma += a[ay + j, ax + i];
                mb += b[by + j, bx + i];
            }
        }
        var n = h * w;
        ma /= n;
        mb /= n;
        double va = 0, vb = 0, cov = 0;
        for (var j = 0; j < h; j++)
        {
            for (var i = 0; i < w; i++)
            {
                var da = a[ay + j, ax + i] - ma;
                var db = b[by + j, bx + i] - mb;
                va += da * da;
                vb += db * db;
                cov += da * db;
            }
        }
        if (va < n || vb < 1e-6)
        {
            return 0;
        }
        return cov / Math.Sqrt(va * vb);
    }

    /// <summary>패치 가운데(가장자리 3픽셀 뺌)를 틀 위에서 ±3픽셀 흔들어 가장 높은 상관.</summary>
    internal static double NccShift(float[,] patch, float[,] tmpl)
    {
        int h = patch.GetLength(0) - 6, w = patch.GetLength(1) - 6;
        var best = double.NegativeInfinity;
        for (var dy = -3; dy <= 3; dy++)
        {
            for (var dx = -3; dx <= 3; dx++)
            {
                best = Math.Max(best, Ncc(patch, tmpl, 3, 3, 3 + dy, 3 + dx, h, w));
            }
        }
        return best;
    }

    internal static float[,]? LoadGray(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        var fr = Frame.Load(path);
        var o = new float[fr.Height, fr.Width];
        for (var j = 0; j < fr.Height; j++)
        {
            for (var i = 0; i < fr.Width; i++)
            {
                var k = (j * fr.Width + i) * 4;
                o[j, i] = fr.Bgra[k + 2] * 0.299f + fr.Bgra[k + 1] * 0.587f + fr.Bgra[k] * 0.114f;
            }
        }
        return o;
    }
}
