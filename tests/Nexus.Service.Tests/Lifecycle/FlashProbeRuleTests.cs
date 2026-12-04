using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class FlashProbeRuleTests
{
    [Theory]
    [InlineData(FlashProbe.Idle, false, false)]
    [InlineData(FlashProbe.NoAnswer, false, false)]
    [InlineData(FlashProbe.Active, false, true)]
    [InlineData(FlashProbe.Idle, true, false)]
    [InlineData(FlashProbe.NoAnswer, true, true)]
    [InlineData(FlashProbe.Active, true, true)]
    public void KeepWaiting_FollowsTheRule(FlashProbe probe, bool sawActiveBefore, bool expected)
    {
        var saw = sawActiveBefore;

        Assert.Equal(expected, FlashProbeRule.KeepWaiting(probe, ref saw));
    }

    [Fact]
    public void ActiveProbe_MakesALaterNoAnswerCountAsBusy()
    {
        var saw = false;

        Assert.False(FlashProbeRule.KeepWaiting(FlashProbe.NoAnswer, ref saw));
        Assert.True(FlashProbeRule.KeepWaiting(FlashProbe.Active, ref saw));
        Assert.True(FlashProbeRule.KeepWaiting(FlashProbe.NoAnswer, ref saw));
        Assert.False(FlashProbeRule.KeepWaiting(FlashProbe.Idle, ref saw));
    }
}
