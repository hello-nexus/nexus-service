using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class AdlxRecoveryTrackerTests
{
    private const string Card = "/gpu-amd/5";

    [Theory]
    [InlineData(1, 30_000)]
    [InlineData(2, 60_000)]
    [InlineData(3, 120_000)]
    [InlineData(6, 600_000)]
    [InlineData(40, 600_000)]
    public void DelayGrowsAndIsCapped(int attempts, int expected) =>
        Assert.Equal(expected, AdlxRecoveryTracker.DelayMs(attempts));

    [Fact]
    public void ColdCardStopsAfterBudget()
    {
        var t = new AdlxRecoveryTracker();
        long now = 0;
        for (var i = 0; i < AdlxRecoveryTracker.MaxColdAttempts; i++)
        {
            Assert.True(t.ShouldAttempt(Card, now));
            t.Attempt(Card, now);
            now += AdlxRecoveryTracker.MaxRetryMs;
        }
        Assert.False(t.ShouldAttempt(Card, now));
    }

    [Fact]
    public void RecoveringCardNeverStopsRetrying()
    {
        var t = new AdlxRecoveryTracker();
        long now = 0;
        t.Died(Card, 0, now);
        for (var i = 0; i < 50; i++)
        {
            Assert.True(t.ShouldAttempt(Card, now));
            t.Attempt(Card, now);
            Assert.False(t.ShouldAttempt(Card, now + 1));
            now += AdlxRecoveryTracker.MaxRetryMs;
        }
        Assert.True(t.IsRecovering(Card));
    }

    [Fact]
    public void HealthyCardGetsFreshBudgetAndQuickDeathKeepsBackoff()
    {
        var t = new AdlxRecoveryTracker();
        t.Attempt(Card, 0);
        t.Died(Card, 0, AdlxRecoveryTracker.HealthyMs + 1);
        Assert.True(t.ShouldAttempt(Card, AdlxRecoveryTracker.HealthyMs + 1));

        var q = new AdlxRecoveryTracker();
        q.Attempt(Card, 1000);
        q.Died(Card, 1000, 2000);
        Assert.False(q.ShouldAttempt(Card, 2000));
    }

    [Fact]
    public void OpenedReportsAttemptsOnceThenClears()
    {
        var t = new AdlxRecoveryTracker();
        t.Died(Card, 0, 0);
        t.Attempt(Card, 0);
        t.Attempt(Card, 100_000);
        Assert.Equal(2, t.Opened(Card));
        Assert.False(t.IsRecovering(Card));
        Assert.Null(t.Opened(Card));
    }

    [Fact]
    public void ReinitRequestIsConsumedOnce()
    {
        var t = new AdlxRecoveryTracker();
        Assert.False(t.TakeReinit());
        t.RequestReinit();
        Assert.True(t.TakeReinit());
        Assert.False(t.TakeReinit());
    }

    [Fact]
    public void RefusedWriteUpdatesRedriveTargetAndLatestWins()
    {
        var t = new AdlxRecoveryTracker();
        t.NoteDuty(Card, 40);
        t.NoteDuty(Card, 70);
        Assert.Equal(70, t.TakeRedrive(Card, softwareControlled: true, leased: false));
        Assert.Null(t.TakeRedrive(Card, softwareControlled: true, leased: false));
    }

    [Fact]
    public void HandBackClearsRedriveTarget()
    {
        var t = new AdlxRecoveryTracker();
        t.NoteDuty(Card, 55);
        t.ClearDuty(Card);
        Assert.Null(t.TakeRedrive(Card, softwareControlled: true, leased: false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RedriveSuppressedWithoutSoftwareControlOrUnderLease(bool software, bool leased)
    {
        var t = new AdlxRecoveryTracker();
        t.NoteDuty(Card, 0);
        Assert.Null(t.TakeRedrive(Card, software, leased));
        Assert.Null(t.TakeRedrive(Card, softwareControlled: true, leased: false));
    }

    [Fact]
    public void EnterRecoveryLiftsColdCapWithoutResettingCount()
    {
        var t = new AdlxRecoveryTracker();
        long now = 0;
        for (var i = 0; i < AdlxRecoveryTracker.MaxColdAttempts; i++)
        {
            t.Attempt(Card, now);
            now += AdlxRecoveryTracker.MaxRetryMs;
        }
        Assert.False(t.ShouldAttempt(Card, now));
        t.EnterRecovery(Card);
        Assert.True(t.ShouldAttempt(Card, now));
        Assert.True(t.IsRecovering(Card));
    }

    [Fact]
    public void RecoveryAttemptsCountOnlyWhileRecovering()
    {
        var t = new AdlxRecoveryTracker();
        t.Attempt(Card, 0);
        Assert.Equal(0, t.RecoveryAttempts(Card));
        t.EnterRecovery(Card);
        t.Attempt(Card, 100_000);
        t.Attempt(Card, 300_000);
        Assert.Equal(2, t.RecoveryAttempts(Card));
        t.Opened(Card);
        Assert.Equal(0, t.RecoveryAttempts(Card));
    }

    [Fact]
    public void ForcedReinitHappensOncePerEpisode()
    {
        var t = new AdlxRecoveryTracker();
        t.EnterRecovery(Card);
        Assert.False(t.TryForceReinit(Card, 3));
        for (var i = 0; i < 3; i++) t.Attempt(Card, i * 1_000_000L);
        Assert.True(t.TryForceReinit(Card, 3));
        t.Attempt(Card, 9_000_000);
        Assert.False(t.TryForceReinit(Card, 3));

        t.RequestReinit();
        Assert.True(t.TryForceReinit(Card, 3));
        Assert.False(t.TryForceReinit(Card, 3));

        t.Died(Card, 0, 1);
        Assert.True(t.TryForceReinit(Card, 3));
        t.Opened(Card);
        Assert.False(t.TryForceReinit(Card, 3));
    }
}
