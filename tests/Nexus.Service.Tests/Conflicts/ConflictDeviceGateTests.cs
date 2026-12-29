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
/// Dedicated-device vendor apps are reported whenever a supported device is
/// present (so the device page can prompt to close them before enabling Nexus
/// Control), and ended automatically only when a supported device is present
/// and Nexus Control is on for it.
/// </summary>
public class ConflictDeviceGateTests
{
    private sealed class FakeUsbEnumerator : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Devices { get; } = new();
        public List<UsbDeviceEntry> Enumerate() => Devices;
    }

    private static InMemoryConfigStore OnboardedStore(bool endOnLaunch = false)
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
            ConflictWatcherPillarTests.TrustAll,
            null,
            h => manager.IsHandlerPresent(h))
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

    [Theory]
    [InlineData(UmbraProtocol.ProductIdV2)]
    [InlineData(UmbraProtocol.ProductIdV1)]
    public void UmbraPresentAndControlOn_IsReportedAndEndedOnStartupAndLaunch(int productId)
    {
        var store = OnboardedStore(endOnLaunch: true);
        var pid = 100;
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light", pid));
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = productId });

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
    public void UmbraAbsentOrUnsupportedHardware_IsNotReportedAndNotEnded_ButStaysInDiagnostics()
    {
        var store = OnboardedStore(endOnLaunch: true);
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light"));
        // Different USB device does not match any supported Umbra VID/PID.
        usb.Devices.Add(new UsbDeviceEntry { VendorId = 0x1A86, ProductId = 0x1234 });

        Assert.Empty(watcher.GetConflicts());
        Assert.True(watcher.IsAppRunning("asiahorse-umbra"));
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetAllRunning().Select(c => c.Id));

        shutdown.EndRunningApps(sweep: true);
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);
    }

    [Theory]
    [InlineData(UmbraProtocol.ProductIdV2)]
    [InlineData(UmbraProtocol.ProductIdV1)]
    public void UmbraPresentWithNexusControlOff_IsReportedForPrompt_ButNotEnded(int productId)
    {
        var store = OnboardedStore(endOnLaunch: true);
        var (watcher, shutdown, usb, gate, killed) = BuildUmbraRig(store, () => Running("Sync_light"));
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = productId });
        gate.SetEnabled("asiahorse-umbra", false);
        // Even if the user manually un-whitelists the app, Nexus Control is still off.
        store.Update(s => s.Ui.ConflictAutoKillExclusions.Clear());

        // Reported so the device page's "close the app first" prompt sees it when enabling Nexus Control.
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndRunningApps(sweep: true);
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);
    }

    [Fact]
    public void WhitelistedAppPausedByVendorAppControlPause_RemainsVisibleWhenDeviceIsPresent()
    {
        var store = OnboardedStore(endOnLaunch: false);
        store.Update(s => s.Ui.ConflictAutoKillExclusions.Add("asiahorse-umbra"));
        var (watcher, shutdown, usb, gate, killed) = BuildUmbraRig(store, () => Running("Sync_light"));
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductIdV2 });
        var pause = new VendorAppControlPause(gate, watcher, store);
        pause.Refresh();

        Assert.False(gate.IsEnabled("asiahorse-umbra"));
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(killed);
    }

    [Fact]
    public void UmbraV2ArrivingMidSession_UnderDefaultSettings_DoesNotEndOutsideAnExistingEndWindow()
    {
        // Default settings: startup shutdown on, end-on-launch off.
        var store = OnboardedStore(endOnLaunch: false);
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light"));

        // Startup sweep with no hub leaves the app running.
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(watcher.GetConflicts());
        Assert.Empty(killed);

        // Hub arrives mid-session outside any launch window: reported, but not ended under default settings.
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductIdV2 });
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);

        // At the next existing launch window (start or logon), the driven hub causes the app to be ended.
        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { "asiahorse-umbra" }, killed);
    }

    [Fact]
    public void UmbraV2ArrivingLater_WithEndOnLaunchEnabled_EndsAppAtNextEndOnLaunchTick()
    {
        var store = OnboardedStore(endOnLaunch: true);
        var (watcher, shutdown, usb, _, killed) = BuildUmbraRig(store, () => Running("Sync_light"));

        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(killed);

        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductIdV2 });
        Assert.Equal(new[] { "asiahorse-umbra" }, watcher.GetConflicts().Select(c => c.Id));

        shutdown.EndOnLaunchTick();
        Assert.Equal(new[] { "asiahorse-umbra" }, killed);
    }

    [Fact]
    public void LaunchNotifier_DoesNotSilenceGatedAppThatShutdownWillNotEnd()
    {
        var store = OnboardedStore(endOnLaunch: true);
        var processes = new Dictionary<string, List<(int Pid, string? Path)>>(StringComparer.OrdinalIgnoreCase);
        var (watcher, shutdown, usb, gate, killed) = BuildUmbraRig(store, () => processes);
        usb.Devices.Add(new UsbDeviceEntry { VendorId = UmbraProtocol.VendorId, ProductId = UmbraProtocol.ProductIdV2 });
        gate.SetEnabled("asiahorse-umbra", false);
        store.Update(s => s.Ui.ConflictAutoKillExclusions.Clear());

        var notifier = new ConflictLaunchNotifier(watcher, store, shutdown);
        var launched = new List<string>();
        notifier.AppLaunched += a => launched.Add(a.Id);

        notifier.Tick(0);
        processes["Sync_light"] = new() { (100, null) };
        watcher.PillarsChanged();
        shutdown.EndOnLaunchTick();
        notifier.Tick(6_000);

        Assert.Empty(killed);
        Assert.Equal(new[] { "asiahorse-umbra" }, launched);
    }

    [Theory]
    [InlineData("asiahorse-umbra", "Sync_light", "asiahorse-umbra")]
    [InlineData("nzxt-kraken", "NZXT Kraken", "nzxt-kraken")]
    [InlineData("tryx-kanali", "Kanali", "tryx")]
    [InlineData("zmatrices", "ZMatrices", "zmatrices-lcd")]
    [InlineData("zmatrices", "ZMatrices", "zmatrices-max-e87")]
    [InlineData("zmatrices", "ZMatrices", "lmk100")]
    [InlineData("zmatrices", "ZMatrices", "arc")]
    [InlineData("deepcool", "DeepCool", "deepcool-mystique")]
    [InlineData("elgato-stream-deck", "StreamDeck", "streamdeck")]
    public void EveryDeviceGatedApp_ReportsWhenPresentAndEndsOnlyWhenDrivenAtExistingEndMoments(
        string appId, string processName, string handlerId)
    {
        var store = OnboardedStore(endOnLaunch: false);
        var present = false;
        var inUse = false;
        // Separate fakes so a wrong Handlers id cannot hide behind DisplayHandlers.
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            displayInUse: _ => false,
            () => Running(processName),
            handlerInUse: h => inUse && string.Equals(h, handlerId, StringComparison.OrdinalIgnoreCase),
            ConflictWatcherPillarTests.TrustAll,
            dynamicLighting: null,
            handlerPresent: h => present && string.Equals(h, handlerId, StringComparison.OrdinalIgnoreCase))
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

        // Device absent: not reported, not ended.
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(watcher.GetConflicts());
        Assert.Empty(killed);

        // Device present with Nexus Control off: reported for the device-page prompt, not ended.
        present = true;
        Assert.Equal(new[] { appId }, watcher.GetConflicts().Select(c => c.Id));
        shutdown.EndRunningApps(sweep: true);
        Assert.Empty(killed);

        // Device becomes driven mid-session under default settings: not ended outside an existing end moment.
        inUse = true;
        shutdown.EndOnLaunchTick();
        Assert.Empty(killed);

        // At the next existing end moment (launch window or end-on-launch enabled), it is ended.
        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { appId }, killed);
    }

    [Theory]
    [InlineData("signalrgb", "SignalRgb")]
    [InlineData("armoury-crate", "ArmouryCrate")]
    [InlineData("hyte-nexus-2", "HYTE Nexus")]
    public void PillarAndAlwaysEndedApps_AreStillEndedWithNoHandlerInUse(string appId, string processName)
    {
        var store = OnboardedStore(endOnLaunch: false);
        var watcher = new ConflictWatcher(
            new MultiplexHub(),
            null,
            new FeatureGates(store),
            displayInUse: _ => false,
            () => Running(processName),
            handlerInUse: _ => false,
            ConflictWatcherPillarTests.TrustAll,
            dynamicLighting: null,
            handlerPresent: _ => false)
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
