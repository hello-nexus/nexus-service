#if WINDOWS
using System.Runtime.Versioning;
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;

namespace Nexus.Service.Platform.Windows;

/// <summary>
/// Keeps the watches and change-only pushes with the console user's helper. A helper that is not
/// the routed one is told to stop what only the routed helper's state needs (a stale watch would
/// keep polling for nobody), and a helper that becomes routed is asked to re-send what the service
/// dropped while it was not. The arming itself is re-asserted by the Connected handlers, which the
/// registry re-raises for the new routed helper. Runs from ConsoleHelperSettled, after every other
/// subscriber, so a fast reply cannot be wiped by a late clear. A helper lost, found, or reconnected
/// within its session is not a handoff and gets no resync.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ConsoleHelperHandoff
{
    public static void Wire(HelperRegistry registry)
    {
        registry.ConsoleHelperSettled += (previous, current) =>
        {
            if (!ConsolePreference.IsHandoff(previous?.SessionId, current?.SessionId)) return;
            if (ReferenceEquals(registry.GetForSession(previous!.SessionId), previous)) Stop(previous);
            LifecycleCommands.ResyncAsync(current!, routed: true).ObserveFaults();
        };
        // A helper that connects while another is routed starts with its defaults (the window-set
        // poller enumerates), so it is stopped from the start.
        registry.Connected += conn =>
        {
            if (!registry.IsRouted(conn)) Stop(conn);
        };
    }

    private static void Stop(HelperConnection conn)
    {
        LockLightingCommands.SetLockInputWatchAsync(conn, false).ObserveFaults();
        XboxBatteryCommands.SetWatchAsync(conn, false).ObserveFaults();
        KeyReactiveCommands.SetKeyWatchAsync(conn, false).ObserveFaults();
        IdleDimCommands.SetWatchAsync(conn, 0, false).ObserveFaults();
        WindowSetCommands.SetWantedAsync(conn, false).ObserveFaults();
        AudioMixerCommands.StreamAsync(conn, false).ObserveFaults();
        ScreenMirrorCommands.StopAsync(conn).ObserveFaults();
        LifecycleCommands.ResyncAsync(conn, routed: false).ObserveFaults();
    }
}
#endif
