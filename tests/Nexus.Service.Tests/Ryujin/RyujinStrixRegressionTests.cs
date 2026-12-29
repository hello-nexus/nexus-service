using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Routes;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Ryujin;

public class RyujinStrixRegressionTests
{
    private static byte[] Report(string hex)
    {
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        bytes.CopyTo(report, 0);
        return report;
    }

    private static byte[] Ryujin2StatusReply(int tempWhole, int tempTenth, int pumpRpm, int fanRpm)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x19;
        r[3] = (byte)tempWhole;
        r[4] = (byte)tempTenth;
        r[5] = (byte)(pumpRpm & 0xFF);
        r[6] = (byte)(pumpRpm >> 8);
        r[7] = (byte)(fanRpm & 0xFF);
        r[8] = (byte)(fanRpm >> 8);
        return r;
    }

    private static byte[] Ryujin3StatusReply(int tempWhole, int tempTenth, int pumpRpm, int fanRpm)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x19;
        r[5] = (byte)tempWhole;
        r[6] = (byte)tempTenth;
        r[7] = (byte)(pumpRpm & 0xFF);
        r[8] = (byte)(pumpRpm >> 8);
        r[10] = (byte)(fanRpm & 0xFF);
        r[11] = (byte)(fanRpm >> 8);
        return r;
    }

    private static byte[] DutyReply(int pump, int fan)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x1A;
        r[4] = (byte)pump;
        r[5] = (byte)fan;
        return r;
    }

    [Fact]
    public void Display_profile_preserves_all_capabilities_for_existing_models()
    {
        var extreme = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId);
        Assert.Equal("extreme", extreme.Key);
        Assert.Equal(640, extreme.Width);
        Assert.Equal(480, extreme.Height);
        Assert.Equal("avi", extreme.Container);
        Assert.Equal((byte)0x02, extreme.BulkWritePipe);
        Assert.Equal((byte)0x82, extreme.BulkReadPipe);
        Assert.True(extreme.HasHardwareMonitor);
        Assert.True(extreme.HasDisplay);
        Assert.True(extreme.HasCooling);
        Assert.True(extreme.HasBrightness);
        Assert.True(extreme.HasRotation);
        Assert.False(extreme.IsWhite);
        Assert.False(extreme.IsStrixLc3);
        Assert.False(extreme.UsesStoredDisplay);

        var white = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite);
        Assert.Equal("white", white.Key);
        Assert.Equal(320, white.Width);
        Assert.Equal(240, white.Height);
        Assert.Equal("gif", white.Container);
        Assert.Equal((byte)0x01, white.BulkWritePipe);
        Assert.Equal((byte)0x81, white.BulkReadPipe);
        Assert.False(white.HasHardwareMonitor);
        Assert.True(white.HasDisplay);
        Assert.True(white.HasCooling);
        Assert.True(white.HasBrightness);
        Assert.False(white.HasRotation);
        Assert.True(white.IsWhite);
        Assert.False(white.IsStrixLc3);
        Assert.True(white.UsesStoredDisplay);

        var ryujin2 = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2);
        Assert.Equal("ryujin2", ryujin2.Key);
        Assert.Equal(0, ryujin2.Width);
        Assert.Equal(0, ryujin2.Height);
        Assert.Equal("", ryujin2.Container);
        Assert.Equal((byte)0x00, ryujin2.BulkWritePipe);
        Assert.Equal((byte)0x00, ryujin2.BulkReadPipe);
        Assert.False(ryujin2.HasHardwareMonitor);
        Assert.False(ryujin2.HasDisplay);
        Assert.True(ryujin2.HasCooling);
        Assert.True(ryujin2.HasBrightness);
        Assert.False(ryujin2.HasRotation);
        Assert.False(ryujin2.IsWhite);
        Assert.False(ryujin2.IsStrixLc3);
        Assert.False(ryujin2.UsesStoredDisplay);
    }

    [Fact]
    public void Cooling_provider_preserves_channels_temp_and_release_for_white_and_ryujin2()
    {
        // Ryujin III White (0x1ADA): channel 1, HasCooling = true
        var whiteFake = new RyujinDeviceFake();
        var whiteHub = new RyujinCoolingHub();
        whiteHub.Attach(whiteFake, RyujinCoolingProtocol.ProductIdWhite);
        try
        {
            var provider = new RyujinCoolingProvider(whiteHub);
            whiteFake.QueueReply(Ryujin3StatusReply(31, 5, 2400, 1200));
            whiteFake.QueueReply(DutyReply(55, 35));
            Assert.True(whiteHub.Poll());

            var channels = provider.GetFanChannels();
            Assert.Equal(2, channels.Count);
            Assert.Equal(2400, Assert.Single(channels, c => c.Kind == FanKinds.Pump).Rpm);
            Assert.Equal(1200, Assert.Single(channels, c => c.Kind == FanKinds.Fan).Rpm);
            Assert.Equal(31.5f, provider.ReadTemperature("asus-ryujin-lcd:liquid")!.Value, 2);

            whiteFake.Writes.Clear();
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 70);
            provider.SetFanSpeed("asus-ryujin-lcd:fan", 45);
            Assert.True(whiteHub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 70, 45 }, Assert.Single(whiteFake.Writes)[0..5]);

            whiteFake.Writes.Clear();
            provider.ReleaseForDisconnect();
            Assert.True(whiteHub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 100, 45 }, Assert.Single(whiteFake.Writes)[0..5]);

            whiteFake.Writes.Clear();
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 65);
            provider.SetFanSpeed("asus-ryujin-lcd:fan", 30);
            Assert.True(whiteHub.Flush());
            whiteFake.Writes.Clear();
            provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 100, (byte)ShutdownHandBack.SafeFanDuty }, Assert.Single(whiteFake.Writes)[0..5]);
        }
        finally
        {
            whiteHub.Detach();
        }

        // Ryujin II (0x1988): channel 0, HasCooling = true
        var r2Fake = new RyujinDeviceFake();
        var r2Hub = new RyujinCoolingHub();
        r2Hub.Attach(r2Fake, RyujinCoolingProtocol.ProductIdRyujin2);
        try
        {
            var provider = new RyujinCoolingProvider(r2Hub);
            r2Fake.QueueReply(Ryujin2StatusReply(29, 8, 2250, 1350));
            r2Fake.QueueReply(DutyReply(60, 40));
            Assert.True(r2Hub.Poll());

            Assert.Equal(29.8f, provider.ReadTemperature("asus-ryujin-lcd:liquid")!.Value, 2);

            r2Fake.Writes.Clear();
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 70);
            provider.SetFanSpeed("asus-ryujin-lcd:fan", 35);
            Assert.True(r2Hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, 70, 35 }, Assert.Single(r2Fake.Writes)[0..5]);

            r2Fake.Writes.Clear();
            provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, 100, (byte)ShutdownHandBack.SafeFanDuty }, Assert.Single(r2Fake.Writes)[0..5]);
        }
        finally
        {
            r2Hub.Detach();
        }
    }

    [Theory]
    [InlineData(RyujinCoolingProtocol.ProductId, 0x01)]
    [InlineData(RyujinCoolingProtocol.ProductIdWhite, 0x01)]
    [InlineData(RyujinCoolingProtocol.ProductIdRyujin2, 0x00)]
    public async Task Worker_disconnect_releases_driven_pump_for_existing_models(int pid, byte expectedChannel)
    {
        var fake = new ResponderHidDevice(pid);
        var hid = new SingleDeviceEnumerator(fake, pid, useRyujin2Interface: pid == RyujinCoolingProtocol.ProductIdRyujin2);
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var provider = new RyujinCoolingProvider(hub);
        var worker = new RyujinCoolingWorker(
            hid, hub, provider, gate,
            new HardwarePresence(new OnlyPidUsb(pid)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && hub.Snapshot.PumpDuty == 50, 10000));

            provider.SetFanSpeed("asus-ryujin-lcd:pump", 65);
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Any(w => w[1] == 0x1A && w[2] == expectedChannel && w[3] == 65), 5000));

            await worker.StopAsync(CancellationToken.None);

            // Disconnect finally block must still release the driven pump to 100% for all cooling-capable models.
            Assert.Contains(fake.Writes, w => w[0] == 0xEC && w[1] == 0x1A && w[2] == expectedChannel && w[3] == 100 && w[4] == 30);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(RyujinCoolingProtocol.ProductId)]
    [InlineData(RyujinCoolingProtocol.ProductIdWhite)]
    public async Task Worker_opens_extreme_and_white_without_ryujin2_interface_filter(int pid)
    {
        var fake = new ResponderHidDevice(pid);
        var openedPaths = new List<string>();
        string expectedPath = $@"\\?\hid#vid_0b05&pid_{pid:x4}&mi_02#non-mi01";
        var hid = new CustomInfoEnumerator(
            new HidDeviceInfo
            {
                VendorId = RyujinCoolingProtocol.VendorId,
                ProductId = pid,
                Path = expectedPath,
                UsagePage = 0xFF00,
                Usage = 0x0001,
                InputReportByteLength = 65,
                OutputReportByteLength = 65,
            },
            path =>
            {
                openedPaths.Add(path);
                return fake;
            });
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(pid)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected, 10000));
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(expectedPath, Assert.Single(openedPaths));
            Assert.Equal(pid, hub.ProductId);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(RyujinCoolingProtocol.ProductId)]
    [InlineData(RyujinCoolingProtocol.ProductIdWhite)]
    [InlineData(RyujinCoolingProtocol.ProductIdRyujin2)]
    public async Task Worker_keeps_periodic_cooling_keepalive_for_existing_models(int pid)
    {
        var fake = new ResponderHidDevice(pid);
        var hid = new SingleDeviceEnumerator(fake, pid, useRyujin2Interface: pid == RyujinCoolingProtocol.ProductIdRyujin2);
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(pid)), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 4, 5000));
            await worker.StopAsync(CancellationToken.None);

            Assert.True(fake.Writes.Count(w => w[1] == 0x99) >= 3, "expected periodic EC 99 status keepalive");
            Assert.True(fake.Writes.Count(w => w[1] == 0x9A) >= 3, "expected periodic EC 9A duty keepalive");
        }
        finally
        {
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(RyujinCoolingProtocol.ProductId)]
    [InlineData(RyujinCoolingProtocol.ProductIdWhite)]
    [InlineData(RyujinCoolingProtocol.ProductIdRyujin2)]
    public void Host_resume_signal_is_noop_for_cooling_capable_models(int pid)
    {
        var hub = new RyujinCoolingHub();
        hub.Attach(new ResponderHidDevice(pid), pid);
        try
        {
            hub.OnSystemResumed();
            Assert.False(hub.TakeResumeRequest());
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void White_display_with_explicit_white_profile_preserves_wire_bytes_and_free_space_check()
    {
        var link = new ExplicitWhiteLink();
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.White);

        // PlayStored(1): 2 frames (EC 5D + EC 51), never STRIX's EC 11 clock frame.
        Assert.True(display.PlayStored(1));
        Assert.Equal(2, link.HidWrites.Count);
        Assert.Equal(RyujinWhiteProtocol.EncodePlayStored(1)[0], link.HidWrites[0]);
        Assert.Equal(RyujinWhiteProtocol.EncodePlayStored(1)[1], link.HidWrites[1]);
        Assert.DoesNotContain(link.HidWrites, w => w[1] == 0x11);

        // PlayDefault(): 2 frames (EC 5D + EC 51), never STRIX's EC 11 clock frame.
        link.HidWrites.Clear();
        Assert.True(display.PlayDefault());
        Assert.Equal(2, link.HidWrites.Count);
        Assert.Equal(RyujinWhiteProtocol.EncodePlayDefault()[0], link.HidWrites[0]);
        Assert.Equal(RyujinWhiteProtocol.EncodePlayDefault()[1], link.HidWrites[1]);
        Assert.DoesNotContain(link.HidWrites, w => w[1] == 0x11);

        // Upload: White select (EC 72 01 01 01), unpadded final chunk, and mandatory free-space drop check.
        link.HidWrites.Clear();
        link.BulkChunks.Clear();
        var gif = new byte[5000];
        var result = display.Upload(gif, slot: 1, nexusStoredKb: 0, progress: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("free space did not drop", result.Message);
        Assert.Contains(link.HidWrites, w => w[1] == 0x72 && w[2] == 0x01 && w[3] == 0x02 && w[4] == 0x01);
        Assert.Equal(2, link.BulkChunks.Count);
        Assert.Equal(4096, link.BulkChunks[0].Length);
        Assert.Equal(904, link.BulkChunks[1].Length);
    }

    [Fact]
    public void Routes_accept_brightness_and_expected_modes_for_extreme_and_white()
    {
        var extreme = RyujinDisplayProfile.Extreme;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50, Rotation = 90, ScreenMode = "monitor", SensorCount = 2 }, extreme));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "image" }, extreme));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 0 }, extreme));

        var white = RyujinDisplayProfile.White;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50, ScreenMode = "default" }, white));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 80, ScreenMode = "image" }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 0 }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, white));
    }

    [Fact]
    public void Extreme_avi_builder_preserves_640x480_15fps_header()
    {
        var avi = RyujinMediaAvi.Build(new[] { new byte[] { 0xFF, 0xD8, 0x00, 0xFF, 0xD9 } });
        Assert.Equal(1_000_000u / 15u, BitConverter.ToUInt32(avi, 32));
        Assert.Equal(0x34BC00u, BitConverter.ToUInt32(avi, 36));
        Assert.Equal(640u, BitConverter.ToUInt32(avi, 64));
        Assert.Equal(480u, BitConverter.ToUInt32(avi, 68));
        Assert.Equal(15u, BitConverter.ToUInt32(avi, 132));
    }

    private sealed class OnlyPidUsb : IUsbEnumerator
    {
        private readonly int _pid;
        public OnlyPidUsb(int pid) => _pid = pid;
        public List<UsbDeviceEntry> Enumerate() => new() { new UsbDeviceEntry { VendorId = RyujinCoolingProtocol.VendorId, ProductId = _pid } };
    }

    private sealed class SingleDeviceEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        private readonly int _pid;
        private readonly bool _useRyujin2Interface;

        public SingleDeviceEnumerator(IHidDevice device, int pid, bool useRyujin2Interface)
        {
            _device = device;
            _pid = pid;
            _useRyujin2Interface = useRyujin2Interface;
        }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != _pid
            ? Array.Empty<HidDeviceInfo>()
            : new[]
            {
                new HidDeviceInfo
                {
                    VendorId = vendorId,
                    ProductId = productId,
                    Path = _useRyujin2Interface ? $@"\\?\hid#vid_0b05&pid_{productId:x4}&mi_01#fake" : $@"\\?\hid#vid_0b05&pid_{productId:x4}#fake",
                    UsagePage = _useRyujin2Interface ? RyujinCoolingProtocol.Ryujin2UsagePage : 0xFF00,
                    Usage = _useRyujin2Interface ? RyujinCoolingProtocol.Ryujin2Usage : 0x0001,
                    InputReportByteLength = 65,
                    OutputReportByteLength = 65,
                },
            };

        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(RyujinCoolingProtocol.VendorId, _pid);
        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }

    private sealed class CustomInfoEnumerator : IHidEnumerator
    {
        private readonly HidDeviceInfo _info;
        private readonly Func<string, IHidDevice?> _open;

        public CustomInfoEnumerator(HidDeviceInfo info, Func<string, IHidDevice?> open)
        {
            _info = info;
            _open = open;
        }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) =>
            vendorId == _info.VendorId && productId == _info.ProductId ? new[] { _info } : Array.Empty<HidDeviceInfo>();

        public IReadOnlyList<HidDeviceInfo> FindAll() => new[] { _info };
        public IHidDevice? Open(string path, bool forInput = false) => _open(path);
    }

    private sealed class ResponderHidDevice : IHidDevice
    {
        private readonly Queue<byte[]> _replies = new();
        private readonly object _lock = new();
        private readonly int _pid;

        public ResponderHidDevice(int pid) => _pid = pid;

        public List<byte[]> Writes { get; } = new();
        public string Path => "fake://ryujin";
        public string? Serial => "SERIAL";
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => _pid;
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;

        public bool Write(ReadOnlySpan<byte> report)
        {
            var copy = report.ToArray();
            lock (_lock)
            {
                Writes.Add(copy);
                switch (copy[1])
                {
                    case 0x99:
                        _replies.Enqueue(_pid == RyujinCoolingProtocol.ProductIdRyujin2
                            ? Ryujin2StatusReply(30, 0, 2200, 1000)
                            : Ryujin3StatusReply(30, 0, 2200, 1000));
                        break;
                    case 0x9A:
                        _replies.Enqueue(DutyReply(50, 30));
                        break;
                    case 0xDC:
                        _replies.Enqueue(Report("EC 5C 00 32 32 01 00 00 00"));
                        break;
                    case 0xD0:
                        _replies.Enqueue(Report("EC 50 00 01 30 14 00 00 01"));
                        break;
                    case 0x82:
                        _replies.Enqueue(Report("EC 02 00 31 2E 30 30"));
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

    private sealed class ExplicitWhiteLink : IRyujinUploadLink
    {
        private readonly Queue<byte[]> _replies = new();
        public List<byte[]> HidWrites { get; } = new();
        public List<byte[]> BulkChunks { get; } = new();
        public int LastWriteError => 0;
        public int LastBulkError => 0;

        public bool WriteReport(byte[] report)
        {
            HidWrites.Add(report.ToArray());
            switch (report[1])
            {
                case 0xD0:
                    _replies.Enqueue(Report("EC 50 00 01 30 14 00 00 01"));
                    break;
                case 0x71:
                    _replies.Enqueue(Report("EC 71 00"));
                    _replies.Enqueue(Report("EE 12 00"));
                    break;
                case 0xF1:
                    // Free space stays constant (0x000068B0 KB) before and after upload so White verify must fail.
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
                default:
                    _replies.Enqueue(Report($"EC {report[1]:X2} 00"));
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
}
