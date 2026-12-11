using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenVersus.Hooking;
using OpenVersus.Native;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// Runs work on the game thread. ProcessEvent, FText construction and the notification
/// manager are only safe there; a background thread queues an action and sets a Win32 timer
/// on the game's window, whose message pump then calls back on the game thread. The C++
/// poller used the same trick with one pending slot; this is a queue.
/// </summary>
public static unsafe class GameThread
{
    private const nuint TimerId = 0x0F5B;
    private static readonly ConcurrentQueue<(string Name, Func<bool> Work, int RetryMs)> s_queue = new();
    private static ILogger? s_log;

    /// <summary>Sets the logger the queue reports to; until then it logs nothing.</summary>
    public static void Attach(ILogger log) => s_log = log;

    /// <summary>
    /// The game's main window: this process's top-level window of class UnrealWindow, or 0 before it exists. Its message pump
    /// runs the queued work. Every Unreal program's windows have that class (the Epic Games Launcher's too), so the first one
    /// on the desktop can be another program's: SetTimer refuses that one (error 5) and nothing posted would run.
    /// </summary>
    public static nint Window
    {
        get
        {
            for (nint window = User32.FindWindowEx(0, 0, "UnrealWindow", null); window != 0; window = User32.FindWindowEx(0, window, "UnrealWindow", null))
            {
                User32.GetWindowThreadProcessId(window, out uint process);
                if (process == (uint)Environment.ProcessId)
                {
                    return window;
                }
            }

            return 0;
        }
    }

    /// <summary>Queues <paramref name="work"/> to run once; false if the game window does not exist yet.</summary>
    public static bool Post(string name, Action work) => Post(name, () =>
    {
        work();
        return true;
    }, 0);

    /// <summary>
    /// Queues <paramref name="work"/>, which returns true when it is finished; until then it is
    /// run again every <paramref name="retryMs"/>. False if the game window does not exist yet.
    /// </summary>
    public static bool Post(string name, Func<bool> work, int retryMs) => Post(name, work, retryMs, 50);

    private static bool Post(string name, Func<bool> work, int retryMs, int delayMs)
    {
        nint window = Window;
        if (window == 0)
        {
            s_log?.Warn($"{name}: UnrealWindow not found; cannot run on the game thread");
            return false;
        }
        s_queue.Enqueue((name, work, retryMs));
        s_log?.Trace($"game thread: queued {name} (delay {delayMs} ms, {s_queue.Count} queued) from thread {Environment.CurrentManagedThreadId}");
        // Set again only to fire sooner, never later: SetTimer on the same id restarts its countdown, so posts closer together
        // than the delay (SquadHud's 16 ms slide, 2026-10-30) kept pushing it back and it never fired again: nothing posted
        // ran after that.
        long due = Environment.TickCount64 + Math.Max(delayMs, 1);
        lock (s_timerLock)
        {
            // (A timer 2 s overdue is taken as lost, a window gone or a busy pump, and set again.)
            if (s_due != 0 && s_due <= due && Environment.TickCount64 < s_due + 2000)
            {
                return true;
            }

            if (User32.SetTimer(window, TimerId, (uint)Math.Max(delayMs, 1), (nint)(delegate* unmanaged<nint, uint, nuint, uint, void>)&TimerProc) == 0)
            {
                s_log?.Warn($"{name}: SetTimer failed ({Marshal.GetLastPInvokeError()})");
                return false;
            }

            s_due = due;
        }

        return true;
    }

    // When the set timer fires (Environment.TickCount64), 0 when none is set.
    private static readonly object s_timerLock = new();
    private static long s_due;

    [UnmanagedCallersOnly]
    private static void TimerProc(nint window, uint message, nuint id, uint time)
    {
        // Cleared before the queue is read: a post from now on (a retry below, or another thread) sets the timer again.
        lock (s_timerLock)
        {
            User32.KillTimer(window, id);
            s_due = 0;
        }

        int pending = s_queue.Count;
        s_log?.Trace($"game thread: timer fired on thread {Environment.CurrentManagedThreadId}, {pending} queued");
        for (int i = 0; i < pending && s_queue.TryDequeue(out var item); i++)
        {
            bool done = HookGuard.Run("GameThread:" + item.Name, item.Work, static work => work(), true);
            if (!done)
            {
                Post(item.Name, item.Work, item.RetryMs, item.RetryMs);
            }
        }
    }
}
