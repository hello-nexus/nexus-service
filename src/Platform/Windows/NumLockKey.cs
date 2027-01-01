#if WINDOWS
using System;
using System.Runtime.InteropServices;

namespace Nexus.Service.Platform.Windows;

/// <summary>Num Lock's toggle bit in the calling process's session (the service's Session 0 has none of its own, so the user-session helper reads it).</summary>
public static class NumLockKey
{
    private const int VK_NUMLOCK = 0x90;

    /// <summary>
    /// GetKeyState reports the calling thread's key state, which only moves as
    /// that thread removes keyboard messages; threads joined by
    /// AttachThreadInput share one keyboard state (GetKeyboardState Remarks,
    /// learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getkeyboardstate).
    /// So the read joins the foreground window's thread for its duration. With
    /// no join (no foreground window, another desktop such as the lock screen
    /// or a secure prompt, an elevated foreground app, or this thread owning
    /// the foreground) the reading is unknown: this thread's own state is stale.
    /// </summary>
    public static bool? IsOn()
    {
        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == IntPtr.Zero ? 0u : GetWindowThreadProcessId(foreground, out _);
        var current = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == current || !AttachThreadInput(current, foregroundThread, true))
        {
            return null;
        }
        try
        {
            return (GetKeyState(VK_NUMLOCK) & 1) != 0;
        }
        finally
        {
            AttachThreadInput(current, foregroundThread, false);
        }
    }

    [DllImport("user32")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attached);

    [DllImport("kernel32")]
    private static extern uint GetCurrentThreadId();
}
#endif
