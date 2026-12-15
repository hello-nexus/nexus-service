using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Ryujin;

public class StrixLc3DisplayTests
{
    private static byte[] Report(string hex)
    {
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        bytes.CopyTo(report, 0);
        return report;
    }

    [Fact]
    public void Protocol_packets_match_armoury_crate_capture()
    {
        // Mode read reply: EC 50 00 01 31 14 00 00 01 30 31 30 33
        Assert.True(StrixLc3Protocol.TryParseDisplayMode(
            Report("EC 50 00 01 31 14 00 00 01 30 31 30 33"),
            out byte mode, out byte a, out byte b));
        Assert.Equal(StrixLc3Protocol.ModeDefault, mode);
        Assert.Equal(0x00, a);
        Assert.Equal(0x00, b);
        Assert.False(StrixLc3Protocol.TryParseDisplayMode(Report("EC 50 00 01 30 14 00 00 01"), out _, out _, out _));

        // Firmware reply: EC 02 00 "AXLC2-S5F9-0105"
        Assert.Equal("AXLC2-S5F9-0105", RyujinWhiteProtocol.TryParseFirmware(
            Report("EC 02 00 41 58 4C 43 32 2D 53 35 46 39 2D 30 31 30 35")));

        // Select file: EC 72 01 01
        Assert.Equal(Report("EC 72 01 01"), StrixLc3Protocol.EncodeSelectFile());

        // Size declaration for 26,172-byte JPEG (0x00663C) and reply 0x1000
        Assert.Equal(Report("EC 7F 02 3C 66 00"), RyujinWhiteProtocol.EncodeStoredSize(26_172));
        Assert.True(RyujinWhiteProtocol.TryParseStoredSizeReply(Report("EC 7F 00 00 10"), out int chunkBytes));
        Assert.Equal(4096, chunkBytes);

        // Play custom image: clock + EC 5D 00 01 11 01 00 00 00 05 + EC 51 11 01
        var ts = new DateTime(2026, 12, 15, 21, 38, 29);
        var playImage = StrixLc3Protocol.EncodePlayImage(ts);
        Assert.Equal(3, playImage.Length);
        Assert.Equal(Report("EC 11 C6 12 15 02 00 21 38 29 01"), playImage[0]);
        Assert.Equal(Report("EC 5D 00 01 11 01 00 00 00 05"), playImage[1]);
        Assert.Equal(Report("EC 51 11 01"), playImage[2]);

        // Play built-in default: clock + EC 5D 00 01 14 00 00 00 00 01 + EC 51 14
        var playDefault = StrixLc3Protocol.EncodePlayDefault(new DateTime(2026, 12, 15, 21, 38, 03));
        Assert.Equal(3, playDefault.Length);
        Assert.Equal(Report("EC 11 C6 12 15 02 00 21 38 03 01"), playDefault[0]);
        Assert.Equal(Report("EC 5D 00 01 14 00 00 00 00 01"), playDefault[1]);
        Assert.Equal(Report("EC 51 14"), playDefault[2]);
    }

    [Fact]
    public void Chunks_zero_pad_final_block_to_4096_bytes()
    {
        var jpeg = new byte[26_172];
        Array.Fill(jpeg, (byte)0xAB);
        var chunks = StrixLc3Protocol.Chunks(jpeg).ToList();

        Assert.Equal(7, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(4096, c.Length));
        Assert.All(chunks[6].AsSpan(0, 1596).ToArray(), b => Assert.Equal(0xAB, b));
        Assert.All(chunks[6].AsSpan(1596).ToArray(), b => Assert.Equal(0x00, b));
    }

    [Fact]
    public void Product_detection_and_profile_preserve_existing_ryujin_models()
    {
        Assert.True(RyujinCoolingProtocol.IsSupportedProduct(RyujinCoolingProtocol.ProductIdStrixLc3));
        Assert.Equal("ROG STRIX LC III LCD", RyujinCoolingProtocol.ModelName(RyujinCoolingProtocol.ProductIdStrixLc3));

        var lc3 = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdStrixLc3);
        Assert.Equal("strix-lc3", lc3.Key);
        Assert.Equal(480, lc3.Width);
        Assert.Equal(480, lc3.Height);
        Assert.Equal("jpg", lc3.Container);
        Assert.Equal(0x02, lc3.BulkWritePipe);
        Assert.Equal(0x82, lc3.BulkReadPipe);
        Assert.True(lc3.HasDisplay);
        Assert.True(lc3.UsesStoredDisplay);
        Assert.False(lc3.HasHardwareMonitor);
        Assert.False(lc3.HasCooling);
        Assert.False(lc3.HasBrightness);

