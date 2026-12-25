namespace BDraftCompanion;

/// <summary>추천 페이지로 보내는 판 상태. 픽은 확정된 순서, 밴은 화면(= 밴) 순서, "-" = 밴 없음.</summary>
internal sealed class BoardMessage
{
    public string Type { get; set; } = "board";
    public string? DraftId { get; set; }
    public string Phase { get; set; } = "idle";
    public string? Map { get; set; }
    public string? First { get; set; }
    public Dictionary<string, string?[]> Slots { get; set; } = new();
    public List<string> Hovers { get; set; } = new();
    public List<string> Unsure { get; set; } = new();
    public string? At { get; set; }

    /// <summary>우리 픽 칸 다섯 자리, 화면 위치 순(위 → 아래) — 픽 · 가픽과 그 자리의 희망 역할.</summary>
    public List<SeatState> Seats { get; set; } = new();

    /// <summary>내 자리(Seats 번호) — 내 희망 역할과 같은 희망을 건 자리가 하나뿐일 때만.</summary>
    public int? Me { get; set; }
}

/// <summary>우리 픽 칸 한 자리: 영웅(확정이면 픽, 아니면 가픽)과 희망 역할(왼쪽 · 오른쪽 아이콘 순, 못 봤으면 빈 목록).</summary>
internal sealed class SeatState
{
    public string? Hero { get; set; }
    public bool Locked { get; set; }
    public string[] Wish { get; set; } = Array.Empty<string>();
}

/// <summary>
/// 화면 읽기를 이어 붙여 한 판의 밴픽 상태를 만든다(화면 · 창과 무관한 순수 논리).
/// - 칸마다 (영웅, 확정 여부)가 Confirm장 연속으로 같아야 받아들인다(넘김 동작 · 깜빡임 거름).
/// - 확정은 되돌리지 않는다: 확정된 칸이 빈칸 · 가픽으로 읽히면 무시하고, 다른 확정 영웅으로 읽히면 고친다.
/// - 밴 · 상대 픽은 보이면 확정이다(상대 가픽은 화면에 안 나옴). 우리 픽은 이름 띠가 밝을 때 확정, 어두우면 가픽.
/// - 픽 순서 = 확정을 본 순서. 밴픽 화면이 사라지면 우리 칸에 남은 영웅도 확정으로 본다
///   (같은 판 밴픽 화면으로 돌아오면 판 중간에 가려졌던 것이니 그 칸들을 가픽으로 되돌린다).
/// - 내 자리 = 로딩 화면의 내 영웅 자리 → 내 이름이 적힌 자리(SeatName) → 희망 역할 순으로, 먼저 정해지는 것.
/// - 희망 역할 아이콘은 그 자리 픽이 확정되면 사라지므로 본 것을 판 끝까지 들고 간다(밴픽 도중 바뀐 자리는 37판 185자리 중 0).
///   희망 역할로 정하는 내 자리 = 내 희망 역할(MyWish)과 같은 희망을 건 자리가 하나뿐일 때 그 자리
///   (리플레이로 내 영웅을 아는 19판 중 18판 맞음 · 1판은 같은 희망의 아군이 있어 정하지 않음 · 틀린 판 0).
/// </summary>
internal sealed class DraftTracker
{
    public const string NoBan = "-";
    public const int Confirm = 2;
    public const float UnsureMargin = 0.08f;
    public static readonly TimeSpan LeaveAfter = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ResumeWithin = TimeSpan.FromSeconds(90);

    /// <summary>
    /// 밴픽 화면이 사라질 때 상대 확정 픽이 이만큼 있어야 판 끝으로 보고 우리 가픽을 확정으로 올린다.
    /// 판 끝엔 상대 픽 4~5(우리가 선픽이면 상대 마지막 픽 전에 화면이 넘어갈 수 있음), 판 중간 이탈은 0~3(10-25~11-09 기록 27번).
    /// </summary>
    public const int EndThemPicks = 4;

