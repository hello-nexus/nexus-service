using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Covers liquidctl --json status parsing (channel pairing, temps) and the
/// control path (right address/channel/duty reach the CLI seam) without a real
/// liquidctl binary.
/// </summary>
public class LinuxLiquidctlProviderTests
{
    private const string KrakenJson = """
    [
      {
        "bus": "hid",
        "address": "/dev/hidraw3",
        "description": "NZXT Kraken X53",
        "status": [
          {"key": "Liquid temperature", "value": 29.9, "unit": "°C"},
          {"key": "Pump speed", "value": 1890, "unit": "rpm"},
          {"key": "Pump duty", "value": 60, "unit": "%"}
        ]
      }
    ]
    """;

    private const string CommanderJson = """
    [
      {
        "bus": "hid",
        "address": "/dev/hidraw5",
        "description": "Corsair Commander Pro",
        "status": [
          {"key": "Fan 1 speed", "value": 800, "unit": "rpm"},
          {"key": "Fan 1 duty", "value": 40, "unit": "%"},
          {"key": "Fan 2 speed", "value": 0, "unit": "rpm"},
          {"key": "Temperature 1", "value": 25.2, "unit": "°C"},
          {"key": "Firmware version", "value": "0.9.212", "unit": ""}
        ]
      }
    ]
    """;

    [Fact]
    public void ParseStatus_Kraken_PumpChannelAndLiquidTemp()
    {
        var devices = LinuxLiquidctlProvider.ParseStatus(KrakenJson);
        var dev = Assert.Single(devices);
        Assert.Equal("/dev/hidraw3", dev.Address);
        Assert.Equal("NZXT Kraken X53", dev.Description);

        var pump = Assert.Single(dev.Channels);
        Assert.Equal("pump", pump.Name);
        Assert.Equal(1890, pump.Rpm);
        Assert.Equal(60, pump.Duty);

        var temp = Assert.Single(dev.Temps);
        Assert.Equal("Liquid temperature", temp.Label);
        Assert.Equal(29.9f, temp.Celsius, 1);
    }

    [Fact]
    public void ParseStatus_Commander_NumberedFansAndIgnoresNonSensorRows()
    {
        var dev = Assert.Single(LinuxLiquidctlProvider.ParseStatus(CommanderJson));
        // fan1 (rpm+duty) and fan2 (rpm only). Firmware string row is ignored.
        Assert.Equal(new[] { "fan1", "fan2" }, dev.Channels.Select(c => c.Name).ToArray());
        var fan1 = dev.Channels[0];
        Assert.Equal(800, fan1.Rpm);
        Assert.Equal(40, fan1.Duty);
        var fan2 = dev.Channels[1];
        Assert.Equal(0, fan2.Rpm);
        Assert.Null(fan2.Duty);
        Assert.Equal("Temperature 1", Assert.Single(dev.Temps).Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void ParseStatus_GarbageOrEmpty_NoDevices(string json)
        => Assert.Empty(LinuxLiquidctlProvider.ParseStatus(json));

    [Fact]
    public void A_channel_with_no_speed_reading_is_marked_rpm_unavailable()
    {
        var p = new LinuxLiquidctlProvider(() => CommanderJson.Replace("""{"key": "Fan 2 speed", "value": 0, "unit": "rpm"},""", """{"key": "Fan 2 duty", "value": 30, "unit": "%"},"""), (_, _, _) => true);

        var channels = p.GetFanChannels();

        Assert.False(channels.Single(c => c.Id.EndsWith(":fan1")).RpmUnavailable);
        var fan2 = channels.Single(c => c.Id.EndsWith(":fan2"));
        Assert.True(fan2.RpmUnavailable);
        Assert.Equal(30, fan2.DutyPercent);
    }

    [Fact]
    public void Fans_of_a_device_a_kernel_hwmon_chip_lists_are_found_through_its_hidraw_node()
    {
        long now = 0;
        var p = new LinuxLiquidctlProvider(() => CommanderJson, (_, _, _) => true, nowMs: () => now);
        var fans = p.GetFanChannels();
        using var sys = new Nexus.Service.Tests.Platform.FakeSysfs();
        sys.Hidraw("hidraw5", "0003:1B1C:0C10.0007");

        Assert.False(p.ListedByHwmon(fans[0].Id, sys.Root));
        sys.Hwmon("hwmon4", "corsaircpro", "0003:1B1C:0C10.0007", fans: false);
        now += LinuxLiquidctlProvider.HwmonCheckMs;
        Assert.False(p.ListedByHwmon(fans[0].Id, sys.Root));

        sys.Hwmon("hwmon5", "corsaircpro", "0003:1B1C:0C10.0007", fans: true);
        // Within the cache window the earlier answer stands.
        now += LinuxLiquidctlProvider.HwmonCheckMs - 1;
        Assert.False(p.ListedByHwmon(fans[0].Id, sys.Root));
        now += 1;
        Assert.All(fans, f => Assert.True(p.ListedByHwmon(f.Id, sys.Root)));
        Assert.False(p.ListedByHwmon("liquidctl:unknown:fan1", sys.Root));
    }

    [Fact]
    public void GetFanChannels_BuildsRouteSafeIdsAndDeviceGrouping()
    {
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => true);
        var ch = Assert.Single(p.GetFanChannels());
        Assert.Equal("liquidctl:dev-hidraw3:pump", ch.Id);
        Assert.DoesNotContain('/', ch.Id); // route-safe
        Assert.Equal("liquidctl:dev-hidraw3", ch.DeviceId);
        Assert.Equal("NZXT Kraken X53", ch.DeviceName);
        Assert.Equal(60, ch.DutyPercent);
        Assert.Equal(1890, ch.Rpm);
    }

    [Theory]
    [InlineData("/dev/hidraw3", 0)]
    [InlineData("/dev/hidraw4", 1)]
    [InlineData(null, 1)]
    public void NativeKrakenOwnsHidraw_HidesOnlyThatNodeEverywhere(string? owned, int expected)
    {
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => true, nativeHidPath: () => owned);
        Assert.Equal(expected, p.GetFanChannels().Count);
        Assert.Equal(expected, p.GetTemperatureSources().Count);
        Assert.Equal(expected, p.GetAll().Count);
    }

