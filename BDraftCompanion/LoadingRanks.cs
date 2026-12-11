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
    };

    private readonly float[,]? _title;
    private readonly float[][,] _digits;

    public bool Ready => _title is not null && _digits.Length == 5;

    public LoadingRanks(string assetDir)
    {
        _title = LoadGray(Path.Combine(assetDir, "rank_title.png"));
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
        if (ts < TitleMin)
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
        if (_title is null || Math.Abs(f.Width * 9.0 / f.Height - 16) > 0.2)
        {
            return 0;
        }
        var s = f.Width / RefW;
        return Ncc(Gray(f, s, TitleBox.X0, TitleBox.Y0, TitleBox.X1 - TitleBox.X0, TitleBox.Y1 - TitleBox.Y0), _title);
    }

    public bool IsLoading(Frame f) => TitleScore(f) >= TitleMin;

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

    private static float[,] Gray(Frame f, double s, double x, double y, int w, int h)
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
    private static double NccShift(float[,] patch, float[,] tmpl)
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

    private static float[,]? LoadGray(string path)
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
