namespace Nexus.Service.Fps;

/// <summary>Frame pacing of the current fps target: the live rate and rolling-window stats.</summary>
public sealed class FramePacing
{
    /// <summary>Same value as the fps/current sensor.</summary>
    public double Fps { get; init; }
    public double FrameMs { get; init; }
    /// <summary>Presents per second across the window.</summary>
    public double? AvgFps { get; init; }
    /// <summary>1000 / the 99th percentile frame time in the window; null until the window holds enough frames.</summary>
    public double? Low1Fps { get; init; }
    public double? MedianMs { get; init; }
}

/// <summary>Frame times over a short window of the current target's presents.</summary>
public sealed class FrameStats
{
    public double AvgMs { get; init; }
    /// <summary>The slowest single frame in the window.</summary>
    public double MaxMs { get; init; }
}

/// <summary>The current target's presents newer than a cursor, for a live frame-time graph.</summary>
public sealed class LiveFrames
{
    /// <summary>The newest present's timestamp; the next read passes it back to get only newer presents.</summary>
    public long Cursor { get; init; }
    /// <summary>Per present, oldest first: ms between it and now.</summary>
    public float[] AgoMs { get; init; } = Array.Empty<float>();
    /// <summary>Per present, oldest first: ms since the present before it.</summary>
    public float[] FrameMs { get; init; } = Array.Empty<float>();
}

/// <summary>Pure stats over an ordered run of present timestamps.</summary>
internal static class FramePacingMath
{
    /// <summary>The fewest intervals a 1% low is reported from, so the 99th percentile is not just the single slowest frame.</summary>
    public const int MinIntervalsForLow = 100;

    /// <summary>Fills <paramref name="intervalsMs"/> with the gaps between consecutive stamps; returns how many.</summary>
    public static int Intervals(ReadOnlySpan<long> ticks, Span<float> intervalsMs)
    {
        var n = Math.Min(Math.Max(0, ticks.Length - 1), intervalsMs.Length);
        for (var i = 0; i < n; i++)
            intervalsMs[i] = (float)((ticks[i + 1] - ticks[i]) / (double)TimeSpan.TicksPerMillisecond);
        return n;
    }

    /// <summary>Average and worst frame time of a window; null with fewer than two intervals.</summary>
    public static (double AvgMs, double MaxMs)? FrameTimes(ReadOnlySpan<long> ticks)
    {
        var n = ticks.Length - 1;
        if (n < 2)
            return null;
        var max = 0L;
        for (var i = 0; i < n; i++)
            max = Math.Max(max, ticks[i + 1] - ticks[i]);
        var avg = (ticks[n] - ticks[0]) / (double)n / TimeSpan.TicksPerMillisecond;
        return (avg, max / (double)TimeSpan.TicksPerMillisecond);
    }

    /// <summary>Average fps, 1% low and median frame time of a window; <paramref name="scratch"/> is reordered.</summary>
    public static (double? Avg, double? Low1, double? MedianMs) Stats(ReadOnlySpan<long> ticks, Span<float> scratch)
    {
        var n = Intervals(ticks, scratch);
        if (n < 1)
            return (null, null, null);
        var spanSeconds = (ticks[n] - ticks[0]) / (double)TimeSpan.TicksPerSecond;
        double? avg = spanSeconds > 0 ? n / spanSeconds : null;
        var sorted = scratch[..n];
        sorted.Sort();
        double median = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
        double? low1 = null;
        if (n >= MinIntervalsForLow)
        {
            var p99 = sorted[Math.Min(n - 1, (int)Math.Ceiling(n * 0.99) - 1)];
            if (p99 > 0)
                low1 = 1000.0 / p99;
        }
        return (avg, low1, median);
    }
}
