using System;
using System.Runtime.InteropServices;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Milliseconds since the OS booted. On Windows this is GetTickCount64, which counts sleep
/// (Environment.TickCount64 does not), so a boot time derived from it (reboot detection, the
/// once-per-boot id) survives a resume, and it matches the OS tick in GetLastInputInfo.
/// Elsewhere it is Environment.TickCount64; use Common.BootClock for sleep-inclusive time there.
/// </summary>
internal static partial class SystemUptime
{
    public static long BootElapsedMs => OperatingSystem.IsWindows() ? (long)GetTickCount64() : Environment.TickCount64;

    [LibraryImport("kernel32.dll")]
    private static partial ulong GetTickCount64();
}
