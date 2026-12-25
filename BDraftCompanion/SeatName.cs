namespace BDraftCompanion;

/// <summary>
/// 우리 픽 칸 아래 띠에 적힌 선수 이름의 그림으로 내 자리를 찾는다 — 글자를 읽지 않고, 전에 확인된 내 자리의 이름 그림(틀)과 대조만 한다.
/// 희망 역할로 찾는 법은 같은 희망을 건 팀원이 있거나 희망을 바꾼 판에서 비거나 틀렸다(사용자 12-25).
/// 띠 방향으로 기운 직사각형을 1px 간격으로 떠서 줄마다 평균을 빼고(띠의 밝기 변화 제거) 상관을 낸다. 칸 좌표의 1px 안팎 차이는 ±Slack을 훑어 맞춘다.
/// 12-11~12-25 106판 1,194장: 틀 하나(세 판에서 번갈아)로 99%를 찾고 다른 사람을 고른 장 0.
/// 임의 이름끼리 앞뒤가 같은 팀원도 2위 0.87 · 내 이름 0.87~0.97로 갈렸다 — 그래서 차이(MinMargin)도 본다.
/// 틀은 이 PC에만 둔다(my-name.bin) — 보내지 않는다.
/// </summary>
internal sealed class SeatName
{
    public const int W = 100, H = 26, Slack = 2;
    public const int BigW = W + 2 * Slack, BigH = H + 2 * Slack;
    public const float MinScore = 0.70f, MinMargin = 0.05f;
    /// <summary>칸 중심에서 띠 방향(왼쪽 끝) · 띠에 수직인 방향(윗변)까지의 거리(기준 px).</summary>
    private const double Left = -64, Top = 82;
    /// <summary>틀로 배울 후보 — 자리마다 마지막 KeepSamples장(SampleEvery 간격).</summary>
    private const int KeepSamples = 8;
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(4);

    private readonly Layout _l;
    private readonly List<SlotSpec> _seats;
    private readonly List<float[][]> _samples = new();
    private DateTime _nextSample = DateTime.MinValue;
    private float[]? _mine;

    public SeatName(Layout layout)
    {
        _l = layout;
        _seats = layout.Slots.Where(s => s.Row == "usPick").OrderBy(s => s.I).ToList();
    }

    public bool Known => _mine is not null;

    /// <summary>밴픽 화면 한 장: 내 이름이 있는 자리(못 찾았거나 두 자리가 비슷하면 null). 배울 후보도 모은다.</summary>
    public int? Read(Frame f, DateTime now)
    {
        var strips = _seats.Select(s => Strip(f, s)).ToArray();
        if (now >= _nextSample || now < _nextSample - SampleEvery)
        {
            _nextSample = now + SampleEvery;
            _samples.Add(strips);
            if (_samples.Count > KeepSamples)
            {
                _samples.RemoveAt(0);
            }
        }
        return _mine is null ? null : Find(_mine, strips);
    }

    /// <summary>새 판 — 앞 판에서 모은 이름 그림은 버린다.</summary>
    public void Reset()
    {
        _samples.Clear();
        _nextSample = DateTime.MinValue;
    }

    /// <summary>이 자리가 내 자리로 확인됐다 → 모은 그림 중 나머지와 가장 닮은 것(픽 연출 · 다른 창에 가린 장 거름)을 틀로 삼는다. 삼았으면 true.</summary>
    public bool Learn(int seat)
    {
        var mats = _samples.Select(s => s[seat]).ToList();
        if (mats.Count < 3)
        {
            return false;
        }
        var cores = mats.Select(Core).ToList();
        var agree = cores.Select((c, i) => mats.Where((_, j) => j != i).Select(m => Score(c, m)).OrderByDescending(x => x).ElementAt((mats.Count - 1) / 2)).ToList();
        var best = agree.IndexOf(agree.Max());
        if (agree[best] < MinScore)
        {
            return false;
        }
        _mine = cores[best];
        return true;
    }

    public void Load(string path)
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            if (raw.Length == W * H * sizeof(float))
            {
                var v = new float[W * H];
                Buffer.BlockCopy(raw, 0, v, 0, raw.Length);
                _mine = v.All(float.IsFinite) ? v : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Save(string path)
    {
        if (_mine is null)
        {
            return;
        }
        var raw = new byte[W * H * sizeof(float)];
        Buffer.BlockCopy(_mine, 0, raw, 0, raw.Length);
        try
        {
            File.WriteAllBytes(path, raw);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int? Find(float[] mine, float[][] strips)
    {
        var scores = strips.Select(s => Score(mine, s)).ToList();
        var best = scores.IndexOf(scores.Max());
        var second = scores.Where((_, i) => i != best).DefaultIfEmpty(-1f).Max();
        return scores[best] >= MinScore && scores[best] - second >= MinMargin ? best : null;
    }

    private float[] Strip(Frame f, SlotSpec seat)
    {
        var u = _l.U(f);
        var (cx, cy) = (_l.X(seat.Side, seat.X, f.Width, u), seat.Y * u);
        var (px, py) = (_l.BandPerp[0], _l.BandPerp[1]);
        var v = new float[BigW * BigH];
        for (var j = 0; j < BigH; j++)
        {
            for (var i = 0; i < BigW; i++)
            {
                var (a, d) = (Left + i, Top + j);
                f.Sample(cx + (a * py - d * px) * u - 0.5, cy + (a * px + d * py) * u - 0.5, out var b, out var g, out var r);
                v[j * BigW + i] = 0.299f * r + 0.587f * g + 0.114f * b;
            }
        }
        return v;
    }

    private static float[] Core(float[] big) => Window(big, Slack, Slack);

    private static float Score(float[] core, float[] big)
    {
        var best = -1f;
        for (var dy = 0; dy <= 2 * Slack; dy++)
        {
            for (var dx = 0; dx <= 2 * Slack; dx++)
            {
                best = Math.Max(best, Patch.Dot(core, Window(big, dx, dy)));
            }
        }
        return best;
    }

    /// <summary>(dx, dy)에서 W×H를 잘라 줄마다 평균을 빼고 길이 1로 — 무늬가 거의 없으면 0.</summary>
    private static float[] Window(float[] big, int dx, int dy)
    {
        var v = new float[W * H];
        double ss = 0;
        for (var j = 0; j < H; j++)
        {
            var row = big.AsSpan((j + dy) * BigW + dx, W);
            var mean = 0f;
            foreach (var x in row)
            {
                mean += x;
            }
            mean /= W;
            for (var i = 0; i < W; i++)
            {
                var x = row[i] - mean;
                v[j * W + i] = x;
                ss += x * x;
            }
        }
        var norm = (float)Math.Sqrt(ss);
        if (norm < 4f * MathF.Sqrt(v.Length))
        {
            Array.Clear(v);
            return v;
        }
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }
        return v;
    }
}
