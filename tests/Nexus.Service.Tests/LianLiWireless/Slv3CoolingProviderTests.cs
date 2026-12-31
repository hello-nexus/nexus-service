using System;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3CoolingProviderTests
{
    private const string Mac = "112233445566";

    [Fact]
    public void IsSlv3Id_matches_only_the_wireless_fan_channel_prefix()
    {
        Assert.True(Slv3CoolingProvider.IsSlv3Id($"lianli-wireless:{Mac}:port0"));
        Assert.False(Slv3CoolingProvider.IsSlv3Id("lianli:port0"));
        Assert.False(Slv3CoolingProvider.IsSlv3Id(""));
    }

    [Fact]
    public void GetFanChannels_and_GetAll_empty_when_hub_disconnected()
    {
        var hub = new Slv3Hub(new Slv3TestHub.FakeDiscovery(), _ => throw new InvalidOperationException());
        var provider = new Slv3CoolingProvider(hub);

        Assert.Empty(provider.GetFanChannels());
        Assert.Empty(provider.GetAll());
    }

    [Fact]
    public void GetFanChannels_surfaces_one_channel_per_occupied_port_with_telemetry_driven_mode()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo
            {
                Mac = Mac,
                BoundToUs = true,
                FanCount = 2,
                Pwm = new[] { Slv3Protocol.PwmFollowMotherboard, 40, 0, 0 },
                Rpm = new[] { 0, 1200, 0, 0 },
            },
        };
        hub.State.MotherboardPwmPercent = 35;
        Assert.True(hub.SetPortDuty(Mac, 1, 16));
        var provider = new Slv3CoolingProvider(hub);

        var channels = provider.GetFanChannels();

        Assert.Equal(2, channels.Count);
        Assert.Equal($"lianli-wireless:{Mac}:port0", channels[0].Id);
        Assert.Equal(FanModes.Auto, channels[0].Mode);       // wire byte 6 -> mobo-sync
        Assert.Equal(35, channels[0].DutyPercent);           // shows the header duty the RX measured
        Assert.Equal($"lianli-wireless:{Mac}:port1", channels[1].Id);
        Assert.Equal(FanModes.Manual, channels[1].Mode);
        Assert.Equal(16, channels[1].DutyPercent);           // wire byte 40 on the 0..255 scale
        Assert.Equal(1200, channels[1].Rpm);
        Assert.Equal(Slv3Protocol.MinDutyPercent, channels[1].MinDuty);
        Assert.All(channels, c => Assert.Equal($"lianli-wireless:{Mac}", c.DeviceId));
    }

    [Fact]
    public void Lancool217_record_keeps_one_channel_per_reported_fan()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 65, FanCount = 2, Pwm = new[] { 40, 40, 0, 0 }, Rpm = new[] { 900, 900, 0, 0 } },
        };

        var channels = new Slv3CoolingProvider(hub).GetFanChannels();

        Assert.Equal(2, channels.Count);
    }

    [Fact]
    public void GetFanChannels_MinDuty_follows_the_fan_family()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo { Mac = Mac, BoundToUs = true, FanCount = 1, FanType = 37 }, // SL-Infinity
            new Slv3FanInfo { Mac = "AABBCCDDEEFF", BoundToUs = true, FanCount = 1, FanType = 24 }, // SLV3-LCD
        };
        var provider = new Slv3CoolingProvider(hub);

        var channels = provider.GetFanChannels();

        Assert.Equal(11, channels[0].MinDuty);
        Assert.Equal(14, channels[1].MinDuty);
    }

    [Fact]
    public void GetFanChannels_skips_unbound_but_exposes_a_bound_zero_count_chain_as_rpm_unavailable()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo { Mac = Mac, BoundToUs = false, FanCount = 2 },
            new Slv3FanInfo { Mac = "AABBCCDDEEFF", BoundToUs = true, FanCount = 0 },
        };
        var provider = new Slv3CoolingProvider(hub);

        var channels = provider.GetFanChannels();
        // Unbound chain skipped; the bound chain that reports no fan count still
        // exposes the controller's physical ports so the user can drive them.
        Assert.Equal(Slv3Protocol.PortsPerRecord, channels.Count);
        Assert.All(channels, c => Assert.StartsWith("lianli-wireless:AABBCCDDEEFF:port", c.Id));
        Assert.All(channels, c => Assert.True(c.RpmUnavailable));

        var component = Assert.Single(provider.GetAll());
        Assert.Equal(Slv3Protocol.PortsPerRecord, component.Devices.Count);
        Assert.All(component.Devices, d => Assert.Null(d.Rpm));
    }

    [Fact]
    public void A_bound_strimer_gets_no_cooling_channels()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            // The Y70 record: dev_type 2 (24-pin Strimer), no fans.
            new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 2, FanCount = 0 },
            new Slv3FanInfo { Mac = "AABBCCDDEEFF", BoundToUs = true, DevType = 0, FanType = 24, FanCount = 1 },
        };
        var provider = new Slv3CoolingProvider(hub);

        var channel = Assert.Single(provider.GetFanChannels());
        Assert.StartsWith("lianli-wireless:AABBCCDDEEFF:port", channel.Id);
        var component = Assert.Single(provider.GetAll());
        Assert.Equal("lianli-wireless:AABBCCDDEEFF", component.Id);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void A_bound_hydroshift_gets_a_pump_channel_and_no_fan_ports(int devType)
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = devType, FanCount = 0 },
            new Slv3FanInfo { Mac = "AABBCCDDEEFF", BoundToUs = true, DevType = 0, FanType = 28, FanCount = 1 },
        };
        var provider = new Slv3CoolingProvider(hub);

        var channels = provider.GetFanChannels();
        Assert.Equal(2, channels.Count);
        Assert.Contains(channels, c => c.Id == $"lianli-wireless:{Mac}:pump" && c.Kind == FanKinds.Pump);
        Assert.DoesNotContain(channels, c => c.Id.StartsWith($"lianli-wireless:{Mac}:port", StringComparison.Ordinal));
    }

    [Fact]
    public void A_bound_hydroshift_lists_one_shared_radiator_fan_channel_beside_the_pump()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo
            {
                Mac = Mac, BoundToUs = true, DevType = 10, FanCount = 3,
                Rpm = new[] { 1200, 1210, 0, 2085 },
            },
        };
        var provider = new Slv3CoolingProvider(hub);

        var channels = provider.GetFanChannels();
        Assert.Equal(2, channels.Count);
        Assert.Single(channels, c => c.Kind == FanKinds.Pump && c.Id == $"lianli-wireless:{Mac}:pump");
        var fans = Assert.Single(channels, c => c.Id == $"lianli-wireless:{Mac}:fans");
        Assert.Equal(1205, fans.Rpm);
        Assert.Equal(FanModes.Auto, fans.Mode);
        Assert.Equal($"lianli-wireless:{Mac}", fans.DeviceId);
        Assert.Equal(2, Assert.Single(provider.GetAll()).Devices.Count);

        Assert.Equal(40, provider.SetFanSpeed(fans.Id, 40));
        for (var port = 0; port < 3; port++)
        {
            Assert.Equal(40, hub.GetPortDuty(Mac, port));
        }
        Assert.Null(hub.GetPortDuty(Mac, 3));
        Assert.Null(hub.GetPumpDuty(Mac));
        var driven = Assert.Single(provider.GetFanChannels(), c => c.Id == fans.Id);
        Assert.Equal(FanModes.Manual, driven.Mode);
        Assert.Equal(40, driven.DutyPercent);
        Assert.True(provider.ReleaseRestoresHardwareControl(fans.Id));

        provider.ReleaseFan(fans.Id);
        for (var port = 0; port < 3; port++)
        {
            Assert.Null(hub.GetPortDuty(Mac, port));
        }
    }

    [Fact]
    public void Writing_the_radiator_fans_leaves_the_pump_channel_exactly_as_it_was()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 10, FanCount = 3, Rpm = new[] { 900, 900, 900, 2085 } } };
        var provider = new Slv3CoolingProvider(hub);
        var pumpBefore = Assert.Single(provider.GetFanChannels(), c => c.Kind == FanKinds.Pump);

        provider.SetFanSpeed($"lianli-wireless:{Mac}:fans", 70);
        provider.ReleaseFan($"lianli-wireless:{Mac}:fans");

        var pumpAfter = Assert.Single(provider.GetFanChannels(), c => c.Kind == FanKinds.Pump);
        Assert.Equal((pumpBefore.Id, pumpBefore.Mode, pumpBefore.DutyPercent, pumpBefore.Rpm), (pumpAfter.Id, pumpAfter.Mode, pumpAfter.DutyPercent, pumpAfter.Rpm));
        Assert.Null(hub.GetPumpDuty(Mac));
    }

    [Fact]
    public void A_hydroshift_with_no_reported_fans_has_no_radiator_fan_channel()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 10, FanCount = 0 } };

        Assert.Equal($"lianli-wireless:{Mac}:pump", Assert.Single(new Slv3CoolingProvider(hub).GetFanChannels()).Id);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(35, false)]
    public void Shutdown_hands_hydroshift_radiator_fans_back_only_while_the_header_has_a_signal(int headerPercent, bool fansKeepLastDuty)
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.MotherboardPwmPercent = headerPercent;
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 10, FanCount = 3 } };
        var provider = new Slv3CoolingProvider(hub);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:pump", 60);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:fans", 40);

        provider.ReleaseAllKeepingDrivenPorts();

        Assert.Null(hub.GetPumpDuty(Mac));
        Assert.Equal(fansKeepLastDuty ? 40 : (int?)null, hub.GetPortDuty(Mac, 1));
    }

    [Fact]
    public void ReleaseAll_hands_every_hydroshift_fan_back_whatever_the_header_reads()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.MotherboardPwmPercent = 0;
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, DevType = 10, FanCount = 3 } };
        var provider = new Slv3CoolingProvider(hub);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:fans", 40);

        provider.ReleaseAll();

        Assert.Null(hub.GetPortDuty(Mac, 2));
    }

    [Fact]
    public void A_driven_hydroshift_pump_reports_rpm_liquid_temperature_and_its_duty()
    {
        var (hub, net, _) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan
        {
            Mac = Convert.FromHexString(Mac), MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0, CoolantTempC = 31, PumpRpm = 2100,
        });
        Assert.True(hub.DriveTick());
        var provider = new Slv3CoolingProvider(hub);

        var pump = Assert.Single(provider.GetFanChannels());
        Assert.Equal(2100, pump.Rpm);
        Assert.Equal(FanModes.Auto, pump.Mode);
        Assert.True(FanProfiles.IsPinnedByDefault(pump));
        var liquid = Assert.Single(provider.GetTemperatureSources());
        Assert.Equal("Cooler", liquid.Category);
        Assert.Equal(31f, liquid.Value);
        Assert.Equal(31f, provider.ReadTemperature(liquid.Id));

        Assert.Equal(60, provider.SetFanSpeed(pump.Id, 60));
        var driven = Assert.Single(provider.GetFanChannels());
        Assert.Equal(FanModes.Manual, driven.Mode);
        Assert.Equal(60, driven.DutyPercent);

        provider.ReleaseFan(pump.Id);
        Assert.Equal(FanModes.Auto, Assert.Single(provider.GetFanChannels()).Mode);
        Assert.Null(hub.GetPumpDuty(Mac));
    }

    [Fact]
    public void GetAll_groups_ports_under_one_component_per_chain()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo
            {
                Mac = Mac,
                BoundToUs = true,
                FanCount = 3,
                Pwm = new[] { 50, Slv3Protocol.PwmFollowMotherboard, Slv3Protocol.PwmFollowMotherboard, 0 },
                Rpm = new[] { 900, 0, 0, 0 },
            },
        };
        var provider = new Slv3CoolingProvider(hub);

        var component = Assert.Single(provider.GetAll());
        Assert.Equal($"lianli-wireless:{Mac}", component.Id);
        Assert.Equal(3, component.Devices.Count);
        Assert.Equal(900, component.Devices[0].Rpm);
        Assert.Equal(20, component.Devices[0].Pwm);          // wire byte 50 -> 20 %
    }

    [Fact]
    public void SetFanSpeed_and_ReleaseFan_drive_the_hub_by_mac_and_port()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, FanCount = 2 } };
        var provider = new Slv3CoolingProvider(hub);

        var applied = provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 45);

        Assert.Equal(45, applied);
        Assert.Equal(45, hub.GetPortDuty(Mac, 0));

        provider.ReleaseFan($"lianli-wireless:{Mac}:port0");

        Assert.Null(hub.GetPortDuty(Mac, 0));
    }

    [Fact]
    public void ReleaseAll_clears_every_bound_port_back_to_mobo_sync()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, FanCount = 2 } };
        var provider = new Slv3CoolingProvider(hub);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 60);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port1", 70);

        provider.ReleaseAll();

        Assert.Null(hub.GetPortDuty(Mac, 0));
        Assert.Null(hub.GetPortDuty(Mac, 1));
    }

    [Fact]
    public void ReleaseAll_clears_a_bound_zero_count_chain_whose_ports_were_driven()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        // Controller reports no fan count but the ports are still exposed and
        // drivable; ReleaseAll must clear them, not skip the chain.
        hub.State.Fans = new[] { new Slv3FanInfo { Mac = Mac, BoundToUs = true, FanCount = 0 } };
        var provider = new Slv3CoolingProvider(hub);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 50);
        Assert.Equal(50, hub.GetPortDuty(Mac, 0));

        provider.ReleaseAll();

        Assert.Null(hub.GetPortDuty(Mac, 0));
    }

    // Persisted-manual-duty restore is covered by CurveEngineTests: bound
    // chains surface in GetFanChannels and the engine's presence-gated
    // replay applies the saved duty through SetFanSpeed.

    private static byte[] FanMacBytes => Convert.FromHexString(Mac);

    private static bool IsFrame(byte[] f, byte rfCmd) =>
        f.Length >= 25 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == rfCmd
        && f.AsSpan(6, 6).SequenceEqual(FanMacBytes);

    private static (Slv3Hub Hub, Slv3TestHub.FakeTxTransport Tx, Slv3CoolingProvider Provider) ConnectedChain()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMacBytes, MasterMac = net.MasterMac, RxType = 1, DevType = 0, FanCount = 2, FansType = 1 });
        Assert.True(hub.DriveTick());
        return (hub, tx, new Slv3CoolingProvider(hub));
    }

    [Theory]
    [InlineData(0, 127)]
    [InlineData(35, Slv3Protocol.PwmFollowMotherboard)]
    public void Stop_hand_back_puts_a_driven_chain_ports_bind_frame_on_the_wire_header_when_live_else_the_safe_duty(int headerPercent, int wirePort0)
    {
        var (hub, tx, provider) = ConnectedChain();
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 20);
        hub.DriveTick();
        hub.State.MotherboardPwmPercent = headerPercent;
        tx.SentFrames.Clear();

        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        var bind = Assert.Single(tx.SentFrames, f => IsFrame(f, Slv3Protocol.RfBind));
        Assert.Equal(wirePort0, bind[21]);
    }

    [Fact]
    public void Stop_hand_back_sends_the_frame_even_when_the_same_tuple_went_out_a_moment_ago()
    {
        var (hub, tx, provider) = ConnectedChain();
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 20);
        hub.DriveTick();
        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
        tx.SentFrames.Clear();
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 20);

        // The same tuple again: a tick's resend window would hold it back, the stop write does not.
        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        Assert.Single(tx.SentFrames, f => IsFrame(f, Slv3Protocol.RfBind));
    }

    [Fact]
    public void Stop_hand_back_leaves_an_undriven_chain_off_the_wire()
    {
        var (hub, tx, provider) = ConnectedChain();
        tx.SentFrames.Clear();

        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        Assert.DoesNotContain(tx.SentFrames, f => IsFrame(f, Slv3Protocol.RfBind));
        Assert.Null(hub.GetPortDuty(Mac, 0));
    }

    [Fact]
    public void A_failed_stop_write_is_reported_by_the_flush()
    {
        var (hub, tx, provider) = ConnectedChain();
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 20);
        hub.DriveTick();
        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
        provider.SetFanSpeed($"lianli-wireless:{Mac}:port0", 20);
        tx.FailSends = true;

        Assert.False(hub.FlushDutiesNow(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Stop_hand_back_puts_a_driven_hydroshift_pump_and_fans_on_the_wire_at_the_safe_duties()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan
        {
            Mac = FanMacBytes, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3, CoolantTempC = 31, PumpRpm = 2100,
        });
        Assert.True(hub.DriveTick());
        hub.State.MotherboardPwmPercent = 0;
        var provider = new Slv3CoolingProvider(hub);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:pump", 60);
        provider.SetFanSpeed($"lianli-wireless:{Mac}:fans", 30);
        Assert.Equal(60, hub.GetPumpDuty(Mac));
        hub.DriveTick();
        tx.SentFrames.Clear();

        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        Assert.Equal(ShutdownHandBack.SafePumpDuty, hub.GetPumpDuty(Mac));
        var bind = Assert.Single(tx.SentFrames, f => IsFrame(f, Slv3Protocol.RfBind));
        Assert.Equal(new byte[] { 127, 127, 127 }, bind[21..24]);
        Assert.Contains(tx.SentFrames, f => IsFrame(f, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public void Stop_hand_back_leaves_an_undriven_hydroshift_alone()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan
        {
            Mac = FanMacBytes, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3, CoolantTempC = 31, PumpRpm = 2100,
        });
        Assert.True(hub.DriveTick());
        hub.State.MotherboardPwmPercent = 0;
        var provider = new Slv3CoolingProvider(hub);
        tx.SentFrames.Clear();

        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        Assert.Null(hub.GetPumpDuty(Mac));
        Assert.Empty(tx.SentFrames);
    }
    [Fact]
    public void Two_wireless_chains_reach_the_fan_sensors_as_distinct_rpm_rows_keyed_by_port_id()
    {
        var (hub, _, _) = Slv3TestHub.CreateConnected();
        hub.State.Fans = new[]
        {
            new Slv3FanInfo { Mac = "BBBBBBBBBBBB", BoundToUs = true, FanCount = 2, Pwm = new[] { 40, 40, 0, 0 }, Rpm = new[] { 1100, 1110, 0, 0 } },
            new Slv3FanInfo { Mac = Mac, BoundToUs = true, FanCount = 1, Pwm = new[] { 40, 0, 0, 0 }, Rpm = new[] { 1200, 0, 0, 0 } },
            // A controller that does not enumerate its fans has no RPM to show.
            new Slv3FanInfo { Mac = "CCCCCCCCCCCC", BoundToUs = true, FanCount = 0, Pwm = new[] { 40, 40, 40, 40 }, Rpm = new[] { 0, 0, 0, 0 } },
        };
        var channels = new Slv3CoolingProvider(hub).GetFanChannels();

        var rows = Nexus.Service.Monitoring.HubCoolerSensors.BuildFanSensors(Array.Empty<TemperatureSource>(), channels)
            .SelectMany(c => c.Sensors).ToDictionary(s => s.Id, s => s.Name);

        Assert.Equal(3, rows.Count);
        Assert.Equal("Wireless Fan 1 (Lian Li Wireless Fan #5566)", rows[$"lianli-wireless:{Mac}:port0"]);
        Assert.Equal("Wireless Fan 1 (Lian Li Wireless Fan #BBBB)", rows["lianli-wireless:BBBBBBBBBBBB:port0"]);
        Assert.Equal("Wireless Fan 2 (Lian Li Wireless Fan #BBBB)", rows["lianli-wireless:BBBBBBBBBBBB:port1"]);
        Assert.All(rows.Keys, id => Assert.Contains(channels, c => c.Id == id));
    }
}
