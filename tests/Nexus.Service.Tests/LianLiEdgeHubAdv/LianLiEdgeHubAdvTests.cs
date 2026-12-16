using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Monitoring;
using Nexus.Service.Peripherals;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.LianLiEdgeHubAdv;
using Xunit;

namespace Nexus.Service.Tests.LianLiEdgeHubAdv;

public class LianLiEdgeHubAdvTests
{
    private static byte[] FromHex(string hex)
    {
        var parts = hex.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bytes = new byte[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            bytes[i] = Convert.ToByte(parts[i], 16);
        }
        return bytes;
    }

    private static byte[] WithWindowsReportId(byte[] payload)
    {
        var buf = new byte[1 + payload.Length];
        buf[0] = 0x00;
        Buffer.BlockCopy(payload, 0, buf, 1, payload.Length);
        return buf;
    }

    // Real captured IN frames from EG-HUB03 USB trace.
    private const string Capture_25_4_and_26_4 =
        "01 01 00 00 00 09 00 00 00 00 09 00 00 19 04 1A 04 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 " +
        "00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";

    private const string Capture_25_3_and_26_5 =
        "01 01 00 00 00 09 00 00 00 00 09 00 00 19 03 1A 05 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 " +
        "00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";

    private const string Capture_26_9_and_26_8 =
        "01 01 00 00 00 09 00 00 00 00 09 00 00 1A 09 1A 08 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 " +
        "00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";

    private const string Capture_27_0_and_26_7 =
        "01 01 00 00 00 09 00 00 00 00 09 00 00 1B 00 1A 07 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 " +
        "00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";

    private const string Capture_27_0_and_26_8 =
        "01 01 00 00 00 09 00 00 00 00 09 00 00 1B 00 1A 08 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 " +
        "00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";

    [Theory]
    [InlineData(Capture_25_4_and_26_4, 25.4f, 26.4f)]
    [InlineData(Capture_25_3_and_26_5, 25.3f, 26.5f)]
    [InlineData(Capture_26_9_and_26_8, 26.9f, 26.8f)]
    [InlineData(Capture_27_0_and_26_7, 27.0f, 26.7f)]
    [InlineData(Capture_27_0_and_26_8, 27.0f, 26.8f)]
    public void TryParseReport_DecodesCapturedFrames_RawAndWindowsPrefixed(string hex, float expected1, float expected2)
    {
        var payload = FromHex(hex);
        Assert.Equal(64, payload.Length);

        Assert.True(LianLiEdgeHubAdvProtocol.TryParseReport(payload, out var rawReading));
        Assert.Equal(expected1, rawReading.Temp1C, precision: 1);
        Assert.Equal(expected2, rawReading.Temp2C, precision: 1);

        var winReport = WithWindowsReportId(payload);
        Assert.Equal(65, winReport.Length);

        Assert.True(LianLiEdgeHubAdvProtocol.TryParseReport(winReport, out var winReading));
        Assert.Equal(expected1, winReading.Temp1C, precision: 1);
        Assert.Equal(expected2, winReading.Temp2C, precision: 1);
    }

