using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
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
        public bool BlockDispose { get; init; }
        public List<byte[]> Writes { get; } = new();
        public bool Disposed { get; private set; }
        public bool IsOpen => !Disposed;
        public string Serial => "RESUME";
        public void DiscardInput() { }
        public void Write(ReadOnlySpan<byte> data) => Writes.Add(data.ToArray());
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Release() => _release.Set();
        public void Dispose()
        {
            if (BlockDispose) _release.Wait(TimeSpan.FromSeconds(30));
            Disposed = true;
        }
    }

    private sealed class CountingDiscovery : INp50PortDiscovery
    {
        public int Calls;
        public IReadOnlyList<Np50PortInfo> Discover()
        {
            Calls++;
            return new[] { new Np50PortInfo { PortName = "TTY_TEST", Serial = "RESUME" } };
        }
    }

    private sealed class MiniHubOnTheBus : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Enumerate() => new()
        {
            new UsbDeviceEntry { VendorId = MiniHubProtocol.VendorId, ProductId = MiniHubProtocol.ProductId },
        };
    }

    [Fact]
    public void Blocked_transport_dispose_does_not_wedge_EnsureConnected()
    {
        var transports = new List<FakeTransport>();
        var hub = new MiniHubHub(new CountingDiscovery(), _ =>
        {
            var t = new FakeTransport { BlockDispose = transports.Count == 0 };
            transports.Add(t);
            return t;
        });
        Assert.True(hub.EnsureConnected());

        var sw = Stopwatch.StartNew();
        hub.Disconnect();
        var reconnect = hub.EnsureConnected();
        sw.Stop();

        try
        {
            Assert.True(reconnect);
            Assert.Equal(2, transports.Count);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(HubTransportCloser.CloseTimeoutMs / 1000.0 + 3));
        }
        finally
        {
            transports[0].Release();
        }
    }

    [Fact]
    public void Blocked_dispose_does_not_hold_the_hub_lock()
    {
        var blocked = new FakeTransport { BlockDispose = true };
        var hub = new MiniHubHub(new CountingDiscovery(), _ => blocked);
        Assert.True(hub.EnsureConnected());
        var closer = new Thread(hub.Disconnect) { IsBackground = true };

        closer.Start();
        Thread.Sleep(200);
        var connected = hub.EnsureConnected();

        try { Assert.True(connected); }
        finally { blocked.Release(); closer.Join(TimeSpan.FromSeconds(5)); }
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
        Assert.True(afterResume.Any(t => Sent(t, 0x03)));
        Assert.True(afterResume.Any(t => Sent(t, 0x05)));
    }

    private static bool Sent(FakeTransport t, byte sub) =>
        t.Writes.Any(w => w.Length >= 3 && w[1] == MiniHubControl && w[2] == sub);
}
