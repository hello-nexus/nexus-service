using System;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Whether the process is stopping because the OS itself is going down
/// (SCM SERVICE_CONTROL_PRESHUTDOWN, or SERVICE_CONTROL_SHUTDOWN where
/// preshutdown is unavailable) rather than a plain service stop or restart.
/// Device transports consult this to run last-chance device hygiene that only
/// makes sense when the host is about to reboot.
///
/// Only ever set from WindowsServiceHost.ControlHandler. It stays false on a
/// shutdown unless the service accepts PRESHUTDOWN - see the constant there for
/// the measured five-second race that makes SERVICE_CONTROL_SHUTDOWN too late.
/// </summary>
public static class HostShutdown
{
    public static volatile bool IsOsShutdown;

    /// <summary>
    /// Whether the service reports STOPPED to the SCM before exiting. A failed run (non-zero exit)
    /// deliberately does not, so the SCM's restart failure action brings it back. During an OS
    /// shutdown a restart is never wanted: it would start the service again in the middle of the
    /// shutdown, re-light the devices that were just blanked and run start-up work (an OTA install)
    /// against a volume that is about to go read-only. So a shutdown always stops cleanly.
    /// </summary>
    public static bool ReportsStopped(int exitCode, bool osShutdown) => exitCode == 0 || osShutdown;

    /// <summary>Cap on Program.FastServiceShutdown's parallel teardown set for a
    /// stop that is not the OS going down (tray quit, /service/stop, an OTA
    /// install, a GPU-change restart). Each of those is followed by a service
    /// that comes back, so the stop stays snappy: the set ends as soon as its
    /// last step does, and the cap only matters when one is slow. Sized so the
    /// OpenRGB daemon still gets its graceful exit (its pending writes and, on an
    /// uninstall, the release of every device) after the fan hand-back and its own
    /// kill tail are paid for.
    /// The installer waits <see cref="StopWaitBound"/> for the stop, so this adds nothing it notices.</summary>
    public static readonly TimeSpan FastTeardownBudget = TimeSpan.FromMilliseconds(4_000);

    /// <summary>Cap on the same set when the OS is going down. Higher because the
    /// OS-shutdown-only work is the slowest in it: the Q-series keyevent execs a
    /// JVM on the panel, and the rest of the set was measured at 1209 ms on a
    /// Y70. The lights-off may also wait out an OpenRGB rescan, which takes
    /// seconds on a slow board. The window this spends from is the preshutdown phase - see the
    /// SERVICE_ACCEPT_PRESHUTDOWN constant in WindowsServiceHost.</summary>
    public static readonly TimeSpan OsShutdownTeardownBudget = TimeSpan.FromMilliseconds(6_000);

    /// <summary>Longest a stop, an OS shutdown or an installer waits for a running
    /// firmware flash. Sized well above a real flash, but short enough that a stuck
    /// one cannot hold the machine for long.</summary>
    public static readonly TimeSpan FlashWaitBudget = TimeSpan.FromMinutes(3);

    /// <summary>Wait hint reported to the SCM on each keep-alive while the flash wait runs,
    /// comfortably longer than the interval between reports.</summary>
    public const uint StopPendingWaitHint = 30_000;

    /// <summary>Longest a stop request can take to end the process: the flash wait, the
    /// OS-shutdown teardown, and slack. The installer waits this long for the SCM to
    /// report the service gone before it falls back to killing it, and the SCM
    /// preshutdown timeout is set to it.</summary>
    public static readonly TimeSpan StopWaitBound =
        FlashWaitBudget + OsShutdownTeardownBudget + TimeSpan.FromSeconds(30);

    /// <summary>SCM preshutdown timeout the installer registers.</summary>
    public static readonly TimeSpan PreshutdownTimeout = StopWaitBound;
}
