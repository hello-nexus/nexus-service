using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.QSeries;

namespace Nexus.Service.Tests.QSeries;

public class QSeriesClockStepTests
{
    [Fact]
    public void A_steady_clock_is_never_a_step()
    {
        var rig = new QSeriesWatcherRig();
        Assert.False(rig.Watcher.ObserveClockStep());
        for (var i = 0; i < 20; i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
            Assert.False(rig.Watcher.ObserveClockStep());
        }
    }

    [Theory]
    [InlineData(3 * 3600)]
    [InlineData(-3 * 3600)]
    [InlineData(600)]
    [InlineData(-600)]
    [InlineData(120)]
    public void A_wall_step_at_or_above_the_threshold_is_seen_once(int stepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        rig.Watcher.ObserveClockStep();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Clock.StepWall(TimeSpan.FromSeconds(stepSeconds));

        Assert.True(rig.Watcher.ObserveClockStep());
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(rig.Watcher.ObserveClockStep());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-5)]
    [InlineData(60)]
    [InlineData(-119)]
    public void A_wall_move_below_the_threshold_is_not_a_step(int stepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        rig.Watcher.ObserveClockStep();
        rig.Clock.StepWall(TimeSpan.FromSeconds(stepSeconds));
        Assert.False(rig.Watcher.ObserveClockStep());
    }

    [Fact]
    public void A_suspend_is_not_a_step_because_the_monotonic_clock_counts_it()
    {
        var rig = new QSeriesWatcherRig();
        rig.Watcher.ObserveClockStep();
        rig.Clock.Advance(TimeSpan.FromHours(8));
        Assert.False(rig.Watcher.ObserveClockStep());
    }

    [Theory]
    [InlineData(3 * 3600)]
    [InlineData(-3 * 3600)]
    public async Task A_step_re_syncs_the_panel_clock_on_the_next_pass_not_at_the_interval(int stepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        rig.Watcher.ObserveClockStep();
        await rig.ClockSyncPassAsync();
        Assert.Equal(1, rig.Adb.SetTimeCount);

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.ClockSyncPassAsync();
        Assert.Equal(1, rig.Adb.SetTimeCount);

        rig.Clock.StepWall(TimeSpan.FromSeconds(stepSeconds));
        Assert.True(rig.Watcher.ObserveClockStep());
        await rig.ClockSyncPassAsync();
        Assert.Equal(2, rig.Adb.SetTimeCount);
        Assert.Contains(rig.Adb.Commands, c => c == $"cmd alarm set-time {rig.Clock.GetUtcNow().ToUnixTimeMilliseconds()}");
    }
}

public class QSeriesRecordMissingGraceTests
{
    private static readonly TimeSpan Grace = QSeriesPortWatcher.RecordMissingGrace;

    [Fact]
    public void The_grace_sits_between_one_build_reload_poll_and_the_stale_session_grace()
    {
        // The SPA's build-reload poll is the slowest way a page reaches a fresh record on its own.
        Assert.True(Grace > TimeSpan.FromSeconds(60));
        Assert.True(Grace < QSeriesPortWatcher.StaleSessionGrace);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3 * 3600)]
    [InlineData(3 * 3600)]
    public async Task No_recovery_reboots_after_the_grace_and_not_before(int wallStepSeconds)
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Watcher.NoteRecordMissing("rec-1");

        rig.Clock.Advance(Grace - TimeSpan.FromSeconds(1));
        rig.Clock.StepWall(TimeSpan.FromSeconds(wallStepSeconds));
        await rig.StaleSessionPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }

    [Fact]
    public async Task A_record_served_within_the_grace_means_no_reboot()
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Watcher.NoteRecordMissing("rec-1");
        rig.Clock.Advance(Grace - TimeSpan.FromSeconds(10));
        rig.Watcher.NoteRecordServed();

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await rig.StaleSessionPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);
    }

    [Fact]
    public async Task A_new_page_socket_alone_does_not_cancel_the_fallback_reboot()
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Watcher.NoteRecordMissing("rec-1");
        rig.Clock.Advance(Grace - TimeSpan.FromSeconds(10));
        rig.Monitor.SocketOpened();

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }

    [Fact]
    public async Task A_page_that_keeps_retrying_a_gone_record_cannot_postpone_the_fallback()
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        rig.Watcher.NoteRecordMissing("rec-1");
        rig.Clock.Advance(TimeSpan.FromSeconds(60));
        rig.Watcher.NoteRecordMissing("rec-1");
        rig.Clock.Advance(Grace - TimeSpan.FromSeconds(60) + TimeSpan.FromSeconds(1));

        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }

    [Fact]
    public async Task A_sighting_from_before_the_panel_was_sighted_is_dropped_and_does_not_block_a_new_one()
    {
        var rig = new QSeriesWatcherRig();
        rig.Watcher.NoteRecordMissing("old");
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.SightAsync();
        rig.Clock.Advance(Grace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);

        rig.Watcher.NoteRecordMissing("new");
        rig.Clock.Advance(Grace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }

    private static (IServiceProvider Sp, DefaultHttpContext Ctx) RouteSide(QSeriesWatcherRig rig, int localPort)
    {
        var services = new ServiceCollection();
        services.AddSingleton(rig.Monitor);
        services.AddSingleton(rig.Watcher);
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = localPort;
        return (services.BuildServiceProvider(), ctx);
    }

    [Fact]
    public async Task The_route_hooks_feed_the_watcher_only_from_the_tunnel_port()
    {
        var rig = new QSeriesWatcherRig();
        await rig.SightAsync();
        var (sp, tunnel) = RouteSide(rig, 9401);
        var (_, main) = RouteSide(rig, 9400);

        // A desktop dashboard on the main port fetching a gone record proves nothing about the panel.
        QSeriesPortWatcher.NotifyTunnelRecordMissing(main, sp, "rec-1");
        rig.Clock.Advance(Grace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);

        QSeriesPortWatcher.NotifyTunnelRecordMissing(tunnel, sp, "rec-1");
        QSeriesPortWatcher.NotifyTunnelRecordServed(tunnel, sp);
        rig.Clock.Advance(Grace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(0, rig.Adb.Reboots);

        QSeriesPortWatcher.NotifyTunnelRecordMissing(tunnel, sp, "rec-1");
        rig.Clock.Advance(Grace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
    }
}
