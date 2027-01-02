#if WINDOWS
using System.Runtime.InteropServices;

namespace Nexus.Service.Platform.Windows;

/// <summary>
/// Num Lock's toggle bit, read with no hook and no thread attach. It needs the
/// user's session (Session 0 has no keyboard state), so the helper reads it.
/// Measured: GetKeyState from a fresh, long-lived or thread-pool thread in the
/// user session follows a Num Lock change another process makes within 100 ms.
/// </summary>
public static class NumLockKey
{
    private const int VK_NUMLOCK = 0x90;

    public static bool IsOn() => (GetKeyState(VK_NUMLOCK) & 1) != 0;

    [DllImport("user32")]
    private static extern short GetKeyState(int virtualKey);
}
#endif
