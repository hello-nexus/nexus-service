using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Conflicts;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

public class LConnectServiceDetectionTests
{
    private static Dictionary<string, List<(int Pid, string? Path)>> Running(params (string Name, int Pid)[] procs)
    {
        var index = new Dictionary<string, List<(int Pid, string? Path)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, pid) in procs)
        {
            if (!index.TryGetValue(name, out var list))
            {
                list = new List<(int Pid, string? Path)>();
                index[name] = list;
            }
            list.Add((pid, null));
        }
        return index;
    }

    private static InMemoryConfigStore OnboardedStore(bool lconnectWhitelisted = false)
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.OnboardingCompleted = true;
            s.FeaturesOnboardingCompleted = true;
            s.LightingOnboardingCompleted = true;
            s.Ui.AutoKillConflictsAtStartup = true;
            s.Ui.EndConflictsOnLaunch = true;
            s.Ui.ConflictAutoKillExclusions.Clear();
            if (lconnectWhitelisted)
            {
                s.Ui.ConflictAutoKillExclusions.Add("lian-li-l-connect");
            }
        });
        return store;
    }

    private static (ConflictWatcher Watcher, ConflictStartupShutdown Shutdown, List<string> Killed) BuildRig(
        InMemoryConfigStore store,
        Func<Dictionary<string, List<(int Pid, string? Path)>>> processes,
        Func<string, bool> handlerInUse,
        Func<string, bool>? handlerPresent = null,
        Func<string, bool>? displayInUse = null)
    {
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            displayInUse: displayInUse ?? (_ => false),
            processes,
            handlerInUse: handlerInUse,
            ConflictWatcherPillarTests.TrustAll,
            dynamicLighting: null,
            handlerPresent: handlerPresent ?? handlerInUse)
        {
            HandlerCacheMs = 0,
        };
        var killed = new List<string>();
        var shutdown = new ConflictStartupShutdown(
            store,
            watcher,
            NullLogger<ConflictStartupShutdown>.Instance,
            def => killed.Add(def.Id),
            _ => false);
        return (watcher, shutdown, killed);
    }

    [Fact]
    public void LConnectConflictProcessNamesAreUnchanged()
    {
        var def = ConflictWatcher.FindById("lian-li-l-connect");
        Assert.NotNull(def);
        Assert.Equal(new[] { "L-Connect 3", "L-Connect", "LConnect3", "LConnect" }, def!.ProcessNames);
        Assert.Equal(new[] { "L-Connect-Service", "L-Connect-Service-Watcher" }, def.ServiceProcessNames);
        Assert.True(def.DefaultWhitelisted);
    }

    [Theory]
    [InlineData("L-Connect-Service")]
    [InlineData("L-Connect-Service-Watcher")]
    [InlineData("LConnect3")]
    public void ARunningLConnectProcessIsTheHolderOfALianLiHandler(string running)
    {
        Assert.Equal("lian-li-l-connect", AccessDeniedHolder.Find("lianli-hydroshift2", n => n == running));
    }

    [Fact]
    public void NothingRunningOrAnUnmappedHandlerHasNoHolder()
    {
        Assert.Null(AccessDeniedHolder.Find("lianli-hydroshift2", _ => false));
        Assert.Null(AccessDeniedHolder.Find("not-a-handler", _ => true));
    }

    [Fact]
    public void TheHolderIsLoggedOncePerStateNotPerRetry()
    {
        string? logged = null;
        Assert.True(Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker.ShouldLogHolder(ref logged, "lian-li-l-connect"));
        Assert.False(Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker.ShouldLogHolder(ref logged, "lian-li-l-connect"));
        Assert.True(Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker.ShouldLogHolder(ref logged, null));
        Assert.True(Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker.ShouldLogHolder(ref logged, "lian-li-l-connect"));
    }

    [Theory]
    [InlineData("L-Connect-Service")]
    [InlineData("L-Connect-Service-Watcher")]
    public void LConnectBackgroundService_IsNotFlaggedOrEnded_WhenNoLianLiDeviceIsDriven(string serviceProcess)
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var (watcher, shutdown, killed) = BuildRig(
            store,
            () => Running((serviceProcess, 300)),
            handlerInUse: _ => false,
            handlerPresent: h => h == "lianli-hydroshift2");

        // Even with HydroShift II present (Nexus Control off) and lighting/cooling pillars on,
        // the background service is NOT flagged globally and NOT ended.
        Assert.Empty(watcher.GetConflicts());
        shutdown.EndRunningApps(sweep: true);
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);
    }

    [Theory]
    [InlineData("L-Connect-Service", "lianli-hydroshift2")]
    [InlineData("L-Connect-Service-Watcher", "lianli-hydroshift2")]
    [InlineData("L-Connect-Service", "lianli-hydroshift-lcd")]
    [InlineData("L-Connect-Service", "lianli-wireless")]
    [InlineData("L-Connect-Service", "lianli")]
    public void LConnectBackgroundService_IsFlaggedAndEligibleToEnd_OnlyWhileNexusDrivesACompetingLianLiDevice(
        string serviceProcess, string drivenHandler)
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var driven = false;
        var (watcher, shutdown, killed) = BuildRig(
            store,
            () => Running((serviceProcess, 301)),
            handlerInUse: h => driven && string.Equals(h, drivenHandler, StringComparison.OrdinalIgnoreCase));

        Assert.Empty(watcher.GetConflicts());

        driven = true;
        var conflict = Assert.Single(watcher.GetConflicts());
        Assert.Equal("lian-li-l-connect", conflict.Id);
        Assert.Equal(serviceProcess, conflict.ProcessName);
        Assert.True(conflict.ServiceProcessOnly);
        Assert.True(conflict.DeviceOverlapKnown);

        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { "lian-li-l-connect" }, killed);
    }

    [Theory]
    [InlineData("L-Connect-Service")]
    [InlineData("L-Connect-Service-Watcher")]
    public void LConnectBackgroundService_WithDefaultWhitelist_DoesNotPauseChosenOnLianLiHandlers(string serviceProcess)
    {
        // Default whitelist state: lian-li-l-connect is in ConflictAutoKillExclusions.
        var store = OnboardedStore(lconnectWhitelisted: true);
        store.Update(s => s.Devices.NexusControlEnabled.Add("lianli-hydroshift2"));
        var gate = new DeviceControlGate(store);
        var (watcher, _, _) = BuildRig(
            store,
            () => Running((serviceProcess, 401)),
            handlerInUse: h => h == "lianli-hydroshift2");

        Assert.False(watcher.IsAppRunning("lian-li-l-connect"));
        Assert.Empty(watcher.GetAllRunning());

        var pause = new VendorAppControlPause(gate, watcher, store);
        pause.Refresh();

        Assert.True(gate.IsEnabled("lianli-hydroshift2"));
        Assert.Null(gate.PausedByApp("lianli-hydroshift2"));
    }

    [Fact]
    public void LConnectWindowApp_WithDefaultWhitelist_StillPausesChosenOnLianLiHandlers()
    {
        var store = OnboardedStore(lconnectWhitelisted: true);
        store.Update(s => s.Devices.NexusControlEnabled.Add("lianli-hydroshift2"));
        var gate = new DeviceControlGate(store);
        var (watcher, _, _) = BuildRig(
            store,
            () => Running(("L-Connect 3", 402)),
            handlerInUse: h => h == "lianli-hydroshift2");

        Assert.True(watcher.IsAppRunning("lian-li-l-connect"));

        var pause = new VendorAppControlPause(gate, watcher, store);
        pause.Refresh();

        Assert.False(gate.IsEnabled("lianli-hydroshift2"));
        Assert.Equal("lian-li-l-connect", gate.PausedByApp("lianli-hydroshift2"));
    }

    [Fact]
    public async Task DesktopModeExit_FiresWhileOnlyLConnectBackgroundServiceRuns()
    {
        var store = OnboardedStore(lconnectWhitelisted: true);
        var (watcher, _, _) = BuildRig(
            store,
            () => Running(("L-Connect-Service", 403)),
            handlerInUse: h => h == "lianli-hydroshift2-curve");
        // Seed detection so DetectionReady is true.
        _ = watcher.GetConflicts();

        var row = DesktopModeTable.Curved;
        var usb = new DesktopModeUsb(new List<UsbDeviceEntry>
        {
            new() { VendorId = row.DesktopVendorId, ProductId = row.DesktopProductId },
            new() { VendorId = row.CompanionVendorId, ProductId = row.CompanionProductId },
        });
        var hid = new DesktopModeHid(row);
        long now = 0;
        var exit = new DesktopModeExit(
            hid,
            new HardwarePresence(usb),
            () => watcher.DetectionReady ? watcher.IsAppRunning("lian-li-l-connect") : null,
            handler => handler == HydroShift2CurveLcdDriver.Id,
            now: () => now,
            delay: (ms, _) => { now += ms; return Task.CompletedTask; });

        await exit.PollAsync(CancellationToken.None);

        Assert.Equal(1, exit.Attempts);
        Assert.Equal(1, hid.Writes);
    }

    [Fact]
    public void ConflictExitRecovery_IgnoresLConnectBackgroundServiceStopAndRestart()
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var procs = Running(("L-Connect-Service", 404));
        var (watcher, _, _) = BuildRig(
            store,
            () => procs,
            handlerInUse: h => h == "lianli-hydroshift2");
        var recoveries = 0;
        var recovery = new ConflictExitRecovery(watcher, () => true, () => recoveries++);

        // Service running -> stopped -> debounce elapses: must never restart OpenRGB.
        recovery.Tick(1_000);
        procs = Running();
        watcher.PillarsChanged();
        recovery.Tick(2_000);
        recovery.Tick(10_000);
        Assert.Equal(0, recoveries);

        // Window app running -> closed -> debounce elapses: still restarts OpenRGB.
        procs = Running(("L-Connect 3", 405));
        watcher.PillarsChanged();
        recovery.Tick(20_000);
        procs = Running();
        watcher.PillarsChanged();
        recovery.Tick(21_000);
        recovery.Tick(27_000);
        Assert.Equal(1, recoveries);
    }

    [Fact]
    public void LaunchNotifier_FiresWhenLConnectWindowOpensWhileBackgroundServiceWasAlreadyRunning()
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        store.Update(s =>
        {
            s.Ui.EndConflictsOnLaunch = false;
            s.Ui.NotifyConflictLaunches = true;
        });
        var procs = Running(("L-Connect-Service", 410));
        var (watcher, _, _) = BuildRig(
            store,
            () => procs,
            handlerInUse: h => h == "lianli-hydroshift2");
        var notifier = new ConflictLaunchNotifier(watcher, store);
        var launched = new List<string>();
        notifier.AppLaunched += a => launched.Add(a.Id);

        // Baseline while only the background service is running: no launch notice.
        notifier.Tick(0);
        notifier.Tick(6_000);
        Assert.Empty(launched);

        // User opens the L-Connect window while the service was already running: notice must fire.
        procs = Running(("L-Connect-Service", 410), ("L-Connect 3", 411));
        watcher.PillarsChanged();
        notifier.Tick(12_000);
        Assert.Equal(new[] { "lian-li-l-connect" }, launched);
    }

    private sealed class DesktopModeUsb : IUsbEnumerator
    {
        private readonly List<UsbDeviceEntry> _entries;
        public DesktopModeUsb(List<UsbDeviceEntry> entries) => _entries = entries;
        public List<UsbDeviceEntry> Enumerate() => _entries;
    }

    private sealed class DesktopModeHid : IHidEnumerator
    {
        private readonly DesktopModeRow _row;
        public int Writes;

        public DesktopModeHid(DesktopModeRow row) => _row = row;

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) =>
            vendorId == _row.DesktopVendorId && productId == _row.DesktopProductId
                ? new[]
                {
                    new HidDeviceInfo
                    {
                        VendorId = vendorId,
                        ProductId = productId,
                        Path = @"\\?\hid#vid_1a86&pid_ad23&mi_01#7&1&0&0000#{4d1e55b2}",
                        UsagePage = (ushort)_row.UsagePage,
                        OutputReportByteLength = _row.ReportLength,
                        InputReportByteLength = _row.ReportLength,
                    },
                }
                : Array.Empty<HidDeviceInfo>();

        public IReadOnlyList<HidDeviceInfo> FindAll() => Array.Empty<HidDeviceInfo>();
        public IHidDevice? Open(string path, bool forInput = false) => new StubHidDevice(this, _row.ReportLength);
    }

    private sealed class StubHidDevice : IHidDevice
    {
        private readonly DesktopModeHid _owner;
        public StubHidDevice(DesktopModeHid owner, int reportLength)
        {
            _owner = owner;
            OutputReportByteLength = reportLength;
            InputReportByteLength = reportLength;
        }
        public string Path => @"\\?\hid#vid_1a86&pid_ad23&mi_01#7&1&0&0000#{4d1e55b2}";
        public int VendorId => DesktopModeTable.Curved.DesktopVendorId;
        public int ProductId => DesktopModeTable.Curved.DesktopProductId;
        public string? Serial => null;
        public int UsagePage => DesktopModeTable.Curved.UsagePage;
        public int Usage => 0;
        public int OutputReportByteLength { get; }
        public int InputReportByteLength { get; }
        public bool Write(ReadOnlySpan<byte> report) { _owner.Writes++; return true; }
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }

    [Fact]
    public void LConnectBackgroundService_IsNotFlagged_WhenDrivingAnUnrelatedVendorDevice()
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var (watcher, shutdown, killed) = BuildRig(
            store,
            () => Running(("L-Connect-Service", 302)),
            handlerInUse: h => h == "corsair" || h == "asiahorse-umbra");

        Assert.Empty(watcher.GetConflicts());
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(killed);
    }

    [Fact]
    public void LConnectWindowApp_TakesPriorityOverBackgroundService_AndKeepsExistingBehavior()
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var (watcher, _, _) = BuildRig(
            store,
            () => Running(("L-Connect-Service", 100), ("L-Connect 3", 500)),
            handlerInUse: _ => false);

        // Window app competes on the lighting pillar even with no handler driven, and wins over the lower-pid service.
        var conflict = Assert.Single(watcher.GetConflicts());
        Assert.Equal("lian-li-l-connect", conflict.Id);
        Assert.Equal("L-Connect 3", conflict.ProcessName);
        Assert.Equal(500, conflict.Pid);
    }

    [Fact]
    public void UsersWithoutLConnect_SeeNoConflicts_AndOtherLianLiDevicesStayDefaultOff()
    {
        var store = OnboardedStore(lconnectWhitelisted: false);
        var (watcher, shutdown, killed) = BuildRig(
            store,
            () => Running(("explorer", 10)),
            handlerInUse: h => h == "lianli-hydroshift2" || h == "lianli-wireless");

        Assert.Empty(watcher.GetConflicts());
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(killed);

        // Other Lian Li handlers keep their default-off and lian-li-l-connect mapping unchanged.
        foreach (var handler in new[] { "lianli", "lianli-tl", "lianli-wireless", "lianli-flex", "lianli-hydroshift-lcd", "lianli-hydroshift2-curve", "lianli-galahad2-lcd", "strimer" })
        {
            Assert.False(DeviceControlPolicy.DefaultOn(handler));
            Assert.Equal("lian-li-l-connect", DeviceControlPolicy.ConflictAppFor(handler));
        }
    }
}
