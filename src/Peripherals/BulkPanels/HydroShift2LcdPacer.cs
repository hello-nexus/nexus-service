using System;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Switch E: shapes the LCD traffic around ring uploads the way the vendor app does, from its USB capture. The vendor streamed an LCD
/// command about every 63 ms (median of 3092 spacings, 10th to 90th percentile 61 to 74 ms), never sent one while a ring upload
/// was being answered, and left 16 ms at the least between its last LCD command and the upload and 9 ms at the least between the
/// answer and its next LCD command (15 uploads, median 10 ms after).
/// </summary>
internal sealed class HydroShift2LcdPacer
{
    /// <summary>Smallest spacing between the starts of two LCD frames.</summary>
    internal const int FrameIntervalMs = 63;

    /// <summary>A ring upload starts no sooner than this after the last LCD command ended.</summary>
    internal const int RingLeadMs = 16;

    /// <summary>The LCD is held off this long after a ring upload ends.</summary>
    internal const int RingTrailMs = 10;

    private readonly Func<long> _nowMs;
    private readonly object _lock = new();
    private long? _lastFrameStart;
    private long? _lastLcdEnd;
    private long _holdUntil;

    public HydroShift2LcdPacer(Func<long> nowMs) => _nowMs = nowMs;

    public long Now => _nowMs();

    /// <summary>How long the next LCD frame still waits; <paramref name="includeRate"/> adds the frame spacing to the hold after a ring upload.</summary>
    public long FrameWaitMs(bool includeRate)
    {
        var now = _nowMs();
        lock (_lock)
        {
            var wait = Math.Max(0, _holdUntil - now);
            if (includeRate && _lastFrameStart is { } start)
            {
                wait = Math.Max(wait, start + FrameIntervalMs - now);
            }
            return wait;
        }
    }

    public void NoteFrame(long start, long end)
    {
        lock (_lock)
        {
            _lastFrameStart = start;
            _lastLcdEnd = end;
        }
    }

    /// <summary>An LCD command that is not a stream frame, such as the overlay wipe.</summary>
    public void NoteLcdCommand(long end)
    {
        lock (_lock)
        {
            _lastLcdEnd = end;
        }
    }

    /// <summary>How long a ring upload still waits for its lead.</summary>
    public long RingWaitMs()
    {
        var now = _nowMs();
        lock (_lock)
        {
            return _lastLcdEnd is { } end ? Math.Max(0, end + RingLeadMs - now) : 0;
        }
    }

    /// <summary>Time since the last LCD command ended, or null before any.</summary>
    public long? LcdIdleMs()
    {
        var now = _nowMs();
        lock (_lock)
        {
            return _lastLcdEnd is { } end ? now - end : null;
        }
    }

    public void NoteRingEnd()
    {
        var now = _nowMs();
        lock (_lock)
        {
            _holdUntil = now + RingTrailMs;
        }
    }
}
