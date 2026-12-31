using System;
using System.Collections.Generic;
using AdvancedSharpAdbClient.Models;
using Nexus.Service.Devices;
using Nexus.Service.QSeries;
using Xunit;
using Verdict = Nexus.Service.QSeries.QSeriesPortWatcher.AdbServerRestartVerdict;

namespace Nexus.Service.Tests.QSeries;

/// <summary>
/// Linux adb-blind recovery: a Q-series panel on USB that adb lists nowhere
/// gets a bounded number of adb server restarts, and nothing else does.
/// </summary>
public class QSeriesAdbBlindServerRestartTests
{
    private const string PanelSerial = "0123456789ABCDEF";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    private static readonly UsbDeviceEntry Panel201D = new()
    {
        VendorId = 0x0E8D, ProductId = 0x201D, Name = "HYTE Q60 Display", Manufacturer = "alps", Serial = PanelSerial,
    };

    private static readonly UsbDeviceEntry Preloader = new()
    {
        VendorId = 0x0E8D, ProductId = 0x2000, Name = "MT65xx Preloader", Manufacturer = "MediaTek",
    };

    private static readonly UsbDeviceEntry MediaTekPhone = new()
    {
        VendorId = 0x0E8D, ProductId = 0x201C, Name = "Android", Manufacturer = "alps", Serial = PanelSerial,
    };

    private static DeviceData Row(string serial, DeviceState state, string model = "") =>
        new() { Serial = serial, State = state, Model = model };

    private static readonly HashSet<string> NoneKnown = new(StringComparer.Ordinal);

    [Fact]
    public void Panel_on_usb_with_an_empty_adb_list_is_blind()
    {
        Assert.True(QSeriesPortWatcher.IsAdbBlindQSeries([], [Panel201D], NoneKnown));
    }

