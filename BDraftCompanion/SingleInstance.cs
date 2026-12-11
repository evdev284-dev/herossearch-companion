namespace BDraftCompanion;

/// <summary>
/// 한 번만 실행 + 넘겨받기. 이미 떠 있는 앱이 있으면 '끝내 달라'는 신호를 보내고, 그 앱이 끝나면 이어서 뜬다.
/// 새 exe를 받아 켰는데 옛 것이 트레이에 남아 있으면, 새 exe가 아무 반응 없이 꺼지던 것을 막는다.
/// 같은 exe를 다시 눌러도 다시 켜기가 된다.
/// </summary>
internal static class SingleInstance
{
    public const string MutexName = "Local\\HerosSearchCompanion_SingleInstance";
    public const string QuitEventName = "Local\\HerosSearchCompanion_Quit";

    /// <summary>잠금을 얻으면 그 잠금(끝날 때 <see cref="Release"/>), 떠 있는 앱이 <paramref name="wait"/> 안에 끝나지 않으면 null.</summary>
    public static Mutex? Acquire(TimeSpan wait, string mutexName = MutexName, string quitName = QuitEventName)
    {
        Mutex m;
        try
        {
            m = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            if (createdNew)
            {
                return m;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 다른 권한(관리자로 띄운 앱 등)이 가진 잠금 — 끝내 달라고 할 수도 없다
            return null;
        }
        try
        {
            using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, quitName))
            {
                quit.Set();
            }
            if (m.WaitOne(wait))
            {
                return m;
            }
        }
        catch (AbandonedMutexException)
        {
            // 떠 있던 앱이 잠금을 놓지 않고 끝남 — 이 경우에도 잠금은 이쪽으로 넘어온다
            return m;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
        }
        m.Dispose();
        return null;
    }

    /// <summary>다른 인스턴스가 '끝내 달라'고 하면 <paramref name="onQuit"/>를 부른다(스레드 풀에서 — UI 스레드로 넘기는 것은 부르는 쪽).
    /// 넘겨받기 전에 남은 신호는 지운다 — 방금 보낸 신호를 이쪽이 받아 바로 끝나지 않게.</summary>
    public static IDisposable ListenForQuit(Action onQuit, string quitName = QuitEventName)
    {
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, quitName);
        quit.Reset();
        var reg = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => onQuit(), null, Timeout.Infinite, executeOnlyOnce: true);
        return new Listener(quit, reg);
    }

    public static void Release(Mutex m)
    {
        try
        {
            m.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 이 스레드가 가진 잠금이 아님 — 닫기만 한다
        }
        m.Dispose();
    }

    private sealed class Listener(EventWaitHandle quit, RegisteredWaitHandle reg) : IDisposable
    {
        public void Dispose()
        {
            reg.Unregister(null);
            quit.Dispose();
        }
    }
}
