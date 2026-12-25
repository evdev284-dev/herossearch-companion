namespace BDraftCompanion;

internal enum SlotKind
{
    Empty,
    Hero,
    NoBan,
    Picking,
}

/// <summary>칸 안쪽 통계: 밝기 평균 · 붉은 화소 비율(상대 '선택 중' 로고) · 이름 줄 바탕 밝기 중앙값(픽 칸).</summary>
internal sealed record SlotStats(float LumMean, float RedFrac, float BandLum);

/// <summary>한 장에서 읽은 칸 하나. Locked = 픽 칸 이름 띠가 밝다(확정). 어두우면 가픽.</summary>
internal sealed record SlotRead(string Row, int I, SlotKind Kind, string? Hero, float Score, float Margin, bool Locked, SlotStats Stats)
{
    public string Key => Row + ":" + I;

    /// <summary>대조 1위 영웅(영웅으로 받지 않은 칸도) — 진단 기록용.</summary>
    public string? Best { get; init; }
}

internal sealed record FrameRead(bool IsDraft, float DraftScore, IReadOnlyList<SlotRead> Slots)
{
    /// <summary>우리 픽 칸 옆 희망 역할 아이콘(보이는 것만).</summary>
    public IReadOnlyList<WishRead> Wishes { get; init; } = Array.Empty<WishRead>();

    /// <summary>내 이름이 적힌 우리 픽 칸(화면 위치 순) — 내 이름을 아직 모르거나 가렸으면 null.</summary>
    public int? NameSeat { get; init; }
}

/// <summary>초상 틀(128px RGBA) — Res×Res 칸 평균 RGB와 불투명 칸 표시. 파일 이름 = hero_info.hero_id.</summary>
internal sealed class Portraits
{
    public List<string> Heroes { get; } = new();
    public List<float[]> Rgb { get; } = new();
    public List<bool[]> Opaque { get; } = new();
    public int Res { get; }

    private Portraits(int res) => Res = res;

    public static Portraits Load(string dir, IReadOnlyDictionary<string, string> idToEn, int res)
    {
        var p = new Portraits(res);
        if (!Directory.Exists(dir))
        {
            return p;
        }
        foreach (var path in Directory.EnumerateFiles(dir, "*.png").OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!idToEn.TryGetValue(Path.GetFileNameWithoutExtension(path), out var en))
            {
                continue;
            }
            try
            {
                using var raw = new Bitmap(path);
                using var bmp = raw.Width == 128 && raw.Height == 128 ? new Bitmap(raw) : new Bitmap(raw, 128, 128);
                var f = Frame.FromBitmap(bmp);
                var (rgb, opaque) = Pool(f, res);
                p.Heroes.Add(en);
                p.Rgb.Add(rgb);
                p.Opaque.Add(opaque);
            }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException)
            {
            }
        }
        return p;
    }

    /// <summary>128 → Res 칸 평균(정수 배율 = 면적 평균). 칸 알파 평균이 0.99 이상이면 불투명.</summary>
    private static (float[] Rgb, bool[] Opaque) Pool(Frame f, int res)
    {
        var k = 128 / res;
        var rgb = new float[res * res * 3];
        var opaque = new bool[res * res];
        for (var cy = 0; cy < res; cy++)
        {
            for (var cx = 0; cx < res; cx++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (var y = cy * k; y < cy * k + k; y++)
                {
                    for (var x = cx * k; x < cx * k + k; x++)
                    {
                        var i = (y * f.Width + x) * 4;
                        b += f.Bgra[i];
                        g += f.Bgra[i + 1];
                        r += f.Bgra[i + 2];
                        a += f.Bgra[i + 3];
                    }
                }
                var n = (float)(k * k);
                var c = cy * res + cx;
                rgb[c * 3] = r / n;
                rgb[c * 3 + 1] = g / n;
                rgb[c * 3 + 2] = b / n;
                opaque[c] = a / n >= 0.99f * 255f;
            }
        }
        return (rgb, opaque);
    }
}

