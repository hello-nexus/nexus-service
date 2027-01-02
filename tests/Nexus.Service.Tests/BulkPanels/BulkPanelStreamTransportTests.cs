using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class BulkPanelStreamTransportTests
{
    [Fact]
    public void Brightness_is_sent_once_per_change()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        Assert.True(hub.Attach(pipe, null));
        var transport = new BulkPanelStreamTransport(hub, "serial");
        int? wanted = 40;
        transport.BindBrightness(() => wanted);

        transport.ApplyBrightness();
        transport.ApplyBrightness();
        wanted = 70;
        transport.ApplyBrightness();

        var levels = pipe.PipeWrites.Where(w => w.Data[2] == 0x04).Select(w => w.Data[4]).ToArray();
        Assert.Equal(new byte[] { 40, 70 }, levels);
    }

    [Fact]
    public void A_reattached_panel_gets_the_backlight_command_again()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        Assert.True(hub.Attach(new RecordingPipe(), null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindBrightness(() => 40);
        transport.ApplyBrightness();

        hub.Detach();
        var pipe = new RecordingPipe();
        Assert.True(hub.Attach(pipe, null));
        var frame = new byte[hub.FrameBytes];
        transport.Write(frame);
        // An explicit apply skips the re-read delay, so only the sent-attach guard holds the command back.
        transport.ApplyBrightness();

        var command = Assert.Single(pipe.PipeWrites, w => w.Data[2] == 0x04).Data;
        Assert.Equal(0, command[3]);
        Assert.Equal(40, command[4]);
    }

    [Fact]
    public void A_static_page_still_re_sends_the_backlight_after_a_reattach()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        Assert.True(hub.Attach(new RecordingPipe(), null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindBrightness(() => 40);
        transport.ApplyBrightness();
        transport.Open();

        hub.Detach();
        var pipe = new RecordingPipe();
        Assert.True(hub.Attach(pipe, null));

        Assert.True(SpinWait.SpinUntil(() => pipe.PipeWrites.ToArray().Any(w => w.Data[2] == 0x04), 5000));
    }

    [Fact]
    public void The_lmk100_gets_picture_mode_before_its_first_backlight_frame_on_every_attach()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindBrightness(() => 40);
        foreach (var pipe in new[] { new RecordingPipe(), new RecordingPipe() })
        {
            hub.Detach();
            Assert.True(hub.Attach(pipe, null));
            transport.ApplyBrightness();

            // As captured from the vendor app on firmware 1.0.3, with the level at 40.
            var commands = pipe.PipeWrites.Select(w => Convert.ToHexString(w.Data)).ToArray();
            Assert.Equal(new[] { "AA2E0501" + new string('0', 74) + "DE00", "AA2E040028" + new string('0', 78) + "2C00" }, commands);
        }
    }

    // Firmware 1.0.3 shows no picture while the level is 0, and applies a later level only once a picture is shown again.
    [Fact]
    public void Waking_an_lmk100_from_0_keeps_pictures_flowing_after_the_new_level()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        int? wanted = 0;
        transport.BindBrightness(() => wanted);
        transport.Open();
        transport.Write(new byte[hub.FrameBytes]);
        transport.ApplyBrightness();

        wanted = 100;
        Assert.True(transport.ApplyBrightness());

        // No new frame comes from the page: the keepalive alone must follow the wake with a picture.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var writes = pipe.Sequence.ToArray();
            int wake = Array.FindIndex(writes, w => w.Pipe == ZMatricesProtocol.CommandPipe && w.Data.Length == 46 && w.Data[2] == 0x04 && w.Data[4] == 100);
            return wake >= 0 && writes.Skip(wake + 1).Any(w => w.Pipe == 0 && w.Data.AsSpan().StartsWith("Start"u8));
        }, 5000));
        var levels = pipe.PipeWrites.Where(w => w.Data[2] == 0x04).Select(w => w.Data[4]).ToArray();
        Assert.Equal(new byte[] { 0, 100 }, levels);
    }

    [Theory]
    [InlineData("lmk100")]
    [InlineData("zmatrices-max-e87")]
    [InlineData("zmatrices-lcd")]
    [InlineData("arc")]
    public void A_replugged_panel_on_a_static_page_gets_a_picture_after_its_backlight(string handlerId)
    {
        var model = new[] { ZMatricesModel.Lmk100, ZMatricesModel.MaxE87, ZMatricesModel.GlacierMatrix, ZMatricesModel.Arc }.Single(m => m.HandlerId == handlerId);
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(model));
        Assert.True(hub.Attach(new RecordingPipe(), null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindBrightness(() => 40);
        transport.Open();
        transport.Write(new byte[hub.FrameBytes]);

        hub.Detach();
        var pipe = new RecordingPipe();
        Assert.True(hub.Attach(pipe, null));

        // The page renders nothing after the replug: the picture has to come from the transport itself.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var writes = pipe.Sequence.ToArray();
            int backlight = Array.FindIndex(writes, w => w.Pipe == ZMatricesProtocol.CommandPipe && w.Data[2] == 0x04 && w.Data[4] == 40);
            return backlight >= 0 && writes.Skip(backlight + 1).Any(w => w.Pipe == 0 && w.Data.AsSpan().StartsWith("Start"u8));
        }, 5000));
        Assert.Equal(0x05, pipe.Sequence.First().Data[2]);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, null)]
    public void An_unset_backlight_is_sent_only_to_the_lmk100(bool lmk100, int? expected)
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver(lmk100 ? ZMatricesModel.Lmk100 : ZMatricesModel.MaxE87));
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindBrightness(() => null);

        transport.ApplyBrightness();

        var sent = pipe.PipeWrites.Where(w => w.Data[2] == 0x04).Select(w => (int?)w.Data[4]).SingleOrDefault();
        Assert.Equal(expected, sent);
    }

    [Fact]
    public void The_hub_reports_each_connection_flip_once()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        var seen = new List<bool>();
        new BulkPanelDiscovery(hub).ConnectionChanged += () => seen.Add(hub.IsConnected);

        Assert.True(hub.Attach(new RecordingPipe(), null));
        hub.Renegotiate();
        hub.Detach();
        hub.Detach();

        Assert.Equal(new[] { true, false }, seen);
    }

    [Fact]
    public void A_throwing_connection_handler_does_not_replace_the_attach_result()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        hub.ConnectionChanged += () => throw new InvalidOperationException("handler");

        Assert.True(hub.Attach(new RecordingPipe(), null));
        hub.Detach();
    }

    [Fact]
    public void Panel_without_a_backlight_command_never_gets_one()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new UndimmableDriver());
        hub.Attach(pipe, null);
        var transport = new BulkPanelStreamTransport(hub, "serial");

        transport.BindBrightness(() => 40);
        transport.ApplyBrightness();

        Assert.Empty(pipe.PipeWrites);
    }

    [Fact]
    public void Discovery_advertises_brightness_only_for_drivers_that_take_it()
    {
        using var zm = new BulkPanelHub(new ZMatricesPanelDriver());
        zm.Attach(new RecordingPipe(), null);
        using var undimmable = new BulkPanelHub(new UndimmableDriver());
        undimmable.Attach(new RecordingPipe(), null);

        Assert.True(new BulkPanelDiscovery(zm).Discover().Single().Profile.SupportsBrightness);
        Assert.False(new BulkPanelDiscovery(undimmable).Discover().Single().Profile.SupportsBrightness);
    }

    [Fact]
    public void Page_touch_reaches_the_sink_as_fractions_of_the_frame()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        var contacts = new ConcurrentQueue<PanelTouchContact>();
        transport.BindTouch(contacts.Enqueue);
        transport.Open();
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Down, 0, 10));
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Up, 0, 10));

        Assert.True(SpinWait.SpinUntil(() => contacts.Count >= 2, 5000));
        Assert.Equal(new[]
        {
            new PanelTouchContact(1, TouchPhase.Down, 10.5 / 1120, 539.5 / 540),
            new PanelTouchContact(1, TouchPhase.Up, 10.5 / 1120, 539.5 / 540),
        }, contacts.Take(2));
    }

    [Fact]
    public void The_secondary_monitor_takes_touch_from_the_page_and_hands_it_back()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        Assert.True(hub.Attach(pipe, null));
        var host = new FakeMonitorHost();
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        var contacts = new ConcurrentQueue<PanelTouchContact>();
        transport.BindTouch(contacts.Enqueue);
        bool wanted = true;
        transport.BindSecondaryMonitor(() => wanted);
        transport.Open();

        transport.ApplySecondaryMonitor();
        Assert.True(SpinWait.SpinUntil(() => transport.SecondaryMonitorState == SecondaryMonitorStates.Active, 5000));
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Down, 0, 10));
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Up, 0, 10));
        Assert.True(SpinWait.SpinUntil(() => host.Monitor!.Touches.Count >= 2, 5000));
        Assert.Empty(contacts);

        wanted = false;
        transport.ApplySecondaryMonitor();
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Down, 0, 10));
        Assert.True(SpinWait.SpinUntil(() => !contacts.IsEmpty, 5000));
        Assert.Equal(2, host.Monitor!.Touches.Count);
    }

    [Fact]
    public void Discovery_advertises_touch_only_for_glass_that_reports_it()
    {
        using var zm = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.MaxE87));
        zm.Attach(new RecordingPipe(), null);
        using var plain = new BulkPanelHub(new UndimmableDriver());
        plain.Attach(new RecordingPipe(), null);

        var profile = new BulkPanelDiscovery(zm).Discover().Single().Profile;
        Assert.True(profile.SupportsTouch);
        Assert.True(profile.BuildCapabilities().Touch);
        Assert.False(new BulkPanelDiscovery(plain).Discover().Single().Profile.BuildCapabilities().Touch);
    }

    [Fact]
    public void Secondary_monitor_streams_the_desktop_and_injects_touch()
    {
        var pipe = new RecordingPipe();
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        Assert.True(hub.Attach(pipe, null));
        var host = new FakeMonitorHost();
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        bool wanted = true;
        transport.BindSecondaryMonitor(() => wanted);
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Down, 0, 10));
        pipe.Input.Enqueue(ZMatricesTouchTests.V1(0, TouchPhase.Up, 0, 10));

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => transport.SecondaryMonitorState == SecondaryMonitorStates.Active, 5000));
        Assert.Contains(pipe.FrameWrites, w => w.AsSpan().StartsWith("Start"u8));
        Assert.True(SpinWait.SpinUntil(() => host.Monitor!.Touches.Count >= 2, 5000));
        Assert.Equal(new[] { (1u, TouchPhase.Down, 10, 539), (1u, TouchPhase.Up, 10, 539) }, host.Monitor!.Touches.Take(2));

        wanted = false;
        transport.ApplySecondaryMonitor();

        Assert.True(host.Monitor!.Disposed);
        Assert.Null(transport.SecondaryMonitorState);
    }

    [Fact]
    public void Secondary_monitor_is_created_with_the_driver_density()
    {
        using var hub = new BulkPanelHub(new UndimmableDriver { SecondaryMonitor = true });
        Assert.True(hub.Attach(new RecordingPipe(), null));
        var host = new FakeMonitorHost();
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        transport.BindSecondaryMonitor(() => true);

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => host.Monitor is not null, 5000));
        Assert.Equal(225, host.CreatedDpi);
    }

    [Fact]
    public void Opening_a_panel_whose_record_already_has_the_monitor_on_starts_it_without_a_keepalive()
    {
        using var hub = new BulkPanelHub(new UndimmableDriver { SecondaryMonitor = true });
        Assert.True(hub.Attach(new RecordingPipe(), null));
        var host = new FakeMonitorHost();
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        transport.BindSecondaryMonitor(() => true);

        transport.Open();

        Assert.True(SpinWait.SpinUntil(() => host.Monitor is not null, 5000));
    }

    [Fact]
    public void A_rejected_first_frame_is_resent_while_the_desktop_stays_still()
    {
        using var hub = new BulkPanelHub(new UndimmableDriver { SecondaryMonitor = true });
        var pipe = new RecordingPipe { RejectWrites = 1 };
        Assert.True(hub.Attach(pipe, null));
        var host = new FakeMonitorHost();
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        transport.BindSecondaryMonitor(() => true);

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => transport.SecondaryMonitorState == SecondaryMonitorStates.Active, 8000));
    }

    [Fact]
    public void A_panel_that_keeps_rejecting_frames_is_handshaken_again()
    {
        var driver = new UndimmableDriver { SecondaryMonitor = true, RenegotiateOnRejectedFrames = true };
        using var hub = new BulkPanelHub(driver);
        var pipe = new RecordingPipe { RejectWrites = 3 };
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial", new FakeMonitorHost());
        transport.BindSecondaryMonitor(() => true);

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => driver.Connects >= 2, 10000));
    }

    [Fact]
    public void A_driver_that_did_not_opt_in_is_never_handshaken_again_for_rejected_frames()
    {
        var driver = new UndimmableDriver { SecondaryMonitor = true };
        using var hub = new BulkPanelHub(driver);
        var pipe = new RecordingPipe { RejectWrites = 3 };
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial", new FakeMonitorHost());
        transport.BindSecondaryMonitor(() => true);

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => transport.SecondaryMonitorState == SecondaryMonitorStates.Active, 10000));
        Assert.Equal(1, driver.Connects);
    }

    [Fact]
    public void Secondary_monitor_reports_a_missing_driver()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        Assert.True(hub.Attach(new RecordingPipe(), null));
        var host = new FakeMonitorHost { Failure = SecondaryMonitorStates.DriverMissing };
        using var transport = new BulkPanelStreamTransport(hub, "serial", host);
        transport.BindSecondaryMonitor(() => true);

        transport.ApplySecondaryMonitor();

        Assert.True(SpinWait.SpinUntil(() => transport.SecondaryMonitorState == SecondaryMonitorStates.DriverMissing, 5000));
    }

    [Fact]
    public void Discovery_offers_the_monitor_only_with_a_host()
    {
        using var hub = new BulkPanelHub(new ZMatricesPanelDriver());
        hub.Attach(new RecordingPipe(), null);

        Assert.True(new BulkPanelDiscovery(hub, new FakeMonitorHost()).Discover().Single().Profile.SupportsSecondaryMonitor);
        Assert.False(new BulkPanelDiscovery(hub).Discover().Single().Profile.SupportsSecondaryMonitor);
        Assert.False(new BulkPanelDiscovery(hub, new NullVirtualMonitorHost()).Discover().Single().Profile.SupportsSecondaryMonitor);
    }

    [Fact]
    public async Task StreamSerial_returns_while_the_hub_lock_is_held()
    {
        var driver = new UndimmableDriver();
        using var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(new RecordingPipe(), null));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = Task.Run(() => hub.Exchange(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        }, false));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            var serial = await Task.Run(() => hub.StreamSerial).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(driver.HandlerId, serial);
        }
        finally
        {
            release.Set();
            await hold.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class FakeMonitorHost : IVirtualMonitorHost
    {
        public bool IsAvailable => true;
        public string? Failure { get; init; }
        public FakeMonitor? Monitor { get; private set; }

        public double? CreatedDpi { get; private set; }
        public double? OwnedDisplayDpi(string adapterName) => null;
        public event Action? OwnedDisplayClaimed { add { } remove { } }

        public IVirtualMonitor? Create(int width, int height, double? dpi, CancellationToken ct, out string failureState)
        {
            CreatedDpi = dpi;
            failureState = Failure ?? SecondaryMonitorStates.Failed;
            if (Failure is not null)
            {
                return null;
            }
            Monitor = new FakeMonitor();
            return Monitor;
        }
    }

    private sealed class FakeMonitor : IVirtualMonitor
    {
        private int _frames;
        public ConcurrentQueue<(uint, TouchPhase, int, int)> Touches { get; } = new();
        public bool Disposed { get; private set; }
        public bool IsAlive => !Disposed;

        public bool TryReadFrame(byte[] destination, int timeoutMs, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _frames) == 1)
            {
                destination.AsSpan().Fill(0x80);
                return true;
            }
            ct.WaitHandle.WaitOne(timeoutMs);
            return false;
        }

        public bool InjectTouch(uint pointerId, TouchPhase phase, int x, int y)
        {
            Touches.Enqueue((pointerId, phase, x, y));
            return true;
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>A panel with no backlight command that connects on any pipe.</summary>
    private sealed class UndimmableDriver : IBulkPanelDriver
    {
        public bool SecondaryMonitor { get; init; }
        public bool SupportsSecondaryMonitor => SecondaryMonitor;
        public double? Dpi => SecondaryMonitor ? 225 : null;
        public bool RenegotiateOnRejectedFrames { get; init; }
        public string HandlerId => "test-undimmable";
        public string Name => "Undimmable";
        public int VendorId => 0x1234;
        public IReadOnlyList<int> ProductIds { get; } = new[] { 0x5678 };
        public string Surface => Nexus.Service.Models.Panel.PanelSurfaces.LcdSquare;
        public int Fps => 30;
        public byte WritePipeId => 0x01;
        public byte ReadPipeId => 0;
        public bool NeedsHidChannel => false;
        public int Connects;
        public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid)
        {
            Interlocked.Increment(ref Connects);
            return (16, 16);
        }
        public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra) => pipe.Write(bgra);
        public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid) { }
    }

    private sealed class RecordingPipe : IBulkUsbPipe
    {
        public List<(byte Pipe, byte[] Data)> PipeWrites { get; } = new();
        public ConcurrentBag<byte[]> FrameWrites { get; } = new();
        /// <summary>Every write in order: frame-pipe writes as 0, command writes as their pipe id.</summary>
        public ConcurrentQueue<(byte Pipe, byte[] Data)> Sequence { get; } = new();
        public ConcurrentQueue<byte[]> Input { get; } = new();

        public int RejectWrites;

        public bool Write(ReadOnlySpan<byte> data)
        {
            if (Interlocked.Decrement(ref RejectWrites) >= 0)
            {
                return false;
            }
            FrameWrites.Add(data.ToArray());
            Sequence.Enqueue((0, data.ToArray()));
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data)
        {
            PipeWrites.Add((pipeId, data.ToArray()));
            Sequence.Enqueue((pipeId, data.ToArray()));
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (Input.TryDequeue(out var packet))
            {
                packet.CopyTo(buffer);
                return packet.Length;
            }
            Thread.Sleep(Math.Min(timeoutMs, 20));
            return 0;
        }

        public void Dispose() { }
    }
}
