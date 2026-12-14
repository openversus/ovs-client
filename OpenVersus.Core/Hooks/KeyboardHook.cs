using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Native;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// The WH_KEYBOARD hook the C++ client installed. It only ever logged F1 presses; kept so the
/// setting means what it meant, installed once (the C++ installed it twice and leaked the first).
/// </summary>
public static unsafe class KeyboardHook
{
    private static nint s_hook;
    private static ILogger? s_log;
    // Temporary check: with OVS_NOTICE_TEST set (any value) at startup, F9 shows the in-match test
    // toast. Without it the key does nothing and logs nothing.
    private static bool s_noticeTest;

    /// <summary>
    /// Installs the hook for the calling thread, with <paramref name="module"/> as the plugin's own
    /// module. False, logged, when Windows refuses it.
    /// </summary>
    public static bool Install(ILogger log, nint module)
    {
        s_log = log;
        s_noticeTest = Environment.GetEnvironmentVariable("OVS_NOTICE_TEST") != null;
        s_hook = User32.SetWindowsHookEx(User32.WH_KEYBOARD, (nint)(delegate* unmanaged<int, nint, nint, nint>)&Proc, module, Kernel32.GetCurrentThreadId());
        if (s_hook == 0)
        {
            log.Warn($"Failed To Hook Keyboard FN: 0x{Marshal.GetLastPInvokeError():X}");
            return false;
        }
        return true;
    }

    /// <summary>Removes the hook if it is installed.</summary>
    public static void Remove()
    {
        if (s_hook != 0)
        {
            User32.UnhookWindowsHookEx(s_hook);
            s_hook = 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nint Proc(int code, nint wParam, nint lParam)
    {
        HookGuard.Run("KeyboardProc", (code, wParam, lParam), static s =>
        {
            bool released = ((long)s.lParam >> 31 & 1) != 0;
            if (s.code >= 0 && !released && (User32.GetAsyncKeyState(User32.VK_F1) & 0x8000) != 0)
            {
                s_log?.Debug("Attempting F1 action");
            }

            // Temporary check. One toast per press: only the message being removed from the queue
            // (HC_ACTION, not a PeekMessage look at it), only F9 itself (wParam is the virtual key), only its
            // first down message (lParam bit 30 is the previous state, so a held key's auto-repeats are skipped).
            bool wasDown = ((long)s.lParam >> 30 & 1) != 0;
            if (s_noticeTest && s.code == HC_ACTION && (int)s.wParam == User32.VK_F9 && !released && !wasDown)
            {
                ShowTestNotice();
            }
        });
        return User32.CallNextHookEx(0, code, wParam, lParam);
    }

    /// <summary>KeyboardProc's code for a message that is being removed from the queue.</summary>
    private const int HC_ACTION = 0;

    /// <summary>Temporary check: posts the System test toast to the game thread and logs one line.</summary>
    private static void ShowTestNotice()
    {
        bool posted = GameThread.Post("NoticeTest", static () =>
        {
            nint manager = GameUi.ShowNotification("Your connection caused a disconnect", "YOUR connection to the other players dropped. This is NOT a problem with the mod, the servers, or the game.", 8.0f, setWidgetClass: true, category: EMvsNotificationCategory.System);
            s_log?.Info(manager != 0
                ? $"[Notice] F9 test toast sent to the notification manager 0x{manager:X}"
                : "[Notice] F9 test toast not shown: no notification manager or widget class yet");
        });
        if (!posted)
        {
            s_log?.Warn("[Notice] F9 test toast: the game window does not exist yet");
        }
    }
}