    [Fact]
    public void NativeKrakenOwnsHidraw_KeepsOtherLiquidctlDevices()
    {
        var p = new LinuxLiquidctlProvider(() => CommanderJson, (_, _, _) => true, nativeHidPath: () => "/dev/hidraw3");
        Assert.Equal(2, p.GetFanChannels().Count);
    }

    [Fact]
    public void NativeKrakenOwnsHidraw_RefusesWritesToThatAddress()
    {
        string? owned = null;
        var writes = 0;
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => { writes++; return true; }, nativeHidPath: () => owned);
        var id = p.GetFanChannels()[0].Id;
        owned = "/dev/hidraw3";
        p.DriveFanSpeed(id, 50);
        Assert.Equal(0, writes);
        owned = null;
        p.DriveFanSpeed(id, 50);
        Assert.Equal(1, writes);
    }

    [Fact]
    public void SetFanSpeed_SendsAddressChannelDutyToCli()
    {
        var calls = new List<(string addr, string chan, int duty)>();
        var p = new LinuxLiquidctlProvider(() => CommanderJson, (a, c, d) => { calls.Add((a, c, d)); return true; });
        p.GetFanChannels(); // populate the control map

        p.SetFanSpeed("liquidctl:dev-hidraw5:fan1", 75);

        var call = Assert.Single(calls);
        Assert.Equal("/dev/hidraw5", call.addr); // raw address, not the sanitized id
        Assert.Equal("fan1", call.chan);
        Assert.Equal(75, call.duty);
    }

    [Fact]
    public void SetFanSpeed_ClampsAndRebuildsMapOnColdCache()
    {
        var calls = new List<(string addr, string chan, int duty)>();
        // No GetFanChannels() first - Drive must lazily rebuild the control map.
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (a, c, d) => { calls.Add((a, c, d)); return true; });
        p.SetFanSpeed("liquidctl:dev-hidraw3:pump", 250); // clamp to 100
        Assert.Equal(("/dev/hidraw3", "pump", 100), Assert.Single(calls));
    }

    [Fact]
    public void SetFanSpeed_RejectedWrite_DoesNotThrow()
    {
        // liquidctl returns non-zero -> seam returns false. Drive must warn-once
        // and not blow up (it still returns the requested duty per the interface).
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => false);
        Assert.Equal(50, p.SetFanSpeed("liquidctl:dev-hidraw3:pump", 50));
    }

    [Fact]
    public void TemperatureSources_AndReadByIdRoundTrip()
    {
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => true);
        var src = Assert.Single(p.GetTemperatureSources());
        // id keyed by sanitized label, not ordinal - stable across reorders
        Assert.Equal("liquidctl:dev-hidraw3:t:liquid-temperature", src.Id);
        Assert.Equal("Hub", src.Category);
        Assert.Equal(29.9f, p.ReadTemperature(src.Id) ?? -1, 1);
        Assert.Null(p.ReadTemperature("liquidctl:dev-hidraw3:t:nonexistent"));
    }

    [Fact]
    public void IsLiquidctlId_OnlyMatchesPrefix()
    {
        Assert.True(LinuxLiquidctlProvider.IsLiquidctlId("liquidctl:x:fan"));
        Assert.False(LinuxLiquidctlProvider.IsLiquidctlId("nvidia:0"));
        Assert.False(LinuxLiquidctlProvider.IsLiquidctlId(""));
    }

    [Fact]
    public void SetFanSpeed_PersistsManualOverride_DriveDoesNot()
    {
        var store = new InMemoryConfigStore();
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => true, store);

        p.SetFanSpeed("liquidctl:dev-hidraw3:pump", 70);
        Assert.Equal(70, store.Load().Cooling.ManualSpeeds["liquidctl:dev-hidraw3:pump"]);

        // Curve-engine path must not pollute the user-override dict.
        p.DriveFanSpeed("liquidctl:dev-hidraw3:pump", 33);
        Assert.Equal(70, store.Load().Cooling.ManualSpeeds["liquidctl:dev-hidraw3:pump"]);
    }

    [Fact]
    public void SetFanSpeed_RejectedWrite_DoesNotPersist()
    {
        var store = new InMemoryConfigStore();
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => false, store);
        p.SetFanSpeed("liquidctl:dev-hidraw3:pump", 70);
        Assert.Empty(store.Load().Cooling.ManualSpeeds);
    }

    [Fact]
    public void GetFanChannels_CurveBoundFan_ReportsCurveMode()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Cooling.Curves.Add(new Nexus.Service.Persistence.CurveDocument
        {
            Id = "c1",
            Outputs = { new Nexus.Service.Persistence.CurveOutputDocument { Id = "liquidctl:dev-hidraw3:pump" } },
        }));
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (_, _, _) => true, store);
        Assert.Equal(FanModes.Curve, Assert.Single(p.GetFanChannels()).Mode);
    }

    [Fact]
    public void HandBackForShutdown_puts_a_driven_pump_at_the_safe_pump_duty()
    {
        var calls = new List<(string addr, string chan, int duty)>();
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (a, c, d) => { calls.Add((a, c, d)); return true; });
        p.DriveFanSpeed("liquidctl:dev-hidraw3:pump", 40);
        calls.Clear();

        p.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Equal(("/dev/hidraw3", "pump", ShutdownHandBack.SafePumpDuty), Assert.Single(calls));
    }

    [Fact]
    public void HandBackForShutdown_puts_a_driven_fan_at_the_safe_fan_duty_and_skips_untouched_channels()
    {
        var calls = new List<(string addr, string chan, int duty)>();
        var p = new LinuxLiquidctlProvider(() => CommanderJson, (a, c, d) => { calls.Add((a, c, d)); return true; });
        p.GetFanChannels();
        p.DriveFanSpeed("liquidctl:dev-hidraw5:fan1", 20);
        calls.Clear();

        p.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Equal(("/dev/hidraw5", "fan1", ShutdownHandBack.SafeFanDuty), Assert.Single(calls));
    }

    [Fact]
    public void HandBackForShutdown_does_not_write_a_channel_a_write_never_reached()
    {
        var calls = new List<(string addr, string chan, int duty)>();
        var p = new LinuxLiquidctlProvider(() => KrakenJson, (a, c, d) => { calls.Add((a, c, d)); return false; });
        p.DriveFanSpeed("liquidctl:dev-hidraw3:pump", 40);
        calls.Clear();

        p.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Empty(calls);
    }
}
