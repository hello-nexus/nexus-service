using System;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Cooling;

/// <summary>Values and budget for the fan and pump hand-back that runs when the service stops.</summary>
public static class ShutdownHandBack
{
    /// <summary>
    /// Fan duty for a device with no firmware or board control mode to return to. Matches the iCUE LINK
    /// and Commander Core fan default and the Ryujin fallback, so every first-party cooler lands on one value.
    /// </summary>
    public const int SafeFanDuty = 50;

    /// <summary>Pump duty for a device with no control mode to return to: a pump never runs slow once Nexus stops watching it.</summary>
    public const int SafePumpDuty = 100;

    /// <summary>Slack kept between the hand-back and the daemon stop for scheduling and logging.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The least a hand-back is given while the cap has room for it. Never taken past what leaves the daemon the least
    /// DaemonStopBudget accepts for a graceful stop.
    /// </summary>
    private static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(200);

    /// <summary>The least a single device write is given to land, whatever is left of a budget: a zero wait would cancel the write itself.</summary>
    private static readonly TimeSpan MinWriteWait = TimeSpan.FromMilliseconds(100);

    /// <summary>The wait to give one blocking write: the budget, but never less than <see cref="MinWriteWait"/>.</summary>
    public static TimeSpan WriteWait(TimeSpan budget) => budget < MinWriteWait ? MinWriteWait : budget;

    /// <summary>Budget for a host stop with no fast teardown (Linux, macOS), where the host's own stop timeout is the limit.</summary>
    public static readonly TimeSpan HostStopBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The shared deadline for every source's hand-back: the teardown cap less what the OpenRGB daemon stop that
    /// waits on it needs (its full graceful deadline, the kill tail of a missed one, and a margin), so a slow
    /// hand-back never forces a daemon kill. On a cap too small for that, the budget shrinks instead (to zero at worst) and
    /// the writes are still issued.
    /// </summary>
    public static TimeSpan FastTeardownBudget(bool osShutdown)
    {
        var cap = osShutdown ? HostShutdown.OsShutdownTeardownBudget : HostShutdown.FastTeardownBudget;
        var budget = cap - (RgbBridge.DaemonExitDeadline + DaemonStopBudget.KillTail + Margin);
        if (budget < Floor)
        {
            budget = Floor;
        }
        // On a cap too small for the daemon's full deadline the hand-back still must not push the daemon below its least
        // graceful deadline: the writes are issued either way, only the wait for them shrinks (to nothing at worst).
        var room = cap - DaemonStopBudget.KillTail - DaemonStopBudget.MinUseful - Margin;
        if (budget > room)
        {
            budget = room;
        }
        return budget < TimeSpan.Zero ? TimeSpan.Zero : budget;
    }
}