/// <summary>
/// 화면 한 장 → 밴픽 화면 여부와 칸 16개. 언어 모델 없이 그림 대조만 쓴다(E:/hots/draft-b-tool/probe/probe_read.py를 옮김).
/// 칸마다: 칸 안쪽(테두리 · 이름 띠 · 자물쇠 제외)을 초상 틀 좌표로 옮겨 Res×Res로 줄이고 91장과 마스크 정규화 상관을 낸다.
/// 고정 변환으로 91장 → 상위 FastK장만 (배율 × 가로 × 세로) 격자로 다시 찾는다.
/// 최고 점수가 HeroMin 미만이거나 칸이 어두우면(HeroMinLum — 점수가 HeroDarkMin 이상이면 HeroDarkLum) 영웅 아님 → 밝기 · 붉은 비율로 빈칸 / 밴 없음 / 선택 중.
/// 칸 조각이 앞 장과 거의 같으면 앞 결과를 다시 쓴다.
/// </summary>
internal sealed class DraftReader
{
    private const int Sub = 2;

    private readonly Layout _l;
    private readonly Portraits _p;
    private sealed record Anchor(AnchorSpec Spec, float[] Feat, int Nx, int Ny, float Contrast);

    private readonly List<Anchor> _anchors, _bars, _locks;
    private readonly Dictionary<string, (float[] Sig, int Best, float Score, float Second)> _cache = new();
    private readonly WishReader _wish;

    public DraftReader(Layout layout, Portraits portraits, string assetDir)
    {
        _l = layout;
        _p = portraits;
        _wish = new WishReader(layout, assetDir);
        _anchors = LoadAnchors(layout.Anchors, assetDir);
        _bars = LoadAnchors(layout.FrameAnchors?.Bars, assetDir);
        _locks = LoadAnchors(layout.FrameAnchors?.Locks, assetDir);
    }

    private static List<Anchor> LoadAnchors(List<AnchorSpec>? specs, string assetDir)
    {
        var anchors = new List<Anchor>();
        foreach (var a in specs ?? new List<AnchorSpec>())
        {
            var path = Path.Combine(assetDir, a.File);
            if (!File.Exists(path))
            {
                continue;
            }
            var img = Frame.Load(path);
            var (nx, ny) = (32, Math.Max(4, (int)Math.Round(32 * a.H / a.W)));
            var feat = Patch.Rect(img, img.Width / 2.0, img.Height / 2.0, img.Width / 2.0, img.Height / 2.0, nx, ny, out var contrast);
            anchors.Add(new Anchor(a, feat, nx, ny, contrast));
        }
        return anchors;
    }

    public int AnchorCount => _anchors.Count + _bars.Count + _locks.Count;

    public int PortraitCount => _p.Heroes.Count;

    public int WishIconCount => _wish.IconCount;

    public FrameRead Read(Frame f)
    {
        var draftScore = DraftScore(f);
        if (draftScore < _l.DraftMin)
        {
            _cache.Clear();
            return new FrameRead(false, draftScore, Array.Empty<SlotRead>());
        }
        return new FrameRead(true, draftScore, ReadSlots(f)) { Wishes = _wish.Read(f) };
    }

    /// <summary>밴픽 화면 판정 없이 희망 역할 아이콘을 읽는다.</summary>
    public IReadOnlyList<WishRead> ReadWishes(Frame f) => _wish.Read(f);

    /// <summary>밴픽 화면 판정 없이 칸 16개를 읽는다.</summary>
    public IReadOnlyList<SlotRead> ReadSlots(Frame f)
    {
        var reads = new List<SlotRead>(_l.Slots.Count);
        foreach (var slot in _l.Slots)
        {
            reads.Add(ReadSlot(f, slot));
        }
        return reads;
    }

    /// <summary>
    /// 두 묶음 점수 중 큰 쪽: 아래 영웅 줄 조각(접혀 있을 때만 제자리) · 틀 조각(영웅 창을 펼쳐도 남음).
    /// </summary>
    public float DraftScore(Frame f) => Math.Max(HeroBarScore(f), FrameScore(f));

