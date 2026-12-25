using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3Lancool217MigrationTests
{
    private const string Mac = "112233445566";
    private static readonly string DeviceId = "lianli-wireless:" + Mac;

    private static void SeedOldTwoFanState(NexusSettings s, string deviceId)
    {
        foreach (var id in new[] { deviceId + ":inner", deviceId + ":outer", deviceId + ":z0" })
        {
            s.Devices.LightingDevicePrefs[id] = new LightingDevicePreference { Brightness = 40 };
            s.Lighting.DeviceLayouts[id] = new DeviceLayout { X = 1 };
            s.Lighting.DevicePins[id] = new DevicePin { Kind = DevicePinKinds.Static, Effect = "fill" };
            s.Lighting.DeviceNames[id] = "renamed";
            s.Lighting.LedColorLocks[id] = new Dictionary<int, string> { [1] = "#ff0000" };
            s.Devices.DisabledLightingDevices.Add(id);
            s.Devices.LightingMaxRates[id] = 30;
        }
        s.Devices.ZonePartitions[deviceId] = new List<ZoneDef> { new() { Name = "a" } };
        s.Devices.DeviceLedOverrides[deviceId] = new List<SegmentLedOverride> { new() { Segment = 1, LedIndex = 30 } };
        s.Devices.DeviceAspectRatios[deviceId] = 2f;
        s.Devices.PortChains[deviceId + ":seg0"] = new List<ChainEntry>();
        s.Devices.LedGroups[deviceId + ":inner"] = new();
        s.Devices.AppliedMappings[deviceId + ":outer"] = new Nexus.Service.Lighting.Mappings.AppliedMappingRef();
        s.Lighting.DeviceGroups.Add(new DeviceGroup { Id = "g", Members = new List<string> { deviceId + ":inner", "keep" } });
        // Unrelated state that must stay.
        s.Devices.LightingDevicePrefs["other:inner"] = new LightingDevicePreference { Brightness = 10 };
        s.Lighting.DevicePins[deviceId + ":lancool217"] = new DevicePin { Kind = DevicePinKinds.Static, Effect = "fill" };
    }

    [Fact]
    public void Old_two_ring_state_is_cleared_and_other_devices_stay()
    {
        var s = new NexusSettings();
        SeedOldTwoFanState(s, DeviceId);
        Assert.True(Slv3Lancool217Migration.Apply(s, Mac));
        foreach (var id in new[] { DeviceId + ":inner", DeviceId + ":outer", DeviceId + ":z0" })
        {
            Assert.False(s.Devices.LightingDevicePrefs.ContainsKey(id));
            Assert.False(s.Lighting.DeviceLayouts.ContainsKey(id));
            Assert.False(s.Lighting.DevicePins.ContainsKey(id));
            Assert.False(s.Lighting.DeviceNames.ContainsKey(id));
            Assert.False(s.Lighting.LedColorLocks.ContainsKey(id));
            Assert.DoesNotContain(id, s.Devices.DisabledLightingDevices);
            Assert.False(s.Devices.LightingMaxRates.ContainsKey(id));
        }
        Assert.False(s.Devices.ZonePartitions.ContainsKey(DeviceId));
        Assert.False(s.Devices.DeviceLedOverrides.ContainsKey(DeviceId));
        Assert.False(s.Devices.DeviceAspectRatios.ContainsKey(DeviceId));
        Assert.False(s.Devices.PortChains.ContainsKey(DeviceId + ":seg0"));
        Assert.False(s.Devices.LedGroups.ContainsKey(DeviceId + ":inner"));
        Assert.False(s.Devices.AppliedMappings.ContainsKey(DeviceId + ":outer"));
        Assert.True(s.Devices.LightingDevicePrefs.ContainsKey("other:inner"));
        Assert.True(s.Lighting.DevicePins.ContainsKey(DeviceId + ":lancool217"));
        Assert.Equal(new[] { "keep" }, s.Lighting.DeviceGroups[0].Members);
        Assert.Equal(new[] { Mac }, s.Devices.LianLiWireless.Lancool217Migrated);
    }

    [Fact]
    public void It_runs_once_per_chain_so_new_state_survives_a_second_pass()
    {
        var s = new NexusSettings();
        SeedOldTwoFanState(s, DeviceId);
        Assert.True(Slv3Lancool217Migration.Apply(s, Mac));
        s.Devices.DeviceLedOverrides[DeviceId] = new List<SegmentLedOverride> { new() { Segment = 0, LedIndex = 90 } };
        Assert.False(Slv3Lancool217Migration.Apply(s, Mac.ToLowerInvariant()));
        Assert.Single(s.Devices.DeviceLedOverrides[DeviceId]);
        Assert.Single(s.Devices.LianLiWireless.Lancool217Migrated);
    }

    [Fact]
    public void Empty_settings_only_gain_the_marker()
    {
        var s = new NexusSettings();
        Assert.True(Slv3Lancool217Migration.Apply(s, Mac));
        Assert.Empty(s.Devices.ZonePartitions);
        Assert.Empty(s.Devices.DeviceLedOverrides);
        Assert.Empty(s.Devices.LightingMaxRates);
    }

    private static (Slv3LightingDeviceProvider Provider, InMemoryConfigStore Store) Rig(int devType, int fansType, bool seed)
    {
        var (hub, net, _) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString(Mac), MasterMac = net.MasterMac, RxType = 3, DevType = (byte)devType, FanCount = 2, FansType = (byte)fansType });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        if (seed)
        {
            store.Update(s => SeedOldTwoFanState(s, DeviceId));
        }
        return (new Slv3LightingDeviceProvider(hub, store, new Np50IdentifyTracker()), store);
    }

    [Fact]
    public void First_sight_of_a_217_chain_migrates_once()
    {
        var (provider, store) = Rig(65, 1, seed: true);
        provider.OnHubStateUpdated();
        provider.OnHubStateUpdated();
        var s = store.Load();
        Assert.Equal(new[] { Mac }, s.Devices.LianLiWireless.Lancool217Migrated);
        Assert.False(s.Devices.ZonePartitions.ContainsKey(DeviceId));
        Assert.False(s.Lighting.DevicePins.ContainsKey(DeviceId + ":inner"));
    }

    [Fact]
    public void A_fresh_install_217_chain_only_gains_the_marker()
    {
        var (provider, store) = Rig(65, 1, seed: false);
        provider.OnHubStateUpdated();
        var s = store.Load();
        Assert.Equal(new[] { Mac }, s.Devices.LianLiWireless.Lancool217Migrated);
        Assert.Empty(s.Devices.ZonePartitions);
        Assert.Empty(s.Devices.DeviceLedOverrides);
    }

    [Theory]
    [InlineData(0, 43)]
    [InlineData(0, 1)]
    [InlineData(3, 0)]
    public void Other_chains_such_as_sl_inf_and_strimer_are_untouched(int devType, int fansType)
    {
        var (provider, store) = Rig(devType, fansType, seed: true);
        provider.OnHubStateUpdated();
        var s = store.Load();
        Assert.Empty(s.Devices.LianLiWireless.Lancool217Migrated);
        Assert.True(s.Lighting.DevicePins.ContainsKey(DeviceId + ":inner"));
        Assert.True(s.Devices.DeviceLedOverrides.ContainsKey(DeviceId) || devType == 0 && fansType == 43);
        Assert.True(s.Devices.LightingDevicePrefs.ContainsKey(DeviceId + ":outer"));
    }
}
