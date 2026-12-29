using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3LcdHubTests
{
    [Fact]
    public void Screens_starts_empty_and_reflects_the_last_UpdateScreens_call()
    {
        var (hub, _, _) = CreateHub();
        Assert.Empty(hub.Screens);

        hub.UpdateScreens(new[] { new Slv3LcdScreenInfo { Serial = "SER1", Position = 1 } });

        var screen = Assert.Single(hub.Screens);
        Assert.Equal("SER1", screen.Serial);
        Assert.Equal(1, screen.Position);
    }

    [Fact]
    public void Discover_returns_the_discovery_ports()
    {
        var (hub, _, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "AAAA111122223333" });

        var ports = hub.Discover();

        var port = Assert.Single(ports);
        Assert.Equal("AAAA111122223333", port.Serial);
    }

    [Fact]
    public void PushImageToSerial_opens_and_pushes()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });

        var ok = hub.PushImageToSerial("SER1", new byte[] { 1, 2, 3 });

        Assert.True(ok);
        var transport = Assert.Single(factory.Opened.Values);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(transport.PushedImages));
    }

    [Fact]
    public void A_failing_ack_read_waits_longer_each_time_up_to_a_second()
    {
        var waits = new List<int>();
        var ms = 0;
        for (var i = 0; i < 10; i++)
        {
            ms = Slv3LcdDrainBackoff.Next(ms);
            waits.Add(ms);
        }
        Assert.Equal(new[] { 10, 20, 40, 80, 160, 320, 640, 1000, 1000, 1000 }, waits);
    }

    [Fact]
    public void PushImageToSerial_hands_a_jpeg_without_a_jfif_header_to_the_wireless_screen_unchanged()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xFE, 0x00, 0x04, 0x41, 0x42, 0xFF, 0xD9 };

        Assert.True(hub.PushImageToSerial("SER1", jpeg));

        var transport = Assert.Single(factory.Opened.Values);
        Assert.Equal(jpeg, Assert.Single(transport.PushedImages));
    }

    [Fact]
    public void PushImageToSerial_reuses_the_cached_transport()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });

        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        Assert.Equal(1, factory.OpenCallCount);
        var transport = Assert.Single(factory.Opened.Values);
        Assert.Equal(2, transport.PushedImages.Count);
    }

    [Fact]
    public void PushImageToSerial_reopens_after_the_transport_goes_stale()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });

        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        factory.Opened["SER1"].SimulateDisconnect();
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        Assert.Equal(2, factory.OpenCallCount);
    }

    [Fact]
    public void A_failed_write_drops_the_handle_and_the_screen_reopens_after_the_backoff()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(discovery, factory.Create, nowMs: () => now);
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        var unplugged = factory.Opened["SER1"];
        unplugged.FailWrites = true;

        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 2 }));
        Assert.True(unplugged.Disposed);

        // Inside the backoff the screen is not reopened.
        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 3 }));
        Assert.Equal(1, factory.OpenCallCount);

        now += 1000;
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 4 }));
        Assert.Equal(2, factory.OpenCallCount);
        Assert.Equal(new byte[] { 4 }, Assert.Single(factory.Opened["SER1"].PushedImages));
    }

    [Fact]
    public void Forget_closes_a_departed_screen_so_its_return_opens_fresh()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        var first = factory.Opened["SER1"];

        hub.Forget("SER1", "left the bus");

        Assert.True(first.Disposed);
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));
        Assert.Equal(2, factory.OpenCallCount);
    }

    [Fact]
    public void A_reopened_screen_gets_its_last_brightness_and_rotation_back()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(discovery, factory.Create, nowMs: () => now);
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.SetBrightness("SER1", 40));
        Assert.True(hub.SetRotation("SER1", 2));
        factory.Opened["SER1"].FailWrites = true;
        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 1 }));

        now += 1000;
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        var reopened = factory.Opened["SER1"];
        Assert.Equal(new byte[] { 40 }, reopened.Brightness);
        Assert.Equal(new byte[] { 2 }, reopened.Rotation);
    }

    [Fact]
    public void A_screen_missing_from_discovery_is_not_looked_up_again_inside_the_backoff()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        var hub = new Slv3LcdHub(discovery, new FakeTransportFactory().Create, nowMs: () => now);

        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        now += 1000;
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 3 }));
    }

    [Fact]
    public void OpenSerials_lists_every_open_connection_and_Forget_closes_it()
    {
        var (hub, _, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));

        Assert.Equal(new[] { "SER1" }, hub.OpenSerials());
        hub.Forget("SER1", "Nexus Control off");
        Assert.Empty(hub.OpenSerials());
    }

    [Fact]
    public void An_oversized_frame_does_not_drop_a_working_handle()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        factory.Opened["SER1"].ThrowOnPush = true;

        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        Assert.False(factory.Opened["SER1"].Disposed);
        Assert.Equal(1, factory.OpenCallCount);
    }

    [Fact]
    public void PushImageToSerial_fails_for_unknown_serial()
    {
        var (hub, _, _) = CreateHub();
        Assert.False(hub.PushImageToSerial("NOPE", new byte[] { 1 }));
    }

    [Fact]
    public void SetBrightness_and_SetRotation_reach_the_transport()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });

        Assert.True(hub.SetBrightness("SER1", 80));
        Assert.True(hub.SetRotation("SER1", 2));

        var transport = factory.Opened["SER1"];
        Assert.Equal(80, Assert.Single(transport.Brightness));
        Assert.Equal(2, Assert.Single(transport.Rotation));
    }

    [Fact]
    public void TryGetPosition_returns_the_transport_groupIndex()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        factory.PendingPosition = 2;

        var ok = hub.TryGetPosition("SER1", out var position);

        Assert.True(ok);
        Assert.Equal(2, position);
    }

    [Fact]
    public void TryGetPosition_fails_when_the_transport_does_not_ack()
    {
        var (hub, _, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });

        var ok = hub.TryGetPosition("SER1", out var position);

        Assert.False(ok);
        Assert.Equal(-1, position);
    }

    [Fact]
    public void PushImageToSerial_returns_false_instead_of_throwing_on_an_oversized_frame()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        factory.Opened["SER1"].ThrowOnPush = true;

        var ok = hub.PushImageToSerial("SER1", new byte[] { 2 });

        Assert.False(ok);
    }

    [Fact]
    public void Dispose_closes_every_open_transport()
    {
        var (hub, factory, discovery) = CreateHub();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));

        hub.Dispose();

        Assert.True(factory.Opened["SER1"].Disposed);
    }

    // ---- Sleep when locked -------------------------------------------------

    private static (Slv3LcdHub Hub, FakeTransportFactory Factory, LcdLockState Lock) LockHub()
    {
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        var factory = new FakeTransportFactory();
        var state = new LcdLockState();
        return (new Slv3LcdHub(discovery, factory.Create, state), factory, state);
    }

    private sealed class LoopState
    {
        public int Applied = -1;
        public bool Slept;
    }

    private static void Pass(Slv3LcdHub hub, LianLiWirelessScreenSettings settings, LoopState loop) =>
        hub.SyncBrightness("SER1", settings, ref loop.Applied, ref loop.Slept);

    [Fact]
    public void Lock_sets_brightness_zero_and_unlock_restores_the_stored_value()
    {
        var (hub, factory, state) = LockHub();
        var settings = new LianLiWirelessScreenSettings { Brightness = 65 };
        var loop = new LoopState();
        Pass(hub, settings, loop);

        state.Set(true);
        Pass(hub, settings, loop);
        state.Set(false);
        Pass(hub, settings, loop);

        Assert.Equal(new byte[] { 65, 0, 65 }, factory.Opened["SER1"].Brightness);
        Assert.Equal(65, settings.Brightness);
    }

    [Fact]
    public void A_screen_that_attaches_while_locked_gets_the_dark_value_first()
    {
        var (hub, factory, state) = LockHub();
        state.Set(true);

        Pass(hub, new LianLiWirelessScreenSettings { Brightness = 65 }, new LoopState());

        Assert.Equal(new byte[] { 0 }, factory.Opened["SER1"].Brightness);
    }

    [Fact]
    public void A_reattach_while_locked_applies_dark_not_the_stored_value()
    {
        var (hub, factory, state) = LockHub();
        var settings = new LianLiWirelessScreenSettings { Brightness = 65 };
        Pass(hub, settings, new LoopState());
        state.Set(true);

        // A new screen loop starts with the sentinel, as after a detach and attach.
        Pass(hub, settings, new LoopState());

        Assert.Equal(0, factory.Opened["SER1"].Brightness[^1]);
        Assert.DoesNotContain(factory.Opened["SER1"].Brightness.Skip(1), b => b == 65);
    }

    [Fact]
    public void The_setting_off_keeps_the_screen_lit_and_unlock_wakes_a_screen_whose_setting_was_turned_off_mid_lock()
    {
        var (hub, factory, state) = LockHub();
        var off = new LianLiWirelessScreenSettings { Brightness = 65, SleepWhenLocked = false };
        var offLoop = new LoopState();
        state.Set(true);
        Pass(hub, off, offLoop);
        Assert.Equal(new byte[] { 65 }, factory.Opened["SER1"].Brightness);
        state.Set(false);

        var (hub2, factory2, state2) = LockHub();
        var settings = new LianLiWirelessScreenSettings { Brightness = 65 };
        var loop = new LoopState();
        state2.Set(true);
        Pass(hub2, settings, loop);
        settings.SleepWhenLocked = false;
        Pass(hub2, settings, loop);
        state2.Set(false);
        Pass(hub2, settings, loop);

        Assert.Equal(new byte[] { 0, 65 }, factory2.Opened["SER1"].Brightness);
    }

    // ---- Concurrency during reconnect/open ---------------------------------

    [Fact]
    public async Task A_slow_open_of_one_screen_does_not_block_frames_or_opens_for_other_screens()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-2", Serial = "SER2" });
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-3", Serial = "SER3" });

        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpen = new ManualResetEventSlim(false);
        var blockSer1 = false;
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                if (blockSer1 && port.Serial == "SER1")
                {
                    openStarted.Set();
                    Assert.True(allowOpen.Wait(TimeSpan.FromSeconds(5)));
                }
                return factory.Create(port);
            },
            nowMs: () => now);

        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 1 }));
        factory.Opened["SER1"].FailWrites = true;
        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 2 }));

        now += 1000;
        blockSer1 = true;
        var reconnectTask = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 3 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));

        // While SER1 is stuck in transport open, SER2 keeps receiving frames and SER3 can open.
        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 2 }));
        Assert.True(hub.SetBrightness("SER2", 75));
        Assert.True(hub.PushImageToSerial("SER3", new byte[] { 9 }));

        allowOpen.Set();
        Assert.True(await reconnectTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, factory.Opened["SER2"].PushedImages.Count);
        Assert.Equal(new byte[] { 75 }, factory.Opened["SER2"].Brightness);
        Assert.Single(factory.Opened["SER3"].PushedImages);
    }

    [Fact]
    public async Task A_slow_failing_open_does_not_block_other_screens_and_sets_backoff()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-2", Serial = "SER2" });

        using var openStarted = new ManualResetEventSlim(false);
        using var allowFail = new ManualResetEventSlim(false);
        var ser1Attempts = 0;
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                if (port.Serial == "SER1")
                {
                    Interlocked.Increment(ref ser1Attempts);
                    openStarted.Set();
                    Assert.True(allowFail.Wait(TimeSpan.FromSeconds(5)));
                    throw new IOException("device hung");
                }
                return factory.Create(port);
            },
            nowMs: () => now);

        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 1 }));

        var failingTask = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));

        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 2 }));

        allowFail.Set();
        Assert.False(await failingTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // Inside the backoff window, SER1 does not re-attempt open.
        Assert.False(hub.PushImageToSerial("SER1", new byte[] { 2 }));
        Assert.Equal(1, Volatile.Read(ref ser1Attempts));
    }

    [Fact]
    public async Task A_slow_discovery_for_one_screen_does_not_block_frames_to_an_open_screen()
    {
        var ports = new List<Slv3LcdPortInfo>
        {
            new() { PortName = "path-1", Serial = "SER1" },
            new() { PortName = "path-2", Serial = "SER2" },
        };
        using var discoverStarted = new ManualResetEventSlim(false);
        using var allowDiscover = new ManualResetEventSlim(false);
        var blockDiscovery = false;
        var discovery = new DelegateDiscovery(() =>
        {
            if (blockDiscovery)
            {
                discoverStarted.Set();
                Assert.True(allowDiscover.Wait(TimeSpan.FromSeconds(5)));
            }
            return ports;
        });
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(discovery, factory.Create);

        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 1 }));

        blockDiscovery = true;
        var openSer1 = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(discoverStarted.Wait(TimeSpan.FromSeconds(5)));

        Assert.True(hub.PushImageToSerial("SER2", new byte[] { 2 }));

        allowDiscover.Set();
        Assert.True(await openSer1.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Concurrent_opens_for_the_same_serial_open_only_once()
    {
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpen = new ManualResetEventSlim(false);
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                openStarted.Set();
                Assert.True(allowOpen.Wait(TimeSpan.FromSeconds(5)));
                return factory.Create(port);
            });

        var first = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));

        var secondResult = false;
        var secondThread = new Thread(() => secondResult = hub.PushImageToSerial("SER1", new byte[] { 2 }))
        {
            IsBackground = true,
        };
        secondThread.Start();
        Assert.True(SpinWait.SpinUntil(() => (secondThread.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
        allowOpen.Set();

        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(secondThread.Join(TimeSpan.FromSeconds(5)));
        Assert.True(secondResult);
        Assert.Equal(1, factory.OpenCallCount);
        Assert.Equal(2, factory.Opened["SER1"].PushedImages.Count);
    }

    [Fact]
    public async Task Forget_during_an_in_flight_open_discards_the_new_transport()
    {
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpen = new ManualResetEventSlim(false);
        var blockNextOpen = true;
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                var transport = factory.Create(port);
                if (blockNextOpen)
                {
                    blockNextOpen = false;
                    openStarted.Set();
                    Assert.True(allowOpen.Wait(TimeSpan.FromSeconds(5)));
                }
                return transport;
            });

        var openTask = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));
        var discarded = factory.Opened["SER1"];

        hub.Forget("SER1", "restart");
        allowOpen.Set();

        Assert.False(await openTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(discarded.Disposed);
        Assert.Empty(hub.OpenSerials());

        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));
        Assert.Equal(2, factory.OpenCallCount);
        Assert.Single(factory.Opened["SER1"].PushedImages);
    }

    [Fact]
    public async Task Forget_during_a_failing_in_flight_open_does_not_poison_backoff()
    {
        long now = 0;
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        using var openStarted = new ManualResetEventSlim(false);
        using var allowFail = new ManualResetEventSlim(false);
        var failFirst = true;
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                if (failFirst)
                {
                    failFirst = false;
                    openStarted.Set();
                    Assert.True(allowFail.Wait(TimeSpan.FromSeconds(5)));
                    throw new IOException("stale handle");
                }
                return factory.Create(port);
            },
            nowMs: () => now);

        var openTask = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));

        hub.Forget("SER1", "restart");
        allowFail.Set();

        Assert.False(await openTask.WaitAsync(TimeSpan.FromSeconds(5)));
        // Without advancing the clock, the next open succeeds immediately because Forget invalidated the failed open.
        Assert.True(hub.PushImageToSerial("SER1", new byte[] { 2 }));
        Assert.Equal(1, factory.OpenCallCount);
    }

    [Fact]
    public async Task Dispose_during_an_in_flight_open_discards_the_new_transport()
    {
        var discovery = new FakeDiscovery();
        discovery.Ports.Add(new Slv3LcdPortInfo { PortName = "path-1", Serial = "SER1" });
        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpen = new ManualResetEventSlim(false);
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(
            discovery,
            port =>
            {
                var transport = factory.Create(port);
                openStarted.Set();
                Assert.True(allowOpen.Wait(TimeSpan.FromSeconds(5)));
                return transport;
            });

        var openTask = Task.Run(() => hub.PushImageToSerial("SER1", new byte[] { 1 }));
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(5)));

        hub.Dispose();
        allowOpen.Set();

        Assert.False(await openTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(factory.Opened["SER1"].Disposed);
    }

    private sealed class DelegateDiscovery : ISlv3LcdDiscovery
    {
        private readonly Func<IReadOnlyList<Slv3LcdPortInfo>> _discover;
        public DelegateDiscovery(Func<IReadOnlyList<Slv3LcdPortInfo>> discover) => _discover = discover;
        public IReadOnlyList<Slv3LcdPortInfo> Discover() => _discover();
    }

    private static (Slv3LcdHub Hub, FakeTransportFactory Factory, FakeDiscovery Discovery) CreateHub()
    {
        var discovery = new FakeDiscovery();
        var factory = new FakeTransportFactory();
        var hub = new Slv3LcdHub(discovery, factory.Create);
        return (hub, factory, discovery);
    }

    private sealed class FakeDiscovery : ISlv3LcdDiscovery
    {
        public List<Slv3LcdPortInfo> Ports { get; } = new();
        public IReadOnlyList<Slv3LcdPortInfo> Discover() => Ports;
    }

    private sealed class FakeTransportFactory
    {
        private readonly object _gate = new();
        private int _openCallCount;

        public Dictionary<string, FakeTransport> Opened { get; } = new(StringComparer.Ordinal);
        public int OpenCallCount => Volatile.Read(ref _openCallCount);
        public byte? PendingPosition { get; set; }

        public ISlv3LcdTransport Create(Slv3LcdPortInfo port)
        {
            var transport = new FakeTransport(port.PortName) { PositionToReturn = PendingPosition };
            lock (_gate)
            {
                _openCallCount++;
                Opened[port.Serial] = transport;
            }
            return transport;
        }
    }

    private sealed class FakeTransport : ISlv3LcdTransport
    {
        private readonly object _writeLock = new();
        private bool _open = true;

        public FakeTransport(string portName)
        {
            PortName = portName;
        }

        public List<byte[]> PushedImages { get; } = new();
        public List<byte> Brightness { get; } = new();
        public List<byte> Rotation { get; } = new();
        public bool Disposed { get; private set; }
        public byte? PositionToReturn { get; set; }
        public bool ThrowOnPush { get; set; }

        public bool IsOpen => _open;
        public string PortName { get; }

        public void SimulateDisconnect() => _open = false;

        /// <summary>Every write fails while the handle still reads as open: an unplugged screen's handle.</summary>
        public bool FailWrites { get; set; }

        public bool PushImage(byte[] jpeg)
        {
            if (ThrowOnPush)
            {
                throw new ArgumentException("jpeg exceeds the payload capacity");
            }
            if (FailWrites)
            {
                return false;
            }
            lock (_writeLock)
            {
                PushedImages.Add(jpeg);
            }
            return true;
        }

        public bool SetBrightness(byte value)
        {
            Brightness.Add(value);
            return true;
        }

        public bool SetRotation(byte value)
        {
            Rotation.Add(value);
            return true;
        }

        public bool TryGetPosition(out byte groupIndex)
        {
            groupIndex = PositionToReturn ?? 0;
            return PositionToReturn.HasValue;
        }

        public void Dispose() => Disposed = true;
    }
}
