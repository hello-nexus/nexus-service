using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Conflicts;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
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
        Assert.True(conflict.DeviceOverlapKnown);

        shutdown.EndRunningApps(sweep: true);
        Assert.Equal(new[] { "lian-li-l-connect" }, killed);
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
