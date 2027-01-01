#if WINDOWS
using System.Runtime.InteropServices;

namespace Nexus.Service.Platform.Windows;

/// <summary>Num Lock's toggle bit, read in the calling process's session (the service's Session 0 has none of its own, so the user-session helper reads it).</summary>
public static class NumLockKey
{
    private const int VK_NUMLOCK = 0x90;

    [DllImport("user32")]
    private static extern short GetKeyState(int virtualKey);

    public static bool IsOn() => (GetKeyState(VK_NUMLOCK) & 1) != 0;
}
#endif