    /// <summary>
    /// 채팅 막대 조각 중 큰 쪽과 자물쇠 줄 좌우 중 큰 쪽 가운데 작은 값 — 둘 다 있어야 밴픽 화면이다.
    /// 화면이 어두워졌거나 자물쇠 줄 한쪽이 가렸으면 0(칸을 믿고 읽을 수 없다 — <see cref="FrameAnchorSpec"/>).
    /// </summary>
    internal float FrameScore(Frame f)
    {
        if (_l.FrameAnchors is not { } spec || _bars.Count == 0 || _locks.Count < 2)
        {
            return 0;
        }
        var bar = _bars.Select(a => Compare(f, a)).MaxBy(x => x.Score);
        var locks = _locks.Select(a => Compare(f, a).Score).ToList();
        return bar.Contrast < spec.ContrastMin || locks.Min() < spec.LockMin ? 0 : Math.Min(bar.Score, locks.Max());
    }

    /// <summary>조각과 화면 그 자리의 상관, 그리고 틀에 견준 명암 비율.</summary>
    private (float Score, float Contrast) Compare(Frame f, Anchor a)
    {
        var u = _l.U(f);
        var s = a.Spec;
        var v = Patch.Rect(f, _l.X("center", s.X, f.Width, u), s.Y * u, s.W * u / 2, s.H * u / 2, a.Nx, a.Ny, out var contrast);
        return (Patch.Dot(a.Feat, v), contrast / a.Contrast);
    }

    /// <summary>
    /// 아래 영웅 줄 조각 상관의 평균(조각이 없으면 0 — 밴픽 화면으로 보지 않는다). 조각이 넷 이상이면 가장 낮은 하나를 뺀 평균도 보고 큰 쪽을 쓴다 —
    /// 게임 안 채팅 창을 열면 오른쪽 아래의 검색 단추 조각이 가려져 평균이 0.76으로 떨어져 밴픽을 못 읽었다(건의 #21).
    /// </summary>
    private float HeroBarScore(Frame f)
    {
        if (_anchors.Count == 0)
        {
            return 0;
        }
        var scores = _anchors.Select(a => Compare(f, a).Score).ToList();
        var all = scores.Sum() / scores.Count;
        return scores.Count >= 4 ? Math.Max(all, (scores.Sum() - scores.Min()) / (scores.Count - 1)) : all;
    }

    private SlotRead ReadSlot(Frame f, SlotSpec slot)
    {
        var u = _l.U(f);
        var cx = _l.X(slot.Side, slot.X, f.Width, u);
        var cy = slot.Y * u;
        var kind = slot.IsBan ? "ban" : "pick";
        var fixedTf = _l.Fixed[kind];
        var (sig, sigValid) = SamplePatch(f, slot, cx, cy, u, fixedTf[0], fixedTf[1], fixedTf[2]);
        int b1;
        float s1, s2;
        if (_cache.TryGetValue(slot.Key, out var c) && MeanAbsDiff(c.Sig, sig) < 2.0f)
        {
            (b1, s1, s2) = (c.Best, c.Score, c.Second);
        }
        else
        {
            (b1, s1, s2) = Match(f, slot, cx, cy, u, kind, sig, sigValid);
            _cache[slot.Key] = (sig, b1, s1, s2);
        }

        var stats = Stats(f, slot, cx, cy, u);
        var bestName = b1 >= 0 ? _p.Heroes[b1] : null;
        var bright = stats.LumMean >= _l.HeroMinLum || (s1 >= _l.HeroDarkMin && stats.LumMean >= _l.HeroDarkLum);
        if (b1 >= 0 && s1 >= _l.HeroMin && bright)
        {
            var locked = slot.IsBan || stats.BandLum >= _l.BandLocked;
            return new SlotRead(slot.Row, slot.I, SlotKind.Hero, _p.Heroes[b1], s1, s1 - s2, locked, stats);
        }
        if (slot.IsBan)
        {
            return new SlotRead(slot.Row, slot.I, stats.LumMean > _l.NoBanLum ? SlotKind.NoBan : SlotKind.Empty, null, s1, 0, true, stats) { Best = bestName };
        }
        return new SlotRead(slot.Row, slot.I, stats.RedFrac > _l.SelectRed ? SlotKind.Picking : SlotKind.Empty, null, s1, 0, false, stats) { Best = bestName };
    }

