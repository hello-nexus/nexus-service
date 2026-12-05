using System;
using System.Threading.Tasks;
using Nexus.Service.QSeries;

namespace Nexus.Service.Tests.QSeries;

/// <summary>Each case steps the wall clock by hours either way and checks the recovery decision still follows real elapsed time.</summary>
public class QSeriesMonotonicTimerTests
{
    private static readonly TimeSpan ThreeHours = TimeSpan.FromHours(3);

    [Theory]
    [InlineData(0)]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task Stale_session_reboot_fires_after_the_grace_whatever_the_wall_does(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Monitor.MarkInboundActivity();

        rig.Clock.Advance(QSeriesPortWatcher.StaleSessionGrace);
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.StaleSessionPassAsync();

        Assert.Equal(1, rig.Adb.Reboots);
    }

    [Theory]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task Stale_session_is_not_aged_by_a_wall_step(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Monitor.MarkInboundActivity();

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.StaleSessionPassAsync();

        Assert.Equal(0, rig.Adb.Reboots);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task Escalation_reboot_waits_for_the_grace_on_real_elapsed_time(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();

        rig.Clock.Advance(QSeriesPortWatcher.EscalationGrace - TimeSpan.FromSeconds(30));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.EscalationPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);

        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        await rig.EscalationPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }

    [Theory]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task Reboot_cooldowns_hold_and_release_on_real_elapsed_time(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Clock.Advance(QSeriesPortWatcher.EscalationGrace + TimeSpan.FromSeconds(1));
        await rig.EscalationPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);

        // Past the shared cooldown the retry spacing still holds whichever way the wall steps.
        rig.Clock.Advance(QSeriesPortWatcher.QshellRebootCooldown + TimeSpan.FromSeconds(1));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.EscalationPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);

        rig.Clock.Advance(TimeSpan.FromMinutes(31));
        await rig.EscalationPassAsync();
        Assert.Equal(2, rig.Adb.Reboots);
    }

    [Theory]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task Clock_resync_interval_follows_real_elapsed_time(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.ClockSyncPassAsync();
        Assert.Equal(1, rig.Adb.SetTimeCount);

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.ClockSyncPassAsync();
        Assert.Equal(1, rig.Adb.SetTimeCount);

        rig.Clock.Advance(TimeSpan.FromMinutes(31));
        await rig.ClockSyncPassAsync();
        Assert.Equal(2, rig.Adb.SetTimeCount);
    }

    [Fact]
    public async Task Clock_sync_pushes_the_wall_time_not_the_monotonic_reading()
    {
        var rig = new QSeriesWatcherRig();
        await rig.ClockSyncPassAsync();

        var expected = rig.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.Contains(rig.Adb.Commands, c => c == $"cmd alarm set-time {expected}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public void Shutdown_silence_follows_real_elapsed_time(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        rig.Clock.Advance(TimeSpan.FromSeconds(60));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        Assert.False(rig.Watcher.PageSilentForShutdownReboot());

        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(rig.Watcher.PageSilentForShutdownReboot());
    }

    [Fact]
    public void A_wall_step_does_not_age_the_tunnel_stamps_the_decisions_read()
    {
        var rig = new QSeriesWatcherRig();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Monitor.BundleRequestEnded(rig.Monitor.BundleRequestStarted(), true);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Clock.StepWall(ThreeHours);

        Assert.True(rig.Monitor.PageLoading(rig.Clock.MonotonicMs));
    }
}
