using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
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

        // Select still JPEG (Capture 1) and animated AVI (Capture 3) slots.
        Assert.Equal(Report("EC 72 01 01"), StrixLc3Protocol.EncodeSelectFile());
        Assert.Equal(Report("EC 72 01 00 01"), StrixLc3Protocol.EncodeSelectFile(StrixLc3Protocol.SlotAnimation));

        // Size declaration for 26,172-byte JPEG (0x00663C) and reply 0x1000
        Assert.Equal(Report("EC 7F 02 3C 66 00"), RyujinWhiteProtocol.EncodeStoredSize(26_172));
        Assert.True(RyujinWhiteProtocol.TryParseStoredSizeReply(Report("EC 7F 00 00 10"), out int chunkBytes));
        Assert.Equal(4096, chunkBytes);

        // Play custom image (Capture 1): clock + EC 5D 00 01 11 01 00 00 00 05 + EC 51 11 01
        var ts = new DateTime(2026, 12, 15, 21, 38, 29);
        var playImage = StrixLc3Protocol.EncodePlayImage(ts);
        Assert.Equal(3, playImage.Length);
        Assert.Equal(Report("EC 11 C6 12 15 02 00 21 38 29 01"), playImage[0]);
        Assert.Equal(Report("EC 5D 00 01 11 01 00 00 00 05"), playImage[1]);
        Assert.Equal(Report("EC 51 11 01"), playImage[2]);

        // Play custom animated GIF (Capture 3): clock + EC 5D 00 01 14 01 01 00 00 01 + EC 51 14 01 01
        var playGif = StrixLc3Protocol.EncodePlayMedia(ts, StrixLc3Protocol.SlotAnimation);
        Assert.Equal(3, playGif.Length);
        Assert.Equal(Report("EC 11 C6 12 15 02 00 21 38 29 01"), playGif[0]);
        Assert.Equal(Report("EC 5D 00 01 14 01 01 00 00 01"), playGif[1]);
        Assert.Equal(Report("EC 51 14 01 01"), playGif[2]);

        // Play built-in default (Capture 1): clock + EC 5D 00 01 14 00 00 00 00 01 + EC 51 14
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
        Assert.True(lc3.HasBrightness);
        Assert.True(lc3.HasRotation);

        // Existing Ryujin models remain unchanged.
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId).HasCooling);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId).HasHardwareMonitor);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId).HasRotation);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite).HasCooling);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite).HasBrightness);
        Assert.False(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite).HasRotation);
        Assert.True(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2).HasCooling);
        Assert.False(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2).HasDisplay);
        Assert.False(RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2).HasRotation);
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
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50 }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 100 }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 0 }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 270 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "monitor" }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 0 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 101 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 45 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 360 }, lc3));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { SensorCount = 2 }, lc3));

        // Extreme stays 0/90 only; White and Ryujin II reject rotation.
        var extreme = RyujinDisplayProfile.Extreme;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 0 }, extreme));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, extreme));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, extreme));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 270 }, extreme));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 0 }, RyujinDisplayProfile.White));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 0 }, RyujinDisplayProfile.Ryujin2));

        // Stored 270 survives when disconnected on STRIX and normalizes to 0 if the user swaps to Extreme.
        var stored270 = new RyujinDisplaySettings { Rotation = 270 };
        Assert.Equal(270, DevicesRoutes.BuildRyujinDisplayState(stored270, connected: false, profile: lc3, productId: RyujinCoolingProtocol.ProductIdStrixLc3).Rotation);
        Assert.Equal(0, DevicesRoutes.BuildRyujinDisplayState(stored270, connected: true, profile: extreme, productId: RyujinCoolingProtocol.ProductId).Rotation);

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
    public void Brightness_write_matches_capture2_three_step_sequence()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 30, initialRotation: 0);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);

        // Brightness step from initial level to mid level.
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetBrightness(50, out int? actual50));
        Assert.Equal(50, actual50);
        var writes50 = link.HidWrites.Where(w => w[1] == 0x5C).ToList();
        Assert.Equal(3, writes50.Count);
        Assert.Equal(Report("EC 5C 01 00 00 1E 00 00 00 1E 14 00 00 00 00 1E 14"), writes50[0]);
        Assert.Equal(Report("EC 5C 01 00 00 1E 00 00 00 1E 14 00 00 00 00 32 14"), writes50[1]);
        Assert.Equal(Report("EC 5C 01 00 00 32 00 00 00 32 14 00 00 00 00 32 14"), writes50[2]);

        // Brightness step from mid level to full level.
        link.HidWrites.Clear();
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetBrightness(100, out int? actual100));
        Assert.Equal(100, actual100);
        var writes100 = link.HidWrites.Where(w => w[1] == 0x5C).ToList();
        Assert.Equal(3, writes100.Count);
        Assert.Equal(Report("EC 5C 01 00 00 32 00 00 00 32 14 00 00 00 00 32 14"), writes100[0]);
        Assert.Equal(Report("EC 5C 01 00 00 32 00 00 00 32 14 00 00 00 00 64 14"), writes100[1]);
        Assert.Equal(Report("EC 5C 01 00 00 64 00 00 00 64 14 00 00 00 00 64 14"), writes100[2]);
    }

    [Fact]
    public void Rotation_write_matches_capture2_bytes()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 100, initialRotation: 0);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);

        // Rotate clockwise to landscape orientation.
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetRotation(90, out int? rot90));
        Assert.Equal(90, rot90);
        var write90 = Assert.Single(link.HidWrites, w => w[1] == 0x5C);
        Assert.Equal(Report("EC 5C 01 5A 00 64 00 00 00 64 14 00 00 00 00 64 14"), write90);

        // Rotate back to default orientation.
        link.HidWrites.Clear();
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetRotation(0, out int? rot0));
        Assert.Equal(0, rot0);
        var write0 = Assert.Single(link.HidWrites, w => w[1] == 0x5C);
        Assert.Equal(Report("EC 5C 01 00 00 64 00 00 00 64 14 00 00 00 00 64 14"), write0);
    }

    [Fact]
    public void Rotation_write_from_270_to_0_clears_byte_4()
    {
        var at270 = Report("EC 5C 00 0E 01 1F 00 00 00 1F 14 00 00 00 00 1F 14");
        var write0 = StrixLc3Protocol.EncodeRotationWrite(at270, 0);
        Assert.Equal(Report("EC 5C 01 00 00 1F 00 00 00 1F 14 00 00 00 00 1F 14"), write0);

        var write90 = StrixLc3Protocol.EncodeRotationWrite(at270, 90);
        Assert.Equal(Report("EC 5C 01 5A 00 1F 00 00 00 1F 14 00 00 00 00 1F 14"), write90);
    }

    [Theory]
    [InlineData(0, "00 00")]
    [InlineData(90, "5A 00")]
    [InlineData(180, "B4 00")]
    [InlineData(270, "0E 01")]
    public void Rotation_encode_and_decode_match_capture_bytes_for_all_four_angles(int degrees, string expectedRotHex)
    {
        var status = Report($"EC 5C 00 {expectedRotHex} 1F 00 00 00 1F 14 00 00 00 00 1F 14");
        Assert.Equal(degrees, StrixLc3Protocol.Rotation(status));

        var baseline = Report("EC 5C 00 00 00 1F 00 00 00 1F 14 00 00 00 00 1F 14");
        var encoded = StrixLc3Protocol.EncodeRotationWrite(baseline, degrees);
        Assert.Equal(Report($"EC 5C 01 {expectedRotHex} 1F 00 00 00 1F 14 00 00 00 00 1F 14"), encoded);

        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 31, initialRotation: 270);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetRotation(degrees, out int? actual));
        Assert.Equal(degrees, actual);
        var write = Assert.Single(link.HidWrites, w => w[1] == 0x5C);
        Assert.Equal(Report($"EC 5C 01 {expectedRotHex} 1F 00 00 00 1F 14 00 00 00 00 1F 14"), write);
    }

    [Fact]
    public void Out_of_range_rotation_readback_returns_null_and_later_choice_clears_both_bytes()
    {
        Assert.Null(StrixLc3Protocol.Rotation(Report("EC 5C 00 00 01 1F 00 00 00 1F 14 00 00 00 00 1F 14")));
        Assert.Null(StrixLc3Protocol.Rotation(Report("EC 5C 00 5A 01 1F 00 00 00 1F 14 00 00 00 00 1F 14")));
        Assert.Null(StrixLc3Protocol.Rotation(Report("EC 5C 00 2D 00 1F 00 00 00 1F 14 00 00 00 00 1F 14")));

        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 31, initialRotation: 256);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);
        Assert.Equal(RyujinWhiteWrite.Ok, display.SetRotation(0, out int? actual));
        Assert.Equal(0, actual);
        var write = Assert.Single(link.HidWrites, w => w[1] == 0x5C);
        Assert.Equal(Report("EC 5C 01 00 00 1F 00 00 00 1F 14 00 00 00 00 1F 14"), write);
    }

    [Fact]
    public void Brightness_write_at_270_preserves_rotation_bytes()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 31, initialRotation: 270);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);

        Assert.Equal(RyujinWhiteWrite.Ok, display.SetBrightness(50, out int? actual));
        Assert.Equal(50, actual);
        var writes = link.HidWrites.Where(w => w[1] == 0x5C).ToList();
        Assert.Equal(3, writes.Count);
        Assert.Equal(Report("EC 5C 01 0E 01 1F 00 00 00 1F 14 00 00 00 00 1F 14"), writes[0]);
        Assert.Equal(Report("EC 5C 01 0E 01 1F 00 00 00 1F 14 00 00 00 00 32 14"), writes[1]);
        Assert.Equal(Report("EC 5C 01 0E 01 32 00 00 00 32 14 00 00 00 00 32 14"), writes[2]);
    }

    public enum Write5cMode { Normal, Mismatch, NonZeroAck, DropAck }

    [Theory]
    [InlineData(Write5cMode.Mismatch)]
    [InlineData(Write5cMode.NonZeroAck)]
    [InlineData(Write5cMode.DropAck)]
    public async Task Worker_attempts_each_brightness_and_rotation_request_once_on_mismatch_nonzero_ack_or_timeout(Write5cMode mode)
    {
        var hidDevice = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0, write5cMode: mode);
        var hid = new StrixEnumerator(hidDevice);
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeDefault;
            d.Brightness = 30;
            d.Rotation = 0;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
            // Only the dropped ack waits this out; the others keep the real timeout so a slow box cannot fail a read.
            DisplayReplyTimeoutMs = mode == Write5cMode.DropAck ? 500 : 3000,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        // Brightness writes 3 EC 5C frames on Mismatch, 1 on NonZeroAck/DropAck (fails on step 1).
        int expectedBrightnessWrites = mode == Write5cMode.Mismatch ? 3 : 1;

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 1, 5000));

            // One rotation request -> exactly 1 EC 5C write across several cycles.
            store.Update(s => s.Devices.RyujinDisplay.Rotation = 90);
            hub.NoteRotationRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C) >= 1, 5000));
            int c1 = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= c1 + 4, 5000));
            Assert.Equal(1, hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C));

            // A new rotation request tries again once.
            hub.NoteRotationRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C) >= 2, 5000));
            int c2 = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= c2 + 4, 5000));
            Assert.Equal(2, hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C));

            // One brightness request -> exactly one attempt across several cycles.
            int beforeBrightness = hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C);
            store.Update(s => s.Devices.RyujinDisplay.Brightness = 80);
            hub.NoteBrightnessRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C) >= beforeBrightness + expectedBrightnessWrites, 5000));
            int c3 = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= c3 + 4, 5000));
            Assert.Equal(beforeBrightness + expectedBrightnessWrites, hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C));

            // A new brightness request tries again once.
            hub.NoteBrightnessRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C) >= beforeBrightness + expectedBrightnessWrites * 2, 5000));
            int c4 = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= c4 + 4, 5000));
            Assert.Equal(beforeBrightness + expectedBrightnessWrites * 2, hidDevice.SnapshotWrites().Count(w => w[1] == 0x5C));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_retries_once_after_link_failure_then_stops_on_mismatch()
    {
        var firstHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var secondHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0, write5cMode: Write5cMode.Mismatch);
        var handles = new Queue<IHidDevice>(new IHidDevice[] { firstHandle, secondHandle });
        int openCount = 0;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref openCount);
            return handles.Count > 0 ? handles.Dequeue() : secondHandle;
        });
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeDefault;
            d.Brightness = 30;
            d.Rotation = 0;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 1, 5000));

            firstHandle.FailWrites = true;
            store.Update(s => s.Devices.RyujinDisplay.Rotation = 270);
            hub.NoteRotationRequest();
            hub.Wake.Release();

            // Reopens after link failure and makes exactly one attempt on the new handle.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 2
                && secondHandle.SnapshotWrites().Count(w => w[1] == 0x5C) >= 1, 5000));
            int c = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= c + 4, 5000));
            Assert.Equal(1, secondHandle.SnapshotWrites().Count(w => w[1] == 0x5C));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Fact]
    public void Connected_strix_with_out_of_range_rotation_reports_null_while_disconnected_and_extreme_use_stored()
    {
        var stored270 = new RyujinDisplaySettings { Rotation = 270 };
        var stored90 = new RyujinDisplaySettings { Rotation = 90 };

        // Connected STRIX with null read-back (e.g. screen at 256 degrees) reports null and serializes "rotation":null.
        var connectedUnknown = DevicesRoutes.BuildRyujinDisplayState(
            stored270, connected: true, profile: RyujinDisplayProfile.StrixLc3,
            productId: RyujinCoolingProtocol.ProductIdStrixLc3, readBackRotation: null);
        Assert.Null(connectedUnknown.Rotation);
        var json = JsonSerializer.Serialize(connectedUnknown, AppJsonContext.Default.RyujinDisplayStateResponse);
        Assert.Contains("\"rotation\":null", json);

        // Connected STRIX with a valid read-back reports that angle.
        var connected270 = DevicesRoutes.BuildRyujinDisplayState(
            stored90, connected: true, profile: RyujinDisplayProfile.StrixLc3,
            productId: RyujinCoolingProtocol.ProductIdStrixLc3, readBackRotation: 270);
        Assert.Equal(270, connected270.Rotation);

        // Disconnected STRIX and Extreme return the stored normalized value.
        var disconnectedStrix = DevicesRoutes.BuildRyujinDisplayState(
            stored270, connected: false, profile: RyujinDisplayProfile.StrixLc3,
            productId: RyujinCoolingProtocol.ProductIdStrixLc3, readBackRotation: null);
        Assert.Equal(270, disconnectedStrix.Rotation);

        var extremeStored90 = DevicesRoutes.BuildRyujinDisplayState(
            stored90, connected: true, profile: RyujinDisplayProfile.Extreme,
            productId: RyujinCoolingProtocol.ProductId, readBackRotation: null);
        Assert.Equal(90, extremeStored90.Rotation);

        var extremeStored270 = DevicesRoutes.BuildRyujinDisplayState(
            stored270, connected: true, profile: RyujinDisplayProfile.Extreme,
            productId: RyujinCoolingProtocol.ProductId, readBackRotation: null);
        Assert.Equal(0, extremeStored270.Rotation);
    }

    [Fact]
    public async Task Extreme_worker_with_stored_270_sends_same_startup_bytes_as_0()
    {
        static async Task<(List<byte[]> Startup, int DisplayWrites)> CaptureExtremeStartupAsync(int storedRotation)
        {
            var device = new ExtremeRecordingHidDevice();
            var hid = new ExtremeEnumerator(device);
            var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductId);
            var store = new InMemoryConfigStore();
            store.Update(s =>
            {
                var d = s.Devices.RyujinDisplay;
                d.ScreenMode = RyujinCoolingWorker.ModeMonitor;
                d.Brightness = 40;
                d.Rotation = storedRotation;
            });
            var gate = new DeviceControlGate(store);
            var hub = new RyujinCoolingHub();
            var fixedNow = new DateTime(2026, 12, 17, 10, 0, 0);
            var worker = new RyujinCoolingWorker(
                hid, hub, new RyujinCoolingProvider(hub), gate,
                new HardwarePresence(usb), store, new StubSensorProvider())
            {
                KeepaliveIntervalMs = 20,
                ReconnectDelayMs = 20,
                Now = () => fixedNow,
            };
            gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);
            try
            {
                await worker.StartAsync(CancellationToken.None);
                // Startup sequence is 12 reports ending with EC 82 firmware query.
                Assert.True(SpinWait.SpinUntil(() => device.SnapshotWrites().Any(w => w[1] == 0x82), 5000));
                // The first cycles must not follow up with a rotation change.
                Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= 4, 5000));
                var writes = device.SnapshotWrites();
                return (writes.Take(12).ToList(), writes.Count(w => w[1] == 0x5C));
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
                hub.Detach();
            }
        }

        var (startup0, displayWrites0) = await CaptureExtremeStartupAsync(0);
        var (startup270, displayWrites270) = await CaptureExtremeStartupAsync(270);

        Assert.Equal(12, startup0.Count);
        Assert.Equal(startup0.Count, startup270.Count);
        for (int i = 0; i < startup0.Count; i++)
        {
            Assert.Equal(startup0[i], startup270[i]);
        }
        Assert.Equal(1, displayWrites0);
        Assert.Equal(1, displayWrites270);
    }

    [Fact]
    public async Task Worker_does_not_overwrite_unset_brightness_or_rotation_on_resume_or_reopen()
    {
        var firstHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var secondHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var thirdHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var handles = new Queue<IHidDevice>(new IHidDevice[] { firstHandle, secondHandle, thirdHandle });
        int openCount = 0;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref openCount);
            return handles.Count > 0 ? handles.Dequeue() : thirdHandle;
        });
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        // Default settings: brightness and rotation were never set in Nexus (40% and 0 deg).
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 1, 5000));
            Assert.Equal(30, hub.ReadBackBrightness);
            Assert.Equal(270, hub.ReadBackRotation);
            Assert.DoesNotContain(firstHandle.SnapshotWrites(), w => w[1] == 0x5C);

            // Host resume must not write default brightness/rotation over the screen's 30% / 270 deg.
            hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 2 && hub.IsConnected, 5000));
            int cyclesAfterResume = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterResume + 3, 5000));
            Assert.DoesNotContain(secondHandle.SnapshotWrites(), w => w[1] == 0x5C);
            var stateAfterResume = DevicesRoutes.BuildRyujinDisplayState(
                store.Load().Devices.RyujinDisplay, hub.IsConnected, hub.Upload,
                RyujinDisplayProfile.StrixLc3, hub.ReadBackBrightness, hub.ProductId, hub.ReadBackRotation);
            Assert.Equal(30, stateAfterResume.Brightness);
            Assert.Equal(270, stateAfterResume.Rotation);

            // Handle reopen after a link failure must also leave 30% / 270 deg untouched.
            secondHandle.FailWrites = true;
            store.Update(s =>
            {
                var d = s.Devices.RyujinDisplay;
                d.ScreenMode = RyujinCoolingWorker.ModeImage;
                d.MediaSha = "AABB";
                d.UploadedSha = "AABB";
                d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
                d.StoredSlot = StrixLc3Protocol.SlotImage;
            });
            hub.Wake.Release();

            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 3
                && thirdHandle.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage), 5000));
            int cyclesAfterReopen = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterReopen + 3, 5000));
            Assert.DoesNotContain(thirdHandle.SnapshotWrites(), w => w[1] == 0x5C);
            var stateAfterReopen = DevicesRoutes.BuildRyujinDisplayState(
                store.Load().Devices.RyujinDisplay, hub.IsConnected, hub.Upload,
                RyujinDisplayProfile.StrixLc3, hub.ReadBackBrightness, hub.ProductId, hub.ReadBackRotation);
            Assert.Equal(30, stateAfterReopen.Brightness);
            Assert.Equal(270, stateAfterReopen.Rotation);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_applies_pending_270_after_stale_reopen_and_skips_rewriting_acknowledged_on_resume()
    {
        var firstHandle = new StrixResponderHidDevice(initialBrightness: 31, initialRotation: 256);
        var secondHandle = new StrixResponderHidDevice(initialBrightness: 31, initialRotation: 0);
        var thirdHandle = new StrixResponderHidDevice(initialBrightness: 31, initialRotation: 0);
        var handles = new Queue<IHidDevice>(new IHidDevice[] { firstHandle, secondHandle, thirdHandle });
        int openCount = 0;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref openCount);
            return handles.Count > 0 ? handles.Dequeue() : thirdHandle;
        });
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeDefault;
            d.Brightness = 31;
            d.Rotation = 0;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 1, 5000));
            // Out-of-range 256 (00 01) on screen must stay null, not 0.
            Assert.Null(hub.ReadBackRotation);

            // Choosing 0 still writes both bytes 3-4 to clear byte 4.
            hub.NoteRotationRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hub.ReadBackRotation == 0, 5000));
            Assert.Contains(firstHandle.SnapshotWrites(), w => w[1] == 0x5C && w[3] == 0x00 && w[4] == 0x00);

            // A 270 request that fails on a stale handle is applied once after reopen.
            firstHandle.FailWrites = true;
            store.Update(s => s.Devices.RyujinDisplay.Rotation = 270);
            hub.NoteRotationRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 2 && hub.ReadBackRotation == 270, 5000));
            var write270 = Assert.Single(secondHandle.SnapshotWrites(), w => w[1] == 0x5C);
            Assert.Equal(0x0E, write270[3]);
            Assert.Equal(0x01, write270[4]);

            // Once acknowledged, a subsequent host resume writes no EC 5C report even if read-back differs.
            hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 3 && hub.IsConnected, 5000));
            int cycles = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cycles + 3, 5000));
            Assert.DoesNotContain(thirdHandle.SnapshotWrites(), w => w[1] == 0x5C);
            Assert.Equal(0, hub.ReadBackRotation);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Fact]
    public void Avi_container_and_slot0_upload_match_capture2_framing()
    {
        var frame1 = new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9 };
        var frame2 = new byte[] { 0xFF, 0xD8, 0x03, 0x04, 0x05, 0xFF, 0xD9 };
        var avi = RyujinMediaAvi.Build(new[] { frame1, frame2 }, StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);

        Assert.True(StrixLc3Protocol.IsAviPayload(avi));
        Assert.Equal(StrixLc3Protocol.SlotAnimation, StrixLc3Protocol.SlotForPayload(avi));
        // Verify AVI main header timing, throughput, and frame dimensions.
        Assert.Equal(40_000u, BitConverter.ToUInt32(avi, 32));
        Assert.Equal(0x41EB00u, BitConverter.ToUInt32(avi, 36));
        Assert.Equal(480u, BitConverter.ToUInt32(avi, 64));
        Assert.Equal(480u, BitConverter.ToUInt32(avi, 68));
        // Verify stream header frame rate.
        Assert.Equal(25u, BitConverter.ToUInt32(avi, 132));

        // Start with a custom animation already playing (mode 0x14, arg1=0x01, arg2=0x01) so upload must leave it first.
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModeDefault, initialModeArg1: 0x01, initialModeArg2: StrixLc3Protocol.AnimationFileIndex);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        var result = display.Upload(avi, slot: StrixLc3Protocol.SlotAnimation, nexusStoredKb: 0, progress: null, CancellationToken.None);
        Assert.True(result.Ok, result.Message);
        int expectedChunks = (avi.Length + 4095) / 4096;
        Assert.Equal(expectedChunks, link.BulkChunks.Count);
        Assert.All(link.BulkChunks, c => Assert.Equal(4096, c.Length));

        // Switched off custom animation (14 01 01) to built-in default (14 00 00) before selecting file.
        Assert.Contains(link.HidWrites, w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModeDefault && w[3] == 0x00 && w[4] == 0x00);

        // Verify animation slot selection (Capture 3: EC 72 01 00 01), size declaration, and commit.
        Assert.Contains(link.HidWrites, w => w[1] == 0x72 && w[2] == 0x01 && w[3] == 0x00 && w[4] == 0x01);
        Assert.Contains(link.HidWrites, w =>
            w[1] == 0x7F && w[2] == 0x02
            && w[3] == (byte)(avi.Length & 0xFF)
            && w[4] == (byte)((avi.Length >> 8) & 0xFF)
            && w[5] == (byte)((avi.Length >> 16) & 0xFF));
        Assert.Contains(link.HidWrites, w => w[1] == 0x73 && w[2] == 0xFF);

        // Captured animation activation (Capture 3: EC 5D 00 01 14 01 01 00 00 01 + EC 51 14 01 01).
        Assert.True(display.PlayStored(StrixLc3Protocol.SlotAnimation));
        Assert.Contains(link.HidWrites, w => w[1] == 0x5D && w[4] == 0x14 && w[5] == 0x01 && w[6] == 0x01 && w[9] == 0x01);
        Assert.Contains(link.HidWrites, w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01 && w[4] == 0x01);

        // STRIX AVI uses an .avi filename on disk, distinct from Extreme's media.avi and STRIX's media.jpg.
        Assert.EndsWith("strix-media.avi", RyujinCoolingWorker.MediaPath(RyujinDisplayProfile.StrixLc3, StrixLc3Protocol.SlotAnimation));
        Assert.EndsWith("media.jpg", RyujinCoolingWorker.MediaPath(RyujinDisplayProfile.StrixLc3, StrixLc3Protocol.SlotImage));
    }

    [Fact]
    public void SendModeChange_rejects_nonzero_status_on_strix_including_ec5d_ok_and_ec51_rejected()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModeDefault, rejectCmd: 0x51, rejectStatus: 0x01);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        Assert.False(display.PlayStored(StrixLc3Protocol.SlotAnimation));
        Assert.Contains(link.HidWrites, w => w[1] == 0x5D && w[4] == 0x14 && w[5] == 0x01 && w[6] == 0x01 && w[9] == 0x01);
        Assert.Contains(link.HidWrites, w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01 && w[4] == 0x01);
        Assert.Contains(log, l => l.Contains("EC 51") && l.Contains("0x01"));
    }

    [Fact]
    public async Task Worker_reopens_handle_and_reasserts_after_link_failure_and_host_resume()
    {
        var firstHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var secondHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var thirdHandle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var fourthHandle = new StrixResponderHidDevice(initialBrightness: 100, initialRotation: 90);
        var handles = new Queue<IHidDevice>(new IHidDevice[] { firstHandle, secondHandle, thirdHandle, fourthHandle });
        int openCount = 0;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref openCount);
            return handles.Count > 0 ? handles.Dequeue() : fourthHandle;
        });
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "AABB";
            d.UploadedSha = "AABB";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotImage;
            d.Brightness = 30;
            d.Rotation = 0;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        // Resume while disconnected is a no-op.
        hub.OnSystemResumed();
        Assert.False(hub.TakeResumeRequest());

        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => firstHandle.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage), 5000));
            Assert.Equal(1, Volatile.Read(ref openCount));

            // Simulate stale HID handle during brightness and rotation requests: worker reopens and applies both.
            firstHandle.FailWrites = true;
            store.Update(s =>
            {
                s.Devices.RyujinDisplay.Brightness = 100;
                s.Devices.RyujinDisplay.Rotation = 90;
            });
            hub.NoteBrightnessRequest();
            hub.NoteRotationRequest();
            hub.Wake.Release();

            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 2
                && secondHandle.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage)
                && hub.ReadBackBrightness == 100
                && hub.ReadBackRotation == 90, 5000));
            Assert.Equal(4, secondHandle.SnapshotWrites().Count(w => w[1] == 0x5C));

            // Simulate host resume after brightness and rotation were already acknowledged:
            // worker reopens, replays the stored image, and writes no EC 5C settings reports.
            hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 3
                && thirdHandle.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage), 5000));
            int cyclesAfterThird = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterThird + 3, 5000));
            Assert.DoesNotContain(thirdHandle.SnapshotWrites(), w => w[1] == 0x5C);
            Assert.Equal(30, hub.ReadBackBrightness);
            Assert.Equal(0, hub.ReadBackRotation);

            // Simulate host resume when cooler reports matching brightness/rotation: zero settings writes, image still replayed.
            hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 4
                && fourthHandle.SnapshotWrites().Any(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage), 5000));
            int cyclesAfterResume = worker.Cycles;
            int dcAfterResume = fourthHandle.SnapshotWrites().Count(w => w[1] == 0xDC);
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAfterResume + 4, 5000));
            Assert.Equal(dcAfterResume, fourthHandle.SnapshotWrites().Count(w => w[1] == 0xDC));
            Assert.DoesNotContain(fourthHandle.SnapshotWrites(), w => w[1] == 0x5C);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(StrixLc3Protocol.ModePlayImage, StrixLc3Protocol.SlotImage, true)]
    [InlineData(StrixLc3Protocol.ModeDefault, 0x00, false)]
    public async Task Worker_failed_slot0_gif_play_records_failure_and_restores_previous_screen(byte initialMode, byte initialSlot, bool expectRestoreStill)
    {
        var avi = RyujinMediaAvi.Build(
            new[] { new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 }, new byte[] { 0xFF, 0xD8, 0x02, 0xFF, 0xD9 } },
            StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);
        var sha = Convert.ToHexString(SHA256.HashData(avi));
        var tempFile = Path.Combine(Path.GetTempPath(), $"strix-gif-test-{Guid.NewGuid():N}.avi");
        await File.WriteAllBytesAsync(tempFile, avi);

        // Display list succeeds while commit for the animation slot is rejected.
        var hidDevice = new StrixResponderHidDevice(initialMode: initialMode, initialModeArg1: initialSlot, rejectPlaySlot0: true);
        var hid = new StrixEnumerator(hidDevice);
        var bulk = new FakeBulkFactory(hidDevice);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = sha;
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotAnimation;
            d.UploadedSha = "";
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3)),
            store, new StubSensorProvider(), bulk)
        {
            KeepaliveIntervalMs = 20,
            MediaFile = () => tempFile,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Upload.State == "failed", 5000));

            var saved = store.Load().Devices.RyujinDisplay;
            Assert.Equal("", saved.UploadedSha);
            Assert.Equal(sha, saved.UploadFailedSha);
            Assert.Equal(StrixLc3Protocol.SlotAnimation, saved.StoredFileSlot);

            var writes = hidDevice.SnapshotWrites();
            // Display list succeeded and animation slot commit was attempted and rejected.
            Assert.Contains(writes, w => w[1] == 0x5D && w[4] == 0x14 && w[5] == 0x01 && w[6] == 0x01 && w[9] == 0x01);
            Assert.Contains(writes, w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01 && w[4] == 0x01);

            if (expectRestoreStill)
            {
                // Previous still image was restored after animation slot rejection.
                var lastPlay = writes.Last(w => w[1] == 0x51);
                Assert.Equal(StrixLc3Protocol.ModePlayImage, lastPlay[2]);
                Assert.Equal(StrixLc3Protocol.SlotImage, lastPlay[3]);
            }
            else
            {
                // Previous built-in animation was restored after animation slot rejection.
                var lastPlay = writes.Last(w => w[1] == 0x51);
                Assert.Equal(StrixLc3Protocol.ModeDefault, lastPlay[2]);
                Assert.Equal(0x00, lastPlay[3]);
                Assert.Equal(0x00, lastPlay[4]);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
            try { File.Delete(tempFile); } catch { }
        }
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

    [Fact]
    public async Task Worker_reasserts_stored_gif_with_captured_activation_across_resume()
    {
        var firstHandle = new StrixResponderHidDevice(initialBrightness: 100, initialRotation: 0);
        var secondHandle = new StrixResponderHidDevice(initialBrightness: 100, initialRotation: 0);
        var handles = new Queue<IHidDevice>(new IHidDevice[] { firstHandle, secondHandle });
        int openCount = 0;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref openCount);
            return handles.Count > 0 ? handles.Dequeue() : secondHandle;
        });
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "CCDD";
            d.UploadedSha = "CCDD";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotAnimation;
            d.Brightness = 100;
            d.Rotation = 0;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => firstHandle.SnapshotWrites().Any(
                w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01 && w[4] == 0x01), 5000));
            Assert.Contains(firstHandle.SnapshotWrites(),
                w => w[1] == 0x5D && w[4] == 0x14 && w[5] == 0x01 && w[6] == 0x01 && w[9] == 0x01);

            hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openCount) >= 2
                && secondHandle.SnapshotWrites().Any(
                    w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01 && w[4] == 0x01), 5000));
            Assert.Contains(secondHandle.SnapshotWrites(),
                w => w[1] == 0x5D && w[4] == 0x14 && w[5] == 0x01 && w[6] == 0x01 && w[9] == 0x01);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
        }
    }

    [Fact]
    public void RestorePrevious_after_erased_animation_upload_failure_stays_on_default_and_warns()
    {
        var link = new FakeStrixLc3Link(
            initialMode: StrixLc3Protocol.ModeDefault,
            initialModeArg1: 0x01,
            initialModeArg2: StrixLc3Protocol.AnimationFileIndex,
            rejectCmd: 0x7F,
            rejectStatus: 0x01);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        var avi = RyujinMediaAvi.Build(
            new[] { new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 }, new byte[] { 0xFF, 0xD8, 0x02, 0xFF, 0xD9 } },
            StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);

        var result = display.Upload(avi, slot: StrixLc3Protocol.SlotAnimation, nexusStoredKb: 0, progress: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(display.Erased);
        Assert.True(display.LeftBuiltIn);
        Assert.DoesNotContain(link.HidWrites, w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModeDefault && w[3] == 0x01);
        Assert.Contains(log, l => l.Contains("custom animation on screen") && l.Contains("erased"));
    }

    [Fact]
    public void RestorePrevious_after_unerased_animation_upload_failure_replays_custom_gif()
    {
        var link = new FakeStrixLc3Link(
            initialMode: StrixLc3Protocol.ModeDefault,
            initialModeArg1: 0x01,
            initialModeArg2: StrixLc3Protocol.AnimationFileIndex,
            eraseEventStatus: RyujinWhiteProtocol.StatusSlotNotReady);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        var avi = RyujinMediaAvi.Build(
            new[] { new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 }, new byte[] { 0xFF, 0xD8, 0x02, 0xFF, 0xD9 } },
            StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);

        var result = display.Upload(avi, slot: StrixLc3Protocol.SlotAnimation, nexusStoredKb: 0, progress: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(display.Erased);
        Assert.False(display.LeftBuiltIn);
        Assert.Contains(link.HidWrites, w => w.SequenceEqual(Report("EC 5D 00 01 14 01 01 00 00 01")));
        Assert.Contains(link.HidWrites, w => w.SequenceEqual(Report("EC 51 14 01 01")));
    }

    [Fact]
    public void RestorePrevious_after_failed_still_upload_restores_previous_custom_gif()
    {
        var link = new FakeStrixLc3Link(
            initialMode: StrixLc3Protocol.ModeDefault,
            initialModeArg1: 0x01,
            initialModeArg2: StrixLc3Protocol.AnimationFileIndex,
            rejectCmd: 0x7F,
            rejectStatus: 0x01);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3)
        {
            NowClock = () => new DateTime(2026, 12, 15, 21, 38, 29),
        };

        var jpeg = new byte[512];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[^2] = 0xFF;
        jpeg[^1] = 0xD9;

        var result = display.Upload(jpeg, slot: StrixLc3Protocol.SlotImage, nexusStoredKb: 0, progress: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(display.Erased);
        Assert.False(display.LeftBuiltIn);
        Assert.Contains(link.HidWrites, w => w.SequenceEqual(Report("EC 5D 00 01 14 01 01 00 00 01")));
        Assert.Contains(link.HidWrites, w => w.SequenceEqual(Report("EC 51 14 01 01")));
    }

    [Fact]
    public async Task Worker_failed_still_play_while_custom_gif_showing_records_failure_and_restores_gif()
    {
        var jpeg = new byte[512];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[^2] = 0xFF;
        jpeg[^1] = 0xD9;
        var sha = Convert.ToHexString(SHA256.HashData(jpeg));
        var tempFile = Path.Combine(Path.GetTempPath(), $"strix-still-test-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(tempFile, jpeg);

        var hidDevice = new StrixResponderHidDevice(
            initialMode: StrixLc3Protocol.ModeDefault,
            initialModeArg1: 0x01,
            rejectPlaySlot1: true);
        var hid = new StrixEnumerator(hidDevice);
        var bulk = new FakeBulkFactory(hidDevice);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = sha;
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotImage;
            d.UploadedSha = "";
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3)),
            store, new StubSensorProvider(), bulk)
        {
            KeepaliveIntervalMs = 20,
            MediaFile = () => tempFile,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Upload.State == "failed", 5000));

            var saved = store.Load().Devices.RyujinDisplay;
            Assert.Equal("", saved.UploadedSha);
            Assert.Equal(sha, saved.UploadFailedSha);
            Assert.Equal(RyujinCoolingProtocol.ProductIdStrixLc3, saved.ImageModePid);

            var writes = hidDevice.SnapshotWrites();
            Assert.Contains(writes, w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModePlayImage && w[3] == StrixLc3Protocol.SlotImage);
            Assert.Equal(Report("EC 5D 00 01 14 01 01 00 00 01"), writes.Last(w => w[1] == 0x5D));
            Assert.Equal(Report("EC 51 14 01 01"), writes.Last(w => w[1] == 0x51));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task Worker_failed_gif_play_when_previous_mode_was_custom_gif_falls_back_to_default_without_retrying()
    {
        var avi = RyujinMediaAvi.Build(
            new[] { new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 }, new byte[] { 0xFF, 0xD8, 0x02, 0xFF, 0xD9 } },
            StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);
        var sha = Convert.ToHexString(SHA256.HashData(avi));
        var tempFile = Path.Combine(Path.GetTempPath(), $"strix-gif-prev-test-{Guid.NewGuid():N}.avi");
        await File.WriteAllBytesAsync(tempFile, avi);

        var hidDevice = new StrixResponderHidDevice(
            initialMode: StrixLc3Protocol.ModeDefault,
            initialModeArg1: 0x01,
            rejectPlaySlot0: true);
        var hid = new StrixEnumerator(hidDevice);
        var bulk = new FakeBulkFactory(hidDevice);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = sha;
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotAnimation;
            d.UploadedSha = "";
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3)),
            store, new StubSensorProvider(), bulk)
        {
            KeepaliveIntervalMs = 20,
            MediaFile = () => tempFile,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Upload.State == "failed", 5000));
            int cyclesAtFail = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cyclesAtFail + 3, 5000));

            var saved = store.Load().Devices.RyujinDisplay;
            Assert.Equal("", saved.UploadedSha);
            Assert.Equal(sha, saved.UploadFailedSha);
            Assert.Equal(0, saved.ImageModePid);

            var writes = hidDevice.SnapshotWrites();
            Assert.Equal(1, writes.Count(w => w[1] == 0x51 && w[2] == StrixLc3Protocol.ModeDefault && w[3] == 0x01 && w[4] == StrixLc3Protocol.AnimationFileIndex));
            Assert.Equal(Report("EC 51 14 00 00"), writes.Last(w => w[1] == 0x51));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            hub.Detach();
            try { File.Delete(tempFile); } catch { }
        }
    }

    private static void AssertWrites(IReadOnlyList<byte[]> writes, params string[] expected)
    {
        Assert.Equal(expected.Length, writes.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(Convert.ToHexString(Report(expected[i])), Convert.ToHexString(writes[i]));
        }
    }

    private static bool IsScreenWrite(byte[] w) => w[1] is 0x5C or 0x51 or 0x5D or 0x11;

    // Capture 4 "Standby Mode off" (the screen-dark writes), recorded from 100% and from 31%, at 270 deg.
    [Theory]
    [InlineData(270, "0E 01", 0x64)]
    [InlineData(270, "0E 01", 0x1F)]
    [InlineData(90, "5A 00", 0x1F)]
    public void Darken_sends_the_recorded_standby_off_sequence_at_the_current_rotation(int rotation, string rot, int brightness)
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: brightness, initialRotation: rotation, initialByte16: 0x00);
        var display = new RyujinWhiteDisplay(link, _ => { }, _ => { }, RyujinDisplayProfile.StrixLc3);

        var before = display.ReadStatus();
        Assert.NotNull(before);
        Assert.True(display.DarkenStrixScreen(before!));

        string b = $"{brightness:X2}";
        AssertWrites(link.HidWrites,
            "EC DC",
            "EC 51 00",
            $"EC 5C 01 {rot} {b} 00 00 00 {b} 14 00 00 00 00 {b}",
            "EC DC",
            $"EC 5C 01 {rot} {b} 00 00 00 {b} 14 00 00 00 00 {b} 14",
            "EC DC",
            $"EC 5C 01 {rot} {b} 00 00 00 {b} 14 00 00 00 00 01",
            "EC DC",
            $"EC 5C 01 {rot} 01 00 00 00 01 14 00 00 00 00 01");
    }

    [Fact]
    public void Darken_stops_at_a_rejected_ec51()
    {
        var link = new FakeStrixLc3Link(initialMode: StrixLc3Protocol.ModePlayImage, initialBrightness: 100, initialRotation: 270, rejectCmd: 0x51);
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add, RyujinDisplayProfile.StrixLc3);

        Assert.False(display.DarkenStrixScreen(display.ReadStatus()!));

        AssertWrites(link.HidWrites, "EC DC", "EC 51 00");
    }

    [Fact]
    public void Standby_on_content_is_the_recorded_list_and_mode_without_the_clock()
    {
        var link = new FakeStrixLc3Link(initialMode: 0x00);
        var display = new RyujinWhiteDisplay(link, _ => { }, _ => { }, RyujinDisplayProfile.StrixLc3);

        Assert.True(display.PlayStrixStandbyOnContent());

        AssertWrites(link.HidWrites, "EC 5D 00 01 14 01 00 00 00 01", "EC 51 14 01");
    }

    [Theory]
    [InlineData(true, 70, 30, 70)]
    [InlineData(true, 40, 0, 40)]
    [InlineData(false, 40, 30, 30)]
    [InlineData(false, 40, 0, 100)]
    [InlineData(false, 40, 1, 100)]
    public void Brightness_after_sleep_is_the_nexus_setting_then_the_value_read_before_then_100(bool set, int setting, int readBefore, int expected)
    {
        var settings = new RyujinDisplaySettings { Brightness = setting, BrightnessSet = set, BrightnessBeforeSleep = readBefore };
        Assert.Equal(expected, RyujinCoolingWorker.BrightnessAfterSleep(settings));
    }

    [Fact]
    public void Screen_off_during_sleep_is_strix_lc3_only_and_round_trips_through_the_settings_file()
    {
        var lc3 = RyujinDisplayProfile.StrixLc3;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenOffDuringSleep = true }, lc3));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenOffDuringSleep = false }, lc3));
        foreach (var other in new[] { RyujinDisplayProfile.Extreme, RyujinDisplayProfile.White, RyujinDisplayProfile.Ryujin2 })
        {
            Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenOffDuringSleep = true }, other));
            Assert.False(DevicesRoutes.BuildRyujinDisplayState(new RyujinDisplaySettings { ScreenOffDuringSleep = true }, connected: true, profile: other).ScreenOffDuringSleep);
        }
        Assert.False(new RyujinDisplaySettings().ScreenOffDuringSleep);
        Assert.False(new RyujinDisplaySettings().BrightnessSet);

        string dir = Path.Combine(Path.GetTempPath(), "nexus-strix-standby-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            using (var store = new JsonConfigStore(path))
            {
                store.Update(s =>
                {
                    DevicesRoutes.ApplyRyujinDisplay(s.Devices.RyujinDisplay, new RyujinDisplayRequest { ScreenOffDuringSleep = true });
                    s.Devices.RyujinDisplay.ScreenDarkForSleep = true;
                    s.Devices.RyujinDisplay.BrightnessBeforeSleep = 31;
                });
            }
            using (var reopened = new JsonConfigStore(path))
            {
                var settings = reopened.Load().Devices.RyujinDisplay;
                Assert.True(settings.ScreenOffDuringSleep);
                Assert.True(settings.ScreenDarkForSleep);
                Assert.Equal(31, settings.BrightnessBeforeSleep);
                Assert.False(settings.BrightnessSet);
                Assert.True(DevicesRoutes.BuildRyujinDisplayState(settings, connected: true, profile: lc3, productId: RyujinCoolingProtocol.ProductIdStrixLc3).ScreenOffDuringSleep);
                // A request without the field leaves the stored value alone; a brightness marks it as set by the user.
                DevicesRoutes.ApplyRyujinDisplay(settings, new RyujinDisplayRequest { Brightness = 50 });
                Assert.True(settings.ScreenOffDuringSleep);
                Assert.True(settings.BrightnessSet);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static readonly DateTime SleepClock = new(2026, 12, 17, 19, 12, 30);

    private sealed class StrixSleepRig
    {
        public required RyujinCoolingWorker Worker { get; init; }
        public required RyujinCoolingHub Hub { get; init; }
        public required IConfigStore Store { get; init; }
        public int OpenCount;

        public void WaitCycles(int count)
        {
            int cycles = Worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => Worker.Cycles >= cycles + count, 5000));
        }

        public void Flip(bool on)
        {
            Store.Update(s => DevicesRoutes.ApplyRyujinDisplay(s.Devices.RyujinDisplay, new RyujinDisplayRequest { ScreenOffDuringSleep = on }));
            Hub.NoteScreenOffDuringSleepRequest();
            Hub.Wake.Release();
            WaitCycles(3);
        }

        public void ResumeOnto(int opens)
        {
            Hub.OnSystemResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref OpenCount) >= opens && Hub.IsConnected, 5000));
            WaitCycles(3);
        }
    }

    private static Task<StrixSleepRig> StartStrixSleepRig(Action<RyujinDisplaySettings> configure, params StrixResponderHidDevice[] handles) =>
        StartStrixSleepRig(new InMemoryConfigStore(), configure, handles);

    private static async Task<StrixSleepRig> StartStrixSleepRig(IConfigStore store, Action<RyujinDisplaySettings> configure, params StrixResponderHidDevice[] handles)
    {
        var queue = new Queue<IHidDevice>(handles);
        var last = handles[^1];
        store.Update(s =>
        {
            s.Devices.RyujinDisplay.ScreenMode = RyujinCoolingWorker.ModeDefault;
            configure(s.Devices.RyujinDisplay);
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub { SleepDarkTimeoutMs = 5000 };
        StrixSleepRig? rig = null;
        var hid = new SequentialStrixEnumerator(() =>
        {
            Interlocked.Increment(ref rig!.OpenCount);
            return queue.Count > 0 ? queue.Dequeue() : last;
        });
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductIdStrixLc3)), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
            Now = () => SleepClock,
        };
        rig = new StrixSleepRig { Worker = worker, Hub = hub, Store = store };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);
        await worker.StartAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && worker.Cycles >= 3, 5000));
        return rig;
    }

    private static async Task StopStrixSleepRig(StrixSleepRig rig)
    {
        await rig.Worker.StopAsync(CancellationToken.None);
        rig.Hub.Detach();
    }

    [Fact]
    public async Task Flipping_screen_off_during_sleep_sends_nothing_either_way()
    {
        var handle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var rig = await StartStrixSleepRig(_ => { }, handle);
        try
        {
            int before = handle.SnapshotWrites().Count;

            rig.Flip(on: true);
            Assert.True(rig.Hub.ScreenOffDuringSleep);
            rig.Flip(on: false);
            Assert.False(rig.Hub.ScreenOffDuringSleep);

            Assert.Equal(before, handle.SnapshotWrites().Count);
            Assert.DoesNotContain(handle.SnapshotWrites(), IsScreenWrite);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task A_restore_that_leaves_the_screen_dark_runs_once_more_at_the_next_session_start_and_never_while_suspending()
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var stuck = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 270, write5cMode: Write5cMode.Mismatch);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 270);
        var rig = await StartStrixSleepRig(d => d.ScreenOffDuringSleep = true, asleep, stuck, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            rig.ResumeOnto(opens: 2);

            var stored = rig.Store.Load().Devices.RyujinDisplay;
            Assert.Equal(1, rig.Hub.ReadBackBrightness);
            Assert.True(stored.ScreenDarkForSleep);
            Assert.Equal(30, stored.BrightnessBeforeSleep);
            int attempted = stuck.SnapshotWrites().Count;
            rig.WaitCycles(5);
            Assert.Equal(attempted, stuck.SnapshotWrites().Count);

            rig.Hub.OnSystemSuspending();
            rig.WaitCycles(3);
            Assert.DoesNotContain(stuck.SnapshotWrites().Skip(attempted), w => w[1] == 0x5D);
            Assert.Equal(30, rig.Store.Load().Devices.RyujinDisplay.BrightnessBeforeSleep);

            rig.ResumeOnto(opens: 3);
            Assert.Equal(30, rig.Hub.ReadBackBrightness);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Suspend_puts_the_restore_mark_on_disk_before_the_first_dark_write()
    {
        var dir = Directory.CreateTempSubdirectory("nexus-strix-mark-").FullName;
        var path = Path.Combine(dir, "settings.json");
        var handle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        using (var store = new JsonConfigStore(path))
        {
            var rig = await StartStrixSleepRig(store, d => d.ScreenOffDuringSleep = true, handle);
            try
            {
                store.FlushNow();
                var marked = new List<bool>();
                handle.OnWrite = w =>
                {
                    if (IsScreenWrite(w)) marked.Add(File.ReadAllText(path).Contains("\"screenDarkForSleep\": true", StringComparison.Ordinal));
                };
                rig.Hub.OnSystemSuspending();

                Assert.NotEmpty(marked);
                Assert.DoesNotContain(false, marked);
            }
            finally
            {
                await StopStrixSleepRig(rig);
            }
        }
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task Suspend_with_the_switch_off_sends_nothing()
    {
        var handle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var rig = await StartStrixSleepRig(_ => { }, handle);
        try
        {
            int before = handle.SnapshotWrites().Count;

            rig.Hub.OnSystemSuspending();
            rig.WaitCycles(3);

            Assert.Equal(before, handle.SnapshotWrites().Count);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
            Assert.False(rig.Hub.DarkSinceResume);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Suspend_with_the_switch_on_sends_the_dark_sequence_once_then_resume_restores_built_in_content_and_brightness()
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 270);
        var rig = await StartStrixSleepRig(d => d.ScreenOffDuringSleep = true, asleep, awake);
        try
        {
            Assert.DoesNotContain(asleep.SnapshotWrites(), IsScreenWrite);
            int before = asleep.SnapshotWrites().Count;

            rig.Hub.OnSystemSuspending();

            AssertWrites(asleep.SnapshotWrites().Skip(before).ToList(),
                "EC DC",
                "EC 51 00",
                "EC 5C 01 0E 01 1E 00 00 00 1E 14 00 00 00 00 1E 14",
                "EC DC",
                "EC 5C 01 0E 01 1E 00 00 00 1E 14 00 00 00 00 1E 14",
                "EC DC",
                "EC 5C 01 0E 01 1E 00 00 00 1E 14 00 00 00 00 01",
                "EC DC",
                "EC 5C 01 0E 01 01 00 00 00 01 14 00 00 00 00 01");
            var stored = rig.Store.Load().Devices.RyujinDisplay;
            Assert.True(stored.ScreenDarkForSleep);
            Assert.Equal(30, stored.BrightnessBeforeSleep);
            Assert.True(rig.Hub.DarkSinceResume);
            Assert.Equal(1, rig.Hub.ReadBackBrightness);

            // Windows may deliver the suspend twice; the second one sends nothing.
            int afterDark = asleep.SnapshotWrites().Count;
            rig.Hub.OnSystemSuspending();
            rig.WaitCycles(3);
            Assert.Equal(afterDark, asleep.SnapshotWrites().Count);

            rig.ResumeOnto(opens: 2);

            var restore = awake.SnapshotWrites().SkipWhile(w => w[1] != 0x5D).ToList();
            AssertWrites(restore,
                "EC 5D 00 01 14 01 00 00 00 01",
                "EC 51 14 01",
                "EC DC",
                "EC 5C 01 0E 01 01 00 00 00 01 14 00 00 00 00 01 14",
                "EC DC",
                "EC 5C 01 0E 01 01 00 00 00 01 14 00 00 00 00 1E 14",
                "EC DC",
                "EC 5C 01 0E 01 1E 00 00 00 1E 14 00 00 00 00 1E 14",
                "EC DC");
            stored = rig.Store.Load().Devices.RyujinDisplay;
            Assert.False(stored.ScreenDarkForSleep);
            Assert.Equal(0, stored.BrightnessBeforeSleep);
            Assert.Equal(30, rig.Hub.ReadBackBrightness);
            Assert.False(rig.Hub.DarkSinceResume);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Theory]
    [InlineData(true, 70, 30, 70)]
    [InlineData(false, 40, 55, 55)]
    [InlineData(false, 40, 1, 100)]
    public async Task Resume_restores_the_brightness_from_the_setting_the_read_or_the_default(bool set, int setting, int screenBefore, int expected)
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: screenBefore, initialRotation: 90);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 90);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.Brightness = setting;
            d.BrightnessSet = set;
        }, asleep, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);
            rig.ResumeOnto(opens: 2);

            var screen = awake.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            var last = screen[^1];
            Assert.Equal(new byte[] { 0x5A, 0x00 }, last[3..5]);
            Assert.Equal(new[] { expected, expected, expected }, new[] { (int)last[5], last[9], last[15] });
            Assert.Equal(expected, rig.Hub.ReadBackBrightness);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Theory]
    [InlineData(StrixLc3Protocol.SlotImage, "EC 5D 00 01 11 01 00 00 00 05", "EC 51 11 01")]
    [InlineData(StrixLc3Protocol.SlotAnimation, "EC 5D 00 01 14 01 01 00 00 01", "EC 51 14 01 01")]
    public async Task Resume_replays_the_picked_picture_or_gif_once_before_the_brightness(int slot, string list, string mode)
    {
        var asleep = new StrixResponderHidDevice(initialMode: StrixLc3Protocol.ModePlayImage, initialModeArg1: 0x01, initialBrightness: 30, initialRotation: 0);
        var awake = new StrixResponderHidDevice(initialMode: 0x00, initialBrightness: 1, initialRotation: 0);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "AABB";
            d.UploadedSha = "AABB";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = slot;
        }, asleep, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);
            rig.ResumeOnto(opens: 2);
            rig.WaitCycles(3);

            var screen = awake.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x11, 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            AssertWrites(screen.Take(3).ToList(), "EC 11 C6 12 17 04 00 19 12 30 01", list, mode);
            Assert.Equal(30, screen[^1][5]);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Service_start_with_the_dark_mark_restores_before_anything_else()
    {
        var handle = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 180);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.ScreenDarkForSleep = true;
            d.BrightnessBeforeSleep = 55;
        }, handle);
        try
        {
            rig.WaitCycles(3);
            var screen = handle.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            Assert.Equal(new byte[] { 0xB4, 0x00 }, screen[^1][3..5]);
            Assert.Equal(55, screen[^1][5]);
            var stored = rig.Store.Load().Devices.RyujinDisplay;
            Assert.False(stored.ScreenDarkForSleep);
            Assert.True(stored.ScreenOffDuringSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Turning_the_switch_off_while_darkened_restores_and_turning_it_on_again_sends_nothing()
    {
        var handle = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var rig = await StartStrixSleepRig(d => d.ScreenOffDuringSleep = true, handle);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);
            int afterDark = handle.SnapshotWrites().Count;

            rig.Flip(on: false);

            var screen = handle.SnapshotWrites().Skip(afterDark).Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            Assert.Equal(30, screen[^1][5]);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
            Assert.False(rig.Hub.DarkSinceResume);

            int afterRestore = handle.SnapshotWrites().Count;
            rig.Flip(on: true);
            rig.Flip(on: false);
            Assert.Equal(afterRestore, handle.SnapshotWrites().Count);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task A_reopen_while_the_host_is_suspended_keeps_the_screen_dark_until_the_standby_resume()
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 270);
        var reopened = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 270);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 270);
        var rig = await StartStrixSleepRig(d => d.ScreenOffDuringSleep = true, asleep, reopened, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);

            // A link failure during Modern Standby reopens the handle with the host still suspended.
            asleep.FailWrites = true;
            rig.Store.Update(s => DevicesRoutes.ApplyRyujinDisplay(s.Devices.RyujinDisplay, new RyujinDisplayRequest { Brightness = 50 }));
            rig.Hub.NoteBrightnessRequest();
            rig.Hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rig.OpenCount) >= 2 && rig.Hub.IsConnected, 5000));
            rig.WaitCycles(3);
            Assert.DoesNotContain(reopened.SnapshotWrites(), w => w[1] is 0x5D or 0x51);
            Assert.True(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);

            rig.Hub.OnStandbyResumed();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rig.OpenCount) >= 3 && rig.Hub.IsConnected, 5000));
            rig.WaitCycles(3);
            var screen = awake.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            Assert.Equal(50, screen[^1][5]);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public void A_standby_resume_drops_a_dark_request_the_worker_never_reached()
    {
        var hub = new RyujinCoolingHub { ScreenOffDuringSleep = true, SleepDarkTimeoutMs = 50 };
        hub.Attach(new NoOpHidDevice(), RyujinCoolingProtocol.ProductIdStrixLc3);
        try
        {
            hub.OnSystemSuspending();
            Assert.True(hub.HostSuspended);

            hub.OnStandbyResumed();

            Assert.Null(hub.TakeDarkRequest());
            Assert.False(hub.HostSuspended);
            Assert.True(hub.TakeResumeRequest());
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Resume_with_a_pick_whose_upload_failed_restores_the_built_in_content()
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 0);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "CCDD";
            d.UploadFailedSha = "CCDD";
            d.UploadedSha = "";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotImage;
        }, asleep, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);
            rig.ResumeOnto(opens: 2);

            var screen = awake.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Select(w => w[1]).ToArray());
            AssertWrites(screen.Take(2).ToList(), "EC 5D 00 01 14 01 00 00 00 01", "EC 51 14 01");
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Restore_with_a_pick_still_uploading_plays_the_built_in_content_first()
    {
        var handle = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 0);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.ScreenDarkForSleep = true;
            d.BrightnessBeforeSleep = 40;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "EEFF";
            d.UploadedSha = "";
            d.UploadFailedSha = "";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotImage;
        }, handle);
        try
        {
            rig.WaitCycles(3);
            var screen = handle.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Take(5).Select(w => w[1]).ToArray());
            AssertWrites(screen.Take(2).ToList(), "EC 5D 00 01 14 01 00 00 00 01", "EC 51 14 01");
            Assert.Equal(40, screen[4][5]);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public async Task Resume_with_a_stored_pick_that_will_not_play_falls_back_to_the_built_in_content()
    {
        var asleep = new StrixResponderHidDevice(initialBrightness: 30, initialRotation: 0);
        var awake = new StrixResponderHidDevice(initialBrightness: 1, initialRotation: 0, rejectPlaySlot1: true);
        var rig = await StartStrixSleepRig(d =>
        {
            d.ScreenOffDuringSleep = true;
            d.ScreenMode = RyujinCoolingWorker.ModeImage;
            d.MediaSha = "AABB";
            d.UploadedSha = "AABB";
            d.MediaPid = RyujinCoolingProtocol.ProductIdStrixLc3;
            d.StoredSlot = StrixLc3Protocol.SlotImage;
        }, asleep, awake);
        try
        {
            rig.Hub.OnSystemSuspending();
            Assert.True(rig.Hub.DarkSinceResume);
            rig.ResumeOnto(opens: 2);

            var screen = awake.SnapshotWrites().Where(IsScreenWrite).ToList();
            Assert.Equal(new byte[] { 0x11, 0x5D, 0x51, 0x5D, 0x51, 0x5C, 0x5C, 0x5C }, screen.Take(8).Select(w => w[1]).ToArray());
            AssertWrites(screen.Skip(1).Take(4).ToList(),
                "EC 5D 00 01 11 01 00 00 00 05", "EC 51 11 01",
                "EC 5D 00 01 14 01 00 00 00 01", "EC 51 14 01");
            Assert.Equal(30, screen[7][5]);
            Assert.False(rig.Store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
        }
        finally
        {
            await StopStrixSleepRig(rig);
        }
    }

    [Fact]
    public void Both_suspend_notifications_wait_on_the_one_dark_request_and_a_reopen_keeps_it()
    {
        var hub = new RyujinCoolingHub { ScreenOffDuringSleep = true, SleepDarkTimeoutMs = 100 };
        hub.Attach(new NoOpHidDevice(), RyujinCoolingProtocol.ProductIdStrixLc3);
        try
        {
            // The SystemEvents leg asks without waiting; the native callback then waits on the same writes.
            var first = hub.RequestSleepDark();
            Assert.NotNull(first);
            Assert.False(first.IsCompleted);
            Assert.Same(first, hub.RequestSleepDark());
            var watch = System.Diagnostics.Stopwatch.StartNew();
            hub.OnSystemSuspending();
            Assert.True(watch.ElapsedMilliseconds >= 50);

            // A reopen during the suspend leaves the request for the new session.
            hub.Detach();
            hub.Attach(new NoOpHidDevice(), RyujinCoolingProtocol.ProductIdStrixLc3);
            Assert.True(hub.HostSuspended);
            var request = hub.TakeDarkRequest();
            Assert.NotNull(request);
            request.TrySetResult();
            Assert.True(first.IsCompleted);

            hub.OnSystemResumed();
            Assert.False(hub.HostSuspended);
            Assert.NotSame(first, hub.RequestSleepDark());
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Suspend_returns_at_once_for_other_ryujin_models()
    {
        foreach (int pid in new[] { RyujinCoolingProtocol.ProductId, RyujinCoolingProtocol.ProductIdWhite, RyujinCoolingProtocol.ProductIdRyujin2 })
        {
            var hub = new RyujinCoolingHub { ScreenOffDuringSleep = true, SleepDarkTimeoutMs = 5000 };
            hub.Attach(new NoOpHidDevice(), pid);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            hub.OnSystemSuspending();
            Assert.True(watch.ElapsedMilliseconds < 1000);
            Assert.Equal(0, hub.Wake.CurrentCount);
            Assert.Null(hub.TakeDarkRequest());
            hub.Detach();
        }
    }

    [Fact]
    public async Task Extreme_worker_ignores_a_stored_switch_and_dark_mark()
    {
        var device = new ExtremeRecordingHidDevice();
        var hid = new ExtremeEnumerator(device);
        var usb = new ToggleUsbEnumerator(RyujinCoolingProtocol.ProductId);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.RyujinDisplay.ScreenMode = RyujinCoolingWorker.ModeMonitor;
            s.Devices.RyujinDisplay.ScreenOffDuringSleep = true;
            s.Devices.RyujinDisplay.ScreenDarkForSleep = true;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub { SleepDarkTimeoutMs = 5000 };
        var worker = new RyujinCoolingWorker(
            hid, hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(usb), store, new StubSensorProvider())
        {
            KeepaliveIntervalMs = 20,
            ReconnectDelayMs = 20,
        };
        gate.SetEnabled(RyujinCoolingProtocol.HandlerId, true);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => device.SnapshotWrites().Any(w => w[1] == 0x82), 5000));
            int before = device.SnapshotWrites().Count(w => w[1] is 0x5C or 0x51 or 0x5D);
            hub.OnSystemSuspending();
            store.Update(s => s.Devices.RyujinDisplay.ScreenOffDuringSleep = false);
            hub.NoteScreenOffDuringSleepRequest();
            hub.Wake.Release();
            int cycles = worker.Cycles;
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cycles + 4, 5000));
            Assert.Equal(before, device.SnapshotWrites().Count(w => w[1] is 0x5C or 0x51 or 0x5D));
            Assert.True(store.Load().Devices.RyujinDisplay.ScreenDarkForSleep);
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
        private readonly byte? _rejectCmd;
        private readonly byte _rejectStatus;
        private readonly byte _eraseEventStatus;
        private readonly byte[] _status;
        private byte _currentMode;
        private byte _currentModeArg1;
        private byte _currentModeArg2;

        public FakeStrixLc3Link(byte initialMode, byte? dropCmd = null, int initialBrightness = 30, int initialRotation = 0, byte? rejectCmd = null, byte rejectStatus = 0x01, byte initialModeArg1 = 0x00, byte initialModeArg2 = 0x00, byte eraseEventStatus = 0x00, byte initialByte16 = 0x14)
        {
            _currentMode = initialMode;
            _currentModeArg1 = initialModeArg1;
            _currentModeArg2 = initialModeArg2;
            _dropCmd = dropCmd;
            _rejectCmd = rejectCmd;
            _rejectStatus = rejectStatus;
            _eraseEventStatus = eraseEventStatus;
            _status = Report("EC 5C 00 00 00 1E 00 00 00 1E 14 00 00 00 00 1E 14");
            _status[3] = (byte)(initialRotation & 0xFF);
            _status[4] = (byte)((initialRotation >> 8) & 0xFF);
            _status[5] = _status[9] = _status[15] = (byte)initialBrightness;
            _status[16] = initialByte16;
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
            if (_rejectCmd == cmd)
            {
                _replies.Enqueue(Report($"EC {cmd:X2} {_rejectStatus:X2}"));
                return true;
            }
            switch (cmd)
            {
                case 0xDC:
                    _replies.Enqueue(_status.ToArray());
                    break;
                case 0x5C:
                    Array.Copy(report, 3, _status, 3, StrixLc3Protocol.StatusLength - 3);
                    _replies.Enqueue(Report("EC 5C 00"));
                    break;
                case 0xD0:
                    _replies.Enqueue(Report($"EC 50 00 01 31 {_currentMode:X2} {_currentModeArg1:X2} {_currentModeArg2:X2} 01 30 31 30 33"));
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
                    byte eventStatus = report[2] == 0x01 ? _eraseEventStatus : (byte)0x00;
                    _replies.Enqueue(Report($"EE 13 {eventStatus:X2} {report[2]:X2}"));
                    break;
                case 0x7F:
                    _replies.Enqueue(Report("EC 7F 00 00 10"));
                    break;
                case 0x51:
                    _currentMode = report[2];
                    _currentModeArg1 = report[3];
                    _currentModeArg2 = report[4];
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

    private sealed class SequentialStrixEnumerator : IHidEnumerator
    {
        private readonly Func<IHidDevice?> _open;
        public SequentialStrixEnumerator(Func<IHidDevice?> open) => _open = open;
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
        public IHidDevice? Open(string path, bool forInput = false) => _open();
    }

    private sealed class FakeBulkFactory : IBulkUsbPipeFactory
    {
        private readonly StrixResponderHidDevice _hid;
        public FakeBulkFactory(StrixResponderHidDevice hid) => _hid = hid;
        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId) => new FakeBulkPipe(_hid);
    }

    private sealed class FakeBulkPipe : IBulkUsbPipe
    {
        private readonly StrixResponderHidDevice _hid;
        public FakeBulkPipe(StrixResponderHidDevice hid) => _hid = hid;
        public int LastError => 0;
        public bool Write(ReadOnlySpan<byte> data)
        {
            _hid.EnqueueChunkAck();
            return true;
        }
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => Write(data);
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
    }

    private sealed class StrixResponderHidDevice : IHidDevice
    {
        private readonly Queue<byte[]> _replies = new();
        private readonly List<byte[]> _writes = new();
        private readonly object _lock = new();
        private readonly bool _rejectPlaySlot0;
        private readonly bool _rejectPlaySlot1;
        private readonly Write5cMode _write5cMode;
        private readonly byte[] _status;
        private byte _mode;
        private byte _modeArg1;

        public volatile bool FailWrites;
        public volatile Action<byte[]>? OnWrite;

        public StrixResponderHidDevice(byte initialMode = StrixLc3Protocol.ModeDefault, byte initialModeArg1 = 0x00, bool rejectPlaySlot0 = false, int initialBrightness = 30, int initialRotation = 0, bool rejectPlaySlot1 = false, Write5cMode write5cMode = Write5cMode.Normal)
        {
            _mode = initialMode;
            _modeArg1 = initialModeArg1;
            _rejectPlaySlot0 = rejectPlaySlot0;
            _rejectPlaySlot1 = rejectPlaySlot1;
            _write5cMode = write5cMode;
            _status = Report("EC 5C 00 00 00 1E 00 00 00 1E 14 00 00 00 00 1E 14");
            _status[3] = (byte)(initialRotation & 0xFF);
            _status[4] = (byte)((initialRotation >> 8) & 0xFF);
            _status[5] = _status[9] = _status[15] = (byte)initialBrightness;
        }

        public void EnqueueChunkAck()
        {
            lock (_lock)
            {
                _replies.Enqueue(Report("EE 14 00 00 10 00"));
            }
        }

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
        public int LastWriteError => FailWrites ? 1167 : 0;

        public bool Write(ReadOnlySpan<byte> report)
        {
            if (FailWrites)
            {
                return false;
            }
            var copy = report.ToArray();
            OnWrite?.Invoke(copy);
            lock (_lock)
            {
                _writes.Add(copy);
                switch (copy[1])
                {
                    case 0xDC:
                        _replies.Enqueue(_status.ToArray());
                        break;
                    case 0x5C:
                        if (_write5cMode == Write5cMode.Normal)
                        {
                            Array.Copy(copy, 3, _status, 3, StrixLc3Protocol.StatusLength - 3);
                            _replies.Enqueue(Report("EC 5C 00"));
                        }
                        else if (_write5cMode == Write5cMode.Mismatch)
                        {
                            _replies.Enqueue(Report("EC 5C 00"));
                        }
                        else if (_write5cMode == Write5cMode.NonZeroAck)
                        {
                            _replies.Enqueue(Report("EC 5C 01"));
                        }
                        break;
                    case 0xD0:
                        _replies.Enqueue(Report($"EC 50 00 01 31 {_mode:X2} {_modeArg1:X2} 00 01 30 31 30 33"));
                        break;
                    case 0x82:
                        _replies.Enqueue(Report("EC 02 00 41 58 4C 43 32 2D 53 35 46 39 2D 30 31 30 35"));
                        break;
                    case 0x71:
                        _replies.Enqueue(Report("EC 71 00"));
                        _replies.Enqueue(Report("EE 12 00"));
                        break;
                    case 0xF1:
                        _replies.Enqueue(Report("EC 71 00 01 E8 7E 00 00 B8 7E 00 00 20 00 00 00 00 20"));
                        break;
                    case 0x73:
                        _replies.Enqueue(Report("EC 73 00"));
                        _replies.Enqueue(Report($"EE 13 00 {copy[2]:X2}"));
                        break;
                    case 0x7F:
                        _replies.Enqueue(Report("EC 7F 00 00 10"));
                        break;
                    case 0x51:
                        if ((_rejectPlaySlot0 && copy[2] == StrixLc3Protocol.ModeDefault && copy[3] == 0x01 && copy[4] == StrixLc3Protocol.AnimationFileIndex)
                            || (_rejectPlaySlot1 && copy[2] == StrixLc3Protocol.ModePlayImage && copy[3] == StrixLc3Protocol.SlotImage))
                        {
                            _replies.Enqueue(Report("EC 51 01"));
                        }
                        else
                        {
                            _mode = copy[2];
                            _modeArg1 = copy[3];
                            _replies.Enqueue(Report("EC 51 00"));
                        }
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

    private sealed class ExtremeEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        public ExtremeEnumerator(IHidDevice device) => _device = device;
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != RyujinCoolingProtocol.ProductId
            ? Array.Empty<HidDeviceInfo>()
            : new[]
            {
                new HidDeviceInfo
                {
                    VendorId = vendorId,
                    ProductId = productId,
                    Path = @"\\?\hid#vid_0b05&pid_1bcb#fake",
                    InputReportByteLength = 65,
                    OutputReportByteLength = 65,
                },
            };
        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(RyujinCoolingProtocol.VendorId, RyujinCoolingProtocol.ProductId);
        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }

    private sealed class ExtremeRecordingHidDevice : IHidDevice
    {
        private readonly List<byte[]> _writes = new();
        private readonly object _lock = new();
        public List<byte[]> SnapshotWrites() { lock (_lock) { return new List<byte[]>(_writes); } }
        public string Path => "fake://extreme";
        public string? Serial => "EXTREME0001";
        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductId;
        public int UsagePage => 0xFF72;
        public int Usage => 0x0001;
        public int LastWriteError => 0;
        public bool Write(ReadOnlySpan<byte> report) { lock (_lock) { _writes.Add(report.ToArray()); } return true; }
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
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
