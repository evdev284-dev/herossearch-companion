namespace BDraftCompanion;

/// <summary>우리 픽 칸 옆 희망 역할 아이콘 하나. Seat = 화면 위치 순(위 → 아래), K = 0(왼쪽 · 금색) · 1(오른쪽 · 파랑).</summary>
internal sealed record WishRead(int Seat, int K, string Role, bool Gold, float Score, float Margin);

/// <summary>
/// 밴픽 화면에서 아군 초상 오른쪽에 뜨는 희망 역할 아이콘(최대 두 개)을 읽는다 — 그 자리 픽이 확정되면 아이콘은 사라진다.
/// 고리(반지름 Ring)가 한 바퀴 밝고 그 안팎이 어두우면 아이콘이 있는 것으로 보고,
/// 고리 안쪽 그림(Side×Side 밝기, 원 밖은 뺌)을 평균 뺀 단위 벡터로 만들어 역할 틀(assets/wish_*.png)과 내적한다.
/// 밝기만 쓰므로 금색 · 파랑이 같은 틀에 맞는다. 틀 만들기 · 점검은 make_wish_icons.py(같은 계산).
/// 10-21~11-14 저장 화면 1,146장의 아이콘 5,213개: 1위 점수 최소 0.93 · 2위와의 차 최소 0.37.
/// </summary>
internal sealed class WishReader
{
    public const int Side = 24;
    private const double Half = 16.0;
    private const double Ring = 22.0, Gap = 17.5, Outer = 28.0;
    private const int Points = 48, Sectors = 12, SectorsOk = 11;
    private const float SectorMin = 80f, OuterMax = 0.5f, GapMax = 0.6f;

    private static readonly bool[] Mask = BuildMask();

    private readonly Layout _l;
    private readonly List<SlotSpec> _seats;
    private readonly List<(string Role, float[] Feat)> _icons = new();

    public WishReader(Layout layout, string assetDir)
    {
        _l = layout;
        _seats = layout.Slots.Where(s => s.Row == "usPick").OrderBy(s => s.I).ToList();
        foreach (var icon in layout.Wish?.Icons ?? new List<WishIcon>())
        {
            var path = Path.Combine(assetDir, icon.File);
            if (!File.Exists(path))
            {
                continue;
            }
            var img = Frame.Load(path);
            if (img.Width != Side || img.Height != Side)
            {
                continue;
            }
            var v = new float[Side * Side];
            for (var c = 0; c < v.Length; c++)
            {
                v[c] = Lum(img.Bgra[c * 4], img.Bgra[c * 4 + 1], img.Bgra[c * 4 + 2]);
            }
            if (Unit(v))
            {
                _icons.Add((icon.Role, v));
            }
        }
    }

    public int IconCount => _icons.Count;

    public IReadOnlyList<WishRead> Read(Frame f)
    {
        if (_icons.Count == 0 || _l.Wish is not { } w)
        {
            return Array.Empty<WishRead>();
        }
        var u = _l.U(f);
        var reads = new List<WishRead>();
        foreach (var seat in _seats)
        {
            for (var k = 0; k < 2; k++)
            {
                var cx = _l.X("us", seat.X + w.Dx + w.Step * k, f.Width, u);
                var cy = (seat.Y + w.Dy) * u;
                if (!Present(f, cx, cy, u, out var gold))
                {
                    continue;
                }
                var v = Feature(f, cx, cy, u);
                var best = -1;
                float s1 = -2f, s2 = -2f;
                for (var i = 0; i < _icons.Count; i++)
                {
                    var s = Patch.Dot(_icons[i].Feat, v);
                    if (s > s1)
                    {
                        s2 = s1;
                        s1 = s;
                        best = i;
                    }
                    else if (s > s2)
                    {
                        s2 = s;
                    }
                }
                if (best >= 0 && s1 >= w.Min)
                {
                    reads.Add(new WishRead(seat.I, k, _icons[best].Role, gold, s1, s1 - s2));
                }
            }
        }
        return reads;
    }

    /// <summary>고리가 한 바퀴 밝고(조각 12개 중 11개 이상) 고리 바깥 · 안쪽 틈이 어두운가. gold = 고리가 붉은 쪽(금색)인가.</summary>
    private static bool Present(Frame f, double cx, double cy, double u, out bool gold)
    {
        gold = false;
        var sector = new float[Sectors];
        float sum = 0, red = 0, blue = 0;
        for (var p = 0; p < Points; p++)
        {
            var a = 2 * Math.PI * p / Points;
            f.Sample(cx + Ring * u * Math.Cos(a) - 0.5, cy + Ring * u * Math.Sin(a) - 0.5, out var b, out var g, out var r);
            var lum = Lum(b, g, r);
            sector[p / (Points / Sectors)] += lum;
            sum += lum;
            red += r;
            blue += b;
        }
        var per = Points / Sectors;
        if (sector.Count(s => s / per > SectorMin) < SectorsOk)
        {
            return false;
        }
        var mean = sum / Points;
        if (CircleLum(f, cx, cy, Outer * u) >= OuterMax * mean || CircleLum(f, cx, cy, Gap * u) >= GapMax * mean)
        {
            return false;
        }
        gold = red > blue;
        return true;
    }

    private static float CircleLum(Frame f, double cx, double cy, double radius)
    {
        float sum = 0;
        for (var p = 0; p < Points; p++)
        {
            var a = 2 * Math.PI * p / Points;
            f.Sample(cx + radius * Math.Cos(a) - 0.5, cy + radius * Math.Sin(a) - 0.5, out var b, out var g, out var r);
            sum += Lum(b, g, r);
        }
        return sum / Points;
    }

    private static float[] Feature(Frame f, double cx, double cy, double u)
    {
        var v = new float[Side * Side];
        var cell = 2 * Half / Side;
        for (var j = 0; j < Side; j++)
        {
            for (var i = 0; i < Side; i++)
            {
                var x = cx + ((i + 0.5) * cell - Half) * u;
                var y = cy + ((j + 0.5) * cell - Half) * u;
                f.Sample(x - 0.5, y - 0.5, out var b, out var g, out var r);
                v[j * Side + i] = Lum(b, g, r);
            }
        }
        Unit(v);
        return v;
    }

    private static float Lum(float b, float g, float r) => 0.299f * r + 0.587f * g + 0.114f * b;

    private static bool[] BuildMask()
    {
        var m = new bool[Side * Side];
        var cell = 2 * Half / Side;
        for (var j = 0; j < Side; j++)
        {
            for (var i = 0; i < Side; i++)
            {
                var x = (i + 0.5) * cell - Half;
                var y = (j + 0.5) * cell - Half;
                m[j * Side + i] = Math.Sqrt(x * x + y * y) <= Half;
            }
        }
        return m;
    }

    /// <summary>원 안쪽 칸만으로 평균을 빼고 길이 1로 — 원 밖은 0. 무늬가 없으면(길이 0) false.</summary>
    private static bool Unit(float[] v)
    {
        double mean = 0;
        var n = 0;
        for (var c = 0; c < v.Length; c++)
        {
            if (Mask[c])
            {
                mean += v[c];
                n++;
            }
        }
        mean /= n;
        double ss = 0;
        for (var c = 0; c < v.Length; c++)
        {
            v[c] = Mask[c] ? (float)(v[c] - mean) : 0f;
            ss += v[c] * v[c];
        }
        var norm = Math.Sqrt(ss);
        if (norm < 1e-6)
        {
            Array.Clear(v);
            return false;
        }
        for (var c = 0; c < v.Length; c++)
        {
            v[c] = (float)(v[c] / norm);
        }
        return true;
    }
}
