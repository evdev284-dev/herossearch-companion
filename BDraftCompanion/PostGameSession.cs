namespace BDraftCompanion;

/// <summary>
/// 판 하나가 끝난 뒤의 화면(요약 · 통계 · 특성 탭)을 따라가며 등급 점수를 확정하거나, 확정하지 못했으면 그 까닭을 한 번 알린다.
/// 여는 때 = 히오스가 리플레이를 쓴 때(<see cref="OnReplay"/>). 앱이 그 신호를 놓쳤어도 '등급 점수' 글자가 보이면 연다.
/// 닫는 때 = 새 밴픽 · 다음 리플레이 · 판 뒤 화면이 <see cref="Gone"/> 넘게 안 보임 · 연 지 <see cref="Limit"/> 지남.
/// 확정 = 같은 값이 <see cref="Hold"/> 이상 이어짐: 숫자는 3초쯤 올라가고 끝에서 같은 값이 0.2초까지 이어진다(수동 녹화 9판, 초당 10장).
/// 못 읽은 장은 이어짐을 끊지 않는다.
/// </summary>
internal sealed class PostGameSession
{
    public static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan Gone = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    /// <summary>확정하지 못한 판: Seen = 판 뒤 화면을 본 장 수, Summary = 그중 요약 탭, Last = 마지막으로 읽힌 값(오르는 중이었을 수 있다).</summary>
    internal sealed record Miss(string Why, string Closed, string? Result, string? Map, int Seen, int Summary, int? Last, string NumberText);

    private bool _open, _done, _ranked;
    private DateTime _opened, _seenAt, _since;
    private int _seen, _summary;
    private int? _value;
    private string? _result, _map;
    private string _number = "";

    /// <summary>판 뒤 화면을 찾는 중인가(확정했으면 아니다).</summary>
    public bool Watching => _open && !_done;

    /// <summary>요약 탭이 보이는데 아직 확정하지 못했다 — 이동안 더 자주 읽는다.</summary>
    public bool Counting { get; private set; }

    /// <summary>방금 연 판 뒤 화면인가 — 리플레이 하나에 파일 알림(생성 · 이름 바꿈)이 두 번 올 수 있다.</summary>
    public bool JustOpened(DateTime now) => _open && now - _opened < TimeSpan.FromSeconds(30);

    /// <param name="ranked">밴픽을 본 판인가 — 빠른 대전 등은 등급 점수가 없으므로 요약 탭에서 '등급 점수'가 보이지 않는 한 놓친 것으로 치지 않는다.</param>
    public Miss? OnReplay(DateTime now, bool ranked)
    {
        var miss = Close("replay");
        Open(now, ranked);
        return miss;
    }

    public Miss? OnDraft() => Close("draft");

    /// <summary>한 장을 넣는다. r = 요약 탭을 읽은 결과(아니면 null), head = 그 밖의 탭에서 읽은 머리말(판 뒤 화면이 아니면 Result가 null).</summary>
    public (int? Delta, Miss? Miss) Offer(PostGamePoints.Reading? r, PostGamePoints.Heading? head, DateTime now)
    {
        Counting = false;
        if (r is not null && !_open)
        {
            Open(now, true);
        }
        if (!_open)
        {
            return (null, null);
        }
        var seen = r is not null || head?.Result is not null;
        if (!seen)
        {
            if (_done)
            {
                return (null, null);   // 확정한 판은 다음 판까지 열어 둔다 — 다른 탭에 오래 있다 돌아와도 다시 적지 않는다
            }
            if (_seen > 0 && now - _seenAt > Gone)
            {
                return (null, Close("gone"));
            }
            return (null, now - _opened > Limit ? Close("limit") : null);
        }
        _seen++;
        _seenAt = now;
        _result = r?.Result ?? head?.Result ?? _result;
        _map = r?.Map ?? head?.Map ?? _map;
        if (r is null)
        {
            return (null, null);
        }
        _summary++;
        if (_done)
        {
            return (null, null);
        }
        Counting = true;
        if (r.NumberText.Length > 0)
        {
            _number = r.NumberText;
        }
        if (r.Delta is not { } d)
        {
            return (null, null);
        }
        if (_value != d)
        {
            (_value, _since) = (d, now);
            return (null, null);
        }
        if (now - _since < Hold)
        {
            return (null, null);
        }
        _done = true;
        Counting = false;
        return (d, null);
    }

    private void Open(DateTime now, bool ranked)
    {
        (_open, _done, _ranked, _opened, _seenAt, _since) = (true, false, ranked, now, now, now);
        (_seen, _summary, _value, _result, _map, _number) = (0, 0, null, null, null, "");
    }

    private Miss? Close(string closed)
    {
        var miss = _open && !_done && (_ranked || _summary > 0);
        _open = false;
        Counting = false;
        if (!miss)
        {
            return null;
        }
        var why = _seen == 0 ? "no-screen" : _summary == 0 ? "no-summary" : _value is null ? "no-number" : "not-settled";
        return new Miss(why, closed, _result, _map, _seen, _summary, _value, _number);
    }
}
