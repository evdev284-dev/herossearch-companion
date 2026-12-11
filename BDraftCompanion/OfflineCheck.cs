using System.Diagnostics;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 저장한 스크린샷을 실제 감시와 같은 경로(고정 조각 → 칸 읽기 → 맵 글자 → 판 상태)로 읽어 JSON 한 파일에 쓴다.
/// 밴픽 화면으로 판정되지 않은 그림도 칸은 읽어 둔다(배치 점검용).
/// </summary>
internal static class OfflineCheck
{
    public static int Run(Home home, IReadOnlyList<string> images, string outPath)
    {
        var layout = Layout.Load(Path.Combine(home.AssetDir, "layout.json"));
        var portraits = Portraits.Load(home.PortraitDir, home.HeroIdToEn, layout.Res);
        var ocr = new MapOcr(home.Maps);
        var results = new List<object>();
        foreach (var path in images)
        {
            var reader = new DraftReader(layout, portraits, home.AssetDir);
            var frame = Frame.Load(path);
            var sw = Stopwatch.StartNew();
            var draftScore = reader.DraftScore(frame);
            var slots = reader.ReadSlots(frame);
            var msFirst = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            reader.ReadSlots(frame);
            var msCached = sw.Elapsed.TotalMilliseconds;
            var (map, text, mapScore) = layout.MapName is null ? (null, "", 0.0) : ocr.Read(frame, layout.MapName.ToRect(layout, frame));

            var wishes = reader.ReadWishes(frame);
            var tracker = new DraftTracker();
            var read = new FrameRead(true, draftScore, slots) { Wishes = wishes };
            var t0 = DateTime.Now;
            for (var k = 0; k < DraftTracker.Confirm; k++)
            {
                tracker.Update(read, t0.AddSeconds(k));
            }
            tracker.Map = map;

            results.Add(new
            {
                image = Path.GetFileName(path),
                width = frame.Width,
                height = frame.Height,
                isDraft = draftScore >= layout.DraftMin,
                draftScore = MathF.Round(draftScore, 3),
                msFirst = Math.Round(msFirst, 1),
                msCached = Math.Round(msCached, 1),
                ocr = new { available = ocr.Available, text, score = Math.Round(mapScore, 3), map },
                slots = slots.Select(s => new
                {
                    key = s.Key,
                    kind = s.Kind.ToString(),
                    hero = s.Hero,
                    best = s.Best,
                    score = MathF.Round(s.Score, 3),
                    margin = MathF.Round(s.Margin, 3),
                    locked = s.Locked,
                    lum = MathF.Round(s.Stats.LumMean, 1),
                    red = MathF.Round(s.Stats.RedFrac, 3),
                    band = MathF.Round(s.Stats.BandLum, 1),
                }),
                wishes = wishes.Select(w => new { seat = w.Seat, k = w.K, role = w.Role, gold = w.Gold, score = MathF.Round(w.Score, 3), margin = MathF.Round(w.Margin, 3) }),
                board = tracker.Board(t0),
            });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(results, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
        return 0;
    }
}
