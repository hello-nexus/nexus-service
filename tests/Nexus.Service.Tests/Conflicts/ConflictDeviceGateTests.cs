using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Conflicts;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lifecycle;
using Nexus.Service.Peripherals.AsiahorseUmbra;
using Nexus.Service.Plugins;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

/// <summary>
/// Dedicated-device vendor apps are only reported and ended while Nexus drives
/// a connected supported device (present + Nexus Control on).
/// </summary>
public class ConflictDeviceGateTests
{
    private sealed class FakeUsbEnumerator : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Devices { get; } = new();
        public List<UsbDeviceEntry> Enumerate() => Devices;
    }

    private static InMemoryConfigStore OnboardedStore(bool endOnLaunch = true)
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.OnboardingCompleted = true;
            s.FeaturesOnboardingCompleted = true;
            s.LightingOnboardingCompleted = true;
            s.Ui.AutoKillConflictsAtStartup = true;
            s.Ui.EndConflictsOnLaunch = endOnLaunch;
            s.Ui.ConflictAutoKillExclusions.Clear();
        });
        return store;
    }

    private static Dictionary<string, List<(int Pid, string? Path)>> Running(string processName, int pid = 420) =>
        new(StringComparer.OrdinalIgnoreCase) { [processName] = new() { (pid, null) } };

    private static (ConflictWatcher Watcher, ConflictStartupShutdown Shutdown, FakeUsbEnumerator Usb, DeviceControlGate Gate, List<string> Killed)
        BuildUmbraRig(InMemoryConfigStore store, Func<Dictionary<string, List<(int Pid, string? Path)>>> processes)
    {
        var usb = new FakeUsbEnumerator();
        var gate = new DeviceControlGate(store);
        var hub = new UmbraHub();
        var manager = new DeviceManager(
            new IDeviceHandler[] { new AsiahorseUmbraHandler(hub) },
            usb,
            new PluginProviderRegistry(),
            gate);
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            h => manager.IsDisplayInUse(h),
            processes,
            h => manager.IsHandlerInUse(h),
            ConflictWatcherPillarTests.TrustAll)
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
        return (watcher, shutdown, usb, gate, killed);
    }

    [Fact]
    public void UmbraV2PresentAndControlOn_IsReportedAndEndedOnStartupAndLaunch()
    {
        var store = OnboardedStore();
        var pid = 100;
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light", pid));
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductId });

        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { "asiahorse-umbra" }, killed);

        // Relaunch under a new pid is ended on the end-on-launch path.
        pid = 200;
        watcher.PillarsChanged();
        shutdown.EndOnLaunchTick();
        Assert.Equal(new[] { "asiahorse-umbra", "asiahorse-umbra" }, killed);
    }

    [Fact]
    public void UmbraAbsentOrUnsupportedHardware_IsNotReportedAndNotEnded()
    {
        var store = OnboardedStore();
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light"));
        // Different USB device (for example an unsupported UMBRA V1) does not match V2 VID/PID.
        usb.Devices.Add(new UsbDeviceEntry { VendorId = 0x1A86, ProductId = 0x1234 });

        Assert.Empty(watcher.GetConflicts());
        Assert.True(watcher.IsAppRunning("asiahorse-umbra"));

        shutdown.EndRunningApps(sweep: true);
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);
    }

    [Fact]
    public void UmbraV2PresentWithNexusControlOff_IsNotReportedAndNotEnded()
    {
        var store = OnboardedStore();
        var (watcher, shutdown, usb, gate, killed) = BuildUmbraRig(store, () => Running("Sync_light"));
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductId });
        gate.SetEnabled("asiahorse-umbra", false);
        // Even if the user manually un-whitelists the app, Nexus Control is still off.
        store.Update(s => s.Ui.ConflictAutoKillExclusions.Clear());

        Assert.Empty(watcher.GetConflicts());

        shutdown.EndRunningApps(sweep: true);
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);
    }

    [Fact]
    public void UmbraV2ArrivingAfterStartup_EndsAppAtNextEndOpportunity()
    {
        var store = OnboardedStore();
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light"));

        // Startup sweep with no hub leaves the app running and does not mark its pid as attempted.
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(watcher.GetConflicts());
        Assert.Empty(killed);

        // Hub is plugged in later; the next end opportunity ends the already-running app.
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductId });
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndOnLaunchTick();
        Assert.Equal(new[] { "asiahorse-umbra" }, killed);
    }

    [Theory]
    [InlineData("asiahorse-umbra", "Sync_light", "asiahorse-umbra")]
    [InlineData("nzxt-kraken", "NZXT Kraken", "nzxt-kraken")]
    [InlineData("tryx-kanali", "Kanali", "tryx")]
    [InlineData("zmatrices", "ZMatrices", "zmatrices-lcd")]
    [InlineData("zmatrices", "ZMatrices", "zmatrices-max-e87")]
    [InlineData("deepcool", "DeepCool", "deepcool-mystique")]
    [InlineData("elgato-stream-deck", "StreamDeck", "streamdeck")]
    public void EveryDeviceGatedApp_IsIgnoredUntilDrivenAndEndedOnceDeviceArrives(string appId, string processName, string handlerId)
    {
        var store = OnboardedStore();
        var inUse = false;
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            h => inUse && string.Equals(h, handlerId, StringComparison.OrdinalIgnoreCase),
            () => Running(processName),
            h => inUse && string.Equals(h, handlerId, StringComparison.OrdinalIgnoreCase),
            ConflictWatcherPillarTests.TrustAll)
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

        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(watcher.GetConflicts());
        Assert.Empty(killed);

        inUse = true;
        Assert.Equal(new[] { appId }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndOnLaunchTick();
        Assert.Equal(new[] { appId }, killed);
    }

    [Theory]
    [InlineData("signalrgb", "SignalRgb")]
    [InlineData("armoury-crate", "ArmouryCrate")]
    [InlineData("hyte-nexus-2", "HYTE Nexus")]
    public void PillarAndAlwaysEndedApps_AreStillEndedWithNoHandlerInUse(string appId, string processName)
    {
        var store = OnboardedStore();
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            _ => false,
            () => Running(processName),
            _ => false,
            ConflictWatcherPillarTests.TrustAll)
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

        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { appId }, watcher.GetConflicts().Select(c => c.Id));
        Assert.Equal(new[] { appId }, killed);
    }
}
