namespace Nexus.Service.Helper;

/// <summary>
/// Decides which last-input ticks <c>LockInputPoller</c> reports. Kept out of
/// the Windows-only poller so the decision runs in the tests on every OS.
/// Ticks are <c>GetLastInputInfo</c>'s 32-bit tick count, the low half of
/// <see cref="Nexus.Service.Lifecycle.SystemUptime.BootElapsedMs"/> on Windows; both count sleep.
/// </summary>
internal sealed class LockInputFilter
{
    /// <summary>
    /// The service only needs its idle window refreshed, so continuous typing
    /// costs one envelope a second instead of one per poll.
    /// </summary>
    internal const int EmitThrottleMs = 1000;

    /// <summary>
    /// Input in the first moment after arming is the tail of the gesture that
    /// locked the machine - the key release of Win+L, the hand leaving the
    /// mouse - and reporting it woke the lighting 165ms into its own fade-out
    /// (measured on T1), which is what this window is sized against. It stays
    /// well under the lock ramp on purpose: a real touch during the tail
    /// of that ramp is still honoured, because BeginBlackoutFade marks the hold
    /// engaged as the ramp starts, so the release picks up from the dimmed
    /// level rather than jumping to full.
    /// </summary>
    internal const int ArmGraceMs = 500;

    private uint _lastSeenTick;
    private long _lastEmitMs;
    private long _armedAtMs;

    /// <param name="baselineTick">Null when the read failed; the previous baseline stays.</param>
    public void Arm(uint? baselineTick, long nowMs)
    {
        if (baselineTick is { } tick) _lastSeenTick = tick;
        _armedAtMs = nowMs;
    }

    public bool ShouldReport(uint tick, long nowMs)
    {
        if (tick == _lastSeenTick) return false;
        _lastSeenTick = tick;

        // Judged on the input's own time: a poll sees input up to a period
        // old. The unsigned 32-bit difference survives the 49.7-day tick wrap.
        if (unchecked(tick - (uint)_armedAtMs) < ArmGraceMs) return false;
        // A tick from before the arm (failed baseline read) wraps to a huge age
        // above; seen this early it is still the locking gesture.
        if (nowMs - _armedAtMs < ArmGraceMs) return false;
        if (nowMs - _lastEmitMs < EmitThrottleMs) return false;
        _lastEmitMs = nowMs;
        return true;
    }
}