    /// <summary>등급전 순서 — 10-20 · 10-21 리플레이 6판과 b_draft_search.DEFAULT_ORDER가 같다.</summary>
    public static readonly (char Team, bool Ban)[] Order =
        "A:ban,B:ban,A:ban,B:ban,A:pick,B:pick,B:pick,A:pick,A:pick,B:ban,A:ban,B:pick,B:pick,A:pick,A:pick,B:pick"
            .Split(',').Select(t => (t[0], t.EndsWith("ban", StringComparison.Ordinal))).ToArray();

    private static readonly string[] Rows = { "usBan", "themBan", "usPick", "themPick" };
    private static readonly Dictionary<string, int> RowLen = new() { ["usBan"] = 3, ["themBan"] = 3, ["usPick"] = 5, ["themPick"] = 5 };

    private sealed class Slot
    {
        public string? Value;
        public bool Locked;
        public long LockSeq;
        public long LockFrame;
        public bool Unsure;
        public (string? Value, bool Locked)? Pending;
        public int PendingCount;

        /// <summary>Finish()가 가픽을 확정으로 올린 칸 — 같은 판 밴픽 화면으로 돌아오면 가픽으로 되돌린다.</summary>
        public bool AutoLocked;
    }

    public const int Seats = 5;

    private readonly Dictionary<string, Slot> _slots = new();
    private readonly string[][] _wish = Enumerable.Range(0, Seats).Select(_ => Array.Empty<string>()).ToArray();
    private readonly (string Key, int Count)[] _wishPending = new (string Key, int Count)[Seats];
    private int? _nameSeat, _namePending;
    private int _nameCount;
    private long _seq;
    private long _frame;
    private int _regressed;
    private DateTime _lastDraftSeen = DateTime.MinValue;

    public string Phase { get; private set; } = "idle";
    public string? DraftId { get; private set; }
    public string? Map { get; set; }
    public string? First { get; private set; }

    /// <summary>로딩 화면이 밴픽을 본 지 이만큼 안에 나오면 같은 판이다(밴픽 끝 → 로딩 화면은 보통 수 초~1분).</summary>
    public static readonly TimeSpan LoadingSameDraft = TimeSpan.FromMinutes(4);

    /// <summary>로딩 화면에서 읽은 내 영웅(초록 이름 카드) — 그 영웅의 자리가 하나면 내 자리다(가장 확실).</summary>
    public string? LoadingMe { get; private set; }

    /// <summary>내 희망 역할(왼쪽 · 오른쪽 아이콘 순) — 비어 있으면 희망 역할로는 내 자리를 정하지 않는다.</summary>
    public IReadOnlyList<string>? MyWish { get; set; }

    /// <summary>밴픽이 끝나 가는가(확정 픽 8개 이상) — 이때 화면이 사라지면 로딩 화면으로 넘어가는 것으로 본다.</summary>
    public bool NearEnd => LockedCount("usPick") + LockedCount("themPick") >= 8;

    /// <summary>확정한 칸이 아직 없다 — 이때 밴픽 화면을 놓쳤다 다시 잡으면 같은 판인지 칸으로는 알 수 없다(<see cref="SeeMap"/>).</summary>
    public bool NothingLocked => LockedTotal() == 0;

    /// <summary>
    /// 밴픽 화면에서 읽은 맵 이름. 모르던 맵이면 받는다. 아는 맵과 다르면: 확정한 칸이 없을 때는 새 판을 연다
    /// (첫 밴 전에 판이 깨지고 곧 다른 판이 잡힌 것 — 칸이 모두 빈칸이라 <see cref="Regressed"/>로는 안 갈린다),
    /// 확정한 칸이 있으면 같은 판이므로 그대로 둔다. 판 상태가 바뀌었으면 true.
    /// </summary>
    public bool SeeMap(string map, DateTime now)
    {
        if (Map == map)
        {
            return false;
        }
        if (Map is not null)
        {
            if (Phase != "draft" || !NothingLocked)
            {
                return false;
            }
            StartNew(now);
            _lastDraftSeen = now;
        }
        Map = map;
        return true;
    }

