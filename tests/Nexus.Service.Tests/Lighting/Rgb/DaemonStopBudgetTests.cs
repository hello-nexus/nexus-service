using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Lifecycle;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class DaemonStopBudgetTests
{
    private static readonly TimeSpan Max = RgbBridge.DaemonExitDeadline;

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(250)]
    [InlineData(300)]
    [InlineData(500)]
    [InlineData(600)]
    [InlineData(450)]
    [InlineData(700)]
    [InlineData(1400)]
    [InlineData(2500)]
    [InlineData(3200)]
    public void A_plain_stop_cap_always_holds(int elapsedMs)
    {
        var cap = HostShutdown.FastTeardownBudget;
        var elapsed = TimeSpan.FromMilliseconds(elapsedMs);

        var deadline = DaemonStopBudget.Deadline(cap, elapsed, Max);

        if (deadline is { } d)
        {
            Assert.True(d >= DaemonStopBudget.MinUseful);
            // The daemon is told at least its floor and still keeps its margin below the deadline.
            Assert.True(d - RgbBridge.DaemonExitMargin >= RgbBridge.DaemonDrainFloor, $"{d} leaves no margin");
            Assert.True(d <= Max);
            Assert.True(elapsed + d + DaemonStopBudget.KillTail <= cap, $"{elapsed} + {d} + {DaemonStopBudget.KillTail} overruns {cap}");
        }
        else
        {
            Assert.True(cap - elapsed - DaemonStopBudget.KillTail < DaemonStopBudget.MinUseful);
        }
    }

    [Fact]
    public void A_fresh_plain_stop_gets_what_the_cap_leaves_after_the_kill_tail()
    {
        var deadline = DaemonStopBudget.Deadline(HostShutdown.FastTeardownBudget, TimeSpan.Zero, TimeSpan.FromDays(1));

        Assert.Equal(HostShutdown.FastTeardownBudget - DaemonStopBudget.KillTail, deadline);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(900)]
    public void A_plain_stop_after_a_typical_lights_off_still_gets_the_full_graceful_deadline(int elapsedMs)
    {
        Assert.Equal(Max, DaemonStopBudget.Deadline(HostShutdown.FastTeardownBudget, TimeSpan.FromMilliseconds(elapsedMs), Max));
    }

    [Fact]
    public void An_os_shutdown_with_time_to_spare_gets_the_full_deadline()
    {
        Assert.Equal(Max, DaemonStopBudget.Deadline(HostShutdown.OsShutdownTeardownBudget, TimeSpan.FromMilliseconds(200), Max));
    }

    [Fact]
    public void Too_little_left_means_no_graceful_stop_instead_of_a_floor_that_overruns_the_cap()
    {
        var elapsed = HostShutdown.OsShutdownTeardownBudget - DaemonStopBudget.KillTail + TimeSpan.FromMilliseconds(10);

        Assert.Null(DaemonStopBudget.Deadline(HostShutdown.OsShutdownTeardownBudget, elapsed, Max));
    }

    [Fact]
    public void The_kill_tail_covers_the_waits_a_kill_really_makes()
    {
        Assert.True(DaemonStopBudget.KillTail > OpenRgbProcessManager.PostKillWait + Nexus.Service.Platform.SmbusMutexReclaimer.WaitTimeout);
    }
}
