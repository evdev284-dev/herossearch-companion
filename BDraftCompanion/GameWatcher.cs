using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 히오스 창을 찾아 그 창 영역만 1초 남짓마다 캡처하고, 밴픽 화면이면 칸을 읽어 판 상태를 만든다.
/// 게임 메모리 · 통신은 건드리지 않는다(화면 캡처만). 캡처는 메모리에서만 쓰고,
/// '밴픽 화면 저장'이 켜져 있으면 판 상태가 바뀐 장만 captures/에 JPEG로 남긴다(리플레이와 정확도 대조용).
/// 밴픽이 끝나 갈 때 화면이 사라지면 그 뒤 PostWindow 동안 PostEvery마다 한 장씩 captures/판/post/에 남긴다
/// — 로딩 화면(열 명의 영웅 이름 · 맵 · 내 닉네임)을 읽는 기능을 만들 자료(사용자 11-14 "로딩 창에서 다시 각 팀의 픽을 확인").
/// </summary>
internal sealed class GameWatcher : IDisposable
{
    private static readonly string[] ProcessNames = { "HeroesOfTheStorm_x64", "HeroesOfTheStorm" };
    private static readonly TimeSpan DraftInterval = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan NoGameInterval = TimeSpan.FromSeconds(3);
    /// <summary>게임 중 겹침이 켜져 있으면 그 사이사이 채팅 칸만 이 주기로 읽는다(원문이 사라지면 번역도 곧 지우게).</summary>
    private static readonly TimeSpan ChatInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MapRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PostWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan PostEvery = TimeSpan.FromSeconds(3);
    private static readonly FrameRead NotDraft = new(false, 0, Array.Empty<SlotRead>());

    private readonly Home _home;
    private readonly Settings _settings;
    private readonly JsonlLog _log;
    private readonly Layout _layout;
    private readonly DraftReader _reader;
    private readonly DraftTracker _tracker = new();
    private readonly SeatName _name;
    private readonly MapOcr _ocr;
    private readonly ChatTranslator _chat;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile bool _stop;
    private DateTime _nextMapTry = DateTime.MinValue;
    private DateTime _nextBlackLog = DateTime.MinValue;
    private volatile string _seenSize = "-";
    private long _lastBlackTicks;
    /// <summary>건의에 붙이는 진단 — 마지막으로 본 게임 화면 크기, 검은 화면을 마지막으로 본 시각(없으면 null).</summary>
    public (string Size, DateTime? Black) Seen()
    {
        var t = Interlocked.Read(ref _lastBlackTicks);
        return (_seenSize, t == 0 ? null : new DateTime(t));
    }
    private DateTime _nextFull = DateTime.MinValue;
    private bool _lastDraft;
    private Process? _game;
    private string? _postDraft;
    private DateTime _postUntil;
    private DateTime _postNext;
    private int _postSaved;
    private int _postBlack;
    private readonly LoadingRanks _ranks;
    private bool _ranksDone;
    private int _ranksSeen;
    /// <summary>로딩 화면을 이만큼 읽어도 모르는 리그(아직 표본 없는 플래티넘 이상 등)가 남으면 그대로 기록한다(테두리 색을 남겨 나중에 틀로).</summary>
    private const int RanksMaxTries = 3;
    private volatile SeatState[] _lastSeats = Array.Empty<SeatState>();
    private readonly LoadingHeroes _loading;
    private readonly PostGamePoints _points;
    private readonly PostGameSession _postGame = new();
    /// <summary>판 뒤 화면을 찾는 동안 · 요약 탭에서 숫자가 멈추기를 기다리는 동안의 간격(탭을 금방 넘겨도 읽도록 — 12-26).</summary>
    private static readonly TimeSpan PostGameInterval = TimeSpan.FromMilliseconds(500), CountingInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>리플레이가 써진 시각(다른 스레드가 넣는다, 0 = 없음).</summary>
    private long _replayTicks;
    /// <summary>지금 판의 밴픽 번호 — 리플레이가 써지면 판 뒤 기록으로 넘어간다.</summary>
    private string? _gameDraft, _endedDraft;
    /// <summary>확정하지 못했을 때 남길 판 뒤 화면 한 장(요약 탭이 먼저).</summary>
    private (Frame Frame, bool Summary, DateTime At)? _postShot;
    /// <summary>로딩 화면 영웅 이름은 몇 장 모아(카드가 미끄러져 들어오는 첫 장 대비) 카드마다 처음 알아본 이름을 쓴다.</summary>
    private const int LoadingTries = 3;
    private static readonly TimeSpan LoadingEvery = TimeSpan.FromSeconds(2);
    /// <summary>한 로딩 화면을 다 읽은 뒤 이만큼은 다시 읽지 않는다(로딩 화면은 길어야 1분 남짓).</summary>
    private static readonly TimeSpan LoadingCooldown = TimeSpan.FromMinutes(3);
    private DateTime _loadingNext = DateTime.MinValue;
    /// <summary>로딩 화면에서 읽은 맵은 이만큼 다시 읽지 않고 쓴다(로딩 화면 하나의 길이).</summary>
    private static readonly TimeSpan LoadingMapHold = TimeSpan.FromSeconds(90);
    private DateTime _loadingMapUntil = DateTime.MinValue;
    private string? _loadingMap;
    /// <summary>확정한 칸 없이 밴픽 화면을 놓쳤다 다시 잡으면 맵 이름을 이만큼 다시 읽어 본다(다른 판일 수 있다 — DraftTracker.SeeMap).</summary>
    private const int MapRecheckTries = 3;
    private int _mapRecheck;
    private int _loadingSeen;
    private LoadingHeroes.Result? _loadingAcc;
    /// <summary>다 읽은 로딩 화면 카드와 페이지로 보낸 랭크(판 번호와 함께) — 랭크가 카드보다 먼저 읽히면 카드를 다 읽은 뒤 영웅을 붙여 다시 보낸다.</summary>
    private (string? DraftId, LoadingHeroes.Result Cards)? _cards;
    private (string DraftId, LoadingRanks.Result Rk)? _sentRanks;

