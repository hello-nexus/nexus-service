using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Peripherals.Hyte.MiniHub;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Peripherals.Hyte.SmartHub;
using Xunit;

namespace Nexus.Service.Tests.Hyte;

/// <summary>Unit tests with fake transports and discovery; no real tty.</summary>
public class HubResumeTests
{
    private const byte MiniHubControl = 0xDD;

    private sealed class FakeTransport : INp50Transport
    {
        private readonly ManualResetEventSlim _release = new(false);
        public ManualResetEventSlim DisposeEntered { get; } = new(false);
        public bool BlockDispose { get; init; }
        public ConcurrentQueue<byte[]> Writes { get; } = new();
        public bool Stale { get; set; }
        public bool Disposed { get; private set; }
        public bool IsOpen => !DisposeEntered.IsSet;
        public string Serial => "RESUME";
        public void DiscardInput() { }
        public void Write(ReadOnlySpan<byte> data)
        {
            if (Stale) throw new IOException("Port lost during suspend");
            Writes.Enqueue(data.ToArray());
        }
        public int Read(Span<byte> buffer, int timeoutMs)
        {
            ReadOnlySpan<byte> reply = Writes.LastOrDefault() switch
            {
                [0xFF, MiniHubControl, 0x02] => [0xFF, MiniHubControl, 0x02, 1, 0, 1, 1],
                [0xFF, MiniHubControl, 0x06] => [0xFF, MiniHubControl, 0x06, 1, 0, 150, 2, 0, 125],
                _ => [],
            };
            reply.CopyTo(buffer);
            return reply.Length;
        }
        public void Release() => _release.Set();
        public void Dispose()
        {
            DisposeEntered.Set();
            if (BlockDispose) _release.Wait(TimeSpan.FromSeconds(30));
            Disposed = true;
        }
    }

    private sealed class CountingDiscovery : INp50PortDiscovery
    {
        public int Calls;
        public string? PortName { get; set; } = "TTY_TEST";
        public IReadOnlyList<Np50PortInfo> Discover()
        {
            Calls++;
            if (PortName is null) return Array.Empty<Np50PortInfo>();
            return new[] { new Np50PortInfo { PortName = PortName, Serial = "RESUME" } };
        }
    }

