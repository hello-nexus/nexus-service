using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Routes;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Ryujin;

public class Ryujin2CoolingTests
{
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

    private static byte[] ControllerSpeedReply(int fan1, int fan2, int fan3, int fan4)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x20;
        r[3] = (byte)(fan4 & 0xFF);
        r[4] = (byte)(fan4 >> 8);
        r[5] = (byte)(fan1 & 0xFF);
        r[6] = (byte)(fan1 >> 8);
        r[7] = (byte)(fan2 & 0xFF);
        r[8] = (byte)(fan2 >> 8);
        r[9] = (byte)(fan3 & 0xFF);
        r[10] = (byte)(fan3 >> 8);
        return r;
    }

    private static byte[] ControllerDutyReply(byte rawDuty)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x21;
        r[4] = rawDuty;
        return r;
    }

    private static byte[] DisplayStatusReply(byte rot = 0x01)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x5C;
        r[4] = 0x64;
        r[5] = rot;
        r[7] = 0x64;
        r[8] = 0x14;
        return r;
    }

    private static byte[] DisplayModeReply()
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x50;
        r[3] = 0x01;
        r[4] = 0x30;
        r[5] = 0x14;
        return r;
    }

    private static byte[] FirmwareReply(string fw = "AURJ1-S750-0104")
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x02;
        System.Text.Encoding.ASCII.GetBytes(fw).CopyTo(r, 3);
        return r;
    }

    private static (RyujinCoolingHub hub, RyujinCoolingProvider provider, RyujinDeviceFake fake) ConnectedRyujin2()
    {
        var fake = new RyujinDeviceFake();
        var hub = new RyujinCoolingHub();
        hub.Attach(fake, RyujinCoolingProtocol.ProductIdRyujin2);
        return (hub, new RyujinCoolingProvider(hub), fake);
    }

    [Fact]
    public void Product_id_and_model_name_are_registered()
    {
        Assert.Equal(0x1988, RyujinCoolingProtocol.ProductIdRyujin2);
        Assert.True(RyujinCoolingProtocol.IsSupportedProduct(0x1988));
        Assert.Equal("ROG Ryujin II", RyujinCoolingProtocol.ModelName(0x1988));
        Assert.DoesNotContain(0x1AA2, RyujinCoolingProtocol.ProductIds);
    }

    [Theory]
    [InlineData(20, 0, 0x14, 0x00)]
    [InlineData(55, 40, 0x37, 0x28)]
    [InlineData(100, 100, 0x64, 0x64)]
    [InlineData(0, 150, 0x14, 0x64)]
    public void Duty_report_uses_channel_zero_and_clamps(int pump, int fan, byte pumpByte, byte fanByte)
    {
        var report = RyujinCoolingProtocol.EncodeSetDuty(pump, fan, RyujinCoolingProtocol.ProductIdRyujin2);

        Assert.Equal(65, report.Length);
        Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, pumpByte, fanByte }, report[0..5]);
        Assert.All(report[5..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Status_reply_parses_ryujin2_offsets_and_little_endian_rpms()
    {
        var reply = Ryujin2StatusReply(34, 6, 0x0BB8, 0x05DC);

        var ok = RyujinCoolingProtocol.TryParseStatus(reply, out var temp, out var pump, out var fan, RyujinCoolingProtocol.ProductIdRyujin2);

        Assert.True(ok);
        Assert.Equal(34.6, temp, 3);
        Assert.Equal(3000, pump);
        Assert.Equal(1500, fan);
    }

    [Fact]
    public void Status_reply_rejects_short_wrong_header_or_implausible_temp()
    {
        var badHeader = Ryujin2StatusReply(30, 0, 2000, 1000);
        badHeader[1] = 0x1A;
        Assert.False(RyujinCoolingProtocol.TryParseStatus(badHeader, out _, out _, out _, RyujinCoolingProtocol.ProductIdRyujin2));
        Assert.False(RyujinCoolingProtocol.TryParseStatus(new byte[8], out _, out _, out _, RyujinCoolingProtocol.ProductIdRyujin2));
        Assert.False(RyujinCoolingProtocol.TryParseStatus(Ryujin2StatusReply(101, 0, 2000, 1000), out _, out _, out _, RyujinCoolingProtocol.ProductIdRyujin2));
        Assert.True(RyujinCoolingProtocol.TryParseStatus(Ryujin2StatusReply(100, 0, 2000, 1000), out _, out _, out _, RyujinCoolingProtocol.ProductIdRyujin2));
    }

    [Theory]
    [InlineData(0x1BCB)]
    [InlineData(0x1ADA)]
    public void Ryujin3_models_keep_channel_one_and_existing_status_offsets(int pid)
    {
        var duty = RyujinCoolingProtocol.EncodeSetDuty(65, 45, pid);
        Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 65, 45 }, duty[0..5]);
        Assert.All(duty[5..], b => Assert.Equal(0, b));

        var reply = Ryujin3StatusReply(32, 7, 2700, 1200);
        Assert.True(RyujinCoolingProtocol.TryParseStatus(reply, out var temp, out var pump, out var fan, pid));
        Assert.Equal(32.7, temp, 3);
        Assert.Equal(2700, pump);
        Assert.Equal(1200, fan);

        var fake = new RyujinDeviceFake();
        var hub = new RyujinCoolingHub();
        hub.Attach(fake, pid);
        try
        {
            fake.QueueReply(reply);
            fake.QueueReply(DutyReply(65, 45));
            Assert.True(hub.Poll());
            Assert.Equal(32.7, hub.Snapshot.LiquidTempC, 3);
            Assert.Equal(2700, hub.Snapshot.PumpRpm);
            Assert.Equal(1200, hub.Snapshot.FanRpm);
            fake.Writes.Clear();

            var provider = new RyujinCoolingProvider(hub);
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 75);
            Assert.True(hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 75, 45 }, Assert.Single(fake.Writes)[0..5]);
            Assert.Contains(provider.GetFanChannels(), c => c.Name == "Ryujin III Pump");
            Assert.Contains(provider.GetFanChannels(), c => c.Name == "Ryujin III Fan");
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Hub_and_provider_poll_and_drive_ryujin2_channels_and_sensors()
    {
        var (hub, provider, fake) = ConnectedRyujin2();
        try
        {
            fake.QueueReply(Ryujin2StatusReply(29, 8, 2250, 1350));
            fake.QueueReply(DutyReply(60, 40));
            fake.QueueReply(ControllerSpeedReply(1100, 1120, 1080, 0));
            fake.QueueReply(ControllerDutyReply(0x4F));

            Assert.True(hub.Poll());

            var pollWrites = fake.Writes.ToArray();
            Assert.Equal(4, pollWrites.Length);
            Assert.Equal(new byte[] { 0xEC, 0x99 }, pollWrites[0][0..2]);
            Assert.Equal(new byte[] { 0xEC, 0x9A }, pollWrites[1][0..2]);
            Assert.Equal(new byte[] { 0xEC, 0xA0 }, pollWrites[2][0..2]);
            Assert.Equal(new byte[] { 0xEC, 0xA1 }, pollWrites[3][0..2]);

            var channels = provider.GetFanChannels();
            Assert.Equal(3, channels.Count);
            var pump = Assert.Single(channels, c => c.Kind == FanKinds.Pump);
            var fan = Assert.Single(channels, c => c.Id == "asus-ryujin-lcd:fan");
            var rad = Assert.Single(channels, c => c.Id == "asus-ryujin-lcd:radiator-fans");
            Assert.Equal("Ryujin II Pump", pump.Name);
            Assert.Equal("Ryujin II Fan", fan.Name);
            Assert.Equal("Ryujin II Radiator Fans", rad.Name);
            Assert.Equal("ASUS ROG Ryujin II", pump.DeviceName);
            Assert.Equal("ASUS ROG Ryujin II", fan.DeviceName);
            Assert.Equal("ASUS ROG Ryujin II", rad.DeviceName);
            Assert.Equal(2250, pump.Rpm);
            Assert.Equal(60, pump.DutyPercent);
            Assert.Equal(1350, fan.Rpm);
            Assert.Equal(40, fan.DutyPercent);
            Assert.Equal(1100, rad.Rpm);
            Assert.Equal(31, rad.DutyPercent);

            var temp = Assert.Single(provider.GetTemperatureSources());
            Assert.Equal("asus-ryujin-lcd:liquid", temp.Id);
            Assert.Equal("ASUS ROG Ryujin II", temp.DeviceName);
            Assert.Equal(29.8f, temp.Value, 2);

            fake.Writes.Clear();
            var infoLines = new List<string>();
            var debugLines = new List<string>();
            hub.Info = infoLines.Add;
            hub.Debug = debugLines.Add;
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 70);
            Assert.True(hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, 70, 40 }, Assert.Single(fake.Writes)[0..5]);
            Assert.Single(infoLines, l => l.Contains("duty pump 60 -> 70") && l.Contains("fan 40 -> 40"));
            Assert.Empty(debugLines);

            fake.Writes.Clear();
            provider.SetFanSpeed("asus-ryujin-lcd:fan", 55);
            Assert.True(hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, 70, 55 }, Assert.Single(fake.Writes)[0..5]);

            fake.Writes.Clear();
            provider.ReleaseForDisconnect();
            Assert.True(hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x00, 100, 55 }, Assert.Single(fake.Writes)[0..5]);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Ryujin2_does_not_periodically_rewrite_duty_on_reassert_or_unchanged_apply()
    {
        var (hub, provider, fake) = ConnectedRyujin2();
        try
        {
            fake.QueueReply(Ryujin2StatusReply(30, 0, 2200, 1000));
            fake.QueueReply(DutyReply(50, 30));
            Assert.True(hub.Poll());
            fake.Writes.Clear();

            provider.SetFanSpeed("asus-ryujin-lcd:pump", 65);
            Assert.True(hub.Flush());
            Assert.Single(fake.Writes);
            fake.Writes.Clear();

            // Periodic keepalive and identical duty writes must not emit new 0x1A reports for 1988.
            provider.ReassertControl();
            Assert.True(hub.Flush());
            provider.DriveFanSpeed("asus-ryujin-lcd:pump", 65);
            Assert.True(hub.Flush());
            Assert.Empty(fake.Writes);

            // Status poll still runs normally (including 0xA0/0xA1 radiator fan reads).
            fake.QueueReply(Ryujin2StatusReply(31, 0, 2300, 1050));
            fake.QueueReply(DutyReply(65, 30));
            fake.QueueReply(ControllerSpeedReply(0, 0, 0, 0));
            fake.QueueReply(ControllerDutyReply(0x4F));
            Assert.True(hub.Poll());
            Assert.Equal(4, fake.Writes.Count);
            Assert.All(fake.Writes, w => Assert.Contains(w[1], new byte[] { 0x99, 0x9A, 0xA0, 0xA1 }));
        }
        finally
        {
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(0x1BCB)]
    [InlineData(0x1ADA)]
    public void Ryujin3_still_rewrites_duty_on_reassert(int pid)
    {
        var fake = new RyujinDeviceFake();
        var hub = new RyujinCoolingHub();
        hub.Attach(fake, pid);
        try
        {
            fake.QueueReply(Ryujin3StatusReply(30, 0, 2200, 1000));
            fake.QueueReply(DutyReply(50, 30));
            Assert.True(hub.Poll());
            var provider = new RyujinCoolingProvider(hub);
            provider.SetFanSpeed("asus-ryujin-lcd:pump", 65);
            Assert.True(hub.Flush());
            fake.Writes.Clear();

            provider.ReassertControl();
            Assert.True(hub.Flush());

            Assert.Equal(new byte[] { 0xEC, 0x1A, 0x01, 65, 30 }, Assert.Single(fake.Writes)[0..5]);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_picks_ryujin2_mi01_ff72_00a1_over_longer_foreign_collection()
    {
        var fake = new RyujinDeviceFake();
        fake.QueueReply(Ryujin2StatusReply(31, 2, 2400, 900));
        fake.QueueReply(DutyReply(50, 30));
        var openedPaths = new List<string>();
        var hid = new MultiCollectionEnumerator(
            new[]
            {
                new HidDeviceInfo { VendorId = 0x0B05, ProductId = 0x1988, Path = @"\\?\hid#vid_0b05&pid_1988&mi_02#foreign", UsagePage = 0xFF00, Usage = 0x0001, InputReportByteLength = 128, OutputReportByteLength = 128 },
                new HidDeviceInfo { VendorId = 0x0B05, ProductId = 0x1988, Path = @"\\?\hid#vid_0b05&pid_1988&mi_00#wrong-mi", UsagePage = 0xFF72, Usage = 0x00A1, InputReportByteLength = 128, OutputReportByteLength = 128 },
                new HidDeviceInfo { VendorId = 0x0B05, ProductId = 0x1988, Path = @"\\?\hid#vid_0b05&pid_1988&mi_01#target", UsagePage = 0xFF72, Usage = 0x00A1, InputReportByteLength = 65, OutputReportByteLength = 65 },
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
            new HardwarePresence(new OnlyPidUsb(0x1988)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected, 10000));
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(@"\\?\hid#vid_0b05&pid_1988&mi_01#target", Assert.Single(openedPaths));
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_skips_ryujin2_when_only_foreign_hid_collections_exist()
    {
        var opened = false;
        var hid = new MultiCollectionEnumerator(
            new[]
            {
                new HidDeviceInfo { VendorId = 0x0B05, ProductId = 0x1988, Path = @"\\?\hid#vid_0b05&pid_1988&mi_02#foreign", UsagePage = 0xFF00, Usage = 0x0001, InputReportByteLength = 65, OutputReportByteLength = 65 },
            },
            _ =>
            {
                opened = true;
                return new RyujinDeviceFake();
            });
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(0x1988)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);

        await worker.StartAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => worker.GateChecks >= 1 && hid.FindCount >= 1, 8000));
        await worker.StopAsync(CancellationToken.None);

        Assert.False(opened);
        Assert.False(hub.IsConnected);
    }

    [Fact]
    public void Handler_and_device_list_name_ryujin2_before_and_after_attach()
    {
        var hub = new RyujinCoolingHub();
        var presence = new HardwarePresence(new OnlyPidUsb(0x1988));
        var handler = new RyujinExtremeHandler(hub, presence);

        Assert.Contains(handler.Identifiers, i => i.VendorId == 0x0B05 && i.ProductId == 0x1988);
        Assert.True(handler.IsConnected(new List<UsbDeviceEntry> { new() { VendorId = 0x0B05, ProductId = 0x1988 } }));
        Assert.Equal("ASUS ROG Ryujin II", handler.Name);

        var manager = new DeviceManager(
            new[] { (IDeviceHandler)handler },
            new OnlyPidUsb(0x1988),
            new Nexus.Service.Plugins.PluginProviderRegistry(),
            new DeviceControlGate(new InMemoryConfigStore()));
        var row = Assert.Single(manager.GetAll());
        Assert.Equal("ASUS ROG Ryujin II", row.Name);
        Assert.True(row.Connected);

        hub.Attach(new RyujinDeviceFake(), 0x1988);
        try
        {
            Assert.Equal("ASUS ROG Ryujin II", new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1BCB))).Name);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_with_control_off_leaves_ryujin2_untouched()
    {
        var fake = new RyujinDeviceFake();
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new OnlyPidEnumerator(fake, 0x1988), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(0x1988)), store, new StubSensorProvider());

        await worker.StartAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => worker.GateChecks >= 1, 8000));
        await worker.StopAsync(CancellationToken.None);

        Assert.False(hub.IsConnected);
        Assert.Empty(fake.Writes.ToArray());
    }

    [Fact]
    public async Task Worker_with_control_on_runs_s750_startup_and_cooling_polls()
    {
        var fake = new RespondingRyujin2Fake();
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new OnlyPidEnumerator(fake, 0x1988), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(0x1988)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Snapshot.StatusFresh && hub.Snapshot.PumpDuty == 50 && hub.Snapshot.RadiatorFanRpm == 1200, 10000));
            Assert.Equal(0x1988, hub.ProductId);
            Assert.Equal("AURJ1-S750-0104", hub.Firmware);
            Assert.Equal(0, hub.ReadBackRotation);
            await worker.StopAsync(CancellationToken.None);

            var writes = fake.Writes.ToArray();
            Assert.Contains(writes, w => w[1] == 0xDC);
            Assert.Contains(writes, w => w[1] == 0xD0);
            Assert.Contains(writes, w => w[1] == 0x82);
            Assert.Contains(writes, w => w[1] == 0x99);
            Assert.Contains(writes, w => w[1] == 0x9A);
            Assert.Contains(writes, w => w[1] == 0xA0);
            Assert.Contains(writes, w => w[1] == 0xA1);
            // Fresh install with unset Ryujin2ScreenMode must leave the cooler screen untouched.
            Assert.DoesNotContain(writes, w => w[1] is 0x51 or 0x52 or 0x53 or 0x5D);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Display_routes_reject_brightness_and_allow_media_picks_for_ryujin2()
    {
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50 }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, RyujinDisplayProfile.Ryujin2));

        var hub = new RyujinCoolingHub();
        hub.Attach(new RyujinDeviceFake(), 0x1988);
        try
        {
            Assert.Null(DevicesRoutes.RefuseMediaPick(hub));
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Inventory_and_catalog_include_ryujin2_without_screen_or_rgb()
    {
        var row = DeviceInventoryMapper.FromRyujinExtreme(true, "394C35653330", 0x1988)!;
        Assert.Equal("asus:ryujin-2", row.ModelKey);
        Assert.Equal("ROG Ryujin II", row.Model);
        Assert.Equal(0x0B05, row.Vid);
        Assert.Equal(0x1988, row.Pid);

        var catalogRow = Assert.Single(LightingDevicesCatalog.All, d => d.VendorId == "0x0B05" && d.ProductId == "0x1988");
        Assert.Equal("nexus", catalogRow.Source);
        Assert.Equal("ASUS", catalogRow.Vendor);
        Assert.Equal("ROG Ryujin II", catalogRow.Model);
        Assert.Equal("aio", catalogRow.Category);
        Assert.Empty(catalogRow.Capabilities);
    }

    private sealed class RespondingRyujin2Fake : IHidDevice
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _replies = new();
        public System.Collections.Concurrent.ConcurrentQueue<byte[]> Writes { get; } = new();
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductIdRyujin2;
        public string Path => @"\\?\hid#vid_0b05&pid_1988&mi_01#fake";
        public string? Serial => "RYUJIN2-TEST";
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;

        public bool Write(ReadOnlySpan<byte> data)
        {
            var copy = data.ToArray();
            Writes.Enqueue(copy);
            byte[]? reply = copy.Length > 1 ? copy[1] switch
            {
                0xDC => DisplayStatusReply(rot: 0x01),
                0xD0 => DisplayModeReply(),
                0x82 => FirmwareReply(),
                0x99 => Ryujin2StatusReply(31, 2, 2400, 900),
                0x9A => DutyReply(50, 30),
                0xA0 => ControllerSpeedReply(1200, 1200, 0, 0),
                0xA1 => ControllerDutyReply(0x80),
                _ => null,
            } : null;
            if (reply is not null)
            {
                _replies.Enqueue(reply);
            }
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (timeoutMs == 0 || !_replies.TryDequeue(out var next))
            {
                return 0;
            }
            next.CopyTo(buffer);
            return next.Length;
        }

        public bool SetFeature(ReadOnlySpan<byte> data) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> data) => true;
        public void Dispose() { }
    }

    private sealed class OnlyPidUsb : IUsbEnumerator
    {
        private readonly int[] _pids;

        public OnlyPidUsb(params int[] pids) => _pids = pids;

        public List<UsbDeviceEntry> Enumerate() => _pids.Select(pid => new UsbDeviceEntry { VendorId = 0x0B05, ProductId = pid }).ToList();
    }

    private sealed class OnlyPidEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        private readonly int _pid;

        public OnlyPidEnumerator(IHidDevice device, int pid)
        {
            _device = device;
            _pid = pid;
        }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != _pid
            ? new List<HidDeviceInfo>()
            : new[]
            {
                new HidDeviceInfo
                {
                    VendorId = vendorId,
                    ProductId = productId,
                    Path = @"\\?\hid#vid_0b05&pid_1988&mi_01#fake",
                    UsagePage = RyujinCoolingProtocol.Ryujin2UsagePage,
                    Usage = RyujinCoolingProtocol.Ryujin2Usage,
                    InputReportByteLength = 65,
                    OutputReportByteLength = 65,
                },
            };

        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(0x0B05, _pid);

        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }

    private sealed class MultiCollectionEnumerator : IHidEnumerator
    {
        private readonly IReadOnlyList<HidDeviceInfo> _infos;
        private readonly Func<string, IHidDevice?> _open;
        private int _findCount;

        public int FindCount => Volatile.Read(ref _findCount);

        public MultiCollectionEnumerator(IReadOnlyList<HidDeviceInfo> infos, Func<string, IHidDevice?> open)
        {
            _infos = infos;
            _open = open;
        }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId)
        {
            Interlocked.Increment(ref _findCount);
            return _infos.Where(i => i.VendorId == vendorId && i.ProductId == productId).ToList();
        }

        public IReadOnlyList<HidDeviceInfo> FindAll() => _infos;

        public IHidDevice? Open(string path, bool forInput = false) => _open(path);
    }
}
