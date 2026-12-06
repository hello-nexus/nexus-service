using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class FailureBackoffTests
{
    [Fact]
    public void Failures_wait_30_seconds_then_1_2_and_5_minutes_then_stop()
    {
        var backoff = new FailureBackoff();
        long now = 1_000;
        var waits = new System.Collections.Generic.List<long>();

        for (var i = 0; i < FailureBackoff.MaxFailures - 1; i++)
        {
            Assert.False(backoff.RecordFailure(now));
            waits.Add(backoff.NextAttemptMs - now);
            Assert.False(backoff.Due(now));
            Assert.True(backoff.Due(backoff.NextAttemptMs));
            now = backoff.NextAttemptMs;
        }

        Assert.Equal(new long[] { 30_000, 60_000, 120_000, 300_000 }, waits.ToArray());
        Assert.True(backoff.RecordFailure(now));
        Assert.True(backoff.Stopped);
        Assert.False(backoff.Due(now + 24L * 3_600_000));
    }

    [Fact]
    public void Success_and_reset_clear_the_count()
    {
        var backoff = new FailureBackoff();
        backoff.RecordFailure(0);
        backoff.RecordSuccess();
        Assert.Equal(0, backoff.Failures);

        for (var i = 0; i < FailureBackoff.MaxFailures; i++)
        {
            backoff.RecordFailure(0);
        }
        Assert.True(backoff.Stopped);

        backoff.Reset();
        Assert.False(backoff.Stopped);
        Assert.True(backoff.Due(0));
    }
}