    private sealed class MiniHubOnTheBus : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Enumerate() => new()
        {
            new UsbDeviceEntry { VendorId = MiniHubProtocol.VendorId, ProductId = MiniHubProtocol.ProductId },
        };
    }

    private static MiniHubHub BlockedFirstHub(List<FakeTransport> transports, int closeBoundMs)
    {
        var hub = new MiniHubHub(new CountingDiscovery(), _ =>
        {
            var t = new FakeTransport { BlockDispose = transports.Count == 0 };
            transports.Add(t);
            return t;
        });
        hub.Closer = new HubTransportCloser("minihub", closeBoundMs);
        return hub;
    }

    [Fact]
    public void EnsureConnected_does_not_block_while_a_close_is_pending()
    {
        var transports = new List<FakeTransport>();
        var hub = BlockedFirstHub(transports, closeBoundMs: 60_000);
        Assert.True(hub.EnsureConnected());
        var closer = new Thread(hub.Disconnect) { IsBackground = true };
        closer.Start();
        Assert.True(transports[0].DisposeEntered.Wait(TimeSpan.FromSeconds(10)));

        // Pre-fix Disconnect disposed under the hub lock, so this call blocks until the dispose returns.
        using var done = new ManualResetEventSlim(false);
        var attempt = new Thread(() => { hub.EnsureConnected(); done.Set(); }) { IsBackground = true };
        attempt.Start();
        var finished = done.Wait(TimeSpan.FromSeconds(5));

        transports[0].Release();
        closer.Join(TimeSpan.FromSeconds(10));
        Assert.True(finished);
    }

    [Fact]
    public void Reopen_waits_for_a_pending_close_and_then_proceeds()
    {
        var transports = new List<FakeTransport>();
        var hub = BlockedFirstHub(transports, closeBoundMs: 60_000);
        Assert.True(hub.EnsureConnected());
        var closer = new Thread(hub.Disconnect) { IsBackground = true };
        closer.Start();
        Assert.True(transports[0].DisposeEntered.Wait(TimeSpan.FromSeconds(10)));

        Assert.False(hub.EnsureConnected());
        Assert.Single(transports);

        transports[0].Release();
        closer.Join(TimeSpan.FromSeconds(10));
        Assert.True(hub.EnsureConnected());
        Assert.Equal(2, transports.Count);
    }

    [Fact]
    public void A_close_that_outlives_its_bound_stops_blocking_reopen()
    {
        var transports = new List<FakeTransport>();
        var hub = BlockedFirstHub(transports, closeBoundMs: 50);
        Assert.True(hub.EnsureConnected());

        hub.Disconnect();

        Assert.True(transports[0].DisposeEntered.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(hub.EnsureConnected, TimeSpan.FromSeconds(10)));
        Assert.False(transports[0].Disposed);
        Assert.Equal(2, transports.Count);
        transports[0].Release();
    }

    [Fact]
    public void A_failure_from_a_swapped_out_transport_does_not_drop_its_replacement()
    {
        var transports = new List<FakeTransport>();
        var hub = new MiniHubHub(new CountingDiscovery(), _ => { var t = new FakeTransport(); transports.Add(t); return t; });
        Assert.True(hub.EnsureConnected());
        hub.Disconnect();
        Assert.True(SpinWait.SpinUntil(hub.EnsureConnected, TimeSpan.FromSeconds(10)));

        hub.Disconnect(transports[0]);

        Assert.True(hub.IsConnected);
        hub.Disconnect(transports[1]);
        Assert.False(hub.IsConnected);
    }

    [Fact]
    public void A_null_expected_transport_never_drops_the_current_one()
    {
        var hub = new MiniHubHub(new CountingDiscovery(), _ => new FakeTransport());
        Assert.True(hub.EnsureConnected());

        hub.Disconnect(null!);

        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void Linux_resume_listener_drops_all_three_serial_hubs()
    {
        var made = new List<FakeTransport>();
        INp50Transport Make(Np50PortInfo _) { var t = new FakeTransport(); made.Add(t); return t; }
        var mini = new MiniHubHub(new CountingDiscovery(), Make);
        var np50 = new Np50Hub(new CountingDiscovery(), Make);
        var smart = new SmartHubHub(new CountingDiscovery(), Make);
        Assert.True(mini.EnsureConnected());
        Assert.True(np50.EnsureConnected());
        Assert.True(smart.EnsureConnected());
        var listener = new Nexus.Service.Platform.Linux.LinuxResumeListener(
            null!, miniHub: mini, np50: np50, smartHub: smart);

        listener.ResumeSerialHubs();

        Assert.False(mini.IsConnected);
        Assert.False(np50.IsConnected);
        Assert.False(smart.IsConnected);
        Assert.All(made, t => Assert.True(t.Disposed));
    }

    [Fact]
    public void MiniHub_resume_drops_the_transport_then_rediscovers()
    {
        var discovery = new CountingDiscovery();
        var transports = new List<FakeTransport>();
        var hub = new MiniHubHub(discovery, _ => { var t = new FakeTransport(); transports.Add(t); return t; });
        Assert.True(hub.EnsureConnected());
        var epoch = hub.ConnectionEpoch;

        hub.OnSystemResumed();

        Assert.False(hub.IsConnected);
        Assert.True(transports[0].Disposed);
        Assert.NotEqual(epoch, hub.ConnectionEpoch);
        Assert.True(hub.EnsureConnected());
        Assert.Equal(2, transports.Count);
        Assert.Equal(2, discovery.Calls);
    }

    [Fact]
    public void Np50_and_SmartHub_resume_drop_the_transport_then_reconnect()
    {
        var np50Transports = new List<FakeTransport>();
        var np50 = new Np50Hub(new CountingDiscovery(), _ => { var t = new FakeTransport(); np50Transports.Add(t); return t; });
        var smartTransports = new List<FakeTransport>();
        var smart = new SmartHubHub(new CountingDiscovery(), _ => { var t = new FakeTransport(); smartTransports.Add(t); return t; });
        Assert.True(np50.EnsureConnected());
        Assert.True(smart.EnsureConnected());

        np50.OnSystemResumed();
        smart.OnSystemResumed();

        Assert.True(np50Transports[0].Disposed);
        Assert.True(smartTransports[0].Disposed);
        Assert.False(np50.IsConnected);
        Assert.False(smart.IsConnected);
        Assert.True(np50.EnsureConnected());
        Assert.True(smart.EnsureConnected());
        Assert.Equal(2, np50Transports.Count);
        Assert.Equal(2, smartTransports.Count);
    }

    // No fake transport callback can pause the two adjacent stores for a racing heartbeat.
    [Fact]
    public void MiniHub_sets_the_serial_before_publishing_the_transport()
    {
        static string TestFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;
        var source = File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestFile())!, "..", "..", "..",
            "src", "Peripherals", "Hyte", "MiniHub", "MiniHubHub.cs"));
        var open = source.IndexOf("_transportFactory(port)", StringComparison.Ordinal);
        Assert.True(open >= 0);
        var serial = source.IndexOf("State.Serial =", open, StringComparison.Ordinal);
        var publish = source.IndexOf("_transport =", open, StringComparison.Ordinal);
        Assert.True(serial >= 0 && serial < publish, "A connected MiniHub must already have its serial.");
        Assert.Contains("volatile INp50Transport? _transport", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MiniHub_heartbeat_publishes_frames_only_when_the_hub_appears_or_leaves()
    {
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        using var hub = new MiniHubHub(new CountingDiscovery(), _ => new FakeTransport());
        var lighting = new MiniHubLightingDeviceProvider(hub, store, new Np50IdentifyTracker());
        var changes = new List<IReadOnlyList<DeviceFrame>>();
        lighting.DevicesChanged += () => changes.Add(lighting.BuildFrames(0));
        using var services = new ServiceCollection()
            .AddSingleton(hub)
            .AddSingleton(new HardwarePresence(new MiniHubOnTheBus()))
            .AddSingleton(gate)
            .AddSingleton(lighting)
            .AddSingleton<MiniHubHeartbeatWorker>()
            .BuildServiceProvider();
        var worker = services.GetRequiredService<MiniHubHeartbeatWorker>();

        gate.SetEnabled("fan-hub", false);
        worker.Tick();
        Assert.Empty(changes);

        gate.SetEnabled("fan-hub", true);
        worker.Tick();
        worker.Tick();
        var arrival = Assert.Single(changes);
        Assert.Equal(4, arrival.Count);
        Assert.All(arrival, frame => Assert.StartsWith("minihub:RESUME:", frame.Id));

        gate.SetEnabled("fan-hub", false);
        worker.Tick();
        worker.Tick();
        Assert.Equal(2, changes.Count);
        Assert.Empty(changes[1]);
    }

    [Fact]
    public void MiniHub_heartbeat_reopens_COM5_after_the_pre_sleep_handle_fails()
    {
        var store = new InMemoryConfigStore();
        var discovery = new CountingDiscovery { PortName = "COM5" };
        var opens = new List<(string Port, FakeTransport Transport)>();
        using var hub = new MiniHubHub(discovery, port =>
        {
            var transport = new FakeTransport();
            opens.Add((port.PortName, transport));
            return transport;
        });
        var lighting = new MiniHubLightingDeviceProvider(hub, store, new Np50IdentifyTracker());
        var frameCounts = new List<int>();
        lighting.DevicesChanged += () => frameCounts.Add(lighting.BuildFrames(0).Count);
        var worker = new MiniHubHeartbeatWorker(hub, new HardwarePresence(new MiniHubOnTheBus()),
            new DeviceControlGate(store), lighting: lighting);
        worker.Tick();
        var first = Assert.Single(opens);
        Assert.Equal("COM5", first.Port);

        // Model a handle that still reports open until the first post-wake poll fails.
        first.Transport.Stale = true;
        discovery.PortName = null;
        worker.Tick();
        Assert.False(hub.IsConnected);
        Assert.True(SpinWait.SpinUntil(() => !hub.Closer.IsPending, TimeSpan.FromSeconds(5)));
        Assert.True(first.Transport.Disposed);
        worker.Tick();
        Assert.Single(opens);
        Assert.Equal(new[] { 4, 0 }, frameCounts);

        discovery.PortName = "COM5";
        for (var i = 0; i < MiniHubTachConsensus.MinAgreeing; i++) worker.Tick();

        Assert.Equal(2, opens.Count);
        Assert.Equal("COM5", opens[1].Port);
        Assert.True(Sent(opens[1].Transport, 0x03));
        Assert.True(Sent(opens[1].Transport, 0x05));
        Assert.True(hub.State.Port1RpmValid);
        Assert.True(hub.State.Port2RpmValid);
        Assert.Equal(1000, hub.State.Port1Rpm);
        Assert.Equal(1200, hub.State.Port2Rpm);
        Assert.Equal(new[] { 4, 0, 4 }, frameCounts);
    }

    [Fact]
    public async Task MiniHub_reconnected_while_locked_streams_black_until_unlock_then_repaints()
    {
        var store = new InMemoryConfigStore();
        var discovery = new CountingDiscovery { PortName = "COM5" };
        var transports = new List<FakeTransport>();
        using var hub = new MiniHubHub(discovery, _ => { var t = new FakeTransport(); transports.Add(t); return t; });
        using var engine = new LightingEngine { FrameIntervalMs = 10 };
        var identify = new Np50IdentifyTracker();
        var lighting = new MiniHubLightingDeviceProvider(hub, store, identify);
        lighting.DevicesChanged += () => engine.UpdateDevices(lighting.BuildFrames(0).ToArray());
        var worker = new MiniHubHeartbeatWorker(hub, new HardwarePresence(new MiniHubOnTheBus()),
            new DeviceControlGate(store), lighting: lighting);
        var blackout = new SleepBlackoutCoordinator(engine, store);
        var timeout = TimeSpan.FromSeconds(5);
        worker.Tick();
        Assert.Equal(4, engine.Devices.Length);
        engine.SetEffect(new FlatColorEffect(200, 0, 0));
        Assert.True(SpinWait.SpinUntil(() => engine.Devices[0].LedBytes[0] == 200, timeout));

        blackout.OnSessionLocked();
        blackout.OnSuspending();
        Assert.True(engine.WaitForBlackout(timeout));
        discovery.PortName = null;
        hub.OnSystemResumed();
        blackout.OnResumed();
        worker.Tick();
        Assert.Empty(engine.Devices);
        discovery.PortName = "COM5";
        worker.Tick();
        Assert.Equal(4, engine.Devices.Length);
        Assert.True(engine.Blackout);

        using var writer = new MiniHubLightingFrameWriter(engine, hub, store, identify);
        Assert.Equal(2, transports.Count);
        var frames = transports[1].Writes.Where(w => w is [0xFF, 0xEE, 0x03, ..]);
        await writer.StartAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => frames.Any(w => w[3] == 4), timeout));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, frames.Take(4).Select(w => w[3]));
        Assert.All(frames, w => Assert.False(w.AsSpan(7).ContainsAnyExcept((byte)0)));

        blackout.OnSessionUnlocked();

        Assert.True(SpinWait.SpinUntil(() => !engine.Blackout, timeout));
        // GRB follows the seven-byte header. Only the first three ports have LEDs.
        foreach (var channel in new[] { 1, 2, 3 })
            Assert.True(SpinWait.SpinUntil(() => frames.Any(w => w[3] == channel && w[8] > 0), timeout));
        Assert.All(frames.Where(w => w[3] == 4), w => Assert.False(w.AsSpan(7).ContainsAnyExcept((byte)0)));
    }

    [Fact]
    public void MiniHub_modes_are_asserted_again_after_a_resume_even_if_another_caller_reconnected_first()
    {
        var store = new InMemoryConfigStore();
        var transports = new List<FakeTransport>();
        var hub = new MiniHubHub(new CountingDiscovery(), _ => { var t = new FakeTransport(); transports.Add(t); return t; });
        var worker = new MiniHubHeartbeatWorker(hub, new HardwarePresence(new MiniHubOnTheBus()), new DeviceControlGate(store), new FeatureGates(store));
        worker.Tick();
        Assert.True(Sent(transports[0], 0x03));
        Assert.True(Sent(transports[0], 0x05));

        var beforeResume = transports.Count;
        hub.OnSystemResumed();
        Assert.True(hub.EnsureConnected());
        worker.Tick();

        var afterResume = transports.Skip(beforeResume).ToList();
        Assert.Contains(afterResume, t => Sent(t, 0x03));
        Assert.Contains(afterResume, t => Sent(t, 0x05));
    }

    private static bool Sent(FakeTransport t, byte sub) =>
        t.Writes.Any(w => w.Length >= 3 && w[1] == MiniHubControl && w[2] == sub);
}
