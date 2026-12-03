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
}