    [Theory]
    [InlineData(DeviceState.Offline)]
    [InlineData(DeviceState.Unauthorized)]
    [InlineData(DeviceState.Online)]
    public void A_listed_panel_row_in_any_state_is_not_blind(DeviceState state)
    {
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([Row(PanelSerial, state)], [Panel201D], NoneKnown));
    }

    [Fact]
    public void A_known_serial_listed_under_another_usb_serial_is_not_blind()
    {
        var known = new HashSet<string>(StringComparer.Ordinal) { "OTHER" };
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([Row("OTHER", DeviceState.Offline)], [Panel201D], known));
    }

    [Fact]
    public void No_hyte_devnode_is_not_blind()
    {
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [Preloader], NoneKnown));
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [MediaTekPhone], NoneKnown));
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [], NoneKnown));
    }

    [Fact]
    public void Decision_waits_out_the_threshold_then_restarts()
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, false, false, TimeSpan.FromSeconds(80), null, 0, false));
        Assert.Equal(Verdict.Restart, QSeriesPortWatcher.DecideAdbServerRestart(true, false, false, TimeSpan.FromSeconds(90), null, 0, false));
    }

    [Fact]
    public void Decision_never_acts_outside_the_blind_state()
    {
        Assert.Equal(Verdict.None, QSeriesPortWatcher.DecideAdbServerRestart(false, false, false, TimeSpan.FromHours(1), null, 0, true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Another_online_device_or_a_busy_panel_holds_even_a_repair(bool anyOnline, bool busy)
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, anyOnline, busy, TimeSpan.FromHours(1), null, 0, true));
    }

    [Fact]
    public void Decision_honors_cooldown_and_cap()
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, false, false, TimeSpan.FromHours(1), TimeSpan.FromSeconds(60), 1, false));
        Assert.Equal(Verdict.Restart, QSeriesPortWatcher.DecideAdbServerRestart(true, false, false, TimeSpan.FromHours(1), TimeSpan.FromMinutes(2), 2, false));
        Assert.Equal(Verdict.Capped, QSeriesPortWatcher.DecideAdbServerRestart(
            true, false, false, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), QSeriesPortWatcher.MaxAdbServerRestarts, false));
    }

    [Fact]
    public void A_repair_skips_threshold_cooldown_and_cap()
    {
        Assert.Equal(Verdict.Restart, QSeriesPortWatcher.DecideAdbServerRestart(
            true, false, false, TimeSpan.Zero, TimeSpan.FromSeconds(5), QSeriesPortWatcher.MaxAdbServerRestarts, true));
    }

    private static (QSeriesWatcherRig Rig, List<TimeSpan> Restarts) NewRig(params UsbDeviceEntry[] usb)
    {
        var restarts = new List<TimeSpan>();
        QSeriesWatcherRig? rig = null;
        rig = new QSeriesWatcherRig(usb, restartAdbServer: () =>
        {
            restarts.Add(TimeSpan.FromMilliseconds(rig!.Clock.MonotonicMs));
            return true;
        });
        return (rig, restarts);
    }

    private static void RunFor(QSeriesWatcherRig rig, TimeSpan duration, IReadOnlyCollection<DeviceData>? adb = null, HashSet<string>? online = null)
    {
        for (var t = TimeSpan.Zero; t < duration; t += Tick)
        {
            rig.Watcher.TryRestartBlindAdbServer(adb ?? [], online ?? new HashSet<string>(), force: false);
            rig.Clock.Advance(Tick);
        }
    }

    [Fact]
    public void A_sustained_blind_spell_gets_spaced_restarts_up_to_the_cap()
    {
        var (rig, restarts) = NewRig(Panel201D);
        var start = TimeSpan.FromMilliseconds(rig.Clock.MonotonicMs);
        RunFor(rig, TimeSpan.FromMinutes(30));

        Assert.Equal(QSeriesPortWatcher.MaxAdbServerRestarts, restarts.Count);
        Assert.True(restarts[0] - start >= TimeSpan.FromSeconds(90));
        for (var i = 1; i < restarts.Count; i++)
        {
            Assert.True(restarts[i] - restarts[i - 1] >= TimeSpan.FromMinutes(2));
        }
    }

    [Fact]
    public void A_short_blind_spell_like_cold_boot_does_nothing()
    {
        var (rig, restarts) = NewRig(Panel201D);
        RunFor(rig, TimeSpan.FromSeconds(70));
        RunFor(rig, Tick, adb: [Row(PanelSerial, DeviceState.Online, "HYTE_Q60_Display")], online: [PanelSerial]);
        RunFor(rig, TimeSpan.FromSeconds(70));

        Assert.Empty(restarts);
    }

    [Fact]
    public void An_online_panel_rearms_the_budget()
    {
        var (rig, restarts) = NewRig(Panel201D);
        RunFor(rig, TimeSpan.FromMinutes(30));
        RunFor(rig, Tick, adb: [Row(PanelSerial, DeviceState.Online, "HYTE_Q60_Display")], online: [PanelSerial]);
        RunFor(rig, TimeSpan.FromMinutes(30));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, restarts.Count);
    }

    [Fact]
    public void A_host_resume_rearms_the_budget()
    {
        var (rig, restarts) = NewRig(Panel201D);
        RunFor(rig, TimeSpan.FromMinutes(30));
        rig.Watcher.OnHostResumed();
        RunFor(rig, TimeSpan.FromMinutes(30));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, restarts.Count);
    }

    [Fact]
    public void Another_online_adb_device_blocks_every_restart()
    {
        var (rig, restarts) = NewRig(Panel201D);
        RunFor(rig, TimeSpan.FromMinutes(30), adb: [Row("PHONE01", DeviceState.Online, "Pixel_8")]);

        Assert.Empty(restarts);
    }

    [Fact]
    public void A_panel_adb_lists_offline_is_left_alone()
    {
        var (rig, restarts) = NewRig(Panel201D);
        RunFor(rig, TimeSpan.FromMinutes(30), adb: [Row(PanelSerial, DeviceState.Offline)]);

        Assert.Empty(restarts);
    }

    [Fact]
    public void Preloader_mode_is_left_alone()
    {
        var (rig, restarts) = NewRig(Preloader);
        RunFor(rig, TimeSpan.FromMinutes(30));

        Assert.Empty(restarts);
    }

    [Fact]
    public void A_repair_restarts_at_once()
    {
        var (rig, restarts) = NewRig(Panel201D);
        rig.Watcher.TryRestartBlindAdbServer([], new HashSet<string>(), force: true);

        Assert.Single(restarts);
    }
}