    public event Action<string>? Board;

    /// <summary>로딩 화면에서 읽은 10명의 랭크(type = "ranks" 메시지 JSON) — 판마다 한 번.</summary>
    public event Action<string>? Ranks;

    /// <summary>랭크를 읽었는데 보낼지 아직 묻지 않았다(rankShare = null) — 게임 위에 묻지 않고 UI 쪽이 나중에 묻는다.</summary>
    public event Action? RankConsentNeeded;
    public event Action<LText>? Status;

    /// <summary>한 장 읽을 때마다: 게임 창 그림 영역(화면 좌표) · 게임 창 · 밴픽 화면인가 — 요약 카드를 띄우고 내리는 데 쓴다.</summary>
    public event Action<Rectangle, IntPtr, bool>? Screen;

    private readonly RankOutbox _outbox;

    public GameWatcher(Home home, Settings settings, JsonlLog log, ChatTranslator chat, RankOutbox outbox)
    {
        _outbox = outbox;
        _home = home;
        _chat = chat;
        _settings = settings;
        _log = log;
        _layout = Layout.Load(Path.Combine(home.AssetDir, "layout.json"));
        _reader = new DraftReader(_layout, Portraits.Load(home.PortraitDir, home.HeroIdToEn, _layout.Res), home.AssetDir);
        _ocr = new MapOcr(home.Maps);
        _ranks = new LoadingRanks(home.AssetDir);
        _loading = new LoadingHeroes(_ocr, home.Heroes);
        _points = new PostGamePoints(home.AssetDir, _ocr, home.Maps);
        _tracker.MyWish = settings.MyWish;
        _name = new SeatName(_layout);
        _name.Load(home.MyNamePath);
        _thread = new Thread(Loop) { IsBackground = true, Name = "draft-watch", Priority = ThreadPriority.BelowNormal };
        _log.Write("start", new { portraits = _reader.PortraitCount, anchors = _reader.AnchorCount, ocr = _ocr.Available, maps = home.Maps.Count, wishIcons = _reader.WishIconCount, myWish = settings.MyWish, myName = _name.Known, ranks = _ranks.Ready, points = _points.Ready });
    }

