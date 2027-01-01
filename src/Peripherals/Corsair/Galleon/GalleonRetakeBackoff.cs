using System;
using System.Diagnostics;

namespace Nexus.Service.Peripherals.Corsair.Galleon;

/// <summary>Spaces retakes of a Galleon that keeps being handed back: the gap doubles up to a cap, and starts over after a quiet spell or <see cref="Reset"/>. Not thread-safe; the owning hub's I/O lock guards it.</summary>
internal sealed class GalleonRetakeBackoff
{
    internal const double BaseGapMs = 30_000;
    // Each retake is a write Windows counts as user input, so a lasting loop must leave room for the idle sleep timer.
    internal const double MaxGapMs = 3_600_000;

    private double _gapMs;
    private bool _quietTaken;
    private bool _refusalNoted;

    /// <summary>True until the one early retake of this gap step is used.</summary>
    public bool QuietRetakeLeft => !_quietTaken;

    /// <summary>Clock stamp before which no retake is allowed.</summary>
    public long NextStamp { get; private set; }

    /// <summary>True when a retake is allowed at <paramref name="now"/>; arms the gap to the one after it.</summary>
    public bool TryTake(long now)
    {
        if (now < NextStamp) return false;
        var quiet = NextStamp == 0 || now - NextStamp >= ToStamps(MaxGapMs);
        _gapMs = quiet ? BaseGapMs : Math.Min(MaxGapMs, _gapMs * 2);
        NextStamp = now + ToStamps(_gapMs);
        _quietTaken = false;
        _refusalNoted = false;
        return true;
    }

    /// <summary>One retake ahead of <see cref="NextStamp"/>, once per gap step; the grown gap then runs again from <paramref name="now"/>.</summary>
    public bool TryTakeQuiet(long now)
    {
        if (_quietTaken) return false;
        _quietTaken = true;
        // The gap starts again, so a later refusal has a new time to log.
        _refusalNoted = false;
        NextStamp = Math.Max(NextStamp, now + ToStamps(_gapMs));
        return true;
    }

    public void Reset()
    {
        NextStamp = 0;
        _gapMs = BaseGapMs;
        _quietTaken = false;
        _refusalNoted = false;
    }

    /// <summary>True for the first refused retake of a gap step, so the wait is logged once.</summary>
    public bool TryNoteRefusal()
    {
        if (_refusalNoted) return false;
        _refusalNoted = true;
        return true;
    }

    private static long ToStamps(double ms) => (long)(ms * Stopwatch.Frequency / 1000);
}
