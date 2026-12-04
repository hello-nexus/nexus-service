using Nexus.Service.Fps;

namespace Nexus.Service.Tests.Fps;

public class FramePacingMathTests
{
    private static long[] Stamps(params double[] intervalsMs)
    {
        var ticks = new long[intervalsMs.Length + 1];
        for (var i = 0; i < intervalsMs.Length; i++)
            ticks[i + 1] = ticks[i] + (long)Math.Round(intervalsMs[i] * TimeSpan.TicksPerMillisecond);
        return ticks;
    }

    private static double[] Repeat(double ms, int count) => Enumerable.Repeat(ms, count).ToArray();

    [Fact]
    public void Steady_sixty_reports_sixty_for_average_and_one_percent_low()
    {
        var ticks = Stamps(Repeat(1000.0 / 60, 600));
        var (avg, low1, median) = FramePacingMath.Stats(ticks, new float[ticks.Length]);
        Assert.InRange(avg!.Value, 59.9, 60.1);
        Assert.InRange(low1!.Value, 59.9, 60.1);
        Assert.InRange(median!.Value, 16.6, 16.7);
    }

    [Fact]
    public void One_percent_low_follows_the_slowest_frames()
    {
        // 2% of the frames are 50 ms hitches, so the 99th percentile lands on one.
        var intervals = Repeat(10, 980).Concat(Repeat(50, 20)).ToArray();
        var ticks = Stamps(intervals);
        var (_, low1, median) = FramePacingMath.Stats(ticks, new float[ticks.Length]);
        Assert.Equal(20, low1!.Value, 3);
        Assert.Equal(10, median!.Value, 3);
    }

    [Fact]
    public void Too_few_frames_have_no_one_percent_low()
    {
        var ticks = Stamps(Repeat(10, FramePacingMath.MinIntervalsForLow - 1));
        var (avg, low1, _) = FramePacingMath.Stats(ticks, new float[ticks.Length]);
        Assert.NotNull(avg);
        Assert.Null(low1);
    }

    [Fact]
    public void A_single_stamp_has_no_stats()
    {
        var (avg, low1, median) = FramePacingMath.Stats(new long[] { 5 }, new float[1]);
        Assert.Null(avg);
        Assert.Null(low1);
        Assert.Null(median);
    }

    [Fact]
    public void Intervals_are_milliseconds_between_consecutive_stamps()
    {
        var ticks = Stamps(8, 16.5, 9);
        var dest = new float[3];
        Assert.Equal(3, FramePacingMath.Intervals(ticks, dest));
        Assert.Equal(new[] { 8f, 16.5f, 9f }, dest);
    }

    // ---- the graph's per-tick peak

    private static long[] Run(double fps, double seconds, double stutterAtSeconds = -1, double stutterMs = 0)
    {
        var list = new List<long> { 0 };
        var t = 0.0;
        var step = 1000.0 / fps;
        while (t < seconds * 1000)
        {
            var next = stutterAtSeconds >= 0 && t < stutterAtSeconds * 1000 && t + step >= stutterAtSeconds * 1000 ? stutterMs : step;
            t += next;
            list.Add((long)Math.Round(t * TimeSpan.TicksPerMillisecond));
        }
        return list.ToArray();
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    [InlineData(240)]
    public void A_steady_run_peaks_at_about_one_frame_time_at_any_rate(int fps)
    {
        var peak = FramePacingMath.PeakInterval(Run(fps, 5));
        Assert.InRange(peak!.Value, 1000.0 / fps * 0.95, 1000.0 / fps * 1.05);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(240)]
    public void A_stutter_in_the_last_second_is_the_peak_and_one_older_than_a_second_is_not(int fps)
    {
        var recent = Run(fps, 10, stutterAtSeconds: 9.6, stutterMs: 180);
        Assert.InRange(FramePacingMath.PeakInterval(recent)!.Value, 179, 181);
        var old = Run(fps, 10, stutterAtSeconds: 6, stutterMs: 180);
        Assert.InRange(FramePacingMath.PeakInterval(old)!.Value, 1000.0 / fps * 0.95, 1000.0 / fps * 1.05);
    }

    [Fact]
    public void The_peak_is_none_without_two_stamps()
    {
        Assert.Null(FramePacingMath.PeakInterval(Array.Empty<long>()));
        Assert.Null(FramePacingMath.PeakInterval(new long[] { 5 }));
    }

    [Fact]
    public void A_late_read_still_sees_a_spike_that_landed_after_the_last_second_of_the_gap()
    {
        // Reads 1.3 s apart: the 150 ms frame ends 1.15 s before the newest present, past a fixed one-second window.
        var ticks = Run(120, 4, stutterAtSeconds: 2.85, stutterMs: 150);
        var newest = ticks[^1];
        var previousRead = newest - (long)(1.3 * TimeSpan.TicksPerSecond);
        Assert.InRange(FramePacingMath.PeakInterval(ticks)!.Value, 8, 9);
        Assert.InRange(FramePacingMath.PeakInterval(ticks, previousRead)!.Value, 149, 151);
    }

    [Fact]
    public void Peaks_read_in_sequence_cover_every_frame_once()
    {
        var ticks = Run(120, 6, stutterAtSeconds: 3.2, stutterMs: 200);
        long Stamp(double seconds) => ticks.Last(t => t <= (long)(seconds * TimeSpan.TicksPerSecond));
        var firstRead = Stamp(3.0);
        var secondRead = Stamp(4.4);
        var up = ticks.Where(t => t <= secondRead).ToArray();
        Assert.InRange(FramePacingMath.PeakInterval(up, firstRead)!.Value, 199, 201);
        // The next read, whose window starts where this one ended, does not see it again.
        var later = ticks.ToArray();
        Assert.InRange(FramePacingMath.PeakInterval(later, secondRead)!.Value, 8, 9);
    }

    [Fact]
    public void Nothing_new_since_the_last_read_has_no_peak()
    {
        var ticks = Run(60, 2);
        Assert.Null(FramePacingMath.PeakInterval(ticks, ticks[^1]));
    }
}
