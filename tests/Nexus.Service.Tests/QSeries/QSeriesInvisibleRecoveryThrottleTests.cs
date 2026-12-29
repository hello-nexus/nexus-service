using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

/// <summary>
/// A service start that finds the panel already misbound reaches the USB-reset
/// recovery through the devnode's own serial. With interface nodes enumerated
/// before the device node, that serial is the device node's, and every throttle
/// on the reset still holds.
/// </summary>
public class QSeriesInvisibleRecoveryThrottleTests
{
    private const string Serial = QSeriesWatcherRig.Serial;
    private const string InstanceId = @"USB\VID_0E8D&PID_201C\" + Serial;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    /// <summary>Interface nodes first, sharing the device's product string, as the enumerator sees them.</summary>
    private static UsbDeviceEntry[] InterfaceFirst(string serial = Serial)
    {
        var result = new List<UsbDeviceEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in new[]
        {
            @"USB\VID_0E8D&PID_201C&MI_00\9&3282fb6a&2&0000",
            @"USB\VID_0E8D&PID_201C\" + serial,
            @"USB\VID_0E8D&PID_201C&MI_01\9&3282fb6a&2&0001",
        })
        {
            UsbDeviceEntryBuilder.Append(result, seen, id, "HYTE Q60 Display", "", "", "", "", "");
        }
        return result.ToArray();
    }

    private sealed class Recorder
    {
        public readonly List<(TimeSpan At, string Serial)> Lookups = new();
        public readonly List<TimeSpan> Resets = new();
    }

    private static (QSeriesWatcherRig Rig, Recorder Log) NewRig(UsbDeviceEntry[] usb, bool devnodeFound = true)
    {
        var log = new Recorder();
        QSeriesWatcherRig? rig = null;
        rig = new QSeriesWatcherRig(
            usb,
            findUsbInstanceId: serial =>
            {
                log.Lookups.Add((TimeSpan.FromMilliseconds(rig!.Clock.MonotonicMs), serial));
                return devnodeFound ? InstanceId : null;
            },
            resetPanelUsb: _ =>
            {
                log.Resets.Add(TimeSpan.FromMilliseconds(rig!.Clock.MonotonicMs));
                return true;
            });
        return (rig, log);
    }

    private static void RunFor(QSeriesWatcherRig rig, TimeSpan duration, bool force = false)
    {
        for (var t = TimeSpan.Zero; t <= duration; t += Tick)
        {
            rig.Watcher.TryRecoverInvisibleQSeries(new HashSet<string>(), force);
            rig.Clock.Advance(Tick);
        }
    }

    [Fact]
    public void Interface_first_order_hands_recovery_the_device_node_serial()
    {
        var entry = Assert.Single(InterfaceFirst());
        Assert.Equal(Serial, entry.Serial);
        Assert.True(QSeriesPortWatcher.IsQSeriesUsbEntry(entry));

        var (rig, log) = NewRig(InterfaceFirst());
        RunFor(rig, TimeSpan.FromMinutes(3));

        Assert.NotEmpty(log.Resets);
        Assert.All(log.Lookups, l => Assert.Equal(Serial, l.Serial));
    }

    [Fact]
    public void Resets_follow_the_cycle_backoff()
    {
        var (rig, log) = NewRig(InterfaceFirst());
        RunFor(rig, TimeSpan.FromMinutes(20));

        Assert.True(log.Resets.Count >= 3, $"resets: {log.Resets.Count}");
        for (var i = 1; i < log.Resets.Count; i++)
        {
            Assert.True(
                log.Resets[i] - log.Resets[i - 1] >= QSeriesCycleBackoff.DelayAfter(i),
                $"reset {i + 1} came {(log.Resets[i] - log.Resets[i - 1]).TotalSeconds}s after the previous one");
        }
    }

    [Fact]
    public void A_missing_devnode_is_looked_up_once_per_recovery_window()
    {
        var (rig, log) = NewRig(InterfaceFirst(), devnodeFound: false);
        RunFor(rig, TimeSpan.FromMinutes(10));

        Assert.Empty(log.Resets);
        Assert.True(log.Lookups.Count is > 0 and <= 7, $"lookups: {log.Lookups.Count}");
        for (var i = 1; i < log.Lookups.Count; i++)
        {
            Assert.True(log.Lookups[i].At - log.Lookups[i - 1].At >= TimeSpan.FromSeconds(90));
        }
    }

    [Fact]
    public void Two_serials_on_one_devnode_reset_it_once()
    {
        // Both serials resolve to the same devnode; the per-devnode cooldown keeps it to one reset.
        var usb = InterfaceFirst().Concat(InterfaceFirst("TESTPANEL0002")).ToArray();
        Assert.Equal(2, usb.Length);
        var (rig, log) = NewRig(usb);
        RunFor(rig, TimeSpan.FromSeconds(100));

        Assert.Single(log.Resets);
        Assert.Contains(log.Lookups, l => l.Serial == "TESTPANEL0002");
    }

    [Fact]
    public void An_unauthorized_panel_gets_two_automatic_resets_and_a_repair_still_runs()
    {
        var (rig, log) = NewRig(InterfaceFirst());
        rig.Watcher.UnauthorizedSerialForTest = Serial;
        RunFor(rig, TimeSpan.FromHours(2));

        Assert.Equal(QSeriesPortWatcher.MaxUnauthorizedResets, log.Resets.Count);

        RunFor(rig, TimeSpan.Zero, force: true);
        Assert.Equal(QSeriesPortWatcher.MaxUnauthorizedResets + 1, log.Resets.Count);
    }

    [Fact]
    public async Task No_reset_lands_inside_our_own_reboot_settle()
    {
        var (rig, log) = NewRig(InterfaceFirst());
        await rig.SightAsync();
        rig.Watcher.NoteRecordMissing("rec-1");
        rig.Clock.Advance(QSeriesPortWatcher.RecordMissingGrace + TimeSpan.FromSeconds(1));
        await rig.StaleSessionPassAsync();
        Assert.Equal(1, rig.Adb.Reboots);
        var rebootedAt = TimeSpan.FromMilliseconds(rig.Clock.MonotonicMs);

        RunFor(rig, TimeSpan.FromMinutes(4));

        var first = Assert.Single(log.Resets.Take(1));
        Assert.True(first - rebootedAt >= QSeriesPortWatcher.QshellRebootCooldown, $"reset {(first - rebootedAt).TotalSeconds}s after the reboot");
    }
}