    /// <summary>로딩 화면 머리의 맵 이름 = 지금 들어가는 판의 맵. 이 판의 로딩 화면일 때(밴픽을 본 지 LoadingSameDraft 안)만 바로잡는다. 바뀌었으면 true.</summary>
    public bool SetMapFromLoading(string map, DateTime now)
    {
        if (Phase == "idle" || now - _lastDraftSeen > LoadingSameDraft || Map == map)
        {
            return false;
        }
        Map = map;
        return true;
    }

    /// <summary>
    /// 로딩 화면이 이 판의 것일 때(밴픽을 본 지 LoadingSameDraft 안) 두 팀의 영웅 — 우리 = 자리의 픽 · 가픽, 상대 = 확정 픽. 아니면 null.
    /// </summary>
    public (IReadOnlyList<string> Us, IReadOnlyList<string> Them)? Teams(DateTime now)
    {
        if (Phase == "idle" || now - _lastDraftSeen > LoadingSameDraft)
        {
            return null;
        }
        List<string> Row(string row, bool lockedOnly) => Enumerable.Range(0, RowLen[row]).Select(i => Get(row + ":" + i))
            .Where(s => s.Value is not null && (s.Locked || !lockedOnly)).Select(s => s.Value!).ToList();
        return (Row("usPick", false), Row("themPick", true));
    }

    /// <summary>한 장을 반영한다. 판 상태가 바뀌었으면 true.</summary>
    public bool Update(FrameRead read, DateTime now)
    {
        if (!read.IsDraft)
        {
            if (Phase == "draft" && now - _lastDraftSeen > LeaveAfter)
            {
                Finish();
                return true;
            }
            return false;
        }

        var changed = false;
        if (Phase != "draft")
        {
            var resume = Phase == "done" && now - _lastDraftSeen <= ResumeWithin && !Regressed(read);
            if (resume)
            {
                UndoAutoLocks();
            }
            else
            {
                StartNew(now);
            }
            Phase = "draft";
            changed = true;
        }
        else if (Regressed(read))
        {
            if (++_regressed >= (LockedTotal() >= 2 ? Confirm : Confirm * 2))
            {
                StartNew(now);
                changed = true;
            }
        }
        else
        {
            _regressed = 0;
        }
        _lastDraftSeen = now;
        _frame++;

        foreach (var r in read.Slots)
        {
            changed |= Apply(r);
        }
        changed |= ApplyWishes(read.Wishes);
        changed |= ApplyName(read.NameSeat);
        var first = InferFirst();
        if (first is not null && first != First)
        {
            First = first;
            changed = true;
        }
        return changed;
    }

    public void Finish()
    {
        // 상대 확정 픽이 덜 찼으면 판 끝이 아니라 판 중간에 밴픽 화면만 가려진 것 — 가픽을 확정으로 올리지 않는다
        if (LockedCount("themPick") >= EndThemPicks)
        {
            foreach (var (key, s) in _slots)
            {
                if (key.StartsWith("usPick", StringComparison.Ordinal) && s.Value is not null && !s.Locked)
                {
                    Lock(s);
                    s.AutoLocked = true;
                }
            }
        }
        Phase = "done";
    }

    /// <summary>같은 판 밴픽 화면으로 돌아왔다 = 판이 끝난 게 아니었다 → Finish()가 확정으로 올린 칸을 가픽으로 되돌린다(영웅 값은 남김).</summary>
    private void UndoAutoLocks()
    {
        foreach (var s in _slots.Values.Where(s => s.AutoLocked))
        {
            s.Locked = false;
            s.AutoLocked = false;
            s.LockSeq = 0;
            s.LockFrame = 0;
        }
    }