    /// <summary>
    /// 판 뒤 평가(리플레이)가 알려 준 내 영웅 → 방금 끝난 밴픽에서 그 영웅 자리의 희망 역할을 '내 희망 역할'로 기억한다.
    /// 그 자리의 희망을 못 봤으면(아이콘을 안 걸었거나 앱이 늦게 켜짐) 그대로 둔다.
    /// </summary>
    public void LearnMyWish(string postGameJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(postGameJson);
            if (!doc.RootElement.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.String)
            {
                return;
            }
            LearnMyWishFor(me.GetString(), _lastSeats, "postgame");
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>내 영웅이 앉은 자리의 희망 역할을 '내 희망 역할'로 기억한다(판 뒤 평가 · 로딩 화면 내 카드).</summary>
    private void LearnMyWishFor(string? hero, IReadOnlyList<SeatState> seats, string source)
    {
        var seat = seats.FirstOrDefault(s => s.Locked && s.Hero == hero);
        if (hero is null || seat is null || seat.Wish.Length == 0 || (_settings.MyWish is { } cur && cur.SequenceEqual(seat.Wish)))
        {
            return;
        }
        _settings.MyWish = seat.Wish;
        _settings.Save();
        _tracker.MyWish = seat.Wish;
        _log.Write("my-wish", new { wish = seat.Wish, hero, source });
    }

    /// <summary>로딩 화면의 내 카드로 확인된 내 자리 → 그 자리의 이름 그림을 내 이름 틀로 기억한다(판마다 새로 — 이름을 바꿔도 따라간다).</summary>
    private void LearnMyName(string? hero, IReadOnlyList<SeatState> seats)
    {
        var mine = Enumerable.Range(0, seats.Count).Where(i => hero is not null && seats[i].Hero == hero).ToList();
        if (mine.Count != 1 || !_name.Learn(mine[0]))
        {
            return;
        }
        _name.Save(_home.MyNamePath);
        _log.Write("my-name", new { seat = mine[0], hero });
    }

    /// <summary>
    /// 로딩 화면(모든 모드에 '전장:' 머리가 있다)이면 열 명의 영웅 이름과 내 카드를 읽는다 — 몇 장 모은 뒤 한 번:
    /// 밴픽 판독이 빠진 칸 채우기(건의 #22) · 내 영웅의 자리에서 내 희망 역할 배우기(건의 #23 — 공개판엔 판 뒤 평가가 없어 배울 길이 이것뿐).
    /// 판 상태가 바뀌었으면 true.
    /// </summary>
    private bool OnLoadingScreen(Frame frame, DateTime now)
    {
        if (!_loading.Available || now < _loadingNext)
        {
            return false;
        }
        var teams = _tracker.Teams(now);
        var res = _loading.Read(frame, LoadingRanks.UsLeft(frame), deep: teams is not null);
        if (teams is { } t)
        {
            res = _loading.Narrow(res, t.Us, t.Them);
        }
        _loadingAcc = _loadingAcc is null || _loadingSeen == 0 ? res : Merge(_loadingAcc, res);
        _loadingSeen++;
        if (_loadingAcc.Known < 10 && _loadingSeen < LoadingTries)
        {
            _loadingNext = now + LoadingEvery;
            return false;
        }
        var acc = _loadingAcc;
        (_loadingSeen, _loadingAcc, _loadingNext) = (0, null, now + LoadingCooldown);
        // 앱을 밴픽 뒤에 켠 판은 등급전 로딩 화면(10명 중 6명 이상 리그 테두리)일 때만 새 판으로 연다 — 빠른 대전 등은 밴픽 도우미 대상이 아니다
        var ranked = _ranks.Read(frame) is { } rk && rk.Left.Concat(rk.Right).Count(x => x.League != "?") >= 6;
        var changed = _tracker.FillFromLoading(acc.Us.Select(c => c.Hero).ToArray(), acc.Them.Select(c => c.Hero).ToArray(), acc.MeHero, now, ranked);
        _log.Write("loading", new
        {
            draftId = _tracker.DraftId,
            usLeft = acc.UsLeft,
            ranked,
            me = acc.MeHero,
            us = acc.Us.Select(c => new { hero = c.Hero, text = c.Text, score = c.Score, me = c.Me, by = c.By }),
            them = acc.Them.Select(c => new { hero = c.Hero, text = c.Text, score = c.Score, by = c.By }),
            changed,
        });
        if (teams is not null)
        {
            // 이 밴픽의 로딩 화면일 때만 — 한참 뒤 다른 판(빠른 대전 등)의 내 영웅이 앞 밴픽의 팀원 영웅과 같으면 그 팀원의 희망을 내 것으로 배웠다(12-21 21:54)
            var seats = _tracker.Board(now).Seats;
            LearnMyWishFor(acc.MeHero, seats, "loading");
            LearnMyName(acc.MeHero, seats);
        }
        _cards = (_tracker.DraftId, acc);
        if (_sentRanks is { } sent && sent.DraftId == _tracker.DraftId)
        {
            Ranks?.Invoke(RanksMessage(sent.DraftId, sent.Rk, acc));
        }
        return changed;
    }

    /// <summary>
    /// 로딩 화면 머리 아래의 맵 이름으로 판의 맵을 바로잡는다(로딩 화면마다 한 번 읽고, 그 판에 받아들여질 때까지 댄다).
    /// 글자 인식이 못 읽는 맵 이름이 있다(알터랙 고개 — 무늬 진 바탕) — 그 판은 밴픽 화면에서 읽은 맵 그대로다.
    /// 밴픽 화면에서 읽은 맵이 다른 판의 것일 수 있다 — 첫 밴 전에 깨진 판에 이어 잡힌 판.
    /// </summary>
    private bool MapFromLoading(Frame frame, DateTime now)
    {
        if (_layout.MapName is null)
        {
            return false;
        }
        if (now >= _loadingMapUntil)
        {
            _loadingMap = _ocr.Read(frame, LoadingMap(frame)).Map;
            _loadingMapUntil = now + (_loadingMap is null ? MapRetry : LoadingMapHold);
        }
        var from = _tracker.Map;
        if (_loadingMap is null || !_tracker.SetMapFromLoading(_loadingMap, now))
        {
            return false;
        }
        _log.Write("loading-map", new { draftId = _tracker.DraftId, from, map = _loadingMap });
        return true;
    }

    private static LoadingHeroes.Result Merge(LoadingHeroes.Result a, LoadingHeroes.Result b) =>
        new(a.UsLeft, Pick(a.Left, b.Left), Pick(a.Right, b.Right));

    private static LoadingHeroes.Card[] Pick(LoadingHeroes.Card[] a, LoadingHeroes.Card[] b) =>
        a.Zip(b, (x, y) => x.Hero is null && y.Hero is not null ? y with { Me = x.Me || y.Me } : x with { Me = x.Me || y.Me }).ToArray();

    /// <summary>로딩 화면 맵 이름(가운데 위 큰 글자, '전장:' 아래) — 1920×1080 기준.</summary>
    internal static Rectangle LoadingMap(Frame f)
    {
        var s = f.Width / 1920.0;
        return Rectangle.FromLTRB((int)(700 * s), (int)(60 * s), (int)(1220 * s), (int)(118 * s));
    }

    public void Start() => _thread.Start();

    /// <summary>히오스가 리플레이를 썼다 = 판이 끝났다 — 이제 판 뒤 화면을 찾는다.</summary>
    public void OnReplay() => Interlocked.Exchange(ref _replayTicks, DateTime.Now.Ticks);

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(3));
        _wake.Dispose();
    }

    private void Loop()
    {
        while (!_stop)
        {
            TimeSpan wait;
            try
            {
                wait = Tick();
            }
            catch (Exception e)
            {
                _log.Error(e);
                wait = IdleInterval;
            }
            _wake.Wait(wait);
        }
    }

    private TimeSpan Tick()
    {
        var now = DateTime.Now;
        if (_settings.Paused)
        {
            Screen?.Invoke(Rectangle.Empty, IntPtr.Zero, false);
            Status?.Invoke(new LText("읽기 멈춤 — 트레이 메뉴에서 다시 켭니다", "Reading paused — turn it back on from the tray menu"));
            return IdleInterval;
        }
        var hwnd = FindGameWindow();
        if (hwnd == IntPtr.Zero)
        {
            if (_tracker.Update(NotDraft, now))
            {
                Emit(now, null, null);
            }
            Screen?.Invoke(Rectangle.Empty, IntPtr.Zero, false);
            Status?.Invoke(new LText("히오스를 기다리는 중", "Waiting for Heroes of the Storm"));
            return NoGameInterval;
        }
        if (Native.IsIconic(hwnd) || !Native.TryGetClientRect(hwnd, out var rect) || rect.Width < 640 || rect.Height < 360)
        {
            Screen?.Invoke(Rectangle.Empty, IntPtr.Zero, false);
            Status?.Invoke(new LText("히오스 창이 최소화돼 있거나 너무 작습니다", "The game window is minimized or too small"));
            return IdleInterval;
        }
        _seenSize = $"{rect.Width}×{rect.Height}";
        if (!_lastDraft && now < _nextFull && _settings.ChatOverlay && _layout.ChatGame is { } fast)
        {
            // 밴픽 화면 판정 사이 — 채팅 칸만 잘라 읽는다(전체 화면 캡처 · 칸 대조 없음)
            var region = fast.ToRect(_layout, rect.Width, rect.Height);
            region.Intersect(new Rectangle(Point.Empty, rect.Size));
            if (region.Width >= 16 && region.Height >= 16)
            {
                using var part = Capture(new Rectangle(rect.X + region.X, rect.Y + region.Y, region.Width, region.Height));
                var crop = Frame.FromBitmap(part);
                _chat.Offer(crop, new Rectangle(Point.Empty, region.Size), "game", new ChatPlace(rect, hwnd, region.Location));
            }
            var left = _nextFull - now;
            return left < ChatInterval ? left : ChatInterval;
        }

        using var bmp = Capture(rect);
        var frame = Frame.FromBitmap(bmp);
        if (IsBlack(frame))
        {
            Interlocked.Exchange(ref _lastBlackTicks, now.Ticks);
            Screen?.Invoke(rect, hwnd, false);
            if (_postDraft is not null)
            {
                _postBlack++;
            }
            if (now >= _nextBlackLog)
            {
                _nextBlackLog = now.AddMinutes(1);
                _log.Write("black", new { rect.Width, rect.Height });
            }
            Status?.Invoke(new LText("게임 화면이 검게 잡힙니다 — 로딩 중이 아니면 게임 화면 모드를 '창 모드(전체 화면)'로 바꿔 주십시오",
                "The game screen is captured as black — unless the game is loading, set its display mode to 'Windowed (Fullscreen)'"));
            return IdleInterval;
        }
        var read = _reader.Read(frame);
        SeeReplay(now);
        Screen?.Invoke(rect, hwnd, read.IsDraft);
        if (read.IsDraft)
        {
            read = read with { NameSeat = _name.Read(frame, now) };
        }
        var before = _tracker.DraftId;
        var changed = _tracker.Update(read, now);
        if (read.IsDraft)
        {
            SeeDraft(_tracker.DraftId);
        }
        if (_tracker.DraftId != before)
        {
            _name.Reset();
        }
        if (read.IsDraft && !_lastDraft && _tracker.Map is not null && _tracker.NothingLocked)
        {
            _mapRecheck = MapRecheckTries;
        }
        if (read.IsDraft && (_tracker.Map is null || _mapRecheck > 0) && now >= _nextMapTry && _layout.MapName is not null)
        {
            _nextMapTry = now + MapRetry;
            var (map, text, score) = _ocr.Read(frame, _layout.MapName.ToRect(_layout, frame));
            var recheck = _tracker.Map is not null;
            _mapRecheck = map is null ? Math.Max(0, _mapRecheck - 1) : 0;
            var was = _tracker.DraftId;
            if (map is not null && _tracker.SeeMap(map, now))
            {
                changed = true;
            }
            _log.Write("ocr", new { draftId = _tracker.DraftId, text, score = Math.Round(score, 3), map, recheck = recheck ? true : (bool?)null, newDraftAfter = _tracker.DraftId != was ? was : null });
        }
        if (!read.IsDraft && _ranks.IsLoading(frame))
        {
            changed |= OnLoadingScreen(frame, now);
            changed |= MapFromLoading(frame, now);
        }
        else if (!read.IsDraft && _points.Ready)
        {
            OnPostGame(frame, now);
        }
        if (changed)
        {
            Emit(now, read, bmp);
        }
        if (_lastDraft && !read.IsDraft && _tracker.Phase == "draft")
        {
            // 판 도중 밴픽 화면이 안 보이기 시작한 첫 장 — 무엇이 가렸는지 되짚게 남긴다
            // (사용 메모 11-10 "카라짐을 왜 못 읽었지?" — 상대 마지막 픽 직전에 화면 판정이 꺼졌는데 그 장면이 안 남아 있었음)
            _log.Write("draft-lost", new { draftId = _tracker.DraftId, draftScore = MathF.Round(read.DraftScore, 3) });
            if (_tracker.DraftId is { } lostId)
            {
                if (_settings.SaveFrames)
                {
                    SaveFrame(bmp, lostId, now);
                }
                if (_tracker.NearEnd && _postDraft != lostId)
                {
                    (_postDraft, _postUntil, _postNext, _postSaved, _postBlack, _ranksDone, _ranksSeen) = (lostId, now + PostWindow, now + PostEvery, 0, 0, false, 0);
                }
            }
        }
        if (_postDraft is not null)
        {
            if (read.IsDraft || now > _postUntil)
            {
                // 밴픽 화면이 돌아왔다(판 중간에 가려졌던 것) · 시간이 다 됐다
                _log.Write("post-frames", new { draftId = _postDraft, saved = _postSaved, black = _postBlack, back = read.IsDraft });
                _postDraft = null;
            }
            if (_postDraft is not null && !_ranksDone && _ranks.Read(frame) is { } rk && (rk.Complete || ++_ranksSeen >= RanksMaxTries))
            {
                _ranksDone = true;
                OnRanks(_postDraft, rk);
            }
            if (_postDraft is not null && now >= _postNext && _settings.SaveFrames)
            {
                SaveFrame(bmp, Path.Combine(_postDraft, "post"), now);
                _postSaved++;
                _postNext = now + PostEvery;
            }
        }
        if ((read.IsDraft ? _layout.ChatDraft : _layout.ChatGame) is { } chat)
        {
            _chat.Offer(frame, chat.ToRect(_layout, frame), read.IsDraft ? "draft" : "game", new ChatPlace(rect, hwnd, Point.Empty));
        }
        Status?.Invoke(read.IsDraft
            ? new LText($"밴픽 화면 읽는 중 · {now:HH:mm:ss}", $"Reading the draft screen · {now:HH:mm:ss}")
            : new LText("밴픽 화면을 기다리는 중", "Waiting for the draft screen"));
        _lastDraft = read.IsDraft;
        var full = read.IsDraft ? DraftInterval : _postGame.Counting ? CountingInterval : _postGame.Watching ? PostGameInterval : IdleInterval;
        _nextFull = now + full;
        return read.IsDraft || !_settings.ChatOverlay || full < ChatInterval ? full : ChatInterval;
    }

    /// <summary>리플레이가 써졌으면 판 뒤 화면 찾기를 연다.</summary>
    internal void SeeReplay(DateTime now)
    {
        if (Interlocked.Exchange(ref _replayTicks, 0) == 0 || _postGame.JustOpened(now))
        {
            return;
        }
        OnPointsMissed(_postGame.OnReplay(now, _gameDraft is not null));
        (_endedDraft, _gameDraft) = (_gameDraft, null);
    }

    /// <summary>밴픽 화면이 보인다 — 앞 판의 판 뒤 화면은 끝났다.</summary>
    internal void SeeDraft(string? draftId)
    {
        OnPointsMissed(_postGame.OnDraft());
        _gameDraft = draftId;
    }

    /// <summary>
    /// 판 뒤 화면 한 장 — 등급 점수가 확정되면 logs/points.jsonl에, 끝내 확정하지 못하면 logs/points-missed.jsonl에 한 줄(둘 다 로컬만 · 보내지 않음).
    /// 통계 · 특성 탭은 머리말(맵 · 승리/패배)로 알아본다. 머리말은 판이 끝난 뒤에만 읽는다(판 중 화면에서 글자 인식을 돌리지 않는다).
    /// </summary>
    internal void OnPostGame(Frame frame, DateTime now)
    {
        var r = _points.Read(frame);
        var head = r is null && _postGame.Watching ? _points.ReadHeading(frame) : null;
        var (delta, miss) = _postGame.Offer(r, head, now);
        OnPointsMissed(miss);
        if (delta is { } d && r is not null)
        {
            _postShot = null;
            var data = new { delta = d, result = r.Result, map = r.Map ?? _tracker.Map, draftId = _endedDraft ?? _tracker.DraftId, numberText = r.NumberText, headerText = r.HeaderText, labelScore = r.LabelScore };
            _log.Write("points", data);
            _log.Points(JsonSerializer.Serialize(new { t = now.ToString("o"), data }, Json.Options));
        }
        else if (_postGame.Watching && _settings.SaveFrames && (r is not null || (head?.Result is not null && _postShot is not { Summary: true })))
        {
            _postShot = (frame, r is not null, now);
        }
    }

    /// <summary>등급 점수를 확정하지 못한 판 — 까닭 한 줄과 판 뒤 화면 한 장(화면 저장이 켜져 있을 때).</summary>
    private void OnPointsMissed(PostGameSession.Miss? miss)
    {
        var shot = _postShot;
        _postShot = null;
        if (miss is null)
        {
            _postShot = _postGame.Watching ? shot : null;
            return;
        }
        string? image = null;
        if (shot is { } s && _settings.SaveFrames)
        {
            var folder = Path.Combine(_endedDraft ?? s.At.ToString("yyyyMMdd-HHmmss"), "summary");
            using var bmp = s.Frame.ToBitmap();
            SaveFrame(bmp, folder, s.At);
            image = Path.Combine(folder, s.At.ToString("HHmmss_fff") + ".jpg");
        }
        var data = new { why = miss.Why, closed = miss.Closed, result = miss.Result, map = miss.Map, draftId = _endedDraft, seen = miss.Seen, summary = miss.Summary, last = miss.Last, numberText = miss.NumberText, image };
        _log.Write("points-missed", data);
        _log.PointsMissed(JsonSerializer.Serialize(new { t = DateTime.Now.ToString("o"), data }, Json.Options));
    }

    private void Emit(DateTime now, FrameRead? read, Bitmap? bmp)
    {
        var board = _tracker.Board(now);
        _lastSeats = board.Seats.ToArray();
        Board?.Invoke(JsonSerializer.Serialize(board, Json.Options));
        _log.Write("board", new
        {
            board,
            draftScore = read is null ? (float?)null : MathF.Round(read.DraftScore, 3),
            nameSeat = read?.NameSeat,
            wishes = read?.Wishes.Select(w => new { seat = w.Seat, k = w.K, role = w.Role, gold = w.Gold, score = MathF.Round(w.Score, 3) }),
            slots = read?.Slots.Select(s => new
            {
                key = s.Key,
                kind = s.Kind.ToString(),
                hero = s.Hero,
                score = MathF.Round(s.Score, 3),
                margin = MathF.Round(s.Margin, 3),
                locked = s.Locked,
                band = MathF.Round(s.Stats.BandLum, 1),
            }),
        });
        if (bmp is not null && read is { IsDraft: true } && _settings.SaveFrames && board.DraftId is not null)
        {
            SaveFrame(bmp, board.DraftId, now);
        }
    }

    /// <summary>
    /// 로딩 화면 랭크 한 판: 기록(drafts 로그) · 로컬 기록(logs/ranks.jsonl — 진단 칸 포함, 보내지 않음) · 동의했으면 보낼 칸(outbox, 진단 칸 없음) · 페이지.
    /// 이름 · 배틀태그는 읽지 않는다 — 리플레이와는 판 시각 · 맵 · 우리/상대 위치로 잇는다.
    /// </summary>
    private void OnRanks(string draftId, LoadingRanks.Result rk)
    {
        object Row(LoadingRanks.Slot s) => s.League == "?" ? new { league = s.League, division = s.Division, rgb = (int[]?)s.Rgb } : new { league = s.League, division = s.Division, rgb = (int[]?)null };
        var data = new
        {
            draftId,
            map = _tracker.Map,
            usLeft = rk.UsLeft,
            us = rk.Us.Select(Row).ToArray(),
            them = rk.Them.Select(Row).ToArray(),
            title = rk.TitleScore,
            minDigit = rk.Left.Concat(rk.Right).Where(x => x.DigitScore is not null).Select(x => x.DigitScore!.Value).DefaultIfEmpty(0).Min(),
        };
        _log.Write("ranks", data);
        _log.Ranks(System.Text.Json.JsonSerializer.Serialize(new { t = DateTime.Now.ToString("o"), data }, Json.Options));
        if (_settings.RankShare == true)
        {
            _outbox.Append(RankOutbox.LineFor(DateTimeOffset.Now, rk, _tracker.Board(DateTime.Now)));
        }
        else if (_settings.RankShare is null)
        {
            RankConsentNeeded?.Invoke();
        }
        _sentRanks = (draftId, rk);
        Ranks?.Invoke(RanksMessage(draftId, rk, _loadingAcc ?? (_cards is { } c && c.DraftId == draftId ? c.Cards : null)));
    }

    /// <summary>
    /// 페이지로 보내는 랭크 메시지. 칸마다 리그 · 단계에 그 카드의 영웅(로딩 화면에서 이름을 알아본 카드만)을 붙이고, 내 카드(초록 이름이 하나뿐일 때)에는 me를 단다.
    /// 영웅은 화면 표시용이다 — 보낼 칸(outbox)의 줄에는 넣지 않는다(약속 문서 companion-ranks-v1).
    /// </summary>
    internal static string RanksMessage(string draftId, LoadingRanks.Result rk, LoadingHeroes.Result? cards)
    {
        if (cards is not null && cards.UsLeft != rk.UsLeft)
        {
            cards = null;
        }
        var mine = cards is null ? Array.Empty<int>() : Enumerable.Range(0, cards.Us.Length).Where(i => cards.Us[i].Me).ToArray();
        var meAt = mine.Length == 1 ? mine[0] : -1;
        static object Row(LoadingRanks.Slot s, LoadingHeroes.Card? c, bool me) =>
            new { league = s.League, division = s.Division, rgb = s.League == "?" ? s.Rgb : null, hero = c?.Hero, me = me ? true : (bool?)null };
        var us = rk.Us.Select((s, i) => Row(s, cards?.Us.ElementAtOrDefault(i), i == meAt)).ToArray();
        var them = rk.Them.Select((s, i) => Row(s, cards?.Them.ElementAtOrDefault(i), false)).ToArray();
        return JsonSerializer.Serialize(new { type = "ranks", draftId, us, them }, Json.Options);
    }

    /// <summary>captures/ 아래 folder(판 번호, 또는 판 번호/post)에 한 장 남긴다.</summary>
    private void SaveFrame(Bitmap bmp, string folder, DateTime now)
    {
        try
        {
            var dir = Path.Combine(_home.CaptureDir, folder);
            Directory.CreateDirectory(dir);
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            bmp.Save(Path.Combine(dir, now.ToString("HHmmss_fff") + ".jpg"), codec, p);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException)
        {
            _log.Error(e);
        }
    }

    /// <summary>전체 화면 독점 모드 등에서 캡처가 검게만 나오는지 — 64×36 점의 평균 밝기.</summary>
    private static bool IsBlack(Frame f)
    {
        double sum = 0;
        for (var j = 0; j < 36; j++)
        {
            for (var i = 0; i < 64; i++)
            {
                var k = ((int)((j + 0.5) * f.Height / 36) * f.Width + (int)((i + 0.5) * f.Width / 64)) * 4;
                sum += f.Bgra[k] + f.Bgra[k + 1] + f.Bgra[k + 2];
            }
        }
        return sum / (64 * 36 * 3) < 2.0;
    }

    private static Bitmap Capture(Rectangle rect)
    {
        var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    private IntPtr FindGameWindow()
    {
        try
        {
            if (_game is null || _game.HasExited)
            {
                _game?.Dispose();
                _game = ProcessNames.SelectMany(Process.GetProcessesByName).FirstOrDefault();
            }
            if (_game is null)
            {
                return IntPtr.Zero;
            }
            _game.Refresh();
            return _game.MainWindowHandle;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _game = null;
            return IntPtr.Zero;
        }
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private const int SwShowNoActivate = 4;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;
    private static readonly IntPtr TopMost = new(-1), NoTopMost = new(-2);

    public static void ShowNoActivate(IntPtr hwnd) => ShowWindow(hwnd, SwShowNoActivate);

    /// <summary>맨 위로 올렸다가 '늘 위' 표시만 풀어, 활성화 없이 다른 창들 위에 둔다.</summary>
    public static void RaiseNoActivate(IntPtr hwnd)
    {
        const uint flags = SwpNoSize | SwpNoMove | SwpNoActivate;
        SetWindowPos(hwnd, TopMost, 0, 0, 0, 0, flags);
        SetWindowPos(hwnd, NoTopMost, 0, 0, 0, 0, flags);
    }

    /// <summary>창의 그림 영역(테두리 · 제목 줄 제외)을 화면 좌표로.</summary>
    public static bool TryGetClientRect(IntPtr hwnd, out Rectangle rect)
    {
        rect = Rectangle.Empty;
        if (!GetClientRect(hwnd, out var r))
        {
            return false;
        }
        var p = new POINT();
        if (!ClientToScreen(hwnd, ref p))
        {
            return false;
        }
        rect = new Rectangle(p.X, p.Y, r.Right - r.Left, r.Bottom - r.Top);
        return true;
    }
}

/// <summary>logs/ 아래 줄 단위 JSON(판 상태 · 맵 읽기 · 사용 메모)과 오류 기록.</summary>
internal sealed class JsonlLog
{
    private readonly string _dir;
    private readonly object _lock = new();

    public JsonlLog(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public void Write(string kind, object data) =>
        Append($"drafts-{DateTime.Now:yyyyMMdd}.jsonl", JsonSerializer.Serialize(new { t = DateTime.Now.ToString("o"), kind, data }, Json.Options));

    /// <summary>로딩 화면 랭크 — 판마다 한 줄(ranks.jsonl).</summary>
    public void Ranks(string line) => Append("ranks.jsonl", line);
    /// <summary>판 끝 요약 화면의 등급 점수 등락 — 판마다 한 줄(points.jsonl).</summary>
    public void Points(string line) => Append("points.jsonl", line);
    /// <summary>등급 점수를 확정하지 못한 판 — 까닭 한 줄(points-missed.jsonl).</summary>
    public void PointsMissed(string line) => Append("points-missed.jsonl", line);

    public void Note(JsonElement note) =>
        Append("notes.jsonl", JsonSerializer.Serialize(new { t = DateTime.Now.ToString("o"), note }, Json.Options));

    /// <summary>판 뒤 평가 결과(postgame.py JSON 그대로) — 판마다 한 줄.</summary>
    public void PostGame(string resultJson) =>
        Append("postgame.jsonl", $"{{\"t\":{JsonSerializer.Serialize(DateTime.Now.ToString("o"))},\"result\":{resultJson.Trim()}}}");

    public void Error(Exception e) => Append("errors.log", $"{DateTime.Now:o} {e.GetType().Name}: {e.Message}\n{e.StackTrace}\n");

    private void Append(string file, string line)
    {
        lock (_lock)
        {
            try
            {
                File.AppendAllText(Path.Combine(_dir, file), line.EndsWith('\n') ? line : line + "\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
