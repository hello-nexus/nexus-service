using System;
using System.Collections.Generic;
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

    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static TouchMapSnapshot Snapshot(bool panelAttached, string? digitizerPath)
    {
        var snapshot = new TouchMapSnapshot();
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
        var (changed, recheck) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0);
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(recheck);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Absence_stays_ok_until_it_persists_then_reports_missing()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0);

        var (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(5));
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
        Assert.Equal(TimeSpan.FromSeconds(30), recheck);

        (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(29));
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));

        (changed, recheck) = tracker.Observe(Snapshot(true, DroppedDevicePath), T0.AddSeconds(35));
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(recheck);
        Assert.Equal("missing", tracker.StateFor("y70"));
    }

    [Fact]
    public void Resume_reenumeration_inside_the_window_never_flaps()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(1));
        var (changed, _) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0.AddSeconds(8));
        Assert.Empty(changed);
        Assert.Equal("ok", tracker.StateFor("y70"));

        // A later absence restarts the window from its own first observation.
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(20));
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(45));
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Recovery_from_missing_is_immediate()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, null), T0);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(31));
        Assert.Equal("missing", tracker.StateFor("y70"));

        var (changed, _) = tracker.Observe(Snapshot(true, Y70DigitizerPath), T0.AddSeconds(32));
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Detached_panel_has_no_state_and_clears_a_missing_one()
    {
        var tracker = new TouchPresenceTracker();
        Assert.Null(tracker.StateFor("y70"));
        tracker.Observe(Snapshot(true, null), T0);
        tracker.Observe(Snapshot(true, null), T0.AddSeconds(31));
        Assert.True(tracker.HasAttachedPanel());

        var (changed, _) = tracker.Observe(Snapshot(false, null), T0.AddSeconds(40));
        Assert.Equal(new[] { "y70" }, changed);
        Assert.Null(tracker.StateFor("y70"));
        Assert.False(tracker.HasAttachedPanel());
    }

    [Fact]
    public void Missing_snapshot_changes_nothing()
    {
        var tracker = new TouchPresenceTracker();
        tracker.Observe(Snapshot(true, Y70DigitizerPath), T0);
        var (changed, recheck) = tracker.Observe(null, T0.AddMinutes(5));
        Assert.Empty(changed);
        Assert.Null(recheck);
        Assert.Equal("ok", tracker.StateFor("y70"));
    }

    [Fact]
    public void Non_catalog_display_yields_no_state()
    {
        var tracker = new TouchPresenceTracker();
        var snapshot = new TouchMapSnapshot();
        snapshot.Displays.Add(new TouchMapDisplayInfo { Id = "x", MonitorInterfacePath = @"\\?\DISPLAY#DEL41B7#5&abc#{e6f07b5f}" });
        tracker.Observe(snapshot, T0);
        Assert.Null(tracker.StateFor("y70"));
        Assert.False(tracker.HasAttachedPanel());
    }
}
