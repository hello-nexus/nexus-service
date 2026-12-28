using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Peripherals.Hyte.MiniHub;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Peripherals.Hyte.SmartHub;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

// Fans on the HYTE hubs driven through the real curve engine, provider, hub and heartbeat; only the serial port is fake.
public class FanSafetyTests
{
    private const string Serial = "FANSAFE";

    // Models the hub: keeps the last duty per port it received, answers the polls, and can lose writes.
    private sealed class HubPort : INp50Transport
    {
        public readonly Dictionary<int, int> SmartDuty = new();
        public (int Port1, int Port2)? MiniDuty;
        public int? Np50Duty;
        public int FailDutyWrites;
        public int DutyWrites;
        private byte[] _last = Array.Empty<byte>();

        public bool IsOpen => true;
        public string Serial => FanSafetyTests.Serial;
        public void DiscardInput() { }

        public void Write(ReadOnlySpan<byte> data)
        {
            var smartDuty = data.Length == 6 && data[1] == 0xCC && data[2] == 0x02;
            var mini = MiniHubProtocol.BuildSetFanSpeed(50, 50);
            var miniDuty = data.Length == mini.Length && data[1] == mini[1] && data[2] == mini[2];
            var np50 = Np50Protocol.BuildSetPortFanSpeeds(1, new[] { 50 });
            var np50Duty = data.Length == np50.Length && data[..4].SequenceEqual(np50.AsSpan(0, 4));
            if (smartDuty || miniDuty || np50Duty)
            {
                if (FailDutyWrites > 0)
                {
                    FailDutyWrites--;
                    throw new TimeoutException("write timed out");
                }
                DutyWrites++;
                if (smartDuty) SmartDuty[data[3] - 1] = data[4];
                else if (miniDuty) MiniDuty = (data[4], data[6]);
                else Np50Duty = data[6];
            }
            _last = data.ToArray();
        }

        // Every Smart Hub reply opens with the echoed command; the zeroes behind it read as fw 0.0.0.0, animation on and all enabled ports below.
        public int Read(Span<byte> buffer, int timeoutMs)
        {
            buffer.Clear();
            _last.AsSpan(0, 3).CopyTo(buffer);
            if (_last[1] == 0xCC && _last[2] == 0x01) buffer.Slice(11, 4).Fill(1);
            return buffer.Length;
        }

        public void Dispose() { }
    }

    private sealed class OnePort : INp50PortDiscovery
    {
        public IReadOnlyList<Np50PortInfo> Discover() => new[] { new Np50PortInfo { PortName = "COM_TEST", Serial = FanSafetyTests.Serial } };
    }

