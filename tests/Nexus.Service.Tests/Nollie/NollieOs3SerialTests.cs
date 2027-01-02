using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Nollie;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Nollie;

/// <summary>
/// NollieOS 3 boards (VID 0x3A59) on the CDC serial port, checked against the
/// fork's NollieCDCController / NollieDevices / NollieControllerDetect, and the
/// guarantee that every earlier-firmware board is driven exactly as before.
/// </summary>
public class NollieOs3SerialTests : IDisposable
{
    public void Dispose() => _hub.Dispose();

    private const string CustomerSerial = "CDAB66F246BE795C";
    private static NollieDevice Os3Eight => NollieProtocol.Lookup(0x3A59, 0x2A08)!;
    private static NollieDevice Os3One => NollieProtocol.Lookup(0x3A59, 0x2A01)!;

    // ── Device table ──

    [Fact]
    public void Os3_one_and_eight_channel_parts_are_serial_with_the_reference_geometry()
    {
        var eight = Os3Eight;
        Assert.Equal("Nollie 8CH OS3", eight.Name);
        Assert.Equal(NollieTransport.Serial, eight.Transport);
        Assert.Equal(8, eight.Channels);
        Assert.Equal(126, eight.MaxLedsPerChannel);
        Assert.Equal(Enumerable.Range(0, 8), Enumerable.Range(0, 8).Select(eight.HardwareChannel));

        var one = Os3One;
        Assert.Equal("Nollie 1CH OS3", one.Name);
        Assert.Equal(NollieTransport.Serial, one.Transport);
        Assert.Equal(1, one.Channels);
        Assert.Equal(630, one.MaxLedsPerChannel);
    }

    [Theory]
    [InlineData(0x2A16)] // Nollie 16CH OS3: compact stream, left to OpenRGB
    [InlineData(0x2A32)] // Nollie 32CH OS3: compact stream, left to OpenRGB
    [InlineData(0x3335)] // Nollie 16 Plus
    [InlineData(0x92A8)] // Nollie 8 Plus (HID)
    public void Other_3a59_models_are_not_in_the_native_table(int pid)
    {
        Assert.Null(NollieProtocol.Lookup(0x3A59, pid));
    }

    [Fact]
    public void Presence_covers_the_os3_vid_and_every_earlier_one()
    {
        Assert.Equal(new[] { 0x3061, 0x16D2, 0x16D5, 0x3A59 }, NollieProtocol.VendorIds);
    }

    /// <summary>Every row that existed before NollieOS 3, field for field.</summary>
    [Fact]
    public void Earlier_firmware_rows_are_unchanged()
    {
        var expected = new (int Vid, int Pid, string Name, int Ch, int Max, NollieTransport T, int If, int Stride)[]
        {
            (0x3061, 0x4714, "Nollie 32CH", 32, 256, NollieTransport.Wide, -1, 25),
            (0x3061, 0x4716, "Nollie 16CH", 16, 256, NollieTransport.Wide, -1, 25),
            (0x16D2, 0x1F01, "Nollie 8CH", 8, 126, NollieTransport.Chunked, -1, 6),
            (0x16D2, 0x1F11, "Nollie 1CH", 1, 630, NollieTransport.Chunked, -1, 30),
            (0x16D2, 0x1616, "Nollie 28 12", 1, 42, NollieTransport.Chunked, -1, 2),
            (0x16D2, 0x1617, "Nollie 28 L1", 8, 525, NollieTransport.Chunked, -1, 25),
            (0x16D2, 0x1618, "Nollie 28 L2", 8, 525, NollieTransport.Chunked, -1, 25),
            (0x16D5, 0x4714, "Nollie 32_OS2", 32, 256, NollieTransport.Wide, -1, 25),
            (0x16D5, 0x4716, "Nollie 16_OS2", 16, 256, NollieTransport.Wide, -1, 25),
            (0x16D5, 0x1F01, "Nollie 8_OS2", 8, 126, NollieTransport.Chunked, -1, 6),
            (0x16D5, 0x1F11, "Nollie 1_OS2", 1, 630, NollieTransport.Chunked, -1, 30),
            (0x16D5, 0x2A32, "Nollie 32_OS2_1", 32, 256, NollieTransport.Wide, 0, 25),
            (0x16D5, 0x2A16, "Nollie 16_OS2_1", 16, 256, NollieTransport.Wide, 0, 25),
            (0x16D5, 0x2A08, "Nollie 8_OS2_1", 8, 126, NollieTransport.Chunked, 2, 6),
            (0x16D5, 0x2C08, "Prism8 8_OS2_1", 8, 126, NollieTransport.Chunked, 2, 6),
            (0x16D5, 0x2A01, "Nollie 1_OS2_1", 1, 630, NollieTransport.Chunked, 2, 30),
        };
        var earlier = NollieProtocol.Devices.Where(d => d.VendorId != 0x3A59).ToArray();
        Assert.Equal(expected.Length, earlier.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            var e = expected[i];
            var d = earlier[i];
            Assert.Equal((e.Vid, e.Pid, e.Name, e.Ch, e.Max, e.T, e.If, e.Stride),
                (d.VendorId, d.ProductId, d.Name, d.Channels, d.MaxLedsPerChannel, d.Transport, d.InterfaceNumber, d.ChunkStride));
        }
    }

    [Fact]
    public void Os3_boards_take_no_standalone_hand_off_or_count_handshake()
    {
        foreach (var d in new[] { Os3Eight, Os3One })
        {
            Assert.False(NollieProtocol.SupportsStandalone(d));
            Assert.False(NollieProtocol.SupportsBuiltInEffect(d));
            Assert.False(d.WantsLedCountHandshake);
            Assert.False(NollieProtocol.WriteRelease(new byte[64], d));
        }
    }

    // ── Frame bytes (NollieCDCController::SetChannelLEDs + BuildBlockFrame) ──

