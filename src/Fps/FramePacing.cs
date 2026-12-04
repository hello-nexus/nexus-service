namespace Nexus.Service.Fps;

/// <summary>Frame pacing of the current fps target: the live rate, rolling-window stats, and the worst frame of the last second for a graph.</summary>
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
    /// <summary>The longest present-to-present interval in ms among the frames of the last <see cref="FramePacingMath.PeakWindowTicks"/>; null when there is none.</summary>
    public double? PeakMs { get; init; }
}

/// <summary>Pure stats over an ordered run of present timestamps.</summary>
internal static class FramePacingMath
{
    /// <summary>The fewest intervals a 1% low is reported from, so the 99th percentile is not just the single slowest frame.</summary>
    public const int MinIntervalsForLow = 100;

    /// <summary>The window the graph's per-tick peak covers.</summary>
    public const long PeakWindowTicks = TimeSpan.TicksPerSecond;

    /// <summary>The longest gap between consecutive stamps whose later stamp is within <see cref="PeakWindowTicks"/> of the newest; null with fewer than two stamps.</summary>
    public static double? PeakInterval(ReadOnlySpan<long> ticks)
    {
        if (ticks.Length < 2) return null;
        var newest = ticks[^1];
        long longest = 0;
        for (var i = ticks.Length - 1; i > 0 && newest - ticks[i] <= PeakWindowTicks; i--)
        {
            var gap = ticks[i] - ticks[i - 1];
            if (gap > longest) longest = gap;
        }
        return longest > 0 ? longest / (double)TimeSpan.TicksPerMillisecond : null;
    }

    /// <summary>Fills <paramref name="intervalsMs"/> with the gaps between consecutive stamps; returns how many.</summary>
    public static int Intervals(ReadOnlySpan<long> ticks, Span<float> intervalsMs)
    {
        var n = Math.Min(Math.Max(0, ticks.Length - 1), intervalsMs.Length);
        for (var i = 0; i < n; i++)
            intervalsMs[i] = (float)((ticks[i + 1] - ticks[i]) / (double)TimeSpan.TicksPerMillisecond);
        return n;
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