    public BoardMessage Board(DateTime now)
    {
        var msg = new BoardMessage { DraftId = DraftId, Phase = Phase, Map = Map, First = First, At = now.ToString("HH:mm:ss") };
        foreach (var row in Rows)
        {
            var n = RowLen[row];
            var arr = new string?[n];
            var states = Enumerable.Range(0, n).Select(i => Get(row + ":" + i)).ToList();
            var shown = row.EndsWith("Ban", StringComparison.Ordinal)
                ? states.Select(s => s.Locked ? s : null).ToList()
                : states.Where(s => s.Locked && s.Value is not null).OrderBy(s => s.LockSeq).Cast<Slot?>().ToList();
            for (var i = 0; i < n && i < shown.Count; i++)
            {
                arr[i] = shown[i]?.Value;
                if (shown[i] is { Unsure: true })
                {
                    msg.Unsure.Add(row + ":" + i);
                }
            }
            if (row == "usPick")
            {
                msg.Hovers.AddRange(states.Where(s => !s.Locked && s.Value is not null).Select(s => s.Value!));
            }
            msg.Slots[row] = arr;
        }
        for (var i = 0; i < Seats; i++)
        {
            var s = Get("usPick:" + i);
            msg.Seats.Add(new SeatState { Hero = s.Value, Locked = s.Locked, Wish = _wish[i] });
        }
        msg.Me = MeSeat();
        return msg;
    }

    private int? MeSeat()
    {
        if (LoadingMe is { } me)
        {
            var at = Enumerable.Range(0, Seats).Where(i => Get("usPick:" + i).Value == me).ToList();
            if (at.Count == 1)
            {
                return at[0];
            }
        }
        if (_nameSeat is { } named)
        {
            return named;
        }
        if (MyWish is { Count: > 0 } mine)
        {
            var hits = Enumerable.Range(0, Seats).Where(i => _wish[i].SequenceEqual(mine)).ToList();
            if (hits.Count == 1)
            {
                return hits[0];
            }
        }
        return null;
    }

    /// <summary>내 이름이 보인 자리가 Confirm장 연속으로 같으면 받는다. 안 보이는 장(픽 연출 · 다른 창)은 건너뛴다.</summary>
    private bool ApplyName(int? seat)
    {
        if (seat is null)
        {
            return false;
        }
        _nameCount = seat == _namePending ? _nameCount + 1 : 1;
        _namePending = seat;
        if (_nameCount < Confirm || seat == _nameSeat)
        {
            return false;
        }
        _nameSeat = seat;
        return true;
    }

    /// <summary>
    /// 로딩 화면에서 읽은 두 팀 영웅(못 읽은 카드는 null)으로 판 상태를 채운다(건의 #22 — 밴픽 판독이 빠진 채 게임에 들어간 판).
    /// 같은 판(밴픽을 본 지 LoadingSameDraft 안)이면 그 판에, 아니면 newIfNone일 때만 새 판을 연다(앱을 밴픽 뒤에 켠 판).
    /// - 판에 이미 있는 영웅은 확정으로 올린다(가픽으로 남아 있던 칸 포함).
    /// - 없는 영웅은 빈칸 → 로딩 화면에 없는 가픽 칸 순으로 넣고, 다섯 명을 다 읽었으면 로딩 화면에 없는 확정 칸(잘못 읽은 칸)도 고친다.
    /// 밴은 로딩 화면에 없으므로 그대로 둔다. me = 내 카드의 영웅(모르면 null). 판 상태가 바뀌었으면 true.
    /// </summary>
    public bool FillFromLoading(IReadOnlyList<string?> us, IReadOnlyList<string?> them, string? me, DateTime now, bool newIfNone)
    {
        var same = Phase != "idle" && now - _lastDraftSeen <= LoadingSameDraft;
        if (!same && !newIfNone)
        {
            return false;
        }
        var changed = false;
        if (!same)
        {
            StartNew(now);
            _lastDraftSeen = now;
            changed = true;
        }
        if (Phase != "done")
        {
            // 밴픽 화면이 막 사라진 판 — 로딩 화면이 보였으니 판 끝이다(가픽 → 확정은 아래에서 로딩 화면 기준으로)
            Phase = "done";
            changed = true;
        }
        changed |= FillRow("usPick", us);
        changed |= FillRow("themPick", them);
        if (me is not null && me != LoadingMe && us.Contains(me))
        {
            LoadingMe = me;
            changed = true;
        }
        return changed;
    }