    /// <summary>The fork's block frame, rebuilt independently: frame_buf blocks of 63 bytes, index first, then 0xFF.</summary>
    private static byte[] ReferenceBlockFrame(NollieDevice d, byte[] frameBuf, int count0)
    {
        var numLeds = d.Channels == 1 ? Math.Max(21, count0) : d.Channels * d.MaxLedsPerChannel;
        var blocks = (numLeds + 20) / 21;
        var packet = new byte[(blocks + 1) * 64];
        for (var b = 0; b < blocks; b++)
        {
            var src = b * 63;
            var size = Math.Min(63, frameBuf.Length - src);
            packet[b * 64] = (byte)b;
            Array.Copy(frameBuf, src, packet, b * 64 + 1, size);
        }
        packet[blocks * 64] = 0xFF;
        return packet;
    }

    private static byte[] Rgb(int leds, int seed)
    {
        var rgb = new byte[leds * 3];
        for (var i = 0; i < rgb.Length; i++) rgb[i] = (byte)(seed + i * 7);
        return rgb;
    }

    [Fact]
    public void Eight_channel_frame_is_every_block_of_every_channel_then_show()
    {
        var d = Os3Eight;
        var frame = new byte[NollieProtocol.SerialFrameBytes(d)];
        var ch0 = Rgb(26, 1);
        var ch3 = Rgb(78, 50);
        Assert.Equal(26, NollieProtocol.WriteSerialChannel(frame, d, 0, ch0));
        Assert.Equal(78, NollieProtocol.WriteSerialChannel(frame, d, 3, ch3));

        var expectedBuf = new byte[8 * 126 * 3];
        void Grb(byte[] rgb, int channel)
        {
            for (var i = 0; i < rgb.Length / 3; i++)
            {
                var o = (channel * 126 + i) * 3;
                expectedBuf[o] = rgb[i * 3 + 1];
                expectedBuf[o + 1] = rgb[i * 3];
                expectedBuf[o + 2] = rgb[i * 3 + 2];
            }
        }
        Grb(ch0, 0);
        Grb(ch3, 3);
        Assert.Equal(expectedBuf, frame);

        var packet = new byte[NollieProtocol.SerialPacketCapacity(d)];
        var length = NollieProtocol.WriteSerialFrame(packet, d, frame, 0);
        Assert.Equal(49 * 64, length);
        Assert.Equal(ReferenceBlockFrame(d, expectedBuf, 0), packet[..length]);

        // Spot checks against the layout: channel 3 starts at block 18, GRB.
        Assert.Equal(18, packet[18 * 64]);
        Assert.Equal(ch3[1], packet[18 * 64 + 1]);
        Assert.Equal(ch3[0], packet[18 * 64 + 2]);
        Assert.Equal(0xFF, packet[48 * 64]);
        Assert.All(packet[(48 * 64 + 1)..length], b => Assert.Equal(0, b));
    }

    [Fact]
    public void A_channel_write_blanks_the_rest_of_its_slot_and_clamps_to_the_ceiling()
    {
        var d = Os3Eight;
        var frame = new byte[NollieProtocol.SerialFrameBytes(d)];
        NollieProtocol.WriteSerialChannel(frame, d, 2, Rgb(126, 9));
        Assert.Equal(126, NollieProtocol.WriteSerialChannel(frame, d, 2, Rgb(200, 9)));
        NollieProtocol.WriteSerialChannel(frame, d, 2, Rgb(4, 3));
        Assert.All(frame[((2 * 126 + 4) * 3)..((3 * 126) * 3)], b => Assert.Equal(0, b));
        Assert.Equal(0, NollieProtocol.WriteSerialChannel(frame, d, 8, Rgb(4, 3)));
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(21, 1)]
    [InlineData(22, 2)]
    [InlineData(630, 30)]
    [InlineData(700, 30)]
    public void One_channel_frame_carries_only_the_blocks_its_count_needs(int leds, int blocks)
    {
        var d = Os3One;
        var frame = new byte[NollieProtocol.SerialFrameBytes(d)];
        var written = NollieProtocol.WriteSerialChannel(frame, d, 0, Rgb(leds, 4));
        var packet = new byte[NollieProtocol.SerialPacketCapacity(d)];
        var length = NollieProtocol.WriteSerialFrame(packet, d, frame, written);
        Assert.Equal((blocks + 1) * 64, length);
        Assert.Equal(ReferenceBlockFrame(d, frame, written), packet[..length]);
    }

    [Fact]
    public void Wire_time_matches_the_reference_driver()
    {
        Assert.Equal(126 * 30 + 1000, NollieProtocol.SerialWireTimeMicros(Os3Eight, 0));
        Assert.Equal(1 * 21 * 2784 / 100 + 400, NollieProtocol.SerialWireTimeMicros(Os3One, 5));
        Assert.Equal(30 * 21 * 2784 / 100 + 400, NollieProtocol.SerialWireTimeMicros(Os3One, 630));
    }

    // ── Controller ──

    /// <summary>Records writes. <see cref="Block"/> holds a write until <see cref="Release"/> or Dispose; <see cref="HoldDispose"/> holds Dispose until <see cref="ReleaseDispose"/>.</summary>
    private sealed class FakeLink : INollieLink
    {
        private readonly object _lock = new();
        private readonly List<byte[]> _writes = new();
        private readonly ManualResetEventSlim _open = new(true);
        private readonly ManualResetEventSlim _disposeOpen = new(true);

        public FakeLink(string path, string? serial) { Path = path; Serial = serial; }
        public string Path { get; }
        public string? Serial { get; }
        public volatile bool WriteResult = true;
        public Exception? WriteThrows;
        public Action? DuringWrite;
        public ManualResetEventSlim WriteEntered { get; } = new();
        public ManualResetEventSlim DisposedEvent { get; } = new();
        public bool Disposed => DisposedEvent.IsSet;

        public byte[][] Writes { get { lock (_lock) return _writes.ToArray(); } }
        public void ClearWrites() { lock (_lock) _writes.Clear(); }
        public void Block() => _open.Reset();
        public void Release() => _open.Set();
        public void HoldDispose() => _disposeOpen.Reset();
        public void ReleaseDispose() => _disposeOpen.Set();

        public bool Write(ReadOnlySpan<byte> data)
        {
            var copy = data.ToArray();
            WriteEntered.Set();
            if (WriteThrows is { } ex) throw ex;
            DuringWrite?.Invoke();
            _open.Wait();
            lock (_lock) _writes.Add(copy);
            return WriteResult;
        }

