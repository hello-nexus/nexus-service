using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Displays;
using Nexus.Service.Platform.Displays;
using Xunit;

namespace Nexus.Service.Tests;

public sealed class TouchPresenceTrackerTests
{
    private const string Y70MonitorPath =
        @"\\?\DISPLAY#RTK0004#5&1264575b&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string Y70DigitizerPath =
        @"\\?\HID#VID_27C0&PID_0859&MI_00&Col01#a&2d89150c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string DroppedDevicePath =
        @"\\?\HID#VID_0000&PID_0002&MI_00#a&2d89150c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private static readonly TimeSpan T0 = TimeSpan.FromHours(1);

    private static TouchMapSnapshot Snapshot(bool panelAttached, string? digitizerPath)
    {
        var snapshot = new TouchMapSnapshot { PointerQueryOk = true, TouchInputEnabled = true };
        if (panelAttached)
            snapshot.Displays.Add(new TouchMapDisplayInfo { Id = "d1", MonitorInterfacePath = Y70MonitorPath });
        if (digitizerPath is not null)
            snapshot.Digitizers.Add(new TouchMapDigitizerInfo { InterfacePath = digitizerPath, AssociatedDisplayId = "d1" });
        return snapshot;
    }

    [Fact]
    public void Present_digitizer_reports_ok_immediately()
    {
        var tracker = new TouchPresenceTracker();
        var (changed, recheck) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0, helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(recheck);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Absence_stays_ok_until_it_persists_then_reports_missing()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0, helperConnected: true);

        var (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(5), helperConnected: true);
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
        Assert.Equal(TimeSpan.FromSeconds(30), recheck);