    private bool FillRow(string row, IReadOnlyList<string?> heroes)
    {
        var known = heroes.Where(h => h is not null).Select(h => h!).Distinct().ToList();
        var slots = Enumerable.Range(0, RowLen[row]).Select(i => Get(row + ":" + i)).ToList();
        var left = new List<string>(known);
        var changed = false;
        foreach (var s in slots.Where(s => s.Value is not null && known.Contains(s.Value)))
        {
            if (!s.Locked)
            {
                Lock(s);
                changed = true;
            }
            s.AutoLocked = false;
            left.Remove(s.Value!);
        }
        var complete = known.Count == RowLen[row];
        foreach (var h in left)
        {
            var target = slots.FirstOrDefault(s => s.Value is null)
                ?? slots.FirstOrDefault(s => !s.Locked && !known.Contains(s.Value!))
                ?? (complete ? slots.FirstOrDefault(s => !known.Contains(s.Value!)) : null);
            if (target is null)
            {
                break;
            }
            target.Value = h;
            target.Unsure = false;
            target.AutoLocked = false;
            target.Pending = null;
            target.PendingCount = 0;
            if (!target.Locked)
            {
                Lock(target);
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// 자리마다 보이는 아이콘(왼쪽 · 오른쪽 순)이 Confirm장 연속으로 같으면 그 자리의 희망으로 받는다.
    /// 안 보이는 장은 건너뛴다(확정 뒤 사라짐 · 픽 연출에 가림). 이미 받은 것보다 짧은 것은 한쪽이 가린 것으로 보고 받지 않는다.
    /// </summary>
    private bool ApplyWishes(IReadOnlyList<WishRead> wishes)
    {
        var changed = false;
        for (var seat = 0; seat < Seats; seat++)
        {
            var obs = wishes.Where(w => w.Seat == seat).OrderBy(w => w.K).Select(w => w.Role).ToArray();
            if (obs.Length == 0)
            {
                continue;
            }
            var key = string.Join("|", obs);
            var count = _wishPending[seat].Key == key ? _wishPending[seat].Count + 1 : 1;
            _wishPending[seat] = (key, count);
            if (count < Confirm || obs.Length < _wish[seat].Length || _wish[seat].SequenceEqual(obs))
            {
                continue;
            }
            _wish[seat] = obs;
            changed = true;
        }
        return changed;
    }

    private void StartNew(DateTime now)
    {
        _slots.Clear();
        for (var i = 0; i < Seats; i++)
        {
            _wish[i] = Array.Empty<string>();
            _wishPending[i] = default;
        }
        _seq = 0;
        _frame = 0;
        _regressed = 0;
        DraftId = now.ToString("yyyyMMdd-HHmmss");
        Map = null;
        First = null;
        LoadingMe = null;
        (_nameSeat, _namePending, _nameCount) = (null, null, 0);
    }

    private Slot Get(string key)
    {
        if (!_slots.TryGetValue(key, out var s))
        {
            s = new Slot();
            _slots[key] = s;
        }
        return s;
    }

    private void Lock(Slot s)
    {
        s.Locked = true;
        s.LockSeq = ++_seq;
        s.LockFrame = _frame;
    }

    private bool Apply(SlotRead r)
    {
        var s = Get(r.Key);
        var isBan = r.Row.EndsWith("Ban", StringComparison.Ordinal);
        var v = r.Kind switch
        {
            SlotKind.Hero => r.Hero,
            SlotKind.NoBan when isBan => NoBan,
            _ => null,
        };
        // 상대 픽은 확정돼야 보인다 = 이름 띠가 밝다. 띠가 어두운데 영웅으로 읽힌 칸은 빈칸 · 다른 창에 가린 칸의 헛읽음이라 버린다
        // (사용 메모 11-12 "카라짐은 뭐야?" — 친구 목록 창이 덮은 빈 칸이 카라짐 0.66으로 읽혀 확정됨.
        //  10-25~11-12 기록: 상대 픽 영웅 판독 1,816건 중 띠 어두움 15건이 모두 가짜 카라짐, 진짜 1,801건은 모두 띠 밝음)
        if (r.Row == "themPick" && !r.Locked)
        {
            v = null;
        }
        var locked = v is not null && (r.Row != "usPick" || r.Locked);
        var obs = (v, locked);
        if (v == s.Value && locked == s.Locked)
        {
            s.Pending = null;
            s.PendingCount = 0;
            return false;
        }
        if (s.Pending != obs)
        {
            s.Pending = obs;
            s.PendingCount = 0;
        }
        if (++s.PendingCount < Confirm)
        {
            return false;
        }
        s.Pending = null;
        s.PendingCount = 0;

        if (s.Locked && !locked)
        {
            return false;
        }
        var changed = s.Value != v;
        s.Value = v;
        if (locked && !s.Locked)
        {
            Lock(s);
            changed = true;
        }
        var unsure = r.Kind == SlotKind.Hero && r.Margin < UnsureMargin;
        changed |= unsure != s.Unsure;
        s.Unsure = unsure;
        return changed;
    }

    /// <summary>
    /// 선픽 팀(A): 확정된 (밴 · 픽) 수가 등급전 순서의 어떤 앞부분과 같아지는 배정이 하나뿐이면 그쪽.
    /// 둘 다 되면(밴 1 · 1 등) 첫 밴을 먼저 본 장의 팀, 그것도 같은 장이면 그대로 둔다.
    /// </summary>
    private string? InferFirst()
    {
        var c = (UB: LockedCount("usBan"), TB: LockedCount("themBan"), UP: LockedCount("usPick"), TP: LockedCount("themPick"));
        if (c.UB + c.TB == 0)
        {
            return First;
        }
        var usFirst = PrefixMatches(c.UB, c.TB, c.UP, c.TP);
        var themFirst = PrefixMatches(c.TB, c.UB, c.TP, c.UP);
        if (usFirst != themFirst)
        {
            return usFirst ? "us" : "them";
        }
        var bans = new[] { "usBan", "themBan" }
            .SelectMany(r => Enumerable.Range(0, 3).Select(i => (Row: r, S: Get(r + ":" + i))))
            .Where(x => x.S.Locked)
            .ToList();
        var firstFrame = bans.Min(x => x.S.LockFrame);
        var rows = bans.Where(x => x.S.LockFrame == firstFrame).Select(x => x.Row).Distinct().ToList();
        return rows.Count == 1 ? (rows[0] == "usBan" ? "us" : "them") : First;
    }

    /// <summary>A 팀 (밴, 픽) · B 팀 (밴, 픽) 수가 순서의 앞 k수와 같은 k가 있는가.</summary>
    private static bool PrefixMatches(int aBan, int bBan, int aPick, int bPick)
    {
        int ab = 0, bb = 0, ap = 0, bp = 0;
        for (var k = 0; k <= Order.Length; k++)
        {
            if (ab == aBan && bb == bBan && ap == aPick && bp == bPick)
            {
                return true;
            }
            if (k == Order.Length)
            {
                break;
            }
            var (team, ban) = Order[k];
            if (team == 'A')
            {
                if (ban) ab++; else ap++;
            }
            else
            {
                if (ban) bb++; else bp++;
            }
        }
        return false;
    }

    private int LockedCount(string row) =>
        Enumerable.Range(0, RowLen[row]).Count(i => Get(row + ":" + i).Locked);

    private int LockedTotal() => _slots.Count(kv => kv.Value.Locked);

    /// <summary>
    /// 같은 화면이 이어진 새 판(밴픽 중 탈주 뒤 곧바로 다음 판 등): 확정해 둔 칸(밴 · 픽 모두)이 모두 빈칸으로 읽힌다.
    /// 확정 칸이 하나뿐이면(첫 밴 직후 탈주) 같은 판정을 두 배 길게 이어서 본다 — Update 참고.
    /// </summary>
    private bool Regressed(FrameRead read)
    {
        var lockedKeys = _slots.Where(kv => kv.Value.Locked).Select(kv => kv.Key).ToHashSet();
        if (lockedKeys.Count == 0)
        {
            return false;
        }
        var seen = read.Slots.Where(r => lockedKeys.Contains(r.Key)).ToList();
        return seen.Count == lockedKeys.Count && seen.All(r => r.Kind == SlotKind.Empty);
    }
}
