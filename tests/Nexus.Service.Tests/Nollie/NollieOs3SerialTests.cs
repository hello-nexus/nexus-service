using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
public class NollieOs3SerialTests
{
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

    private sealed class FakeLink : INollieLink
    {
        public FakeLink(string path, string? serial) { Path = path; Serial = serial; }
        public string Path { get; }
        public string? Serial { get; }
        public List<byte[]> Writes { get; } = new();
        public bool WriteResult { get; set; } = true;
        public bool Disposed { get; private set; }
        public bool Write(ReadOnlySpan<byte> data) { Writes.Add(data.ToArray()); return WriteResult; }
        public void Dispose() => Disposed = true;
    }

    private long _ticks = 1;
    private readonly List<TimeSpan> _sleeps = new();

    private NollieController Serial(FakeLink link, NollieDevice spec)
        => new(link, spec, () => _ticks, s => { _sleeps.Add(s); _ticks += (long)(s.TotalSeconds * Stopwatch.Frequency) + 1; });

    [Fact]
    public void Channels_are_buffered_and_the_latch_sends_one_frame()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        var c = Serial(link, Os3Eight);
        Assert.True(c.SendChannel(0, Rgb(26, 1)));
        Assert.True(c.SendChannel(3, Rgb(78, 50)));
        Assert.Empty(link.Writes);

        _ticks += Stopwatch.Frequency * 3;
        Assert.True(c.SendLatch());

        var frame = new byte[NollieProtocol.SerialFrameBytes(Os3Eight)];
        NollieProtocol.WriteSerialChannel(frame, Os3Eight, 0, Rgb(26, 1));
        NollieProtocol.WriteSerialChannel(frame, Os3Eight, 3, Rgb(78, 50));
        var expected = ReferenceBlockFrame(Os3Eight, frame, 0);
        // First frame goes out twice, the second after the board's wire time.
        Assert.Equal(2, link.Writes.Count);
        Assert.All(link.Writes, w => Assert.Equal(expected, w));
        var sleep = Assert.Single(_sleeps);
        Assert.InRange(sleep.TotalMilliseconds, 4.7, 4.8);
    }

    [Fact]
    public void A_steady_stream_sends_once_per_frame_and_a_two_second_gap_resends()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        var c = Serial(link, Os3Eight);
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        link.Writes.Clear();

        _ticks += Stopwatch.Frequency / 30;
        c.SendChannel(1, Rgb(3, 1));
        c.SendLatch();
        var single = Assert.Single(link.Writes);
        // The buffer was blanked: channel 0 not sent this tick is dark.
        Assert.All(single[1..64], b => Assert.Equal(0, b));
        Assert.Equal(6, single[6 * 64]);
        Assert.NotEqual(0, single[6 * 64 + 1] | single[6 * 64 + 2] | single[6 * 64 + 3]);

        link.Writes.Clear();
        _ticks += Stopwatch.Frequency * 2 + Stopwatch.Frequency / 10;
        c.SendChannel(0, Rgb(3, 1));
        c.SendLatch();
        Assert.Equal(2, link.Writes.Count);
    }

    [Fact]
    public void One_channel_latch_sizes_the_frame_from_the_channel_count()
    {
        var link = new FakeLink("/dev/ttyACM0", "S1");
        var c = Serial(link, Os3One);
        c.SendChannel(0, Rgb(40, 2));
        c.SendLatch();
        Assert.All(link.Writes, w => Assert.Equal(3 * 64, w.Length));
    }

    [Fact]
    public void Serial_boards_refuse_standalone_release_and_count_handshake_without_writing()
    {
        var link = new FakeLink("COM6", CustomerSerial);
        var c = Serial(link, Os3Eight);
        Assert.False(c.SendStandalone(false, false, 1, 2, 3));
        Assert.False(c.Release(false, false, 1, 2, 3));
        Assert.False(c.SendLedCounts(new[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        Assert.Empty(link.Writes);
        Assert.False(c.IsReleased);
    }

    [Fact]
    public void Failed_serial_writes_count_toward_the_reattach()
    {
        var link = new FakeLink("COM6", CustomerSerial) { WriteResult = false };
        var c = Serial(link, Os3Eight);
        c.SendChannel(0, Rgb(3, 1));
        Assert.False(c.SendLatch());
        Assert.Equal(2, c.ConsecutiveWriteFailures);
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
        public List<(int, int)> FindCalls { get; } = new();
        public Dictionary<string, FakeLink> Links { get; } = new();

        public IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId)
        {
            FindCalls.Add((vendorId, productId));
            return Present.Where(p => p.Vid == vendorId && p.Pid == productId).Select(p => p.Port).ToList();
        }

        public INollieLink? Open(NollieSerialPortInfo port)
        {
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

    private NollieConnectionWorker Worker()
    {
        var provider = new NollieLightingDeviceProvider(_hub, _store, new Np50IdentifyTracker());
        return new NollieConnectionWorker(_hid, _hub, provider, new DeviceControlGate(_store), _store,
            new HardwarePresence(_bus), () => _now, serialPorts: _ports);
    }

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
        Assert.True(_ports.Links["COM6"].Disposed);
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

    /// <summary>The board falls back to its own effects 3 s after the last frame, so an unchanged engine frame still goes out every tick.</summary>
    [Fact]
    public void The_writer_sends_a_frame_every_tick_while_output_is_unchanged()
    {
        var id = $"nollie-s-{CustomerSerial}";
        _store.Update(s => s.Devices.ZoneLedCounts[$"{id}:ch0"] = 26);
        PlugOs3Eight();
        Worker().Tick();
        var link = _ports.Links["COM6"];
        link.Writes.Clear();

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

        writer.Tick();
        var first = link.Writes.Count;
        Assert.InRange(first, 1, 2);
        writer.Tick();
        writer.Tick();
        Assert.Equal(first + 2, link.Writes.Count);
        var last = link.Writes[^1];
        Assert.Equal(49 * 64, last.Length);
        Assert.Equal(new byte[] { 0, 20, 10, 30 }, last[..4]);
    }
}