        (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(29), helperConnected: true);
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));

        (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(35), helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(recheck);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void Resume_reenumeration_inside_the_window_never_flaps()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0, helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(1), helperConnected: true);
        var (changed, _) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0.AddSeconds(8), helperConnected: true);
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));

        // A later absence restarts the window from its own first observation.
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(20), helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(45), helperConnected: true);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Recovery_from_missing_is_immediate()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0, helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(31), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));

        var (changed, _) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0.AddSeconds(32), helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Detached_panel_has_no_state_and_clears_a_missing_one()
    {
        var tracker = new TouchPresenceTracker();
        Assert.Null(tracker.StateFor("y70"));
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0.AddSeconds(-1), helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0, helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(31), helperConnected: true);
        Assert.True(tracker.HasAttachedPanel());

        var (changed, _) = tracker.Observe(Snapshot(false, null), T0.AddSeconds(40), helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(tracker.StateFor("y70"));
        Assert.False(tracker.HasAttachedPanel());
    }

    [Fact]
    public void Helper_gone_clears_the_state()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0, helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(31), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));

        var (changed, recheck) = tracker.Observe(null, T0.AddSeconds(40), helperConnected: false);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(recheck);
        Assert.Null(tracker.StateFor("y70"));
        Assert.Equal(new[] { "y70" }, TrackerWithOk().Clear());
    }

    [Fact]
    public void Failed_query_with_a_helper_connected_keeps_state_and_pending_absence()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(2), helperConnected: true);

        var (changed, recheck) = tracker.Observe(null, T0.AddSeconds(10), helperConnected: true);
        Assert.Empty(changed);
        Assert.Null(recheck);
        Assert.Equal("ok", tracker.StateFor("y70"));
        Assert.True(tracker.HasAttachedPanel());

        // The pending absence continues from its original start, with no flap.
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(33), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));
        tracker.Observe(null, T0.AddSeconds(40), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void Another_helper_disconnecting_does_not_clear_while_one_remains()
    {
        var tracker = TrackerWithOk();
        // A second session's helper left; the routed one still answers or merely times out.
        tracker.Observe(null, T0.AddSeconds(5), helperConnected: true);
        Assert.Equal("ok", tracker.StateFor("y70"));
        tracker.Observe(null, T0.AddSeconds(10), helperConnected: false);
        Assert.Null(tracker.StateFor("y70"));
    }

    [Fact]
    public void Retry_backs_off_then_stops_until_reset()
    {
        var retry = new TouchPresenceRetry();
        var epoch = retry.Epoch;
        Assert.Equal((TimeSpan.FromSeconds(5), true), retry.Failed(epoch, true));
        Assert.Equal((TimeSpan.FromSeconds(30), false), retry.Failed(epoch, true));
        Assert.Equal((TimeSpan.FromMinutes(2), false), retry.Failed(epoch, true));
        Assert.Null(retry.Failed(epoch, true).Delay);

        retry.Reset();
        Assert.Equal((TimeSpan.FromSeconds(5), true), retry.Failed(retry.Epoch, true));
    }

    [Fact]
    public void Retry_is_not_scheduled_without_a_tracked_panel_once_a_snapshot_succeeded()
    {
        var retry = new TouchPresenceRetry();
        retry.MarkSuccess();
        Assert.Null(retry.Failed(retry.Epoch, false).Delay);
    }

    [Fact]
    public void Retry_runs_at_boot_before_any_snapshot_succeeded_even_with_no_panel_tracked()
    {
        var retry = new TouchPresenceRetry();
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Failed(retry.Epoch, false).Delay);
        Assert.Equal(TimeSpan.FromSeconds(30), retry.Failed(retry.Epoch, false).Delay);
        Assert.Equal(TimeSpan.FromMinutes(2), retry.Failed(retry.Epoch, false).Delay);
        Assert.Null(retry.Failed(retry.Epoch, false).Delay);
    }

    [Fact]
    public void Helper_connect_forgets_an_earlier_success()
    {
        var retry = new TouchPresenceRetry();
        retry.MarkSuccess();
        retry.Reset(helperConnected: true);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Failed(retry.Epoch, false).Delay);
    }

    [Fact]
    public void A_pass_begun_before_a_reset_cannot_spend_the_restarted_schedule()
    {
        var retry = new TouchPresenceRetry();
        var stale = retry.Epoch;
        retry.Reset();
        Assert.Equal((null, false), retry.Failed(stale, true));
        Assert.Equal((TimeSpan.FromSeconds(5), true), retry.Failed(retry.Epoch, true));
    }

    private static TouchPresenceTracker TrackerWithOk()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0, helperConnected: true);
        return tracker;
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public void Unjudgeable_snapshot_never_reports_missing_and_keeps_state(bool pointerQueryOk, bool touchEnabled, int unnamed)
    {
        var tracker = TrackerWithOk();
        var blind = Snapshot(true, null);
        blind.PointerQueryOk = pointerQueryOk;
        blind.TouchInputEnabled = touchEnabled;
        blind.UnnamedTouchPointers = unnamed;

        tracker.Observe(blind, T0.AddSeconds(5), helperConnected: true);
        var (changed, recheck) = tracker.Observe(blind, T0.AddSeconds(120), helperConnected: true);

        Assert.Empty(changed);
        Assert.Null(recheck);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Unjudgeable_snapshot_before_any_state_leaves_it_unset()
    {
        var tracker = new TouchPresenceTracker();
        var blind = Snapshot(true, null);
        blind.TouchInputEnabled = false;
        tracker.Observe(blind, T0, helperConnected: true);
        Assert.Null(tracker.StateFor("y70"));
        Assert.True(tracker.HasAttachedPanel());
    }

    [Fact]
    public void Absence_pending_before_sleep_does_not_count_through_it()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(2), helperConnected: true);

        // Resume: the first post-wake check is long after the pending absence began.
        tracker.ResetPending();
        var (changed, recheck) = tracker.Observe(Snapshot(true, null), T0.AddMinutes(30), helperConnected: true);
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
        Assert.Equal(TimeSpan.FromSeconds(30), recheck);

        tracker.Observe(Snapshot(true, null), T0.AddMinutes(30).AddSeconds(31), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void A_silent_gap_restarts_the_absence_window_even_without_a_reset()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(2), helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddMinutes(30), helperConnected: true);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Only_reportable_families_are_tracked()
    {
        var tracker = new TouchPresenceTracker();
        var snapshot = new TouchMapSnapshot { PointerQueryOk = true, TouchInputEnabled = true };
        snapshot.Displays.Add(new TouchMapDisplayInfo { Id = "x", MonitorInterfacePath = @"\\?\DISPLAY#CRXED00#5&1a2b3c4d&0&UID1#{e6f07b5f}" });
        tracker.Observe(snapshot, T0, helperConnected: true);
        Assert.False(tracker.HasAttachedPanel());
        Assert.Null(tracker.StateFor("xeneon-edge"));
    }

    [Fact]
    public void Non_catalog_display_yields_no_state()
    {
        var tracker = new TouchPresenceTracker();
        var snapshot = new TouchMapSnapshot();
        snapshot.Displays.Add(new TouchMapDisplayInfo { Id = "x", MonitorInterfacePath = @"\\?\DISPLAY#DEL41B7#5&abc#{e6f07b5f}" });
        tracker.Observe(snapshot, T0, helperConnected: true);
        Assert.Null(tracker.StateFor("y70"));
        Assert.False(tracker.HasAttachedPanel());
    }

    [Fact]
    public void Never_seen_digitizer_reports_no_state_past_the_window()
    {
        var tracker = new TouchPresenceTracker();
        var (changed, recheck) = tracker.Observe(Snapshot(true, null), T0, helperConnected: true);
        Assert.Empty(changed);
        Assert.Null(recheck);
        (changed, recheck) = tracker.Observe(Snapshot(true, null), T0.AddSeconds(31), helperConnected: true);
        Assert.Empty(changed);
        Assert.Null(recheck);
        Assert.Null(tracker.StateFor("y70"));
        Assert.True(tracker.HasAttachedPanel());
    }

    [Fact]
    public void Seen_then_absent_digitizer_turns_missing_after_the_window()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(1), helperConnected: true);
        var (changed, _) = tracker.Observe(Snapshot(true, null), T0.AddSeconds(32), helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void Display_detach_resets_the_seen_latch()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(Snapshot(false, null), T0.AddSeconds(1), helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(2), helperConnected: true);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(40), helperConnected: true);
        Assert.Null(tracker.StateFor("y70"));
    }

    [Fact]
    public void Seen_latch_survives_a_helper_restart()
    {
        var tracker = TrackerWithOk();
        tracker.Observe(null, T0.AddSeconds(1), helperConnected: false);
        Assert.Null(tracker.StateFor("y70"));

        tracker.Observe(Snapshot(true, null), T0.AddSeconds(2), helperConnected: true);
        Assert.Equal("ok", tracker.StateFor("y70"));
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(33), helperConnected: true);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void Resolved_from_DI_tracks_y70_touch_state()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TouchPresenceTracker>();
        using var provider = services.BuildServiceProvider();
        var tracker = provider.GetRequiredService<TouchPresenceTracker>();

        var (changed, _) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0, helperConnected: true);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }
}
