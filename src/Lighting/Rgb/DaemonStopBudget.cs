using System;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// How much of a teardown cap the graceful part of the daemon stop may take. What a missed deadline still costs
/// (the kill, its wait, the SMBus mutex reclaim) is derived from the waits those steps really make, plus a margin
/// for the kill itself, the reclaim thread and logging, so the whole sequence ends inside the cap.
/// </summary>
internal static class DaemonStopBudget
{
    /// <summary>For Kill(entireProcessTree), the reclaim thread's start and the log lines.</summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(250);

    /// <summary>Minimum teardown budget reserved for the post-daemon SPD page-0 reset.</summary>
    internal static readonly TimeSpan SpdResetReserve = TimeSpan.FromMilliseconds(500);

    /// <summary>The least deadline worth a graceful stop (the daemon's floor plus its exit margin, as computed here); below it the daemon is killed.</summary>
    internal static TimeSpan MinUseful => RgbBridge.DaemonDrainFloor + RgbBridge.DaemonExitMargin;

    /// <summary>What a stop that missed its deadline still needs.</summary>
    internal static TimeSpan KillTail => OpenRgbProcessManager.PostKillWait + SmbusMutexReclaimer.WaitTimeout + Margin;

    /// <summary>
    /// The deadline to give the graceful stop, or null when what is left of <paramref name="cap"/> after
    /// <paramref name="elapsed"/> cannot hold a graceful stop, its kill tail, and any <paramref name="reserve"/>
    /// (the daemon is then killed at once). Never more than <paramref name="max"/>.
    /// </summary>
    internal static TimeSpan? Deadline(TimeSpan cap, TimeSpan elapsed, TimeSpan max, TimeSpan? reserve = null)
    {
        var left = cap - elapsed - KillTail - (reserve ?? TimeSpan.Zero);
        if (left < MinUseful)
        {
            return null;
        }
        return left < max ? left : max;
    }
}
