using System.Diagnostics;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

public class GalleonRetakeBackoffTests
{
    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    private static (GalleonRetakeBackoff Backoff, long Now) Grown()
    {
        var backoff = new GalleonRetakeBackoff();
        var now = Ms(1000);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(backoff.TryTake(now));
            now = backoff.NextStamp;
        }
        return (backoff, now);
    }

    [Fact]
    public void An_early_retake_after_a_reset_runs_the_base_gap_not_the_grown_one()
    {
        var (backoff, now) = Grown();
        backoff.Reset();

        Assert.True(backoff.TryTakeQuiet(now));

        Assert.Equal(now + Ms(GalleonRetakeBackoff.BaseGapMs), backoff.NextStamp);
    }

    [Fact]
    public void The_early_retake_is_single_and_restarts_the_grown_gap_and_its_log_line()
    {
        var (backoff, now) = Grown();
        Assert.True(backoff.TryNoteRefusal());

        Assert.True(backoff.TryTakeQuiet(now));

        Assert.False(backoff.TryTakeQuiet(now));
        Assert.Equal(now + Ms(GalleonRetakeBackoff.MaxGapMs), backoff.NextStamp);
        Assert.True(backoff.TryNoteRefusal());
        Assert.False(backoff.TryNoteRefusal());
    }
}
