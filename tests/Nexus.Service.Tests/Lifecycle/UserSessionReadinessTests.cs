using System;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class UserSessionReadinessTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task Returns_at_once_when_ready()
    {
        var delays = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => true, TimeSpan.FromSeconds(20), Poll,
            _ => { delays++; return Task.CompletedTask; }, () => 0);
        Assert.True(ok);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task Waits_until_the_signal_appears()
    {
        long now = 0;
        var polls = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => ++polls > 3, TimeSpan.FromSeconds(20), Poll,
            d => { now += (long)d.TotalMilliseconds; return Task.CompletedTask; }, () => now);
        Assert.True(ok);
        Assert.Equal(750, now);
    }

    [Fact]
    public async Task Gives_up_at_the_timeout()
    {
        long now = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => false, TimeSpan.FromSeconds(2), Poll,
            d => { now += (long)d.TotalMilliseconds; return Task.CompletedTask; }, () => now);
        Assert.False(ok);
        Assert.Equal(2000, now);
    }
}