    private sealed class OnTheBus : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Enumerate() => new()
        {
            new UsbDeviceEntry { VendorId = SmartHubProtocol.VendorId, ProductId = SmartHubProtocol.ProductId },
        };
    }

    private static InMemoryConfigStore Store()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.FeaturesOnboardingCompleted = true;
            s.Features.Cooling = true;
            s.Cooling.ThermalGuardEnabled = false;
        });
        return store;
    }

    private static (SmartHubHub Hub, SmartHubCoolingProvider Fans, SmartHubHeartbeatWorker Beat, HubPort Port) SmartHub(InMemoryConfigStore store)
    {
        var port = new HubPort();
        var hub = new SmartHubHub(new OnePort(), _ => port);
        Assert.True(hub.EnsureConnected());
        var fans = new SmartHubCoolingProvider(hub);
        var beat = new SmartHubHeartbeatWorker(hub, new HardwarePresence(new OnTheBus()), store, fans, new DeviceControlGate(store), new FeatureGates(store));
        return (hub, fans, beat, port);
    }

    private static CurveDocument Flat(string id, string output, int speed) => new()
    {
        Id = id,
        Name = id,
        Type = "Flat",
        Outputs = { new CurveOutputDocument { Id = output, Type = "Fan" } },
        Flat = new FlatCurveData { Speed = speed },
    };

    private static void Tick(CurveEngine engine, ref long now)
    {
        now += 60_000;
        var at = now;
        engine.Clock = () => at;
        engine.Tick();
    }

    [Fact]
    public void SmartHub_one_lost_speed_increase_reaches_the_fan_within_the_next_ticks()
    {
        var store = Store();
        var fan = SmartHubCoolingProvider.FanId(Serial, 0);
        store.Update(s => s.Cooling.Curves.Add(Flat("c", fan, 20)));
        var (hub, fans, beat, port) = SmartHub(store);
        hub.State.Fans[0].SeenFan = true;
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        beat.Tick();
        Tick(engine, ref now);
        Assert.Equal(20, port.SmartDuty[0]);

        store.Update(s => s.Cooling.Curves[0].Flat!.Speed = 100);
        port.FailDutyWrites = 1;
        Tick(engine, ref now);
        for (var i = 0; i < 2; i++)
        {
            beat.Tick();
            hub.State.Fans[0].SeenFan = true;
            Tick(engine, ref now);
        }

        Assert.Equal(100, port.SmartDuty[0]);
    }

    [Fact]
    public void SmartHub_a_lost_manual_speed_reaches_the_fan_within_the_next_ticks()
    {
        var store = Store();
        var fan = SmartHubCoolingProvider.FanId(Serial, 0);
        store.Update(s => s.Cooling.ManualSpeeds[fan] = 20);
        var (_, fans, beat, port) = SmartHub(store);
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        beat.Tick();
        Tick(engine, ref now);
        Assert.Equal(20, port.SmartDuty[0]);

        port.FailDutyWrites = 1;
        store.Update(s => s.Cooling.ManualSpeeds[fan] = 100);
        fans.SetFanSpeed(fan, 100);
        beat.Tick();
        Tick(engine, ref now);

        Assert.Equal(100, port.SmartDuty[0]);
    }

    [Fact]
    public void MiniHub_one_lost_speed_increase_reaches_the_fan_within_the_next_ticks()
    {
        var store = Store();
        var port = new HubPort();
        var hub = new MiniHubHub(new OnePort(), _ => port);
        Assert.True(hub.EnsureConnected());
        hub.State.Port1Fans = 1;
        var fans = new MiniHubCoolingProvider(hub);
        store.Update(s => s.Cooling.Curves.Add(Flat("c", $"minihub:{Serial}:port1", 30)));
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        Tick(engine, ref now);
        Assert.Equal(30, port.MiniDuty!.Value.Port1);

        store.Update(s => s.Cooling.Curves[0].Flat!.Speed = 100);
        port.FailDutyWrites = 1;
        Tick(engine, ref now);
        Tick(engine, ref now);
        Tick(engine, ref now);

        Assert.Equal(100, port.MiniDuty!.Value.Port1);
    }

    [Fact]
    public void Np50_one_lost_speed_increase_reaches_the_fan_within_the_next_ticks()
    {
        var store = Store();
        var port = new HubPort();
        var hub = new Np50Hub(new OnePort(), _ => port);
        Assert.True(hub.EnsureConnected());
        hub.State.Ports[0].Devices.Add(new Np50FanDevice { Index = 1, Model = "FP12" });
        var fans = new Np50CoolingProvider(hub);
        store.Update(s => s.Cooling.Curves.Add(Flat("c", $"np50:{Serial}:port1:dev1", 30)));
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        Tick(engine, ref now);
        Assert.Equal(30, port.Np50Duty);

        store.Update(s => s.Cooling.Curves[0].Flat!.Speed = 100);
        port.FailDutyWrites = 1;
        for (var i = 0; i < 3; i++) Tick(engine, ref now);

        Assert.Equal(100, port.Np50Duty);
    }

    // The port drops in a burst of failures and a lighting write reopens it before the next tick.
    [Fact]
    public void A_speed_increase_that_meets_a_dropped_hub_reaches_the_fan_once_it_is_back()
    {
        var store = Store();
        var port = new HubPort();
        var hub = new MiniHubHub(new OnePort(), _ => port);
        Assert.True(hub.EnsureConnected());
        hub.State.Port1Fans = 1;
        var fan = $"minihub:{Serial}:port1";
        var fans = new MiniHubCoolingProvider(hub);
        store.Update(s => s.Cooling.ManualSpeeds[fan] = 30);
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        Tick(engine, ref now);
        Assert.Equal(30, port.MiniDuty!.Value.Port1);

        hub.Disconnect();
        store.Update(s => s.Cooling.ManualSpeeds[fan] = 100);
        fans.SetFanSpeed(fan, 100);
        Assert.True(hub.EnsureConnected());
        Tick(engine, ref now);

        Assert.Equal(100, port.MiniDuty!.Value.Port1);
    }

    [Fact]
    public void A_settled_hub_fan_is_not_written_again()
    {
        var store = Store();
        var port = new HubPort();
        var hub = new MiniHubHub(new OnePort(), _ => port);
        Assert.True(hub.EnsureConnected());
        hub.State.Port1Fans = 1;
        store.Update(s => s.Cooling.Curves.Add(Flat("c", $"minihub:{Serial}:port1", 30)));
        var engine = new CurveEngine(new MiniHubCoolingProvider(hub), store, new MultiplexHub());
        long now = 0;

        for (var i = 0; i < 5; i++) Tick(engine, ref now);

        Assert.Equal(1, port.DutyWrites);
    }

    [Fact]
    public void SmartHub_a_released_fan_is_not_held_stopped_while_another_port_is_driven()
    {
        var store = Store();
        var stopped = SmartHubCoolingProvider.FanId(Serial, 0);
        var other = SmartHubCoolingProvider.FanId(Serial, 1);
        store.Update(s =>
        {
            s.Cooling.ManualSpeeds[stopped] = 0;
            s.Cooling.ManualSpeeds[other] = 60;
        });
        var (_, fans, beat, port) = SmartHub(store);
        beat.Tick();
        beat.Tick();
        Assert.True(fans.GetFanChannels().Count == 2);
        Assert.Equal(0, port.SmartDuty[0]);

        fans.ReleaseFan(stopped);
        store.Update(s => s.Cooling.ManualSpeeds.Remove(stopped));
        beat.Tick();

        Assert.True(port.SmartDuty[0] >= 50, $"released fan held at {port.SmartDuty[0]}%");
        Assert.Equal(60, port.SmartDuty[1]);
    }

    [Fact]
    public void A_fan_following_a_channel_that_disappears_does_not_stay_at_its_old_low_speed()
    {
        var store = Store();
        var source = SmartHubCoolingProvider.FanId(Serial, 0);
        store.Update(s =>
        {
            s.Cooling.ManualSpeeds[source] = 20;
            s.Cooling.Curves.Add(new CurveDocument
            {
                Id = "sync",
                Name = "sync",
                Type = "Sync",
                Outputs = { new CurveOutputDocument { Id = "board:fan", Type = "Fan" } },
                Sync = new SyncCurveData { SourceChannelId = source, Proportional = true },
            });
        });
        var fans = new TwoFans(source, "board:fan");
        var engine = new CurveEngine(fans, store, new MultiplexHub());
        long now = 0;
        Tick(engine, ref now);
        Tick(engine, ref now);
        Assert.Equal(20, fans.Duty["board:fan"]);

        fans.Present.Remove(source);
        for (var i = 0; i < 5; i++) Tick(engine, ref now);

        Assert.True(fans.Duty["board:fan"] >= CurveEngine.MissingSourceDuty, $"follower left at {fans.Duty["board:fan"]}%");
    }

    // The first write overruns the budget, so the composite skips the second fan's write; both answer again before the next tick.
    [Fact]
    public void A_write_skipped_while_a_device_was_slow_is_retried_on_the_next_tick()
    {
        var store = Store();
        store.Update(s =>
        {
            var curve = Flat("c", "ext:fan0", 20);
            curve.Outputs.Add(new CurveOutputDocument { Id = "ext:fan1", Type = "Fan" });
            s.Cooling.Curves.Add(curve);
        });
        var slow = new SlowFans();
        var noPorts = new NoPorts();
        var composite = new CompositeFanControlProvider(
            new TwoFans("mb:fan0"),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new Nexus.Service.Plugins.PluginProviderRegistry(),
            new CompositeFanControlProvider.FanSource(id => id.StartsWith("ext:", StringComparison.Ordinal), slow))
        { CallBudget = TimeSpan.FromMilliseconds(500) };
        var engine = new CurveEngine(composite, store, new MultiplexHub());
        long now = 0;
        Tick(engine, ref now);
        Assert.Equal(20, slow.Read("ext:fan1"));

        store.Update(s => s.Cooling.Curves[0].Flat!.Speed = 100);
        slow.Open.Reset();
        Tick(engine, ref now);
        slow.Open.Set();
        Assert.True(System.Threading.SpinWait.SpinUntil(() => composite.GetFanChannels().Any(c => c.Id == "ext:fan1"), 5000));
        Tick(engine, ref now);
        Tick(engine, ref now);

        Assert.Equal(100, slow.Read("ext:fan0"));
        Assert.Equal(100, slow.Read("ext:fan1"));
    }

    private sealed class NoPorts : INp50PortDiscovery
    {
        public IReadOnlyList<Np50PortInfo> Discover() => Array.Empty<Np50PortInfo>();
    }

    private sealed class SlowFans : IFanControlProvider
    {
        public readonly System.Threading.ManualResetEventSlim Open = new(true);
        private readonly TwoFans _fans = new("ext:fan0", "ext:fan1");
        public int Read(string id) { lock (_fans) return _fans.Duty.GetValueOrDefault(id); }
        public IReadOnlyList<Nexus.Service.Models.Cooling.FanChannel> GetFanChannels() { lock (_fans) return _fans.GetFanChannels(); }
        public IReadOnlyList<Nexus.Service.Models.Cooling.TemperatureSource> GetTemperatureSources() => _fans.GetTemperatureSources();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) { DriveFanSpeed(channelId, dutyPercent); return dutyPercent; }
        public void DriveFanSpeed(string channelId, int dutyPercent)
        {
            Open.Wait();
            lock (_fans) _fans.Duty[channelId] = dutyPercent;
        }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public System.Threading.Tasks.Task<IReadOnlyList<Nexus.Service.Models.Cooling.FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<Nexus.Service.Models.Cooling.FanCalibrationProgress> progress, System.Threading.CancellationToken ct)
            => _fans.CalibrateAsync(fanIds, progress, ct);
    }

    private sealed class TwoFans : IFanControlProvider
    {
        public readonly HashSet<string> Present;
        public readonly Dictionary<string, int> Duty = new();
        public TwoFans(params string[] ids) => Present = new HashSet<string>(ids);
        public IReadOnlyList<Nexus.Service.Models.Cooling.FanChannel> GetFanChannels() =>
            Present.Select(id => new Nexus.Service.Models.Cooling.FanChannel { Id = id, Name = id, DutyPercent = Duty.GetValueOrDefault(id) }).ToList();
        public IReadOnlyList<Nexus.Service.Models.Cooling.TemperatureSource> GetTemperatureSources() => Array.Empty<Nexus.Service.Models.Cooling.TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) { Duty[channelId] = dutyPercent; return dutyPercent; }
        public void DriveFanSpeed(string channelId, int dutyPercent) => Duty[channelId] = dutyPercent;
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public System.Threading.Tasks.Task<IReadOnlyList<Nexus.Service.Models.Cooling.FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<Nexus.Service.Models.Cooling.FanCalibrationProgress> progress, System.Threading.CancellationToken ct)
            => System.Threading.Tasks.Task.FromResult<IReadOnlyList<Nexus.Service.Models.Cooling.FanCalibration>>(Array.Empty<Nexus.Service.Models.Cooling.FanCalibration>());
    }
}