    /// <summary>고정 변환으로 모든 틀 → 상위 FastK장만 격자로 다시 찾아 1 · 2위를 낸다.</summary>
    private (int Best, float Score, float Second) Match(Frame f, SlotSpec slot, double cx, double cy, double u, string kind, float[] sig, bool[] sigValid)
    {
        var n = _p.Heroes.Count;
        var best = new float[n];
        Array.Fill(best, -2f);
        for (var h = 0; h < n; h++)
        {
            best[h] = Joint(_p.Rgb[h], _p.Opaque[h], sig, sigValid);
        }
        if (!_l.Grid.TryGetValue(kind, out var g))
        {
            // 격자 없음 = 틀이 화면 그림 그대로(게임 초상) — 고정 변환 점수가 곧 결과
            var order = Enumerable.Range(0, n).OrderByDescending(h => best[h]).Take(2).ToArray();
            return order.Length switch
            {
                0 => (-1, -2f, -2f),
                1 => (order[0], best[order[0]], -2f),
                _ => (order[0], best[order[0]], best[order[1]]),
            };
        }
        var top = Enumerable.Range(0, n).OrderByDescending(h => best[h]).Take(_l.FastK).ToArray();
        var refined = new float[n];
        Array.Fill(refined, -2f);
        foreach (var s in g.S)
        {
            foreach (var dx in g.Dx)
            {
                foreach (var dy in g.Dy)
                {
                    var (patch, valid) = SamplePatch(f, slot, cx, cy, u, s, dx, dy);
                    if (valid.Count(v => v) < 30)
                    {
                        continue;
                    }
                    foreach (var h in top)
                    {
                        refined[h] = Math.Max(refined[h], Joint(_p.Rgb[h], _p.Opaque[h], patch, valid));
                    }
                }
            }
        }
        int b1 = -1;
        float s1 = -2, s2 = -2;
        foreach (var h in top)
        {
            if (refined[h] > s1)
            {
                s2 = s1;
                s1 = refined[h];
                b1 = h;
            }
            else if (refined[h] > s2)
            {
                s2 = refined[h];
            }
        }
        return (b1, s1, s2);
    }

    /// <summary>
    /// 틀 변환 (배율 s, dx, dy — 기준 px, 상대 칸은 dx 부호 반대)으로 칸의 정사각형(한 변 128·s·u)을 Res×Res로 줄인다.
    /// 칸마다 Sub×Sub 표본의 평균(면적 평균 근사). 표본이 모두 칸 안쪽이어야 쓸 수 있는 칸.
    /// </summary>
    private (float[] Rgb, bool[] Valid) SamplePatch(Frame f, SlotSpec slot, double cx, double cy, double u, double s, double dx, double dy)
    {
        var res = _p.Res;
        var side = 128.0 * s * u;
        var ox = cx + (slot.IsOurs ? dx : -dx) * u - side / 2;
        var oy = cy + dy * u - side / 2;
        var cell = side / res;
        var rgb = new float[res * res * 3];
        var valid = new bool[res * res];
        for (var j = 0; j < res; j++)
        {
            for (var i = 0; i < res; i++)
            {
                float r = 0, g = 0, b = 0;
                var inside = true;
                for (var sj = 0; sj < Sub; sj++)
                {
                    for (var si = 0; si < Sub; si++)
                    {
                        var x = ox + (i + (si + 0.5) / Sub) * cell;
                        var y = oy + (j + (sj + 0.5) / Sub) * cell;
                        inside &= Interior(slot, (x - cx) / u, (y - cy) / u);
                        f.Sample(x - 0.5, y - 0.5, out var bb, out var gg, out var rr);
                        r += rr;
                        g += gg;
                        b += bb;
                    }
                }
                var c = j * res + i;
                const float n = Sub * Sub;
                rgb[c * 3] = r / n;
                rgb[c * 3 + 1] = g / n;
                rgb[c * 3 + 2] = b / n;
                valid[c] = inside;
            }
        }
        return (rgb, valid);
    }