        public void Dispose()
        {
            _disposeOpen.Wait();
            DisposedEvent.Set();
            _open.Set();
        }
    }

    /// <summary>Bounds a wait on a signal, so a regression fails the test rather than hanging it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private long _ticks = 1;
    private readonly List<TimeSpan> _sleeps = new();

    /// <summary>A serial controller on the fake clock whose sends run only through <see cref="Send"/>, on the test thread.</summary>
    private NollieController Serial(FakeLink link, NollieDevice spec, bool thread = false)
        => new(link, spec, () => Interlocked.Read(ref _ticks), s =>
        {
            lock (_sleeps) _sleeps.Add(s);
            Interlocked.Add(ref _ticks, (long)(s.TotalSeconds * Stopwatch.Frequency) + 1);
        }, serialThread: thread);

    private static bool Send(NollieController c) => c.SerialSender!.SendPending();

    [Fact]
    public void Channels_are_buffered_and_the_latch_sends_one_frame()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        using var c = Serial(link, Os3Eight);
        Assert.True(c.SendChannel(0, Rgb(26, 1)));
        Assert.True(c.SendChannel(3, Rgb(78, 50)));
        Assert.False(Send(c));
        Assert.Empty(link.Writes);

        Interlocked.Add(ref _ticks, Stopwatch.Frequency * 3);
        Assert.True(c.SendLatch());
        Assert.True(Send(c));
        Assert.False(Send(c));

