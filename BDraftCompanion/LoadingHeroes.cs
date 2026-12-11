namespace BDraftCompanion;

/// <summary>
/// 로딩 화면 카드 10장의 영웅 이름(흰 글자)을 Windows 내장 문자 인식으로 읽어 영웅 목록과 맞춘다 — 밴픽 판독이 빠진 칸을 채우고(건의 #22),
/// 내 카드(선수 이름이 초록 — 우리 팀 첫 카드)의 영웅으로 내 자리를 배운다(건의 #23). 좌표는 1920×1080 기준(LoadingRanks와 같은 카드 줄).
/// 글자 칸은 흰 화소만 검게 남겨(카드 그림 · 색 있는 선수 이름 지움) 두 배로 키워 읽는다.
/// </summary>
internal sealed class LoadingHeroes
{
    private const double RefW = 1920;
    private const double MinScore = 0.75;
    private static readonly int[] Scales = { 2, 3, 4 };

    /// <summary>카드 줄 위 끝(LoadingRanks.Ys)에서 영웅 이름 줄 · 선수 이름 줄까지(위 · 아래).</summary>
    private const int NameTop = 48, NameBottom = 80, PlayerTop = 78, PlayerBottom = 98;

    /// <summary>글자 칸 가로(왼쪽 팀 · 오른쪽 팀).</summary>
    private static readonly (int X0, int X1)[] Cols = { (104, 318), (1598, 1812) };

    private readonly MapOcr _ocr;
    private readonly (string En, string Ko)[] _heroes;

    public LoadingHeroes(MapOcr ocr, IEnumerable<HeroName> heroes)
    {
        _ocr = ocr;
        _heroes = heroes.Select(h => (h.En, h.Ko)).ToArray();
    }

    public bool Available => _ocr.Available && _heroes.Length > 0;

    /// <summary>카드 하나: 영웅(영문 키, 못 알아보면 null) · 읽은 글자 · 닮음 · 선수 이름이 초록인가(나).</summary>
    internal sealed record Card(string? Hero, string Text, double Score, bool Me);

    internal sealed record Result(bool UsLeft, Card[] Left, Card[] Right)
    {
        public Card[] Us => UsLeft ? Left : Right;
        public Card[] Them => UsLeft ? Right : Left;
        public int Known => Left.Concat(Right).Count(c => c.Hero is not null);

        /// <summary>내 카드의 영웅 — 우리 팀에서 초록 이름이 정확히 하나일 때만.</summary>
        public string? MeHero => Us.Count(c => c.Me) == 1 ? Us.First(c => c.Me).Hero : null;
    }

    public Result Read(Frame f, bool usLeft)
    {
        var sides = new Card[2][];
        for (var side = 0; side < 2; side++)
        {
            sides[side] = new Card[5];
            for (var r = 0; r < 5; r++)
            {
                sides[side][r] = ReadCard(f, side, LoadingRanks.Ys[r]);
            }
        }
        return new Result(usLeft, sides[0], sides[1]);
    }

    private Card ReadCard(Frame f, int side, int y)
    {
        var s = f.Width / RefW;
        var (x0, x1) = Cols[side];
        var rect = Rect(f, s, x0, y + NameTop, x1, y + NameBottom);
        // 배율마다 인식 결과가 달라(같은 그림에서 2배는 읽고 3배는 못 읽는 칸이 있음) 몇 배율로 읽어 가장 닮은 것을 쓴다
        string text = "";
        string? hero = null;
        var score = 0.0;
        if (rect.Width >= 8 && rect.Height >= 8)
        {
            var mask = WhiteText(f.Crop(rect));
            foreach (var k in Scales)
            {
                var t = _ocr.Recognize(Pad(MapOcr.Upscale(mask, k), 24));
                var (h, sc) = MapOcr.BestName(t, _heroes);
                if (sc > score || text.Length == 0)
                {
                    (text, hero, score) = (t, h, sc);
                }
                if (score >= 1.0)
                {
                    break;
                }
            }
        }
        var me = IsGreen(f, Rect(f, s, x0, y + PlayerTop, x1, y + PlayerBottom));
        return new Card(score >= MinScore ? hero : null, text.Trim(), Math.Round(score, 3), me);
    }

    private static Rectangle Rect(Frame f, double s, int x0, int y0, int x1, int y1)
    {
        var r = Rectangle.FromLTRB((int)(x0 * s), (int)(y0 * s), (int)(x1 * s), (int)(y1 * s));
        r.Intersect(new Rectangle(0, 0, f.Width, f.Height));
        return r;
    }

    /// <summary>둘레에 흰 여백(인식기는 글자가 가장자리에 붙으면 자주 못 읽는다).</summary>
    internal static Frame Pad(Frame f, int m)
    {
        var w = f.Width + 2 * m;
        var h = f.Height + 2 * m;
        var buf = new byte[w * h * 4];
        Array.Fill(buf, (byte)255);
        for (var y = 0; y < f.Height; y++)
        {
            Buffer.BlockCopy(f.Bgra, y * f.Width * 4, buf, ((y + m) * w + m) * 4, f.Width * 4);
        }
        return new Frame(w, h, buf);
    }

    /// <summary>흰 글자(밝고 색이 거의 없는 화소)는 검게, 나머지는 희게 — 인식기에 바탕 그림이 안 섞이게.</summary>
    internal static Frame WhiteText(Frame f)
    {
        var buf = new byte[f.Bgra.Length];
        for (var i = 0; i < f.Bgra.Length; i += 4)
        {
            int b = f.Bgra[i], g = f.Bgra[i + 1], r = f.Bgra[i + 2];
            var lo = Math.Min(r, Math.Min(g, b));
            var hi = Math.Max(r, Math.Max(g, b));
            var v = (byte)(lo >= 150 && hi - lo <= 70 ? 0 : 255);
            buf[i] = buf[i + 1] = buf[i + 2] = v;
            buf[i + 3] = 255;
        }
        return new Frame(f.Width, f.Height, buf);
    }

    /// <summary>선수 이름 줄에 초록 글자가 있는가(내 이름만 초록 — 아군은 파랑, 상대는 빨강).</summary>
    internal static bool IsGreen(Frame f, Rectangle r)
    {
        var n = 0;
        for (var y = r.Top; y < r.Bottom; y++)
        {
            for (var x = r.Left; x < r.Right; x++)
            {
                var i = (y * f.Width + x) * 4;
                int b = f.Bgra[i], g = f.Bgra[i + 1], rr = f.Bgra[i + 2];
                if (g > 120 && g > rr * 1.4 && g > b * 1.4)
                {
                    n++;
                }
            }
        }
        return n >= 25 * (f.Width / RefW) * (f.Width / RefW);
    }
}