        // Existing Ryujin models remain unchanged.
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId).HasCooling);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId).HasHardwareMonitor);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite).HasCooling);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite).HasBrightness);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2).HasCooling);
        Assert.False(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2).HasDisplay);
    }

    [Fact]
    public void Cooling_provider_exposes_no_channels_for_strix_lc3()
    {
        var hub = new RyujinCoolingHub();
        hub.Attach(new NoOpHidDevice(), RyujinCoolingProtocol.ProductIdStrixLc3);
        var provider = new RyujinCoolingProvider(hub);

        Assert.Empty(provider.GetFanChannels());
        Assert.Empty(provider.GetTemperatureSources());
        Assert.Empty(provider.GetAll());
        Assert.Null(provider.ReadTemperature(RyujinCoolingProtocol.ChannelPrefix + ":liquid"));

        // Existing Ryujin Extreme still exposes its pump and fan channels.
        hub.Detach();
        hub.Attach(new NoOpHidDevice(), RyujinCoolingProtocol.ProductId);
        Assert.Equal(2, provider.GetFanChannels().Count);
    }

    [Fact]
    public void Routes_and_inventory_mapper_handle_strix_lc3()
    {
        var lc3 = RyujinDisplayProfile.StrixLc3;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "default" }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "image" }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "monitor" }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, lc3));

        var state = DevicesRoutes.BuildRyujinDisplayState(new RyujinDisplaySettings(), connected: true, profile: lc3, productId: RyujinCoolingProtocol.ProductIdStrixLc3);
        Assert.Equal("strix-lc3", state.Model);
        Assert.Equal("default", state.ScreenMode);

        var dto = DeviceInventoryMapper.FromRyujinExtreme(true, "205C32573633", RyujinCoolingProtocol.ProductIdStrixLc3);
        Assert.NotNull(dto);
        Assert.Equal("asus:strix-lc3-lcd", dto!.ModelKey);
        Assert.Equal("ROG STRIX LC III LCD", dto.Model);
        Assert.Equal(0x0B05, dto.Vid);
        Assert.Equal(0x1B4F, dto.Pid);
    }

    [Fact]
    public void Upload_and_play_replay_capture_sequence_without_requiring_free_space_drop()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        var jpeg = new byte[26_172];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[^2] = 0xFF;
        jpeg[^1] = 0xD9;

        var result = display.Upload(jpeg, slot: 1, nexusStoredKb: 0, progress: null, CancellationToken.None);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(7, result.Chunks);
        Assert.Equal(7, link.BulkChunks.Count);
        Assert.All(link.BulkChunks, c => Assert.Equal(4096, c.Length));

        // Switched off mode 0x11 to 0x14 before selecting file EC 72 01 01.
        Assert.Contains(link.HidWrites, w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModeDefault);
        Assert.Contains(link.HidWrites, w => w[1] == 0x72 && w[2] == 0x01 && w[3] == 0x01 && w[4] == 0x00);
        Assert.Contains(link.HidWrites, w => w[1] == 0x7F && w[2] == 0x02 && w[3] == 0x3C && w[4] == 0x66 && w[5] == 0x00);
        Assert.Contains(link.HidWrites, w => w[1] == 0x73 && w[2] == 0xFF);

        Assert.True(display.PlayStored(1));
        Assert.Contains(link.HidWrites, w => w[1] == 0x5D && w[4] == 0x11 && w[5] == 0x01 && w[9] == 0x05);
        Assert.Contains(link.HidWrites, w => w[1] == 0x51 && w[2] == 0x11 && w[3] == 0x01);
    }

    [Fact]
    public void PlayDefault_ec11_acked_but_ec5d_timeout_does_not_mark_left_built_in()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, dropCmd: 0x5D);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            ReplyTimeoutMs = 20,
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 03),
        };

        var result = display.Upload(new byte[128], slot: 1, nexusStoredKb: 0, progress: null, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.False(display.LeftBuiltIn);
        Assert.Contains(link.HidWrites, w => w[1] == 0x11);
        Assert.Contains(link.HidWrites, w => w[1] == 0x5D);
    }

    [Fact]
    public void Cooling_provider_ignores_duty_writes_without_mutating_state_for_strix_lc3()
    {
        var hid = new RecordingHidDevice();
        var hub = new RyujinCoolingHub();
        hub.Attach(hid, RyujinCoolingProtocol.ProductIdStrixLc3);
        var provider = new RyujinCoolingProvider(hub);

        provider.SetFanSpeed(RyujinCoolingProtocol.ChannelPrefix + ":pump", 75);
        provider.DriveFanSpeed(RyujinCoolingProtocol.ChannelPrefix + ":fan", 60);
        Assert.True(hub.Flush());
        Assert.Empty(hid.Writes);

        // Switching to a cooling-capable model must not emit stale duties from the ignored writes.
        hub.Detach();
        hub.Attach(hid, RyujinCoolingProtocol.ProductId);
        provider.ReassertControl();
        Assert.True(hub.Flush());
        Assert.Empty(hid.Writes);
    }

    [Fact]
    public async Task Worker_skips_idle_ec_dc_keepalive_for_strix_lc3_and_disconnects_on_usb_loss()
    {
        var hidDevice = new StrixResponderHidDevice();
        var hid = new StrixEnumerator(hidDevice);
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 1, 5000));

            int cyclesAfterConnect = worker.Cycles;
            int writesAfterConnect = hidDevice.SnapshotWrites().Count;
            Assert.Equal(1, hidDevice.SnapshotWrites().Count(w => w[1] == 0xDC));

            // Let several idle keepalive ticks run; no EC DC or other HID writes may go out.
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterConnect + 5, 5000));
            Assert.Equal(writesAfterConnect, hidDevice.SnapshotWrites().Count);

            // When Nexus actually has a mode change to send, the worker wakes and talks to the device.
            store.Update(s =>
            {
                var d = s.Devices.RyujinDisplay;
                d.ScreenMode = RyujinCoolingWorker.ModeImage;
                d.MediaSha = "AABB";
                d.UploadedSha = "AABB";
                d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            });
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hidDevice.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage), 5000));

            // Still no idle EC DC after the mode change completes.
            int cyclesAfterPlay = worker.Cycles;
            int dcCountAfterPlay = hidDevice.SnapshotWrites().Count(w => w[1] == 0xDC);
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterPlay + 4, 5000));
            Assert.Equal(dcCountAfterPlay, hidDevice.SnapshotWrites().Count(w => w[1] == 0xDC));

            // Leaving USB ends the session without issuing an HID poll.
            usb.Present = false;
            Assert.True(SpinWait.SpinUntil(() => !hub.IsConnected, 5000));
            Assert.Equal(dcCountAfterPlay, hidDevice.SnapshotWrites().Count(w => w[1] == 0xDC));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    private sealed class FakeStrixLc3Link : IRyujinUploadLink
    {
        private readonly Queue<byte[]> _replies = new();
        private readonly byte? _dropCmd;
        private byte _currentMode;

        public FakeStrixLc3Link(byte initialMode, byte? dropCmd = null)
        {
            _currentMode = initialMode;
            _dropCmd = dropCmd;
        }

        public List<byte[]> HidWrites { get; } = new();
        public List<byte[]> BulkChunks { get; } = new();

        public int LastWriteError => 0;
        public int LastBulkError => 0;

        public bool WriteReport(byte[] report)
        {
            HidWrites.Add(report.ToArray());
            byte cmd = report[1];
            if (_dropCmd == cmd)
            {
                return true;
            }
            switch (cmd)
            {
                case 0xD0:
                    _replies.Enqueue(Report($"EC 50 00 01 31 {_currentMode:X2} 00 00 01 30 31 30 33"));
                    break;
                case 0x71:
                    _replies.Enqueue(Report("EC 71 00"));
                    _replies.Enqueue(Report("EE 12 00"));
                    break;
                case 0xF1:
                    _replies.Enqueue(Report("EC 71 00 01 E8 7E 00 00 B0 68 00 00 20 07 00 00 00 20"));
                    break;
                case 0x72:
                    _replies.Enqueue(Report("EC 72 00"));
                    break;
                case 0x73:
                    _replies.Enqueue(Report("EC 73 00"));
                    _replies.Enqueue(Report($"EE 13 00 {report[2]:X2}"));
                    break;
                case 0x7F:
                    _replies.Enqueue(Report("EC 7F 00 00 10"));
                    break;
                case 0x51:
                    _currentMode = report[2];
                    _replies.Enqueue(Report("EC 51 00"));
                    break;
                default:
                    _replies.Enqueue(Report($"EC {cmd:X2} 00"));
                    break;
            }
            return true;
        }

        public int ReadReport(Span<byte> buffer, int timeoutMs)
        {
            if (_replies.Count == 0)
            {
                return 0;
            }
            var next = _replies.Dequeue();
            next.CopyTo(buffer);
            return next.Length;
        }

        public bool WriteChunk(ReadOnlySpan<byte> chunk)
        {
            BulkChunks.Add(chunk.ToArray());
            _replies.Enqueue(Report("EE 14 00 00 10 00"));
            return true;
        }

        public void Pause(int ms) { }
    }

    private sealed class RecordingHidDevice : IHidDevice
    {
        public List<byte[]> Writes { get; } = new();
        public string Path => "fake://strix-lc3";
        public string? Serial => "205C32573633";
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductIdStrixLc3;
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;
        public bool Write(ReadOnlySpan<byte> report) { Writes.Add(report.ToArray()); return true; }
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }

    private sealed class ToggleUsbEnumerator : IUsbEnumerator
    {
        private readonly int _pid;
        public volatile bool Present = true;
        public ToggleUsbEnumerator(int pid) => _pid = pid;
        public List<UsbDeviceEntry> Enumerate() => Present
            ? new() { new UsbDeviceEntry { VendorId = RyujinCoolingProtocol.VendorId, ProductId = _pid } }
            : new();
    }

    private sealed class StrixEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        public StrixEnumerator(IHidDevice device) => _device = device;
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != RyujinCoolingProtocol.ProductIdStrixLc3
            ? Array.Empty<HidDeviceInfo>()
            : new[]
            {
                new HidDeviceInfo
                {
                    VendorId = vendorId,
                    ProductId = productId,
                    Path = @"\\?\hid#vid_0b05&pid_1b4f&mi_01#fake",
                    UsagePage = RyujinCoolingProtocol.Ryujin2UsagePage,
                    Usage = RyujinCoolingProtocol.Ryujin2Usage,
                    InputReportByteLength = 65,
                    OutputReportByteLength = 65,
                },
            };
        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(RyujinCoolingProtocol.VendorId, RyujinCoolingProtocol.ProductIdStrixLc3);
        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }

    private sealed class StrixResponderHidDevice : IHidDevice
    {
        private readonly Queue<byte[]> _replies = new();
        private readonly List<byte[]> _writes = new();
        private readonly object _lock = new();

        public List<byte[]> SnapshotWrites()
        {
            lock (_lock)
            {
                return new List<byte[]>(_writes);
            }
        }

        public string Path => "fake://strix-lc3";
        public string? Serial => "205C32573633";
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductIdStrixLc3;
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;

        public bool Write(ReadOnlySpan<byte> report)
        {
            var copy = report.ToArray();
            lock (_lock)
            {
                _writes.Add(copy);
                switch (copy[1])
                {
                    case 0xDC:
                        _replies.Enqueue(Report("EC 5C 00 00 00 1E 00 00 00 1E 14 00 00 00 00 1E 14"));
                        break;
                    case 0xD0:
                        _replies.Enqueue(Report("EC 50 00 01 31 14 00 00 01 30 31 30 33"));
                        break;
                    case 0x82:
                        _replies.Enqueue(Report("EC 02 00 41 58 4C 43 32 2D 53 35 46 39 2D 30 31 30 35"));
                        break;
                    default:
                        _replies.Enqueue(Report($"EC {copy[1]:X2} 00"));
                        break;
                }
            }
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            lock (_lock)
            {
                if (_replies.Count == 0)
                {
                    return 0;
                }
                var next = _replies.Dequeue();
                next.CopyTo(buffer);
                return next.Length;
            }
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }

    private sealed class NoOpHidDevice : IHidDevice
    {
        public string Path => "fake://strix-lc3";
        public string? Serial => "205C32573633";
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductIdStrixLc3;
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;
        public bool Write(ReadOnlySpan<byte> report) => true;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }
}