    [Fact]
    public void TryParseReport_RejectsMalformedFrames()
    {
        var valid = FromHex(Capture_26_9_and_26_8);

        // Wrong lengths
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(Array.Empty<byte>(), out _));
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(valid[..63], out _));
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(new byte[66], out _));

        // 65-byte report with non-zero report ID
        var badReportId = WithWindowsReportId(valid);
        badReportId[0] = 0x01;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(badReportId, out _));

        // Wrong header bytes
        var badHeader0 = (byte[])valid.Clone();
        badHeader0[0] = 0x02;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(badHeader0, out _));

        var badHeader1 = (byte[])valid.Clone();
        badHeader1[1] = 0x00;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(badHeader1, out _));

        // Tenths byte out of 0..9
        var badTenths1 = (byte[])valid.Clone();
        badTenths1[14] = 10;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(badTenths1, out _));

        var badTenths2 = (byte[])valid.Clone();
        badTenths2[16] = 0xFF;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(badTenths2, out _));

        // Out-of-range temperatures (> 120 C or < -20 C)
        var tooHot = (byte[])valid.Clone();
        tooHot[13] = 121;
        tooHot[14] = 0;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(tooHot, out _));

        var tooHotTenths = (byte[])valid.Clone();
        tooHotTenths[13] = 120;
        tooHotTenths[14] = 1;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(tooHotTenths, out _));

        var tooCold = (byte[])valid.Clone();
        tooCold[15] = unchecked((byte)(sbyte)-21);
        tooCold[16] = 0;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(tooCold, out _));

        var sentinelHighByte = (byte[])valid.Clone();
        sentinelHighByte[13] = 0x80; // -128 as sbyte
        sentinelHighByte[14] = 0;
        Assert.False(LianLiEdgeHubAdvProtocol.TryParseReport(sentinelHighByte, out _));
    }

    [Fact]
    public void PollPayload_IsExactly01FollowedBy63Zeros()
    {
        var payload = LianLiEdgeHubAdvProtocol.BuildPollPayload();
        Assert.Equal(64, payload.Length);
        Assert.Equal(0x01, payload[0]);
        for (var i = 1; i < payload.Length; i++)
        {
            Assert.Equal(0x00, payload[i]);
        }

        var hidReport = LianLiEdgeHubAdvProtocol.BuildHidOutputReport();
        Assert.Equal(65, hidReport.Length);
        Assert.Equal(0x00, hidReport[0]);
        Assert.Equal(0x01, hidReport[1]);
        for (var i = 2; i < hidReport.Length; i++)
        {
            Assert.Equal(0x00, hidReport[i]);
        }
    }

    [Theory]
    [InlineData(0x39B0, 0x0101, true)]
    [InlineData(0x39B0, 0x0104, false)]
    [InlineData(0x39B0, 0x0100, false)]
    [InlineData(0x39B0, 0x0000, false)]
    [InlineData(0x0416, 0x0101, false)]
    [InlineData(0x0CF2, 0xA102, false)]
    public void IsSupported_GatesExactlyOn39B0_0101(int vid, int pid, bool expected)
    {
        Assert.Equal(expected, LianLiEdgeHubAdvProtocol.IsSupported(vid, pid));
    }

    private sealed class FakeUsbEnumerator : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Entries { get; } = new();
        public List<UsbDeviceEntry> Enumerate() => new(Entries);
    }

    private sealed class FakeHidDevice : IHidDevice
    {
        private readonly Queue<Func<int, (int Result, byte[]? Data)>> _readScript = new();

        public int VendorId { get; init; } = LianLiEdgeHubAdvProtocol.VendorId;
        public int ProductId { get; init; } = LianLiEdgeHubAdvProtocol.ProductId;
        public string Path { get; init; } = @"\\?\hid#vid_39b0&pid_0101";
        public string? Serial { get; init; }
        public int UsagePage { get; init; } = LianLiEdgeHubAdvProtocol.UsagePage;
        public int Usage { get; init; } = LianLiEdgeHubAdvProtocol.Usage;

        public List<byte[]> Writes { get; } = new();
        public int SetFeatureCalls { get; private set; }
        public int GetFeatureCalls { get; private set; }
        public int GetInputReportCalls { get; private set; }
        public int SetOutputReportCalls { get; private set; }
        public bool FailWrites { get; set; }
        public bool Disposed { get; private set; }

        public void EnqueueReply(byte[] report) => _readScript.Enqueue(_ => (report.Length, report));
        public void EnqueueTimeout() => _readScript.Enqueue(_ => (0, null));
        public void EnqueueDisconnect() => _readScript.Enqueue(_ => (-1, null));
        public void EnqueueAction(Func<int, (int Result, byte[]? Data)> fn) => _readScript.Enqueue(fn);

        public bool SetFeature(ReadOnlySpan<byte> report) { SetFeatureCalls++; return false; }
        public bool GetFeature(Span<byte> buffer) { GetFeatureCalls++; return false; }
        public bool GetInputReport(Span<byte> buffer) { GetInputReportCalls++; return false; }
        public bool SetOutputReport(ReadOnlySpan<byte> report) { SetOutputReportCalls++; return false; }

        public bool Write(ReadOnlySpan<byte> report)
        {
            Writes.Add(report.ToArray());
            return !FailWrites;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (_readScript.Count == 0)
            {
                return 0;
            }
            var (result, data) = _readScript.Dequeue()(timeoutMs);
            if (result > 0 && data is not null)
            {
                var copy = Math.Min(result, buffer.Length);
                data.AsSpan(0, copy).CopyTo(buffer);
                return copy;
            }
            return result;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeHidEnumerator : IHidEnumerator
    {
        public List<(int Vid, int Pid)> FindCalls { get; } = new();
        public List<(string Path, bool ForInput)> OpenCalls { get; } = new();
        public List<HidDeviceInfo> Devices { get; } = new();
        public Func<string, IHidDevice?>? OnOpen { get; set; }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId)
        {
            FindCalls.Add((vendorId, productId));
            return Devices.FindAll(d => d.VendorId == vendorId && d.ProductId == productId);
        }

        public IHidDevice? Open(string path, bool forInput = false)
        {
            OpenCalls.Add((path, forInput));
            return OnOpen?.Invoke(path);
        }
    }

    [Fact]
    public void Hub_WhenOnlyOther39B0PidIsPresent_NeverTouchesHid()
    {
        var usb = new FakeUsbEnumerator();
        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x39B0, ProductId = 0x0104 });
        var hid = new FakeHidEnumerator();
        hid.Devices.Add(new HidDeviceInfo
        {
            VendorId = 0x39B0,
            ProductId = 0x0104,
            Path = @"\\?\hid#vid_39b0&pid_0104",
            UsagePage = 0xFF00,
            Usage = 0x0001,
        });

        using var hub = new LianLiEdgeHubAdvHub(hid, new HardwarePresence(usb));
        hub.PollOnce();

        Assert.Empty(hid.FindCalls);
        Assert.Empty(hid.OpenCalls);
        Assert.Null(hub.CurrentReading);
    }

    [Fact]
    public void Hub_WritesOnlyThe01PollReport_AndOpensForInput()
    {
        var usb = new FakeUsbEnumerator();
        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x39B0, ProductId = 0x0101 });

        var fakeDev = new FakeHidDevice();
        fakeDev.EnqueueReply(WithWindowsReportId(FromHex(Capture_26_9_and_26_8)));

        var hid = new FakeHidEnumerator
        {
            OnOpen = _ => fakeDev,
        };
        hid.Devices.Add(new HidDeviceInfo
        {
            VendorId = 0x39B0,
            ProductId = 0x0101,
            Path = fakeDev.Path,
            UsagePage = 0xFF00,
            Usage = 0x0001,
        });

        long now = 1000;
        using var hub = new LianLiEdgeHubAdvHub(hid, new HardwarePresence(usb), () => now);
        hub.PollOnce();

        Assert.Equal(new[] { (0x39B0, 0x0101) }, hid.FindCalls);
        Assert.Equal(new[] { (fakeDev.Path, true) }, hid.OpenCalls);
        Assert.Single(fakeDev.Writes);
        Assert.Equal(LianLiEdgeHubAdvProtocol.BuildHidOutputReport(), fakeDev.Writes[0]);
        Assert.Equal(0, fakeDev.SetFeatureCalls);
        Assert.Equal(0, fakeDev.GetFeatureCalls);
        Assert.Equal(0, fakeDev.GetInputReportCalls);
        Assert.Equal(0, fakeDev.SetOutputReportCalls);

        Assert.NotNull(hub.CurrentReading);
        Assert.Equal(26.9f, hub.CurrentReading!.Value.Temp1C, precision: 1);
        Assert.Equal(26.8f, hub.CurrentReading!.Value.Temp2C, precision: 1);
    }

    [Fact]
    public void Hub_Coexistence_InterleavedRepliesTimeoutsAndReconnect_NeverThrowsOrStalls()
    {
        var usb = new FakeUsbEnumerator();
        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x39B0, ProductId = 0x0101 });

        var dev1 = new FakeHidDevice();
        var dev2 = new FakeHidDevice();
        var openCount = 0;

        var hid = new FakeHidEnumerator
        {
            OnOpen = _ => ++openCount == 1 ? dev1 : dev2,
        };
        hid.Devices.Add(new HidDeviceInfo
        {
            VendorId = 0x39B0,
            ProductId = 0x0101,
            Path = dev1.Path,
            UsagePage = 0xFF00,
            Usage = 0x0001,
        });

        long now = 10_000;
        using var hub = new LianLiEdgeHubAdvHub(
            hid,
            new HardwarePresence(usb),
            () => now,
            pollIntervalMs: 1000,
            readTimeoutMs: 50,
            staleAfterMs: 5000,
            maxBackoffMs: 4000);

        var sw = Stopwatch.StartNew();

        // Tick 1: L-Connect already queued an interleaved reply before our poll,
        // plus a malformed frame and a fresher reply arrive after our poll.
        dev1.EnqueueReply(WithWindowsReportId(FromHex(Capture_25_4_and_26_4))); // pre-drain
        dev1.EnqueueTimeout();                                                  // pre-drain ends
        dev1.EnqueueReply(new byte[65]);                                        // malformed after write
        dev1.EnqueueReply(WithWindowsReportId(FromHex(Capture_26_9_and_26_8))); // valid after write
        dev1.EnqueueTimeout();                                                  // post-drain ends

        var delay1 = hub.PollOnce();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), delay1);
        Assert.Equal(new LianLiEdgeHubAdvReading(26.9f, 26.8f), hub.CurrentReading);

        // Tick 2: Dropped reply (timeout). Keeps last reading briefly and backs off.
        now += 1000;
        dev1.EnqueueTimeout(); // pre-drain empty
        dev1.EnqueueTimeout(); // post-write timeout
        var delay2 = hub.PollOnce();
        Assert.True(delay2 > TimeSpan.FromMilliseconds(1000));
        Assert.Equal(new LianLiEdgeHubAdvReading(26.9f, 26.8f), hub.CurrentReading);

        // Tick 3: Interleaved L-Connect reply arrives in pre-drain, then our own poll reply is dropped.
        // We still accept the valid interleaved frame and recover normal cadence.
        now += 2000;
        dev1.EnqueueReply(WithWindowsReportId(FromHex(Capture_27_0_and_26_7))); // pre-drain from L-Connect
        dev1.EnqueueTimeout();                                                  // pre-drain ends
        dev1.EnqueueTimeout();                                                  // post-write timeout
        var delay3 = hub.PollOnce();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), delay3);
        Assert.Equal(new LianLiEdgeHubAdvReading(27.0f, 26.7f), hub.CurrentReading);

        // Tick 4: Device disconnects mid-read -> handle disposed, backs off without busy-looping.
        now += 1000;
        dev1.EnqueueDisconnect();
        var delay4 = hub.PollOnce();
        Assert.True(dev1.Disposed);
        Assert.True(delay4 >= TimeSpan.FromMilliseconds(2000));
        Assert.False(hub.IsConnected);

        // Tick 5: Device reconnects -> reopens handle and resumes reading.
        now += 2000;
        dev2.EnqueueTimeout();                                                  // pre-drain empty
        dev2.EnqueueReply(WithWindowsReportId(FromHex(Capture_27_0_and_26_8))); // post-write reply
        dev2.EnqueueTimeout();                                                  // post-drain ends
        var delay5 = hub.PollOnce();
        Assert.Equal(2, openCount);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), delay5);
        Assert.Equal(new LianLiEdgeHubAdvReading(27.0f, 26.8f), hub.CurrentReading);

        // Staleness: after staleAfterMs with no fresh frame, CurrentReading returns null.
        now += 6000;
        Assert.Null(hub.CurrentReading);

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"poll loop stalled: took {sw.ElapsedMilliseconds}ms");

        // Every write across both handles was strictly the 0x01 poll report.
        var expectedReport = LianLiEdgeHubAdvProtocol.BuildHidOutputReport();
        Assert.All(dev1.Writes.Concat(dev2.Writes), w => Assert.Equal(expectedReport, w));
    }

    [Fact]
    public void CoolingProvider_ExposesCoolerSensorsAndCurveSources_NoFanChannels()
    {
        var usb = new FakeUsbEnumerator();
        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x39B0, ProductId = 0x0101 });

        var fakeDev = new FakeHidDevice();
        fakeDev.EnqueueTimeout();
        fakeDev.EnqueueReply(WithWindowsReportId(FromHex(Capture_26_9_and_26_8)));
        fakeDev.EnqueueTimeout();

        var hid = new FakeHidEnumerator { OnOpen = _ => fakeDev };
        hid.Devices.Add(new HidDeviceInfo
        {
            VendorId = 0x39B0,
            ProductId = 0x0101,
            Path = fakeDev.Path,
            UsagePage = 0xFF00,
            Usage = 0x0001,
        });

        long now = 1000;
        using var hub = new LianLiEdgeHubAdvHub(hid, new HardwarePresence(usb), () => now);
        var provider = new LianLiEdgeHubAdvCoolingProvider(hub);

        Assert.Empty(provider.GetFanChannels());
        Assert.Empty(provider.GetTemperatureSources());
        Assert.Empty(provider.GetAll());

        hub.PollOnce();

        Assert.Empty(provider.GetFanChannels());
        var sources = provider.GetTemperatureSources();
        Assert.Equal(2, sources.Count);

        Assert.Equal(LianLiEdgeHubAdvProtocol.Temp1SensorId, sources[0].Id);
        Assert.Equal(LianLiEdgeHubAdvProtocol.Temp1Name, sources[0].Name);
        Assert.Equal(26.9f, sources[0].Value, precision: 1);
        Assert.Equal(LianLiEdgeHubAdvProtocol.DeviceId, sources[0].DeviceId);
        Assert.Equal(LianLiEdgeHubAdvProtocol.ProductName, sources[0].DeviceName);
        Assert.False(sources[0].FanProbe);

        Assert.Equal(LianLiEdgeHubAdvProtocol.Temp2SensorId, sources[1].Id);
        Assert.Equal(LianLiEdgeHubAdvProtocol.Temp2Name, sources[1].Name);
        Assert.Equal(26.8f, sources[1].Value, precision: 1);

        Assert.Equal(26.9f, provider.ReadTemperature(LianLiEdgeHubAdvProtocol.Temp1SensorId)!.Value, precision: 1);
        Assert.Equal(26.8f, provider.ReadTemperature(LianLiEdgeHubAdvProtocol.Temp2SensorId)!.Value, precision: 1);
        Assert.Null(provider.ReadTemperature("other:temp1"));

        // Verify projection into Cooler category via HubCoolerSensors.
        var coolers = HubCoolerSensors.Build(sources);
        var component = Assert.Single(coolers);
        Assert.Equal(LianLiEdgeHubAdvProtocol.DeviceId, component.Id);
        Assert.Equal(LianLiEdgeHubAdvProtocol.ProductName, component.Name);
        Assert.Equal(2, component.Sensors.Count);
        Assert.Equal("Temperature", component.Sensors[0].Type);
        Assert.Equal("26.9 °C", component.Sensors[0].Formatted);
        Assert.Equal("26.8 °C", component.Sensors[1].Formatted);
    }

    [Fact]
    public void DeviceInventory_ListsEdgeHubAdvFromUsbAsControllerWithNoLighting()
    {
        var usb = new[]
        {
            new UsbDeviceEntry
            {
                VendorId = LianLiEdgeHubAdvProtocol.VendorId,
                ProductId = LianLiEdgeHubAdvProtocol.ProductId,
                Name = "USB Input Device",
            },
        };

        var rows = DeviceInventoryMapper.FromUsb(
            usb,
            Array.Empty<IDeviceHandler>(),
            new HashSet<string>(),
            new HashSet<(int, int)>(),
            AllSupportedDevices.All);

        var row = Assert.Single(rows);
        Assert.Equal("Lian Li", row.Vendor);
        Assert.Equal("EDGE Hub ADV", row.Model);
        Assert.Equal("lianli:edge-hub-adv", row.ModelKey);
        Assert.Equal(Nexus.Service.Models.Devices.SystemDeviceCategories.Controller, row.Category);
        Assert.Equal(0x39B0, row.Vid);
        Assert.Equal(0x0101, row.Pid);
    }
}