    /// <summary>마스크 정규화 상관(RGB 합산, 채널별 평균 뺌) — 틀 불투명 칸 ∧ 칸 안쪽 칸에서만.</summary>
    internal static float Joint(float[] t, bool[] tOpaque, float[] p, bool[] pValid)
    {
        double cnt = 0;
        Span<double> sT = stackalloc double[3], sTT = stackalloc double[3], sP = stackalloc double[3], sPP = stackalloc double[3], sTP = stackalloc double[3];
        for (var c = 0; c < pValid.Length; c++)
        {
            if (!pValid[c] || !tOpaque[c])
            {
                continue;
            }
            cnt++;
            for (var ch = 0; ch < 3; ch++)
            {
                double tv = t[c * 3 + ch], pv = p[c * 3 + ch];
                sT[ch] += tv;
                sTT[ch] += tv * tv;
                sP[ch] += pv;
                sPP[ch] += pv * pv;
                sTP[ch] += tv * pv;
            }
        }
        if (cnt < 1)
        {
            return -2f;
        }
        double cov = 0, vt = 0, vp = 0;
        for (var ch = 0; ch < 3; ch++)
        {
            cov += sTP[ch] - sT[ch] * sP[ch] / cnt;
            vt += Math.Max(sTT[ch] - sT[ch] * sT[ch] / cnt, 1e-6);
            vp += Math.Max(sPP[ch] - sP[ch] * sP[ch] / cnt, 1e-6);
        }
        return (float)(cov / Math.Sqrt(vt * vp));
    }

    private bool Interior(SlotSpec slot, double rx, double ry)
    {
        if (slot.IsBan)
        {
            return HexInside(rx, ry, _l.BanHex, _l.BanInset) && ry <= _l.BanLockCut;
        }
        return HexInside(rx, ry, _l.PickHex, _l.PickInset) && BandD(slot, rx, ry) <= _l.BandEdge;
    }

    private static bool HexInside(double rx, double ry, double[] hex, double inset)
    {
        double w = hex[0], s = hex[1], h = hex[2];
        var ax = Math.Abs(rx);
        var limY = s + (h - s) * Math.Clamp(1.0 - ax / w, 0, 1) - inset * 1.15;
        return ax <= w - inset && Math.Abs(ry) <= limY;
    }

    private double BandD(SlotSpec slot, double rx, double ry)
    {
        var px = slot.IsOurs ? -_l.BandPerp[0] : _l.BandPerp[0];
        return rx * px + ry * _l.BandPerp[1];
    }

    /// <summary>칸 상자 안 화소를 한 번 훑어 안쪽 밝기 · 붉은 비율과 이름 줄 바탕 밝기(중앙값 — 글자는 무시)를 잰다.</summary>
    private SlotStats Stats(Frame f, SlotSpec slot, double cx, double cy, double u)
    {
        var reach = (slot.IsBan ? _l.BanHex[2] + 30 : _l.PickHex[2] + 40) * u;
        var x0 = Math.Max(0, (int)(cx - reach));
        var x1 = Math.Min(f.Width, (int)(cx + reach));
        var y0 = Math.Max(0, (int)(cy - reach));
        var y1 = Math.Min(f.Height, (int)(cy + reach));
        double lumSum = 0;
        int n = 0, red = 0;
        var band = new List<float>();
        var sx = slot.IsOurs ? 1.0 : -1.0;
        for (var y = y0; y < y1; y++)
        {
            var ry = (y + 0.5 - cy) / u;
            for (var x = x0; x < x1; x++)
            {
                var rx = (x + 0.5 - cx) / u;
                var i = (y * f.Width + x) * 4;
                float b = f.Bgra[i], g = f.Bgra[i + 1], r = f.Bgra[i + 2];
                var lum = 0.299f * r + 0.587f * g + 0.114f * b;
                if (Interior(slot, rx, ry))
                {
                    lumSum += lum;
                    n++;
                    if (r > 1.6f * g && r > 1.4f * b && r > 60)
                    {
                        red++;
                    }
                }
                else if (!slot.IsBan)
                {
                    var d = BandD(slot, rx, ry);
                    var lat = rx * _l.BandPerp[1] * sx + ry * _l.BandPerp[0];
                    if (d >= _l.BandStrip[0] && d <= _l.BandStrip[1] && Math.Abs(lat) <= _l.BandLat)
                    {
                        band.Add(lum);
                    }
                }
            }
        }
        band.Sort();
        var bandMed = band.Count > 0 ? band[band.Count / 2] : 0f;
        return new SlotStats(n > 0 ? (float)(lumSum / n) : 0f, n > 0 ? (float)red / n : 0f, bandMed);
    }

    private static float MeanAbsDiff(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return float.MaxValue;
        }
        double s = 0;
        for (var i = 0; i < a.Length; i++)
        {
            s += Math.Abs(a[i] - b[i]);
        }
        return (float)(s / a.Length);
    }
}