        var frame = new byte[NollieProtocol.SerialFrameBytes(Os3Eight)];
        NollieProtocol.WriteSerialChannel(frame, Os3Eight, 0, Rgb(26, 1));
        NollieProtocol.WriteSerialChannel(frame, Os3Eight, 3, Rgb(78, 50));
        var expected = ReferenceBlockFrame(Os3Eight, frame, 0);
        // First frame goes out twice, the second after the board's wire time.
        var writes = link.Writes;
        Assert.Equal(2, writes.Length);
        Assert.All(writes, w => Assert.Equal(expected, w));
        TimeSpan sleep;
        lock (_sleeps) sleep = Assert.Single(_sleeps);
        Assert.InRange(sleep.TotalMilliseconds, 4.7, 4.8);
    }

    [Fact]
    public void A_steady_stream_sends_once_per_frame_and_a_two_second_gap_resends()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        using var c = Serial(link, Os3Eight);
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        Assert.True(Send(c));
        Assert.Equal(2, link.Writes.Length);
        link.ClearWrites();

        Interlocked.Add(ref _ticks, Stopwatch.Frequency / 30);
        c.SendChannel(1, Rgb(3, 1));
        c.SendLatch();
        Assert.True(Send(c));
        var single = Assert.Single(link.Writes);
        // The buffer was blanked: channel 0 not sent this tick is dark.
        Assert.All(single[1..64], b => Assert.Equal(0, b));
        Assert.Equal(6, single[6 * 64]);
        Assert.NotEqual(0, single[6 * 64 + 1] | single[6 * 64 + 2] | single[6 * 64 + 3]);

        link.ClearWrites();
        Interlocked.Add(ref _ticks, Stopwatch.Frequency * 2 + Stopwatch.Frequency / 10);
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        Assert.True(Send(c));
        Assert.Equal(2, link.Writes.Length);
    }

    [Fact]
    public void A_frame_posted_while_one_waits_replaces_it()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        using var c = Serial(link, Os3Eight);
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        c.SendChannel(0, Rgb(3, 200));
        c.SendLatch();
        Assert.True(Send(c));
        Assert.False(Send(c));
        var frame = new byte[NollieProtocol.SerialFrameBytes(Os3Eight)];
        NollieProtocol.WriteSerialChannel(frame, Os3Eight, 0, Rgb(3, 200));
        var expected = ReferenceBlockFrame(Os3Eight, frame, 0);
        Assert.All(link.Writes, w => Assert.Equal(expected, w));
    }

    [Fact]
    public void One_channel_latch_sizes_the_frame_from_the_channel_count()
    {
        var link = new FakeLink("/dev/ttyACM0", "S1");
        using var c = Serial(link, Os3One);
        c.SendChannel(0, Rgb(40, 2));
        c.SendLatch();
        Assert.True(Send(c));
        var writes = link.Writes;
        Assert.Equal(2, writes.Length);
        Assert.All(writes, w => Assert.Equal(3 * 64, w.Length));
    }

    [Fact]
    public void Serial_boards_refuse_standalone_release_and_count_handshake_without_writing()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        using var c = Serial(link, Os3Eight);
        Assert.False(c.SendStandalone(false, false, 1, 2, 3));
        Assert.False(c.Release(false, false, 1, 2, 3));
        Assert.False(c.SendLedCounts(new[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        Assert.False(Send(c));
        Assert.Empty(link.Writes);
        Assert.False(c.IsReleased);
    }

    [Fact]
    public void Failed_serial_writes_count_toward_the_reattach()
    {
        var link = new FakeLink("COM6", CustomerSerial) { WriteResult = false };
        using var c = Serial(link, Os3Eight);
        c.SendChannel(0, Rgb(3, 1));
        Assert.True(c.SendLatch());
        Assert.True(Send(c));
        Assert.Equal(2, c.ConsecutiveWriteFailures);
    }

    [Fact]
    public void A_write_that_throws_counts_as_a_failure_and_the_sender_keeps_going()
    {
        var link = new FakeLink("COM-throws", CustomerSerial) { WriteThrows = new InvalidOperationException("port gone") };
        using var c = Serial(link, Os3Eight);
        var warnings = new List<string>();
        void Collect(string line) { if (line.Contains("COM-throws", StringComparison.Ordinal)) lock (warnings) warnings.Add(line); }
        Nexus.Service.Platform.ServiceLog.LineWritten += Collect;
        try
        {
            for (var i = 1; i <= 2; i++)
            {
                c.SendChannel(0, Rgb(3, 1));
                c.SendLatch();
                Assert.True(Send(c));
                Assert.Equal(i, c.ConsecutiveWriteFailures);
            }
            link.WriteThrows = null;
            c.SendChannel(0, Rgb(3, 1));
            c.SendLatch();
            Assert.True(Send(c));
            Assert.Equal(0, c.ConsecutiveWriteFailures);
            Assert.NotEmpty(link.Writes);
        }
        finally
        {
            Nexus.Service.Platform.ServiceLog.LineWritten -= Collect;
        }
        lock (warnings) Assert.Single(warnings);
    }

    [Fact]
    public void A_write_that_finishes_after_the_detach_reports_nothing()
    {
        var link = new FakeLink("COM6", CustomerSerial) { WriteResult = false };
        using var hub = new NollieHub();
        var c = Serial(link, Os3Eight);
        hub.Attach(c);
        link.DuringWrite = () => hub.Detach(c.DeviceId);
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        Assert.True(Send(c));
        Assert.Single(link.Writes);
        Assert.Equal(0, c.ConsecutiveWriteFailures);
    }

    /// <summary>A board that stops reading blocks only its own sender: the frame writer, other Nollies and the detach go on.</summary>
    [Fact]
    public async Task A_stalled_serial_board_delays_neither_other_controllers_nor_its_detach()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        link.Block();
        link.HoldDispose();
        var hidSpec = NollieProtocol.Lookup(0x16D5, 0x2A08)!;
        var hid = new NollieLightingDeviceProviderTests.FakeHidDevice(0x16D5, 0x2A08, "hid-path", "OLD");
        using var hub = new NollieHub();
        var stalled = Serial(link, Os3Eight, thread: true);
        hub.Attach(stalled);
        hub.Attach(new NollieController(hid, hidSpec));

        stalled.SendChannel(0, Rgb(21, 0));
        stalled.SendLatch();
        Assert.True(link.WriteEntered.Wait(Bound));

        var ticks = System.Threading.Tasks.Task.Run(() =>
        {
            for (var tick = 0; tick < 10; tick++)
            {
                foreach (var c in hub.Controllers)
                {
                    Assert.True(c.SendChannel(0, Rgb(21, tick)));
                    Assert.True(c.SendLatch());
                }
            }
        });
        await ticks.WaitAsync(Bound);
        Assert.Equal(20, hid.Writes.Count);
        Assert.Empty(link.Writes);

        var detach = System.Threading.Tasks.Task.Run(() => hub.Detach(stalled.DeviceId));
        await detach.WaitAsync(Bound);
        Assert.False(stalled.IsAttached);
        Assert.False(stalled.SendLatch());
        Assert.False(link.Disposed);
        Assert.True(hub.IsClosing("COM6"));

        link.ReleaseDispose();
        await stalled.Closed.WaitAsync(Bound);
        Assert.True(link.Disposed);
        Assert.False(hub.IsClosing("COM6"));
    }

    [Fact]
    public void The_card_ids_are_the_ones_earlier_firmware_saved_under()
    {
        var c = Serial(new FakeLink("COM6", CustomerSerial), Os3Eight);
        Assert.Equal($"nollie-s-{CustomerSerial}", c.DeviceId);
        Assert.Equal(
            Enumerable.Range(0, 8).Select(i => $"nollie-s-{CustomerSerial}:ch{i}"),
            Os3Eight.Ports.Select(p => NollieLightingDeviceProvider.PortId(c.DeviceId, p)));

        var noSerial = Serial(new FakeLink("COM6", ""), Os3Eight);
        Assert.Equal("nollie-p-COM6", noSerial.DeviceId);
    }

    /// <summary>The OS2.1 8CH over HID, through the link adapter: report bytes as the protocol writers produce them.</summary>
    [Fact]
    public void Earlier_firmware_hid_reports_are_unchanged()
    {
        var spec = NollieProtocol.Lookup(0x16D5, 0x2A08)!;
        var hid = new NollieLightingDeviceProviderTests.FakeHidDevice(0x16D5, 0x2A08, "hid-path", CustomerSerial);
        var c = new NollieController(hid, spec);
        Assert.Equal($"nollie-s-{CustomerSerial}", c.DeviceId);
        var rgb = Rgb(26, 1);
        Assert.True(c.SendChannel(2, rgb));
        Assert.True(c.SendLatch());

        var expected = new List<byte[]>();
        for (var chunk = 0; chunk < 2; chunk++)
        {
            var report = new byte[65];
            var len = Math.Min(63, rgb.Length - chunk * 63);
            NollieProtocol.WriteChunk(report, spec, 2, chunk, rgb.AsSpan(chunk * 63, len));
            expected.Add(report);
        }
        var latch = new byte[65];
        NollieProtocol.WriteLatch(latch);
        expected.Add(latch);
        Assert.Equal(expected, hid.Writes);
        Assert.Equal(12, hid.Writes[0][1]);
        Assert.Equal(rgb[1], hid.Writes[0][2]);
        Assert.Equal(0xFF, hid.Writes[2][1]);
    }

    // ── Detector claims ──

    [Fact]
    public void Os3_one_and_eight_channel_detectors_are_claimed_and_the_rest_left_to_openrgb()
    {
        var claim = NativeDetectorClaims.All.Single(c => c.Key == NativeDetectorClaims.Nollie);
        Assert.Equal(new[]
        {
            "Nollie 32CH", "Nollie 16CH", "Nollie 8CH", "Nollie 1CH", "Nollie 28 12", "Nollie 28 L1",
            "Nollie 28 L2", "Nollie 32_OS2", "Nollie 16_OS2", "Nollie 8_OS2", "Nollie 1_OS2",
            "Nollie 32_OS2_1", "Nollie 16_OS2_1", "Nollie 8_OS2_1", "Prism8 8_OS2_1", "Nollie 1_OS2_1",
            "Nollie 8CH OS3", "Nollie 1CH OS3",
        }, claim.Detectors);
        Assert.Equal(new[] { "nollie" }, claim.Handlers);

        foreach (var macOS in new[] { false, true })
        {
            var on = NativeDetectorClaims.ResolveDisabled(_ => true, macOS);
            var off = NativeDetectorClaims.ResolveDisabled(_ => false, macOS);
            foreach (var held in new[] { "Nollie 8CH OS3", "Nollie 1CH OS3" })
            {
                Assert.Contains(held, on);
                Assert.Contains(held, off);
            }
            foreach (var left in new[] { "Nollie 16CH OS3", "Nollie 32CH OS3", "Nollie 16 Plus", "Nollie 8 Plus" })
            {
                Assert.DoesNotContain(left, on);
                Assert.DoesNotContain(left, off);
            }
        }
    }

    [Fact]
    public void Every_native_row_has_a_catalog_entry()
    {
        var native = Nexus.Service.Peripherals.AllSupportedDevices.All
            .Where(d => d.Source == "nexus")
            .Select(d => (d.VendorId.ToUpperInvariant(), d.ProductId.ToUpperInvariant()))
            .ToHashSet();
        foreach (var d in NollieProtocol.Devices)
        {
            Assert.Contains(($"0X{d.VendorId:X4}", $"0X{d.ProductId:X4}"), native);
        }
    }

    // ── Connection worker ──

    private sealed class Bus : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Entries { get; } = new();
        public List<UsbDeviceEntry> Enumerate() => new(Entries);
    }

    private sealed class Hid : IHidEnumerator
    {
        public List<HidDeviceInfo> Infos { get; } = new();
        public List<NollieLightingDeviceProviderTests.FakeHidDevice> Devices { get; } = new();
        public List<string> Opened { get; } = new();
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId)
            => Infos.Where(i => i.VendorId == vendorId && i.ProductId == productId).ToList();
        public IReadOnlyList<HidDeviceInfo> FindAll() => Infos.ToList();
        public IHidDevice? Open(string path, bool forInput = false)
        {
            Opened.Add(path);
            return Devices.FirstOrDefault(d => d.Path == path);
        }
    }

    private sealed class Ports : INollieSerialPorts
    {
        public List<(int Vid, int Pid, NollieSerialPortInfo Port)> Present { get; } = new();
        public bool OpenFails { get; set; }
        public Exception? OpenThrows { get; set; }
        public Exception? FindThrows { get; set; }
        public List<(int, int)> FindCalls { get; } = new();
        public Dictionary<string, FakeLink> Links { get; } = new();

        public IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId)
        {
            FindCalls.Add((vendorId, productId));
            if (FindThrows is not null) throw FindThrows;
            return Present.Where(p => p.Vid == vendorId && p.Pid == productId).Select(p => p.Port).ToList();
        }

        public INollieLink? Open(NollieSerialPortInfo port)
        {
            if (OpenThrows is not null) throw OpenThrows;
            if (OpenFails) return null;
            var link = new FakeLink(port.PortName, port.Serial);
            Links[port.PortName] = link;
            return link;
        }
    }

    private readonly NollieHub _hub = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly Bus _bus = new();
    private readonly Hid _hid = new();
    private readonly Ports _ports = new();
    private long _now;

    private NollieConnectionWorker Worker(IConfigStore? store = null)
    {
        store ??= _store;
        var provider = new NollieLightingDeviceProvider(_hub, store, new Np50IdentifyTracker());
        return new NollieConnectionWorker(_hid, _hub, provider, new DeviceControlGate(store), store,
            new HardwarePresence(_bus), () => _now, serialPorts: _ports);
    }

    /// <summary>A USB device that is no Nollie, so the bus reads as enumerated while the boards come and go.</summary>
    private static UsbDeviceEntry Keyboard => new() { VendorId = 0x046D, ProductId = 0xC33F, Serial = "KB" };

    /// <summary>The customer's board after the update: 3A59:2A08, its vendor HID interface 2 still present, plus COM6.</summary>
    private void PlugOs3Eight(string portSerial = CustomerSerial)
    {
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x2A08, Serial = CustomerSerial });
        _hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = 0x3A59, ProductId = 0x2A08, Path = "hid-mi02", Serial = CustomerSerial,
            UsagePage = 0xFF00, Usage = 0x0001, OutputReportByteLength = 65,
        });
        _ports.Present.Add((0x3A59, 0x2A08, new NollieSerialPortInfo("COM6", portSerial)));
    }

    [Fact]
    public void An_os3_board_attaches_on_its_serial_port_under_its_saved_id_and_keeps_its_saved_counts()
    {
        var id = $"nollie-s-{CustomerSerial}";
        _store.Update(s =>
        {
            var saved = new[] { 26, 52, 78, 78, 0, 0, 0, 0 };
            for (var ch = 0; ch < 8; ch++) s.Devices.ZoneLedCounts[$"{id}:ch{ch}"] = saved[ch];
        });
        var before = new Dictionary<string, int>(_store.Load().Devices.ZoneLedCounts);
        PlugOs3Eight();

        Worker().Tick();

        var c = Assert.Single(_hub.Controllers);
        Assert.Equal(id, c.DeviceId);
        Assert.Equal("COM6", c.Path);
        Assert.Same(Os3Eight, c.Spec);
        Assert.Empty(_hid.Opened);
        Assert.Equal(before, _store.Load().Devices.ZoneLedCounts);
    }

    [Fact]
    public void A_port_serial_in_another_case_takes_the_hid_serial()
    {
        PlugOs3Eight(CustomerSerial.ToLowerInvariant());
        Worker().Tick();
        Assert.Equal($"nollie-s-{CustomerSerial}", Assert.Single(_hub.Controllers).DeviceId);
    }

    [Fact]
    public void A_port_that_will_not_open_is_retried_and_attaches_once_free()
    {
        PlugOs3Eight();
        _ports.OpenFails = true;
        var worker = Worker();
        worker.Tick();
        Assert.Empty(_hub.Controllers);

        _ports.OpenFails = false;
        worker.Tick();
        Assert.Single(_hub.Controllers);
    }

    [Fact]
    public void A_devnode_whose_port_has_not_landed_is_retried()
    {
        PlugOs3Eight();
        var port = _ports.Present[0];
        _ports.Present.Clear();
        var worker = Worker();
        worker.Tick();
        Assert.Empty(_hub.Controllers);

        _ports.Present.Add(port);
        worker.Tick();
        Assert.Single(_hub.Controllers);

        var calls = _ports.FindCalls.Count;
        worker.Tick();
        Assert.Equal(calls, _ports.FindCalls.Count);
    }

    [Fact]
    public void Unplugging_an_os3_board_detaches_it_and_closes_the_port()
    {
        PlugOs3Eight();
        var worker = Worker();
        worker.Tick();
        Assert.Single(_hub.Controllers);

        _bus.Entries.Clear();
        _ports.Present.Clear();
        worker.Tick();
        Assert.Empty(_hub.Controllers);
        Assert.True(_ports.Links["COM6"].DisposedEvent.Wait(Bound));
    }

    [Fact]
    public async Task A_board_detached_for_failed_writes_is_not_reopened_until_its_port_has_closed()
    {
        PlugOs3Eight();
        var link = new FakeLink("COM6", CustomerSerial) { WriteResult = false };
        var c = Serial(link, Os3Eight);
        _hub.Attach(c);
        var worker = Worker();
        worker.Tick();
        Assert.Empty(_ports.Links);

        for (var i = 0; i < 2; i++)
        {
            c.SendChannel(0, Rgb(3, 1));
            c.SendLatch();
            Assert.True(Send(c));
        }
        Assert.Equal(3, c.ConsecutiveWriteFailures);
        link.HoldDispose();
        worker.Tick();
        Assert.Empty(_hub.Controllers);

        worker.Tick();
        Assert.Empty(_ports.Links);
        Assert.Empty(_hub.Controllers);

        link.ReleaseDispose();
        await c.Closed.WaitAsync(Bound);
        worker.Tick();
        Assert.Equal("COM6", Assert.Single(_hub.Controllers).Path);
        Assert.True(_ports.Links.ContainsKey("COM6"));
    }

    [Fact]
    public void A_board_that_leaves_and_returns_without_a_port_starts_its_settle_count_over()
    {
        PlugOs3Eight();
        var entries = _bus.Entries.ToList();
        _bus.Entries.Add(Keyboard);
        _ports.Present.Clear();
        var worker = Worker();
        for (var i = 0; i < NollieConnectionWorker.NoPortSettleReconciles + 2; i++) worker.Tick();
        Assert.Equal(NollieConnectionWorker.NoPortSettleReconciles, _ports.FindCalls.Count);

        _bus.Entries.RemoveAll(e => e.VendorId == 0x3A59);
        worker.Tick();
        _bus.Entries.AddRange(entries);
        for (var i = 0; i < NollieConnectionWorker.NoPortSettleReconciles + 2; i++) worker.Tick();
        Assert.Equal(2 * NollieConnectionWorker.NoPortSettleReconciles, _ports.FindCalls.Count);
    }

    [Fact]
    public void An_empty_bus_from_a_failed_enumeration_keeps_the_no_port_count()
    {
        PlugOs3Eight();
        var entries = _bus.Entries.ToList();
        _ports.Present.Clear();
        var worker = Worker();
        for (var i = 0; i < NollieConnectionWorker.NoPortSettleReconciles + 2; i++) worker.Tick();
        Assert.Equal(NollieConnectionWorker.NoPortSettleReconciles, _ports.FindCalls.Count);

        _bus.Entries.Clear();
        worker.Tick();
        _bus.Entries.AddRange(entries);
        for (var i = 0; i < NollieConnectionWorker.NoPortSettleReconciles + 2; i++) worker.Tick();
        // One lookup on the changed bus, which settles at once: the count carried over.
        Assert.Equal(NollieConnectionWorker.NoPortSettleReconciles + 1, _ports.FindCalls.Count);
    }

    /// <summary>Hands <see cref="Read"/> a document of its own, so a lookup that skipped the read lock finds nothing.</summary>
    private sealed class ReadViewStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();
        public NexusSettings ReadView { get; } = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Read(Action<NexusSettings> reader) => reader(ReadView);
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    [Fact]
    public void Saved_ids_for_the_casing_are_read_through_the_store_read()
    {
        const string savedSerial = "cdab66f246be795c";
        var store = new ReadViewStore();
        store.ReadView.Lighting.DeviceLayouts[$"nollie-s-{savedSerial}:ch0"] = new DeviceLayout();
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x2A08, Serial = CustomerSerial });
        _ports.Present.Add((0x3A59, 0x2A08, new NollieSerialPortInfo("COM6", CustomerSerial)));

        Worker(store).Tick();

        Assert.Equal($"nollie-s-{savedSerial}", Assert.Single(_hub.Controllers).DeviceId);
    }

    // ── Hub close tracking ──

    [Fact]
    public async Task A_pending_close_leaves_the_closing_list_once_it_finishes_with_no_lookup()
    {
        using var hub = new NollieHub();
        var link = new FakeLink("COM6", CustomerSerial);
        link.HoldDispose();
        var c = Serial(link, Os3Eight);
        hub.Attach(c);
        hub.Detach(c.DeviceId);
        Assert.Equal(1, hub.ClosingCount);

        link.ReleaseDispose();
        await c.Closed.WaitAsync(Bound);
        Assert.True(SpinWait.SpinUntil(() => hub.ClosingCount == 0, Bound));
    }

    [Fact]
    public async Task Disposing_the_hub_clears_pending_closes()
    {
        var hub = new NollieHub();
        var link = new FakeLink("COM6", CustomerSerial);
        link.HoldDispose();
        var c = Serial(link, Os3Eight);
        hub.Attach(c);
        hub.Detach(c.DeviceId);
        Assert.Equal(1, hub.ClosingCount);

        hub.Dispose();
        Assert.Equal(0, hub.ClosingCount);
        link.ReleaseDispose();
        await c.Closed.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_close_still_pending_past_the_bound_is_logged_once()
    {
        using var hub = new NollieHub(TimeSpan.FromMilliseconds(1));
        var link = new FakeLink("COM-hung", CustomerSerial);
        link.HoldDispose();
        var c = Serial(link, Os3Eight);
        var lines = new List<string>();
        using var logged = new ManualResetEventSlim();
        void Collect(string line)
        {
            if (!line.Contains("COM-hung", StringComparison.Ordinal)) return;
            lock (lines) lines.Add(line);
            logged.Set();
        }
        Nexus.Service.Platform.ServiceLog.LineWritten += Collect;
        try
        {
            hub.Attach(c);
            hub.Detach(c.DeviceId);
            Assert.True(logged.Wait(Bound));
            Assert.True(hub.IsClosing("COM-hung"));

            link.ReleaseDispose();
            await c.Closed.WaitAsync(Bound);
            Assert.True(SpinWait.SpinUntil(() => hub.ClosingCount == 0, Bound));
        }
        finally
        {
            Nexus.Service.Platform.ServiceLog.LineWritten -= Collect;
        }
        lock (lines) Assert.Contains("still closing", Assert.Single(lines));
    }

    // ── Windows port lookup ──

    private sealed class Devnodes : WindowsNollieSerialDiscovery.IDevnodes
    {
        public List<string> Ids { get; } = new();
        public Dictionary<string, string> Ports { get; } = new();
        public Dictionary<string, string> Parents { get; } = new();
        public Dictionary<string, uint> LocateResults { get; } = new();
        public Dictionary<string, uint> Caps { get; } = new();
        private readonly List<string> _byInst = new();

        public IEnumerable<string> PresentUsbIds() => Ids;
        public string PortName(string instanceId) => Ports.TryGetValue(instanceId, out var p) ? p : "";

        public uint Locate(string instanceId, out uint devInst)
        {
            _byInst.Add(instanceId);
            devInst = (uint)_byInst.Count;
            return LocateResults.TryGetValue(instanceId, out var cr) ? cr : WindowsNollieSerialDiscovery.CrSuccess;
        }

        public string UsbDeviceId(uint devInst, string instanceId)
            => Parents.TryGetValue(_byInst[(int)devInst - 1], out var parent) ? parent : instanceId;

        public bool TryCapabilities(uint devInst, out uint caps) => Caps.TryGetValue(_byInst[(int)devInst - 1], out caps);

        /// <summary>An OS3 8CH's CDC function on <paramref name="port"/> under a composite parent with this serial tail.</summary>
        public void AddBoard(string port, string serialTail, bool uniqueSerial = true)
        {
            var parent = $@"USB\VID_3A59&PID_2A08\{serialTail}";
            var function = $@"USB\VID_3A59&PID_2A08&MI_00\7&{serialTail}&0&0000";
            Ids.Add(parent);
            Ids.Add(function);
            Ports[function] = port;
            Parents[function] = parent;
            Caps[parent] = uniqueSerial ? WindowsNollieSerialDiscovery.DevcapUniqueId : 0;
        }
    }

    [Fact]
    public void Windows_lookup_reads_the_port_and_the_composite_parent_serial()
    {
        var d = new Devnodes();
        d.AddBoard("COM6", CustomerSerial);
        d.AddBoard("COM7", "6&2A3B&0&1", uniqueSerial: false);
        Assert.Equal(new[] { ("COM6", CustomerSerial), ("COM7", "") }, WindowsNollieSerialDiscovery.FindIn(d, 0x3A59, 0x2A08));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Windows_lookup_skips_a_devnode_that_left_mid_walk(bool parentLeft)
    {
        var d = new Devnodes();
        d.AddBoard("COM6", CustomerSerial);
        d.AddBoard("COM7", "LEFT");
        var left = parentLeft ? d.Parents.Single(p => p.Value.EndsWith("LEFT", StringComparison.Ordinal)).Value
                              : d.Ports.Single(p => p.Value == "COM7").Key;
        d.LocateResults[left] = WindowsNollieSerialDiscovery.CrNoSuchDevnode;
        Assert.Equal(new[] { ("COM6", CustomerSerial) }, WindowsNollieSerialDiscovery.FindIn(d, 0x3A59, 0x2A08));
    }

    [Fact]
    public void Windows_lookup_throws_when_a_present_devnode_cannot_be_read()
    {
        var d = new Devnodes();
        d.AddBoard("COM6", CustomerSerial);
        d.LocateResults[d.Ports.Single().Key] = 0x1F;
        Assert.Throws<InvalidOperationException>(() => WindowsNollieSerialDiscovery.FindIn(d, 0x3A59, 0x2A08));
    }

    [Fact]
    public void An_os2_board_with_the_same_pid_still_attaches_over_hid_and_never_looks_for_a_port()
    {
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x16D5, ProductId = 0x2A08, Serial = CustomerSerial });
        var device = new NollieLightingDeviceProviderTests.FakeHidDevice(0x16D5, 0x2A08, "hid-os2", CustomerSerial);
        _hid.Devices.Add(device);
        _hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = 0x16D5, ProductId = 0x2A08, Path = "hid-os2", Serial = CustomerSerial,
            UsagePage = 0xFF00, Usage = 0x0001, OutputReportByteLength = 65,
        });

        Worker().Tick();

        var c = Assert.Single(_hub.Controllers);
        Assert.Equal($"nollie-s-{CustomerSerial}", c.DeviceId);
        Assert.Equal("hid-os2", c.Path);
        Assert.Equal(NollieTransport.Chunked, c.Spec.Transport);
        Assert.Empty(_ports.FindCalls);
    }

    [Fact]
    public void A_3a59_model_left_to_openrgb_is_never_touched()
    {
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x92A8, Serial = "PLUS" });
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x2A16, Serial = "SIXTEEN" });
        Worker().Tick();
        Assert.Empty(_hub.Controllers);
        Assert.Empty(_ports.FindCalls);
        Assert.Empty(_hid.Opened);
    }

    /// <summary>An old-firmware board next to an OS3 board on this VID set, both on the bus.</summary>
    private NollieLightingDeviceProviderTests.FakeHidDevice PlugOldHid()
    {
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x16D5, ProductId = 0x2A08, Serial = "OLD" });
        var device = new NollieLightingDeviceProviderTests.FakeHidDevice(0x16D5, 0x2A08, "hid-old", "OLD");
        _hid.Devices.Add(device);
        _hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = 0x16D5, ProductId = 0x2A08, Path = "hid-old", Serial = "OLD",
            UsagePage = 0xFF00, Usage = 0x0001, OutputReportByteLength = 65,
        });
        return device;
    }

    private void UnplugOldHid()
    {
        _bus.Entries.RemoveAll(e => e.VendorId == 0x16D5);
        _hid.Devices.Clear();
        _hid.Infos.RemoveAll(i => i.VendorId == 0x16D5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_serial_failure_never_keeps_hid_boards_from_attaching_or_detaching(bool openThrows)
    {
        PlugOs3Eight();
        PlugOldHid();
        Exception failure = new TypeInitializationException("System.IO.Ports.SerialPort", new DllNotFoundException("libSystem.IO.Ports.Native"));
        if (openThrows) _ports.OpenThrows = failure;
        else _ports.FindThrows = failure;
        var worker = Worker();

        worker.Tick();
        var old = Assert.Single(_hub.Controllers);
        Assert.Equal("hid-old", old.Path);

        UnplugOldHid();
        worker.Tick();
        Assert.Empty(_hub.Controllers);
    }

    [Fact]
    public void A_failed_port_lookup_keeps_the_attached_os3_board()
    {
        PlugOs3Eight();
        var worker = Worker();
        worker.Tick();
        var attached = Assert.Single(_hub.Controllers);

        _ports.FindThrows = new InvalidOperationException("CM_Get_Device_ID_List failed (CR=0x1F)");
        _now += NollieConnectionWorker.RecheckMs;
        worker.Tick();
        worker.Tick();

        Assert.Same(attached, Assert.Single(_hub.Controllers));
        Assert.False(_ports.Links["COM6"].Disposed);

        // A lookup that works again and finds no port is the board leaving.
        _ports.FindThrows = null;
        _ports.Present.Clear();
        worker.Tick();
        Assert.Empty(_hub.Controllers);
    }

    [Fact]
    public void A_board_without_a_port_stops_holding_the_reconcile_open_and_is_found_on_the_recheck()
    {
        PlugOs3Eight();
        var port = _ports.Present[0];
        _ports.Present.Clear();
        var worker = Worker();

        for (var i = 0; i < NollieConnectionWorker.NoPortSettleReconciles + 3; i++) worker.Tick();
        Assert.Equal(NollieConnectionWorker.NoPortSettleReconciles, _ports.FindCalls.Count);
        Assert.Empty(_hub.Controllers);

        _ports.Present.Add(port);
        worker.Tick();
        Assert.Empty(_hub.Controllers);
        _now += NollieConnectionWorker.RecheckMs;
        worker.Tick();
        Assert.Single(_hub.Controllers);
    }

    [Theory]
    [InlineData("cdab66f246be795c", "CDAB66F246BE795C")]
    [InlineData("CDAB66F246BE795C", "cdab66f246be795c")]
    public void Saved_state_reapplies_whatever_case_the_os_reports_the_serial_in(string savedSerial, string portSerial)
    {
        var id = $"nollie-s-{savedSerial}";
        _store.Update(s =>
        {
            s.Devices.ZoneLedCounts[$"{id}:ch0"] = 26;
            s.Devices.ZoneLedCounts[$"{id}:ch1"] = 52;
        });
        var before = new Dictionary<string, int>(_store.Load().Devices.ZoneLedCounts);
        // No HID interface listed, so only the saved id can supply the casing.
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x2A08, Serial = portSerial });
        _ports.Present.Add((0x3A59, 0x2A08, new NollieSerialPortInfo("COM6", portSerial)));

        Worker().Tick();

        var c = Assert.Single(_hub.Controllers);
        Assert.Equal(id, c.DeviceId);
        Assert.Equal(savedSerial, c.Serial);
        var counts = _store.Load().Devices.ZoneLedCounts;
        foreach (var (k, v) in before) Assert.Equal(v, counts[k]);
        Assert.All(counts.Keys, k => Assert.StartsWith(id + ":", k, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("layout")]
    [InlineData("chain")]
    [InlineData("partition")]
    public void A_saved_id_found_only_in_layouts_chains_or_partitions_sets_the_casing(string kind)
    {
        const string savedSerial = "cdab66f246be795c";
        var key = $"nollie-s-{savedSerial}:ch0";
        _store.Update(s =>
        {
            switch (kind)
            {
                case "layout": s.Lighting.DeviceLayouts[key] = new DeviceLayout(); break;
                case "chain": s.Devices.PortChains[key] = new List<ChainEntry>(); break;
                default: s.Devices.ZonePartitions[key] = new List<ZoneDef>(); break;
            }
        });
        _bus.Entries.Add(new UsbDeviceEntry { VendorId = 0x3A59, ProductId = 0x2A08, Serial = CustomerSerial });
        _ports.Present.Add((0x3A59, 0x2A08, new NollieSerialPortInfo("COM6", CustomerSerial)));

        Worker().Tick();

        Assert.Equal($"nollie-s-{savedSerial}", Assert.Single(_hub.Controllers).DeviceId);
    }

    [Fact]
    public void Opening_a_port_that_is_not_there_returns_null()
    {
        Assert.Null(new NollieSerialPorts().Open(new NollieSerialPortInfo("/dev/nexus-test-no-such-port", "X")));
    }

    /// <summary>The board falls back to its own effects 3 s after the last frame, so an unchanged engine frame still goes out every tick.</summary>
    [Fact]
    public void The_writer_sends_a_frame_every_tick_while_output_is_unchanged()
    {
        var id = $"nollie-s-{CustomerSerial}";
        _store.Update(s => s.Devices.ZoneLedCounts[$"{id}:ch0"] = 26);
        var link = new FakeLink("COM6", CustomerSerial);
        var c = Serial(link, Os3Eight);
        _hub.Attach(c);

        var provider = new NollieLightingDeviceProvider(_hub, _store, new Np50IdentifyTracker());
        var engine = new LightingEngine();
        var frames = provider.BuildFrames(0).ToArray();
        foreach (var frame in frames)
        {
            for (var i = 0; i < frame.LedCount; i++) frame.SetLed(i, 10, 20, 30);
            frame.Publish();
        }
        engine.UpdateDevices(frames);
        var writer = new NollieLightingFrameWriter(engine, _hub, _store, new Np50IdentifyTracker());

        // First frame twice, then one per tick.
        for (var tick = 0; tick < 3; tick++)
        {
            Interlocked.Add(ref _ticks, Stopwatch.Frequency / 30);
            writer.Tick();
            Assert.True(Send(c));
        }
        var writes = link.Writes;
        Assert.Equal(4, writes.Length);
        var last = writes[^1];
        Assert.Equal(49 * 64, last.Length);
        Assert.Equal(new byte[] { 0, 20, 10, 30 }, last[..4]);
    }
}
