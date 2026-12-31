using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient.Models;
using Nexus.Service.Common.ExternalTools;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.QSeries;
using Xunit;
using Verdict = Nexus.Service.QSeries.QSeriesPortWatcher.AdbServerRestartVerdict;

namespace Nexus.Service.Tests.QSeries;

/// <summary>
/// Linux adb-blind recovery: a Q-series panel on USB that adb lists nowhere
/// gets a bounded, spaced number of adb server restarts, and nothing else does.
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

    private static DeviceData OnlinePanel => Row(PanelSerial, DeviceState.Online, "HYTE_Q60_Display");

    private static readonly HashSet<string> NoneKnown = new(StringComparer.Ordinal);

    private sealed class MutableUsb : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Entries = new();
        public List<UsbDeviceEntry> Enumerate() => Entries.ToList();
    }

    private sealed class Target : IAdbDeviceTarget
    {
        public string Serial => PanelSerial;
        public string Package => "com.hellonexus.qshell";
        public Task<string> ShellAsync(string command, CancellationToken ct) => Task.FromResult("");
        public bool InstallInProgress { get; set; }
    }

    // ── pure decision ────────────────────────────────────────────────────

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
    public void No_hyte_devnode_is_not_blind()
    {
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [Preloader], NoneKnown));
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [MediaTekPhone], NoneKnown));
        Assert.False(QSeriesPortWatcher.IsAdbBlindQSeries([], [], NoneKnown));
    }

    [Fact]
    public void Decision_waits_out_the_threshold_then_restarts()
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, false, TimeSpan.FromSeconds(80), TimeSpan.Zero, 0, false));
        Assert.Equal(Verdict.Restart, QSeriesPortWatcher.DecideAdbServerRestart(true, false, TimeSpan.FromSeconds(90), TimeSpan.Zero, 0, false));
        Assert.Equal(Verdict.None, QSeriesPortWatcher.DecideAdbServerRestart(false, false, TimeSpan.FromHours(1), TimeSpan.Zero, 0, true));
    }

    [Fact]
    public void A_hold_stops_even_a_repair()
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, true, TimeSpan.FromHours(1), TimeSpan.Zero, 0, true));
    }

    [Fact]
    public void Decision_honors_backoff_and_cap_and_a_repair_skips_both()
    {
        Assert.Equal(Verdict.Hold, QSeriesPortWatcher.DecideAdbServerRestart(true, false, TimeSpan.FromHours(1), TimeSpan.FromSeconds(30), 1, false));
        Assert.Equal(Verdict.Capped, QSeriesPortWatcher.DecideAdbServerRestart(
            true, false, TimeSpan.FromHours(1), TimeSpan.Zero, QSeriesPortWatcher.MaxAdbServerRestarts, false));
        Assert.Equal(Verdict.Restart, QSeriesPortWatcher.DecideAdbServerRestart(
            true, false, TimeSpan.Zero, TimeSpan.FromMinutes(5), QSeriesPortWatcher.MaxAdbServerRestarts, true));
    }

    // ── watcher-driven ───────────────────────────────────────────────────

    private sealed class Harness
    {
        public required QSeriesWatcherRig Rig;
        public required MutableUsb Usb;
        public readonly List<TimeSpan> Restarts = new();
        public List<DeviceData> Adb = new();

        public QSeriesPortWatcher Watcher => Rig.Watcher;

        public TimeSpan Now => TimeSpan.FromMilliseconds(Rig.Clock.MonotonicMs);

        public async Task RunFor(TimeSpan duration, bool force = false)
        {
            for (var t = TimeSpan.Zero; t < duration; t += Tick)
            {
                var online = Adb.Where(d => d.State == DeviceState.Online && d.Serial == PanelSerial).Select(d => d.Serial).ToHashSet();
                await Watcher.TryRestartBlindAdbServerAsync(Adb, online, force, CancellationToken.None);
                Rig.Clock.Advance(Tick);
            }
        }
    }

    private static Harness NewHarness(FlashGate? flash = null, IAdbDeviceRegistry? registry = null, params UsbDeviceEntry[] usb)
    {
        var mutable = new MutableUsb { Entries = (usb.Length == 0 ? [Panel201D] : usb).ToList() };
        Harness? h = null;
        var rig = new QSeriesWatcherRig(
            restartAdbServer: () =>
            {
                h!.Restarts.Add(h.Now);
                return true;
            },
            usbEnumerator: mutable, flashGate: flash, deviceRegistry: registry);
        h = new Harness { Rig = rig, Usb = mutable };
        rig.Adb.Devices = () => h.Adb.ToList();
        return h;
    }

    [Fact]
    public async Task A_sustained_blind_spell_gets_backed_off_restarts_up_to_the_cap()
    {
        var h = NewHarness();
        var start = h.Now;
        await h.RunFor(TimeSpan.FromMinutes(60));

        Assert.Equal(QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
        Assert.True(h.Restarts[0] - start >= TimeSpan.FromSeconds(90));
        for (var i = 1; i < h.Restarts.Count; i++)
        {
            Assert.True(h.Restarts[i] - h.Restarts[i - 1] >= QSeriesCycleBackoff.DelayAfter(i));
        }
    }

    [Fact]
    public async Task A_short_blind_spell_like_cold_boot_does_nothing()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromSeconds(70));
        h.Adb = [OnlinePanel];
        await h.RunFor(Tick);
        h.Adb = [];
        await h.RunFor(TimeSpan.FromSeconds(70));

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task A_panel_that_flaps_online_after_each_restart_cannot_loop()
    {
        var h = NewHarness();
        for (var cycle = 0; cycle < 20; cycle++)
        {
            await h.RunFor(TimeSpan.FromMinutes(5));
            h.Adb = [OnlinePanel];
            await h.RunFor(TimeSpan.FromMinutes(1));
            h.Adb = [];
        }

        Assert.Equal(QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Fact]
    public async Task A_healthy_online_period_rearms_the_budget()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromMinutes(60));
        h.Adb = [OnlinePanel];
        await h.RunFor(QSeriesCycleBackoff.HealthyReset + Tick + Tick);
        h.Adb = [];
        await h.RunFor(TimeSpan.FromMinutes(60));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Fact]
    public async Task A_host_resume_rearms_the_budget()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromMinutes(60));
        h.Watcher.MarkHostResumed();
        await h.RunFor(TimeSpan.FromMinutes(60));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Fact]
    public async Task A_panel_detach_rearms_the_budget()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromMinutes(60));
        h.Usb.Entries = [];
        await h.RunFor(QSeriesCycleBackoff.GoneConfirm + Tick);
        h.Usb.Entries = [Panel201D];
        await h.RunFor(TimeSpan.FromMinutes(60));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Fact]
    public async Task A_full_unplug_through_the_tick_rearms_the_budget()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromMinutes(60));
        h.Usb.Entries = [];
        for (var t = TimeSpan.Zero; t <= QSeriesCycleBackoff.GoneConfirm; t += Tick)
        {
            await h.Watcher.TickAsync(CancellationToken.None);
            h.Rig.Clock.Advance(Tick);
        }
        h.Usb.Entries = [Panel201D];
        await h.RunFor(TimeSpan.FromMinutes(60));

        Assert.Equal(2 * QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Fact]
    public async Task A_usb_flap_shorter_than_the_debounce_keeps_the_cap()
    {
        var h = NewHarness();
        await h.RunFor(TimeSpan.FromMinutes(60));
        for (var flap = 0; flap < 10; flap++)
        {
            h.Usb.Entries = [];
            await h.RunFor(Tick);
            await h.Watcher.TickAsync(CancellationToken.None);
            h.Rig.Clock.Advance(Tick);
            h.Usb.Entries = [Panel201D];
            await h.RunFor(TimeSpan.FromMinutes(5));
        }

        Assert.Equal(QSeriesPortWatcher.MaxAdbServerRestarts, h.Restarts.Count);
    }

    [Theory]
    [InlineData(DeviceState.Online)]
    [InlineData(DeviceState.Recovery)]
    [InlineData(DeviceState.Sideload)]
    [InlineData(DeviceState.Authorizing)]
    [InlineData(DeviceState.Unauthorized)]
    [InlineData(DeviceState.Offline)]
    [InlineData(DeviceState.Host)]
    public async Task Another_adb_row_in_any_state_blocks_every_restart_and_repair(DeviceState state)
    {
        var h = NewHarness();
        h.Adb = [Row("PHONE01", state)];
        await h.RunFor(TimeSpan.FromMinutes(30));
        await h.RunFor(Tick, force: true);

        Assert.Empty(h.Restarts);
        Assert.Equal(QSeriesPortWatcher.AdbBlindHeld, h.Watcher.AdbBlindStateForTest);
    }

    [Fact]
    public async Task A_panel_adb_lists_offline_is_left_alone()
    {
        var h = NewHarness();
        h.Adb = [Row(PanelSerial, DeviceState.Offline)];
        await h.RunFor(TimeSpan.FromMinutes(30));

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task Preloader_mode_is_left_alone()
    {
        var h = NewHarness(usb: Preloader);
        await h.RunFor(TimeSpan.FromMinutes(30));

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task A_flash_holds_every_restart()
    {
        var flash = new FlashGate();
        Assert.True(flash.TryAcquire(out _));
        var h = NewHarness(flash: flash);
        await h.RunFor(TimeSpan.FromMinutes(30));
        await h.RunFor(Tick, force: true);

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task An_install_holds_every_restart()
    {
        var registry = new AdbDeviceRegistry();
        registry.Register(new Target { InstallInProgress = true });
        var h = NewHarness(registry: registry);
        await h.RunFor(TimeSpan.FromMinutes(30));

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task Our_own_panel_reboot_settling_holds_the_restart()
    {
        var h = NewHarness();
        h.Watcher.NoteQshellRebootForTest(PanelSerial);
        var rebootAt = h.Now;
        await h.RunFor(TimeSpan.FromMinutes(30));

        Assert.NotEmpty(h.Restarts);
        Assert.True(QSeriesPortWatcher.RebootSettleRemaining(rebootAt, h.Restarts[0]) is null);
    }

    [Fact]
    public async Task A_device_appearing_after_the_tick_list_was_read_skips_the_restart()
    {
        var h = NewHarness();
        var tickList = new List<DeviceData>();
        h.Rig.Adb.Devices = () => [Row("10.0.0.5:5555", DeviceState.Online, "HYTE_Q60_Display")];
        for (var t = TimeSpan.Zero; t < TimeSpan.FromMinutes(30); t += Tick)
        {
            await h.Watcher.TryRestartBlindAdbServerAsync(tickList, new HashSet<string>(), false, CancellationToken.None);
            h.Rig.Clock.Advance(Tick);
        }

        Assert.Empty(h.Restarts);
    }

    [Fact]
    public async Task A_repair_restarts_at_once()
    {
        var h = NewHarness();
        await h.RunFor(Tick, force: true);

        Assert.Single(h.Restarts);
    }

    // ── Repair connection gate ───────────────────────────────────────────

    [Fact]
    public async Task Linux_repair_is_accepted_only_when_a_restart_can_run()
    {
        var h = NewHarness();
        Assert.Equal(QSeriesPortWatcher.AdbBlindNone, h.Watcher.AdbBlindStateForTest);
        Assert.NotNull(h.Watcher.RequestLinkRepair(isWindows: false, isLinux: true));

        await h.RunFor(Tick);
        Assert.Equal(QSeriesPortWatcher.AdbBlindReady, h.Watcher.AdbBlindStateForTest);
        Assert.Null(h.Watcher.RequestLinkRepair(isWindows: false, isLinux: true));
        Assert.Equal("a repair is already in flight", h.Watcher.RequestLinkRepair(isWindows: false, isLinux: true));
    }

    [Fact]
    public void Linux_repair_rejections_name_the_reason()
    {
        Assert.Null(QSeriesPortWatcher.LinuxLinkRepairRejection(QSeriesPortWatcher.AdbBlindReady));
        Assert.StartsWith("repair held", QSeriesPortWatcher.LinuxLinkRepairRejection(QSeriesPortWatcher.AdbBlindHeld));
        Assert.StartsWith("no repair applies", QSeriesPortWatcher.LinuxLinkRepairRejection(QSeriesPortWatcher.AdbBlindNone));
    }

    [Fact]
    public void Other_hosts_keep_their_repair_gate()
    {
        var h = NewHarness();
        Assert.NotNull(h.Watcher.RequestLinkRepair(isWindows: false, isLinux: false));
        Assert.Null(h.Watcher.RequestLinkRepair(isWindows: true, isLinux: false));
    }
}
