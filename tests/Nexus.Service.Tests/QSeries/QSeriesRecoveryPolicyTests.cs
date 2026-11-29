using System;
using AdvancedSharpAdbClient.Models;
using Nexus.Service.Devices;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public class OfflineResetBackoffTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(6, 30)]
    [InlineData(40, 30)]
    public void Delay_doubles_then_caps(int cycles, int expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), QSeriesOfflineResetPolicy.DelayAfter(cycles));
    }

    [Fact]
    public void First_cycle_is_immediate_and_field_cadence_is_throttled()
    {
        Assert.Equal(TimeSpan.Zero, QSeriesOfflineResetPolicy.DelayAfter(0));
        // 11-29 field cadence was a cycle every 2.2 to 8.4 min; by the fourth the gap is 8 min.
        Assert.True(QSeriesOfflineResetPolicy.DelayAfter(3) > TimeSpan.FromMinutes(5));
    }
}

public class UsbSwitchTrackerTests
{
    private const string Panel = "0123456789ABCDEF";
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 0, 36, 16, TimeSpan.Zero);

    private static string Link(int vid, int pid, string serial) =>
        $@"\\?\USB#VID_{vid:X4}&PID_{pid:X4}#{serial}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}";

    [Fact]
    public void Panel_pid_switch_with_quiet_cooler_is_panel_initiated()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out var detail));
        Assert.Contains("201D -> 2005", detail);
    }

    [Fact]
    public void Cooler_event_near_the_switch_means_the_hub_was_disturbed()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(-3));
        t.Observe(false, Link(0x0E8D, 0x201C, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Cooler_event_long_before_the_switch_is_ignored()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0.AddMinutes(-5));
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Same_pid_replug_is_a_reseat()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(2));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Arrival_long_after_removal_is_not_a_switch()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddSeconds(30));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(35), out _));
    }

    [Fact]
    public void Switch_expires_after_the_attribution_window()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(59), out _));
        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(61), out _));
    }

    [Fact]
    public void Other_serial_and_unparseable_links_never_match()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, "OTHERPHONE"), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, "OTHERPHONE"), T0.AddMilliseconds(400));
        t.Observe(true, "garbage", T0);

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(5), out _));
    }

    [Fact]
    public void No_events_means_no_suppression()
    {
        Assert.False(new QSeriesUsbSwitchTracker().TryGetPanelInitiatedSwitch(Panel, T0, out _));
    }
}

public class ClassifyAdbVisibilityTests
{
    private static UsbDeviceEntry Entry() => new() { VendorId = 0x0E8D, ProductId = 0x201D, Name = "HYTE Q60 Display" };

    [Fact]
    public void Names_the_fault_layer()
    {
        var offline = new[] { new DeviceData { Serial = "S", State = DeviceState.Offline } };
        Assert.Contains("protocol", QSeriesPortWatcher.ClassifyAdbVisibility(offline, [Entry()]));
        Assert.Contains("adb blind", QSeriesPortWatcher.ClassifyAdbVisibility([], [Entry()]));
        Assert.Equal("link absent", QSeriesPortWatcher.ClassifyAdbVisibility([], []));
    }
}
