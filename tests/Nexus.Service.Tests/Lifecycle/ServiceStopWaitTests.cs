using System;
using System.Diagnostics;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class ServiceStopWaitTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(5);

    [Fact]
    public void AlreadyStopped_ReturnsAtOnceWithoutPolling()
    {
        var checks = 0;

        var stopped = ServiceStopWait.WaitUntilStopped(() => { checks++; return false; }, TimeSpan.FromSeconds(30), Poll);

        Assert.True(stopped);
        Assert.Equal(1, checks);
    }

    [Fact]
    public void ReturnsAsSoonAsTheServiceLeavesTheLiveStates()
    {
        var checks = 0;
        var clock = Stopwatch.StartNew();

        var stopped = ServiceStopWait.WaitUntilStopped(() => ++checks <= 3, TimeSpan.FromSeconds(30), Poll);

        Assert.True(stopped);
        Assert.Equal(4, checks);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ServiceThatNeverStops_FallsThroughToTheKillOnlyAfterTheBound()
    {
        var bound = TimeSpan.FromMilliseconds(80);
        var clock = Stopwatch.StartNew();

        var stopped = ServiceStopWait.WaitUntilStopped(() => true, bound, Poll);

        Assert.False(stopped);
        Assert.True(clock.Elapsed >= bound);
    }
}
