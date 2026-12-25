using System.Drawing;
using System.Text.RegularExpressions;

namespace BDraftCompanion;

/// <summary>
/// 판 끝 요약 화면('&lt;맵&gt; 승리/패배' · 요약 탭)의 '등급 점수' — 그 판의 등급 점수 등락(+200 · −199 같은 값)을 읽는다(사용자 2026-12-21).
/// 리플레이 · 게임 로그 어디에도 점수가 없어 이 화면이 유일한 출처다. 로컬 기록만 한다(logs/points.jsonl, 보내지 않음).
/// 요약 화면 알아보기 = '등급 점수' 글자 칸이 틀(assets/points_label.png)과 정규화 상관 0.6 이상 — 계산 · 좌표 · 틀은 make_points_assets.py와 같다
/// (수동 녹화 9판: 요약 화면 18장 넘음 · 그 10초 전 다른 화면 9장 못 넘음).
/// 숫자는 0부터 올라가는 연출이라 같은 값이 이어져야 확정한다(<see cref="PostGameSession"/>).
/// 머리말(맵 이름 + 승리/패배)도 읽어 부호를 맞춘다 — 인식기가 '−'를 놓쳐도 '패배'면 음수.
/// 한국어 게임 클라이언트 전용(글자 틀이 한글).
/// </summary>
internal sealed class PostGamePoints
{
    private const double RefW = 1920;
    internal static readonly (int X0, int Y0, int X1, int Y1) LabelBox = (427, 647, 543, 693);
    private static readonly (int X0, int Y0, int X1, int Y1) NumberBox = (380, 700, 600, 790);
    private static readonly (int X0, int Y0, int X1, int Y1) HeaderBox = (70, 8, 700, 62);
    internal const double LabelMin = 0.6;

    private readonly float[,]? _label;
    private readonly MapOcr _ocr;
    private readonly IReadOnlyList<MapName> _maps;

    public bool Ready => _label is not null && _ocr.Available;

    public PostGamePoints(string assetDir, MapOcr ocr, IReadOnlyList<MapName> maps)
    {
        _label = LoadingRanks.LoadGray(Path.Combine(assetDir, "points_label.png"));
        _ocr = ocr;
        _maps = maps;
    }

    internal sealed record Reading(int? Delta, string? Result, string? Map, string NumberText, string HeaderText, double LabelScore);

    /// <summary>'등급 점수' 글자 칸이 틀과 닮은 정도(16:9 화면만 — 그 밖은 0).</summary>
    public double LabelScore(Frame f)
    {
        if (_label is null || Math.Abs(f.Width * 9.0 / f.Height - 16) > 0.2)
        {
            return 0;
        }
        var s = f.Width / RefW;
        var (x0, y0, x1, y1) = LabelBox;
        return LoadingRanks.NccShift(LoadingRanks.Gray(f, s, x0, y0, x1 - x0, y1 - y0), _label);
    }

    public bool IsSummary(Frame f) => LabelScore(f) >= LabelMin;

    /// <summary>판 뒤 화면(요약 · 통계 · 특성 탭 공통)의 머리말 — '<맵> 승리/패배'. 판 뒤 화면이 아니면 Result가 null.</summary>
    internal sealed record Heading(string? Result, string? Map, string Text);

    public Heading ReadHeading(Frame f)
    {
        if (!_ocr.Available || Math.Abs(f.Width * 9.0 / f.Height - 16) > 0.2)
        {
            return new Heading(null, null, "");
        }
        var head = Recognize(f, f.Width / RefW, HeaderBox, LightText, 1);
        var result = head.Contains("패배") ? "loss" : head.Contains("승리") ? "win" : null;
        var (map, score) = MapOcr.Best(head, _maps);
        return new Heading(result, score >= 0.6 ? map : null, head.Trim());
    }

    /// <summary>요약 화면이면 숫자 · 머리말을 읽는다(아니면 null).</summary>
    public Reading? Read(Frame f)
    {
        var score = LabelScore(f);
        if (score < LabelMin || !_ocr.Available)
        {
            return null;
        }
        var s = f.Width / RefW;
        var head = ReadHeading(f);
        // 배율마다 인식 결과가 달라(같은 숫자를 1배는 못 읽고 2배는 읽음 — 10-20 '−171') 읽힐 때까지 배율을 바꾼다
        var num = "";
        int? delta = null;
        foreach (var k in Scales)
        {
            num = Recognize(f, s, NumberBox, LightText, k);
            if ((delta = ParseDelta(num, head.Result)) is not null)
            {
                break;
            }
        }
        return new Reading(delta, head.Result, head.Map, num.Trim(), head.Text, Math.Round(score, 3));
    }

    private static readonly int[] Scales = { 1, 2, 3 };

    /// <summary>칸을 잘라 가림(mask) 뒤 k배(1920 폭보다 작은 창이면 그 비율만큼 더) 키워 읽는다.</summary>
    private string Recognize(Frame f, double s, (int X0, int Y0, int X1, int Y1) box, Func<Frame, Frame> mask, int k)
    {
        var r = Rectangle.FromLTRB((int)(box.X0 * s), (int)(box.Y0 * s), (int)(box.X1 * s), (int)(box.Y1 * s));
        r.Intersect(new Rectangle(0, 0, f.Width, f.Height));
        if (r.Width < 8 || r.Height < 8)
        {
            return "";
        }
        var up = Math.Max(1, (int)Math.Round(k / Math.Min(1.0, s)));
        var crop = mask(f.Crop(r));
        return _ocr.Recognize(LoadingHeroes.Pad(up > 1 ? MapOcr.Upscale(crop, up) : crop, 24));
    }

    /// <summary>밝은 글자(흰색 · 옅은 하늘색 — 등급 점수 숫자는 푸른 기가 있다)는 검게, 나머지는 희게.</summary>
    internal static Frame LightText(Frame f)
    {
        var buf = new byte[f.Bgra.Length];
        for (var i = 0; i < f.Bgra.Length; i += 4)
        {
            int b = f.Bgra[i], g = f.Bgra[i + 1], r = f.Bgra[i + 2];
            var v = (byte)(Math.Min(r, Math.Min(g, b)) >= 150 ? 0 : 255);
            buf[i] = buf[i + 1] = buf[i + 2] = v;
            buf[i + 3] = 255;
        }
        return new Frame(f.Width, f.Height, buf);
    }

    /// <summary>한 판 등락은 200 안팎이다(수동 녹화 · 실전 171~220). 이보다 크면 '1'을 '4'로 읽은 것(−112 → −412)이나 옆 글자가 붙은 것(203 4)으로 보고 버린다.</summary>
    internal const int MaxDelta = 400;

    /// <summary>
    /// 인식 글자 → 등락. 칸 전체가 숫자 꼴일 때만 받는다 — '-2다0'(실제 −200)에서 −2를 뽑으면 그 값이 1초 넘게 이어져 확정돼 버린다.
    /// 숫자가 없거나 0이면 null(아직 오르는 중). 머리말이 패배면 음수, 승리면 양수로 맞춘다.
    /// </summary>
    internal static int? ParseDelta(string text, string? result)
    {
        var t = Regex.Replace(text, @"[\s,.]", "").Replace('O', '0').Replace('o', '0');
        var m = Regex.Match(t, @"^([-−–—~]?)(\d{1,4})$");
        if (!m.Success || !int.TryParse(m.Groups[2].Value, out var v) || v is 0 or > MaxDelta)
        {
            return null;
        }
        var neg = result switch { "loss" => true, "win" => false, _ => m.Groups[1].Value.Length > 0 };
        return neg ? -v : v;
    }
}
