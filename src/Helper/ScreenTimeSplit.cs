using System;

namespace Nexus.Service.Helper;

/// <summary>
/// Pure accounting for splitting a helper's open focus session at a routing change. The helper
/// owns the split: it closes the segment at its last poll, the last moment it knows the app was
/// in front, and restarts at now, so the span between is counted once at most and the service
/// never records anything itself on a routing change.
/// </summary>
public static class ScreenTimeSplit
{
    /// <param name="hasApp">A session is open.</param>
    /// <param name="startMs">When the open session started.</param>
    /// <param name="lastPollMs">The last poll that saw the session; clamped into [start, now].</param>
    /// <param name="nowMs">The moment of the routing change.</param>
    public static (bool HasClosed, long ClosedStartMs, long ClosedEndMs, long NewStartMs) AtRoutingChange(
        bool hasApp, long startMs, long lastPollMs, long nowMs)
    {
        if (!hasApp) return (false, 0, 0, nowMs);
        var end = Math.Min(Math.Max(lastPollMs, startMs), nowMs);
        return (end > startMs, startMs, end, nowMs);
    }
}
