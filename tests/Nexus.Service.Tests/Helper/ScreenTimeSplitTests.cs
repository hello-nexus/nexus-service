using Nexus.Service.Helper;
using Xunit;

namespace Nexus.Service.Tests.Helper;

public sealed class ScreenTimeSplitTests
{
    [Fact]
    public void Closes_at_the_last_poll_and_restarts_at_now()
    {
        var (has, start, end, restart) = ScreenTimeSplit.AtRoutingChange(true, startMs: 1_000, lastPollMs: 9_000, nowMs: 10_000);
        Assert.True(has);
        Assert.Equal(1_000, start);
        Assert.Equal(9_000, end);
        Assert.Equal(10_000, restart);
    }

    [Fact]
    public void The_closed_segment_and_the_restarted_one_never_overlap()
    {
        var (_, _, closedEnd, restart) = ScreenTimeSplit.AtRoutingChange(true, 0, 4_000, 5_000);
        Assert.True(closedEnd <= restart);
    }

    [Theory]
    [InlineData(500, 1_000)]
    [InlineData(20_000, 10_000)]
    public void Clamps_a_last_poll_outside_the_session(long lastPoll, long expectedEnd)
    {
        var (has, _, end, _) = ScreenTimeSplit.AtRoutingChange(true, 1_000, lastPoll, 10_000);
        Assert.Equal(expectedEnd, end);
        Assert.Equal(expectedEnd > 1_000, has);
    }

    [Fact]
    public void Records_nothing_without_an_open_session()
    {
        var (has, _, _, restart) = ScreenTimeSplit.AtRoutingChange(false, 0, 0, 7_000);
        Assert.False(has);
        Assert.Equal(7_000, restart);
    }

    [Fact]
    public void A_zero_length_segment_is_not_recorded()
    {
        var (has, _, _, _) = ScreenTimeSplit.AtRoutingChange(true, 5_000, 5_000, 6_000);
        Assert.False(has);
    }
}
