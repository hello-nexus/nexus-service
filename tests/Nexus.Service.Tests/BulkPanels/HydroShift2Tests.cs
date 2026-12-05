using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class HydroShift2Tests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            System.IO.File.Delete(path);
        }
    }

    // Replies captured from the Y70's HydroShift II LCD-S (firmware lianlih2s_0001_0027).
    private const string VersionReplyHex = "0AC8060000000000" + "6C69616E6C696832735F303030315F30303237";
    private const string ParamsReplyHex = "FAC8140000000000" + "0B00000000200000000000000A4E5ED6D8E566E100000113";

    // ── protocol ──

    [Fact]
    public void Decodes_the_captured_version_reply()
    {
        Assert.Equal("lianlih2s_0001_0027", HydroShift2Protocol.DecodeVersion(Reply(VersionReplyHex)));
    }

    [Fact]
    public void Decodes_the_captured_params_reply()
    {
        var reading = HydroShift2Protocol.DecodeParams(Reply(ParamsReplyHex));

        Assert.NotNull(reading);
        Assert.Equal(32, reading.CoolantC);
        Assert.Equal(2638, reading.PumpRpm);
        Assert.Equal(new[] { 0, 0, 0 }, reading.FanRpm);
        Assert.Equal("5ED6D8E566E1", reading.Mac);
    }

    [Fact]
    public void Rejects_a_reply_to_another_command()
    {
        Assert.Null(HydroShift2Protocol.DecodeParams(Reply(VersionReplyHex)));
        Assert.Null(HydroShift2Protocol.DecodeVersion(Reply(ParamsReplyHex)));
    }

    [Theory]
    [InlineData(1000, 1590)]
    [InlineData(1600, 1590)]
    [InlineData(2000, 1200)]
    [InlineData(2080, 1120)]
    [InlineData(2600, 600)]
    [InlineData(3200, 0)]
    [InlineData(4000, 0)]
    public void Pump_timer_follows_the_square_head_table(int rpm, int timer)
    {
        Assert.Equal(timer, HydroShift2Protocol.PumpTimer(rpm));
    }

    [Theory]
    [InlineData(1600, 1500)]
    [InlineData(1870, 1000)]
    [InlineData(2000, 840)]
    [InlineData(2080, 680)]
    [InlineData(2500, 10)]
    [InlineData(3200, 10)]
    public void Pump_timer_follows_the_round_head_table(int rpm, int timer)
    {
        Assert.Equal(timer, HydroShift2Protocol.PumpTimer(rpm, round: true));
    }

    [Fact]
    public void Crc_is_ccitt_xmodem()
    {
        Assert.Equal(0x31C3, HydroShift2Protocol.Crc16Ccitt("123456789"u8));
    }

    [Fact]
    public void Sync_pump_fan_carries_the_timer_fans_and_crc()
    {
        var plain = Decrypt(HydroShift2Protocol.EncodeSyncPumpFan(2000, new byte[] { 10, 20, 30 }, 7));

        Assert.Equal(HydroShift2Protocol.CommandSyncPumpFan, plain[0]);
        var block = plain.AsSpan(8, 16).ToArray();
        Assert.Equal(new byte[] { 0xFF, 0x0F, 0xA2, 0x00, 0x04, 0xB0, 10, 20, 30 }, block[..9]);
        var crc = HydroShift2Protocol.Crc16Ccitt(block.AsSpan(0, 12));
        Assert.Equal(new[] { (byte)(crc >> 8), (byte)crc }, block[12..14]);
    }

    [Fact]
    public void Ring_packet_is_compressed_rgb_with_its_frame_trailer()
    {
        var rgb = Enumerable.Range(0, HydroShift2Protocol.RingLedCount * 3).Select(i => (byte)(i * 7)).ToArray();

        var packet = HydroShift2Protocol.EncodeRing(rgb, 1, 1, 9);

        var plain = Decrypt(packet);
        Assert.Equal(HydroShift2Protocol.CommandPushRgb, plain[0]);
        int length = (plain[12] << 24) | (plain[13] << 16) | (plain[14] << 8) | plain[15];
        var payload = packet.AsSpan(512).ToArray();
        Assert.Equal(length, payload.Length);
        Assert.Equal(new byte[] { 0, 1, 1, HydroShift2Protocol.RingLedCount }, payload[^4..]);
        var (_, decoded) = TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4));
        Assert.Equal(rgb, decoded);
    }

    [Fact]
    public void Every_effect_fits_one_ring_upload()
    {
        foreach (var mode in HydroShift2RingEffects.Modes)
        {
            var (frames, interval) = HydroShift2RingEffects.Render(mode, [], 4, 0, false);
            var packed = frames.SelectMany(f => f).ToArray();

            var payload = HydroShift2Protocol.EncodeRing(packed, frames.Count, interval, 1).AsSpan(512).ToArray();

            Assert.Equal(new byte[] { (byte)(frames.Count >> 8), (byte)frames.Count, interval, HydroShift2Protocol.RingLedCount }, payload[^4..]);
            Assert.Equal(packed, TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data);
        }
    }

    [Fact]
    public void Overlay_png_is_a_panel_sized_png()
    {
        var png = HydroShift2Protocol.EmptyOverlayPng();

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        Assert.Equal(HydroShift2Protocol.Width, (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]);
        Assert.Equal(HydroShift2Protocol.Height, (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);
    }

    // ── driver ──

    [Fact]
    public void Connect_hides_the_firmware_overlay_and_reports_the_square_glass()
    {
        var driver = new HydroShift2LcdDriver();
        var pipe = new FirmwarePipe();

        var geometry = driver.Connect(pipe, null);

        Assert.Equal((480, 480), geometry);
        Assert.Equal("lianlih2s_0001_0027", driver.Firmware);
        Assert.Equal(
            new byte[]
            {
                HydroShift2Protocol.CommandGetVersion, HydroShift2Protocol.CommandStopPlay,
                HydroShift2Protocol.CommandFrameRate, HydroShift2Protocol.CommandSetClock,
                HydroShift2Protocol.CommandStopClock, HydroShift2Protocol.CommandPushPng,
            },
            pipe.Commands);
    }

    [Fact]
    public void Connect_on_the_round_head_reports_a_round_glass()
    {
        var driver = new HydroShift2LcdDriver();
        Assert.Equal("Lian Li HydroShift II", driver.Name);

        Assert.Equal((480, 480), driver.Connect(new FirmwarePipe { ProductId = HydroShift2Protocol.ProductIdCircle }, null));
        Assert.True(driver.Round);
        Assert.Equal(Nexus.Service.Models.Panel.PanelSurfaces.LcdRound, driver.Surface);
        Assert.Equal("Lian Li HydroShift II LCD-C", driver.Name);

        driver.Connect(new FirmwarePipe { ProductId = HydroShift2Protocol.ProductIdSquare }, null);
        Assert.False(driver.Round);
        Assert.Equal(Nexus.Service.Models.Panel.PanelSurfaces.LcdSquare, driver.Surface);
    }

    [Fact]
    public void Connect_drains_a_stale_StopPlay_reply_left_by_the_previous_session()
    {
        var pipe = new FirmwarePipe();
        pipe.Pending.Enqueue(Reply(HydroShift2Protocol.CommandStopPlay.ToString("X2") + "C8"));
        var driver = new HydroShift2LcdDriver();

        Assert.Equal((480, 480), driver.Connect(pipe, null));

        Assert.Equal("lianlih2s_0001_0027", driver.Firmware);
        Assert.Equal(2, pipe.ReadsBeforeFirstWrite);
        Assert.Empty(pipe.Pending);
    }

    [Fact]
    public void Connect_survives_a_transport_that_throws_while_draining()
    {
        var pipe = new FirmwarePipe { ThrowOnFirstRead = true };

        Assert.Equal((480, 480), new HydroShift2LcdDriver().Connect(pipe, null));
    }

    [Fact]
    public void Connect_fails_when_the_panel_never_answers()
    {
        var pipe = new FirmwarePipe { Silent = true };

        Assert.Null(new HydroShift2LcdDriver().Connect(pipe, null));
    }

    [Fact]
    public void Frame_is_one_transfer_with_increasing_timestamps()
    {
        var driver = new HydroShift2LcdDriver();
        var pipe = new FirmwarePipe();
        driver.Connect(pipe, null);
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, new byte[480 * 480 * 4]));
        Assert.True(driver.SendFrame(pipe, null, new byte[480 * 480 * 4]));

        Assert.All(pipe.Writes, w => Assert.Equal(new byte[] { 0xFF, 0xD8 }, w[512..514]));
        var stamps = pipe.Writes.Select(w => BitConverter.ToUInt32(Decrypt(w), 4)).ToArray();
        Assert.True(stamps[1] > stamps[0]);
    }

    [Fact]
    public void A_stale_reply_left_on_the_pipe_is_skipped()
    {
        var driver = new HydroShift2LcdDriver();
        var pipe = new FirmwarePipe();
        driver.Connect(pipe, null);
        pipe.Pending.Enqueue(Reply("7BC8"));

        var reading = driver.ReadParams(pipe);

        Assert.Equal(2638, reading?.PumpRpm);
    }

    [Fact]
    public void Disconnect_hands_a_driven_pump_back_to_the_defaults()
    {
        var driver = new HydroShift2LcdDriver();
        var pipe = new FirmwarePipe();
        driver.Connect(pipe, null);
        driver.SyncPumpFan(pipe, 3200, new byte[] { 0, 0, 0 }, driven: true);
        pipe.Writes.Clear();

        driver.Disconnect(pipe, null);

        var handBack = Assert.Single(pipe.SyncPumpFans);
        Assert.Equal(HydroShift2Protocol.PumpTimer(HydroShift2Protocol.DefaultPumpRpm), handBack.Timer);
        Assert.Equal(new byte[] { 80, 80, 80 }, handBack.Fans);
        Assert.Equal(HydroShift2Protocol.CommandStopPlay, pipe.Commands[^1]);
    }

    [Fact]
    public void Disconnect_leaves_an_undriven_or_handed_back_pump_alone()
    {
        var driver = new HydroShift2LcdDriver();
        var pipe = new FirmwarePipe();
        driver.Connect(pipe, null);
        driver.SyncPumpFan(pipe, 3200, new byte[] { 0, 0, 0 }, driven: true);
        driver.SyncPumpFan(pipe, 2080, new byte[] { 80, 80, 80 }, driven: false);
        pipe.Writes.Clear();

        driver.Disconnect(pipe, null);

        Assert.Equal(new[] { HydroShift2Protocol.CommandStopPlay }, pipe.Commands);
    }

    [Fact]
    public void Turning_nexus_control_off_hands_the_pump_back_through_the_hub()
    {
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        var pipe = new FirmwarePipe();
        hub.Attach(pipe, null);
        var aio = new HydroShift2Aio(hub, driver, _ => false);
        aio.SetPumpDuty(100);
        aio.Tick(10_000);
        pipe.Writes.Clear();

        hub.Detach();

        Assert.Equal(HydroShift2Protocol.PumpTimer(HydroShift2Protocol.DefaultPumpRpm), Assert.Single(pipe.SyncPumpFans).Timer);
    }

    [Theory]
    [InlineData(0, 0.5f, 0.08f)]
    [InlineData(3, 0.92f, 0.08f)]
    [InlineData(6, 0.92f, 0.5f)]
    [InlineData(9, 0.92f, 0.92f)]
    [InlineData(12, 0.5f, 0.92f)]
    [InlineData(15, 0.08f, 0.92f)]
    [InlineData(18, 0.08f, 0.5f)]
    [InlineData(21, 0.08f, 0.08f)]
    public void Ring_leds_sit_round_the_square_bezel(int index, float u, float v)
    {
        var (actualU, actualV) = Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.SquareRingPosition(index);
        Assert.Equal(u, actualU, 3);
        Assert.Equal(v, actualV, 3);
    }

    [Theory]
    [InlineData(0, 0.5f, 0.08f)]
    [InlineData(6, 0.92f, 0.5f)]
    [InlineData(12, 0.5f, 0.92f)]
    [InlineData(18, 0.08f, 0.5f)]
    public void Ring_leds_sit_round_the_round_head_clockwise_from_the_top(int index, float u, float v)
    {
        var (actualU, actualV) = Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.CircleRingPosition(index);
        Assert.Equal(u, actualU, 3);
        Assert.Equal(v, actualV, 3);
    }

    // ── AIO loop ──

    [Fact]
    public void Polls_telemetry_and_leaves_the_pump_alone_until_driven()
    {
        var (aio, pipe) = Attached();

        aio.Tick(10_000);

        Assert.Equal(32, aio.Params?.CoolantC);
        Assert.DoesNotContain(HydroShift2Protocol.CommandSyncPumpFan, pipe.Commands);
        Assert.False(aio.FanPresent(0));
    }

    // GetParams reply recorded from L-Connect 3 polling a HydroShift II LCD-S with three fans spinning.
    private const string ThreeFanParamsHex = "FAC8F4CF59090000" + "0B03292929220439" + "0443044A0B52BB02E4E566E1";

    [Fact]
    public void Fans_that_report_a_speed_are_found_and_the_zones_follow()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        pipe.ParamsHex = ThreeFanParamsHex;
        var changed = 0;
        aio.AvailabilityChanged += () => changed++;

        aio.Tick(11_500);

        Assert.True(aio.FanPresent(0) && aio.FanPresent(1) && aio.FanPresent(2));
        Assert.Equal(2, aio.HighestFanSlot());
        Assert.Equal(1, changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fans_are_forgotten_when_the_unit_disconnects_even_if_the_dongle_owned_it(bool wirelessOwned)
    {
        var owned = false;
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        var pipe = new FirmwarePipe();
        Assert.True(hub.Attach(pipe, null));
        var aio = new HydroShift2Aio(hub, driver, _ => owned);
        pipe.ParamsHex = ThreeFanParamsHex;
        aio.Tick(10_000);
        Assert.True(aio.FanPresent(0));
        owned = wirelessOwned;
        aio.Tick(11_500);

        // Unplug: the hub detaches, the loop notices on its next tick.
        hub.Detach();
        aio.Tick(13_000);

        Assert.False(aio.FanPresent(0));
        Assert.Equal(-1, aio.HighestFanSlot());
    }

    private (Nexus.Service.Lighting.HydroShift2LightingFrameWriter Writer, HydroShift2Aio Aio, FirmwarePipe Pipe, NexusSettings Settings, Nexus.Service.Lighting.Engine.LightingEngine Engine) WriterWithFans(bool fans = true)
    {
        var (aio, pipe) = Attached();
        if (fans)
        {
            pipe.ParamsHex = ThreeFanParamsHex;
        }
        aio.Tick(10_000);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hs2-writer-" + Guid.NewGuid().ToString("N") + ".json");
        _tempFiles.Add(path);
        var store = new TestableConfigStore(path);
        var settings = store.Load();
        settings.Devices.HydroShift2Lighting = new HydroShift2LightingSettings { Mode = HydroShift2RingEffects.Static, Colors = new List<string> { "#FF0000" } };
        var engine = new Nexus.Service.Lighting.Engine.LightingEngine();
        var writer = new Nexus.Service.Lighting.HydroShift2LightingFrameWriter(engine, aio, store, new Nexus.Service.Lighting.Np50IdentifyTracker());
        pipe.Writes.Clear();
        return (writer, aio, pipe, settings, engine);
    }

    private static List<byte[]> Uploads(FirmwarePipe pipe) =>
        pipe.Writes.Where(w => Decrypt(w)[0] == HydroShift2Protocol.CommandPushRgb).ToList();

    private static byte[] FirstFrame(byte[] upload)
    {
        var payload = upload.AsSpan(512).ToArray();
        return TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data[..(96 * 3)];
    }

    private static (byte[] Frames, int Count, int Interval, int Leds, int Compressed) DecodeUpload(byte[] upload)
    {
        var payload = upload.AsSpan(512).ToArray();
        var frames = TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data;
        return (frames, (payload[^4] << 8) | payload[^3], payload[^2], payload[^1], payload.Length - 4);
    }

    [Fact]
    public void A_static_colour_from_the_writer_is_thirty_identical_frames_at_the_vendor_interval()
    {
        var (writer, aio, pipe, _, _) = WriterWithFans();
        writer.RunTick();
        aio.Tick(20_000);

        var (frames, count, interval, leds, compressed) = DecodeUpload(Assert.Single(Uploads(pipe)));

        Assert.Equal(HydroShift2Protocol.StillFrames, count);
        Assert.Equal(HydroShift2Protocol.StillIntervalTicks, interval);
        Assert.Equal(96, leds);
        Assert.Equal(count * leds * 3, frames.Length);
        for (int f = 1; f < count; f++)
        {
            Assert.True(frames.AsSpan(0, leds * 3).SequenceEqual(frames.AsSpan(f * leds * 3, leds * 3)));
        }
        Assert.True(compressed < 64, $"a still compresses to {compressed} bytes");
    }

    [Fact]
    public void A_single_frame_ring_set_is_sent_as_the_vendor_still_and_dedupes_on_content()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        pipe.Writes.Clear();

        Assert.True(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Assert.False(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Assert.True(aio.SetRingAnimation(Solid(0, 255, 0), 1, 1));
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(20_000);

        var (frames, count, interval, leds, _) = DecodeUpload(Assert.Single(Uploads(pipe)));
        Assert.Equal((HydroShift2Protocol.StillFrames, HydroShift2Protocol.StillIntervalTicks, 24), (count, interval, leds));
        Assert.Equal(0, frames[0]);
        Assert.Equal(255, frames[1]);
        Assert.Equal(255, frames[(count - 1) * leds * 3 + 1]);
    }

    [Fact]
    public void A_real_multi_frame_loop_is_left_as_it_is_and_a_still_after_it_is_a_change()
    {
        var (aio, _) = Attached();
        var two = Solid(255, 0, 0).Concat(Solid(0, 0, 255)).ToArray();

        Assert.True(aio.SetRingAnimation(two, 2, 140));
        Assert.False(aio.SetRingAnimation(two, 2, 140));
        Assert.True(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Assert.False(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Assert.True(aio.SetRingAnimation(two, 2, 140));
    }

    [Fact]
    public void Every_answered_ring_upload_is_logged_with_its_shape_and_first_leds()
    {
        var (writer, aio, pipe, _, _) = WriterWithFans();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        writer.RunTick();
        aio.Tick(20_000);

        var line = Assert.Single(lines);
        Assert.Matches(@"ring upload answered: 30 frames x 96 LEDs, interval 100, \d+ B, \d+ ms, reply C8 00 00 00 00, first LED ring #FE0000 fan1 #FE0000 fan2 #FE0000 fan3 #FE0000", line);
    }

    // Drives a live source: the content changes at its own pace and the lighting configuration never does.
    private static long Stream(HydroShift2Aio aio, long now, long runMs, long changeEveryMs)
    {
        var shade = 0;
        for (var end = now + runMs; now < end; now += 100)
        {
            if ((now - (end - runMs)) % changeEveryMs == 0)
            {
                aio.SetRingAnimation(Solid((byte)(++shade % 250), 1, 2), 1, 1, userChange: false);
            }
            aio.Tick(now);
        }
        return now;
    }

    private static long Run(HydroShift2Aio aio, long now, long forMs)
    {
        for (var end = now + forMs; now < end; now += 100)
        {
            aio.Tick(now);
        }
        return now;
    }

    [Theory]
    [InlineData(100)]
    [InlineData(700)]
    [InlineData(1_000)]
    [InlineData(2_000)]
    [InlineData(5_000)]
    [InlineData(11_000)]
    [InlineData(30_000)]
    public void A_live_stream_of_stills_stays_bounded_whatever_its_pace(long changeEveryMs)
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);

        var now = Stream(aio, 10_000, 15 * 60_000, changeEveryMs);

        Assert.InRange(lines.Count, 1, 20);
        Assert.Contains(lines.Skip(1), l => l.Contains("earlier stream uploads not logged"));

        // The last stream upload is logged once the source goes quiet, unless it was logged when it went out.
        var last = FirstFrame(Uploads(pipe)[^1]);
        var held = !lines[^1].Contains($"first LED ring #{last[0]:X2}{last[1]:X2}{last[2]:X2}");
        var before = lines.Count;
        Run(aio, now, 75_000);
        Assert.Equal(held ? before + 1 : before, lines.Count);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(2_000)]
    [InlineData(3_000)]
    public void Picks_a_short_time_apart_all_log_with_their_colour(long apartMs)
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        var now = 10_000L;
        aio.Tick(now);
        var colours = new[] { (255, 0, 0, "#FF0000"), (0, 255, 0, "#00FF00"), (0, 0, 255, "#0000FF"), (255, 255, 0, "#FFFF00"), (0, 255, 255, "#00FFFF"), (255, 0, 255, "#FF00FF") };

        foreach (var (r, g, b, _) in colours)
        {
            aio.SetRing(Solid((byte)r, (byte)g, (byte)b));
            now = Run(aio, now, apartMs);
        }
        now = Run(aio, now, 3_000);

        // The gate may merge picks closer than it into one upload, but every upload that goes out is logged with its colour.
        var uploads = Uploads(pipe).Where((u, i) => i == 0 || !u.AsSpan(512).SequenceEqual(Uploads(pipe)[i - 1].AsSpan(512))).Select(u => FirstFrame(u)).ToList();
        Assert.Equal(uploads.Count, lines.Count);
        Assert.DoesNotContain(lines, l => l.Contains("not logged"));
        for (int i = 0; i < uploads.Count; i++)
        {
            var f = uploads[i];
            Assert.Contains($"first LED ring #{f[0]:X2}{f[1]:X2}{f[2]:X2}", lines[i]);
        }
        Assert.Contains(colours[^1].Item4, lines[^1]);
    }

    [Fact]
    public void A_pick_in_the_middle_of_a_live_stream_logs_at_once()
    {
        var (aio, _) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);
        var now = Stream(aio, 10_000, 5 * 60_000, 700);
        var before = lines.Count;

        aio.SetRing(Solid(0, 200, 0));
        now = Run(aio, now, 2_200);

        Assert.Equal(before + 1, lines.Count);
        Assert.Contains("first LED ring #00C800", lines[^1]);
    }

    [Fact]
    public void A_pick_that_goes_out_after_the_gate_still_logs_even_when_the_live_source_keeps_changing()
    {
        var (aio, _) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);
        var now = Stream(aio, 10_000, 60_000, 300);
        var before = lines.Count;

        aio.SetRingAnimation(Solid(0, 200, 0), 1, 1, userChange: true);
        aio.SetRingAnimation(Solid(1, 200, 0), 1, 1, userChange: false);
        now = Run(aio, now, 2_200);

        Assert.Equal(before + 1, lines.Count);
        Assert.Contains("first LED ring #01C800", lines[^1]);
    }

    [Fact]
    public void Two_picks_closer_together_than_the_gate_both_upload_and_both_log()
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);

        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_400);
        aio.Tick(12_200);

        Assert.Equal(2, Uploads(pipe).Count);
        Assert.Equal(2, lines.Count);
        Assert.Contains("first LED ring #FF0000", lines[0]);
        Assert.Contains("first LED ring #00FF00", lines[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_held_upload_line_is_written_when_the_unit_goes_away_and_never_after_a_reconnect(bool wirelessTakeover)
    {
        var owned = false;
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        var pipe = new FirmwarePipe();
        Assert.True(hub.Attach(pipe, null));
        var aio = new HydroShift2Aio(hub, driver, _ => owned);
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.SetRingAnimation(Solid(0, 255, 0), 1, 1, userChange: false);
        aio.Tick(12_200);
        Assert.Single(lines);

        if (wirelessTakeover)
        {
            owned = true;
            aio.Tick(12_400);
        }
        else
        {
            hub.Detach();
            aio.Tick(12_400);
        }

        Assert.Equal(2, lines.Count);
        Assert.Contains("first LED ring #00FF00", lines[1]);

        if (wirelessTakeover)
        {
            owned = false;
        }
        else
        {
            Assert.True(hub.Attach(pipe, null));
        }
        for (var t = 13_000L; t < 60_000; t += 100)
        {
            aio.Tick(t);
        }

        // The ring is sent again after the return, a fresh upload logged once, carrying nothing from before.
        Assert.Equal(3, lines.Count);
        Assert.DoesNotContain(lines.Skip(1), l => l.Contains("not logged"));
    }

    [Fact]
    public async Task Stopping_the_service_writes_a_held_upload_line()
    {
        var (aio, _) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.SetRingAnimation(Solid(0, 255, 0), 1, 1, userChange: false);
        aio.Tick(12_200);
        Assert.Single(lines);

        await aio.StopAsync(default);

        Assert.Equal(2, lines.Count);
        Assert.Contains("first LED ring #00FF00", lines[1]);
    }

    // A live source whose colour the test sets: the effect object, and so the lighting configuration, never changes.
    private sealed class SetColourEffect : Nexus.Service.Lighting.Engine.IEffect
    {
        public volatile byte Shade = 10;
        public string Name => "set-colour";
        public void RenderFrame(Nexus.Service.Lighting.Engine.CanvasBuffer canvas, double tickMs) => canvas.Fill(Shade, 0, 0);
        public void Dispose() { }
    }

    // Red follows the render time, so a loop rendered ahead has frames that differ and a phase that can be told.
    private sealed class RollingEffect : Nexus.Service.Lighting.Engine.Effects.IClockOnlyEffect
    {
        public string Name => "rolling";
        public void RenderFrame(Nexus.Service.Lighting.Engine.CanvasBuffer canvas, double tickMs) => canvas.Fill((byte)(40 + (tickMs / 50 % 100)), 0, 0);
        public void Dispose() { }
    }

    private sealed class LiveRig : IDisposable
    {
        public readonly Nexus.Service.Lighting.Engine.LightingEngine Engine;
        public readonly Nexus.Service.Lighting.HydroShift2LightingFrameWriter Writer;
        public readonly HydroShift2Aio Aio;
        public readonly NexusSettings Settings;
        public readonly List<string> Lines = new();
        public readonly SetColourEffect Effect = new();
        public readonly string[] Ids;
        public readonly Nexus.Service.Lighting.DevicePinTracker Pins = new();
        public readonly FirmwarePipe Pipe;
        public long Now = 10_000;
        public long ClockMs = 1_000_000;

        /// <param name="rolling">Every zone follows a clock-only animation of its own, so the writer renders loops ahead instead of streaming.</param>
        public LiveRig(HydroShift2Tests owner, bool rolling = false)
        {
            var (aio, pipe) = Attached();
            pipe.ParamsHex = ThreeFanParamsHex;
            Pipe = pipe;
            Aio = aio;
            // Latency is zero, so answer times and the loop phase derived from them are exact.
            Aio.TickClock = () => 0;
            Aio.Tick(Now);
            Aio.UploadLog = Lines.Add;
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hs2-live-" + Guid.NewGuid().ToString("N") + ".json");
            owner._tempFiles.Add(path);
            var store = new TestableConfigStore(path);
            Settings = store.Load();
            Settings.Devices.HydroShift2Lighting = new HydroShift2LightingSettings { Mode = HydroShift2LightingSettings.CanvasMode };
            Engine = new Nexus.Service.Lighting.Engine.LightingEngine { Pins = Pins, FrameIntervalMs = 10 };
            if (rolling)
            {
                Engine.PinLookTag = _ => "a";
                Engine.PinEffectFactory = (_, _) => new RollingEffect();
            }
            Ids = new[]
            {
                Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId,
                Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanZoneId(0),
                Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanZoneId(1),
                Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanZoneId(2),
            };
            Engine.UpdateDevices(Ids.Select((id, i) => new Nexus.Service.Lighting.Engine.DeviceFrame(i, id, 24, i * 100, 100, 90, 90, 0)).ToArray());
            Engine.SetEffect(Effect);
            if (rolling)
            {
                foreach (var id in Ids)
                {
                    Pins.Set(id, new DevicePin { Kind = DevicePinKinds.Animate, Effect = "rolling" });
                }
            }
            Writer = new Nexus.Service.Lighting.HydroShift2LightingFrameWriter(Engine, Aio, store, new Nexus.Service.Lighting.Np50IdentifyTracker())
            {
                Clock = () => ClockMs,
            };
        }

        public int RingFirstByte() => Engine.Devices.First(d => d.Id == Ids[0]).LedBytes[0];

        // Waits on the engine's own frame events, so no fixed sleep decides the outcome.
        public async Task Until(Func<bool> condition)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFrame()
            {
                if (condition())
                {
                    done.TrySetResult();
                }
            }
            Engine.FramePublished += OnFrame;
            try
            {
                OnFrame();
                await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Engine.FramePublished -= OnFrame;
            }
        }

        public async Task ShowShade(byte shade)
        {
            Effect.Shade = shade;
            await Until(() => RingFirstByte() == shade);
        }

        // Runs the writer and the AIO loop once per engine frame until the condition holds, with the AIO clock held where a test put it.
        public async Task PumpUntil(Func<bool> done)
        {
            for (var i = 0; i < 10_000 && !done(); i++)
            {
                Writer.RunTick();
                Aio.Tick(Now);
                if (done())
                {
                    return;
                }
                var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnFrame() => frame.TrySetResult();
                Engine.FramePublished += OnFrame;
                try
                {
                    await frame.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
                finally
                {
                    Engine.FramePublished -= OnFrame;
                }
            }
        }

        public void Tick()
        {
            Writer.RunTick();
            Now += 2_100;
            Aio.Tick(Now);
        }

        public void Dispose() => Engine.Dispose();
    }

    [Fact]
    public async Task A_new_look_that_renders_late_is_still_the_users_change()
    {
        using var rig = new LiveRig(this);
        await rig.ShowShade(10);
        rig.Tick();
        Assert.Single(rig.Lines);

        // A configuration change whose new look has not rendered yet, for far longer than any short settle.
        rig.Settings.Lighting.DeviceLayouts[rig.Ids[0]] = new DeviceLayout { X = 321 };
        rig.Tick();
        rig.ClockMs += 20_000;
        rig.Tick();
        await rig.ShowShade(20);
        rig.Tick();

        Assert.Equal(2, rig.Lines.Count);
        Assert.DoesNotContain(rig.Lines, l => l.Contains("not logged"));
    }

    [Fact]
    public async Task A_change_whose_content_never_moves_does_not_leave_the_user_flag_latched()
    {
        using var rig = new LiveRig(this);
        await rig.ShowShade(10);
        rig.Tick();
        Assert.Single(rig.Lines);

        rig.Settings.Lighting.DeviceLayouts[rig.Ids[0]] = new DeviceLayout { X = 321 };
        rig.Tick();
        rig.ClockMs += 31_000;
        rig.Tick();
        await rig.ShowShade(20);
        rig.Tick();

        // Plain live content now, inside the per-minute cap: held, not logged.
        Assert.Single(rig.Lines);
    }

    [Fact]
    public async Task A_static_pin_recoloured_from_the_swatches_is_a_user_change_through_the_writer()
    {
        using var rig = new LiveRig(this);
        await rig.ShowShade(10);
        rig.Tick();
        Assert.Single(rig.Lines);
        var before = rig.Engine.AheadSignature(rig.Ids);

        foreach (var id in rig.Ids)
        {
            rig.Pins.Set(id, new DevicePin { Kind = DevicePinKinds.Static, Color = "#102030" });
        }
        await rig.Until(() => rig.Engine.AheadSignature(rig.Ids) != before && rig.RingFirstByte() == 0x10);
        rig.Tick();
        Assert.Equal(2, rig.Lines.Count);

        var pinned = rig.Engine.AheadSignature(rig.Ids);
        foreach (var id in rig.Ids)
        {
            rig.Pins.Set(id, new DevicePin { Kind = DevicePinKinds.Static, Color = "#FF0000" });
        }
        await rig.Until(() => rig.Engine.AheadSignature(rig.Ids) != pinned && rig.RingFirstByte() == 0xFF);
        rig.Tick();

        Assert.Equal(3, rig.Lines.Count);
        Assert.Matches(@"first LED ring #F[0-9A-F]0000", rig.Lines[^1]);
        Assert.DoesNotContain("not logged", rig.Lines[^1]);
    }

    [Fact]
    public void Identical_stills_with_different_raw_intervals_do_not_upload_twice()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);

        Assert.True(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Assert.False(aio.SetRingAnimation(Solid(255, 0, 0), 1, 37));
        aio.Tick(20_000);

        Assert.Single(Uploads(pipe));
    }

    [Fact]
    public void A_still_resent_after_a_resume_is_still_the_vendor_format()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(1_000);
        aio.Tick(30_000);
        aio.OnSystemResumed();
        pipe.Writes.Clear();
        aio.Tick(40_000);
        aio.Tick(40_000 + HydroShift2Aio.ResumeRewipeMs);
        aio.Tick(100_000);

        // The resumed upload and its repeat.
        var both = Uploads(pipe);
        Assert.Equal(2, both.Count);
        var (frames, count, interval, _, _) = DecodeUpload(both[0]);
        Assert.Equal((HydroShift2Protocol.StillFrames, HydroShift2Protocol.StillIntervalTicks), (count, interval));
        Assert.Equal(255, frames[0]);
    }

    [Fact]
    public void An_unanswered_still_upload_is_retried_in_the_vendor_format()
    {
        var (aio, pipe) = Attached();
        aio.Tick(1_000);
        pipe.Silent = true;
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        pipe.Silent = false;
        pipe.Writes.Clear();
        aio.Tick(60_000);

        var (_, count, interval, _, _) = DecodeUpload(Assert.Single(Uploads(pipe)));
        Assert.Equal((HydroShift2Protocol.StillFrames, HydroShift2Protocol.StillIntervalTicks), (count, interval));
    }

    [Fact]
    public void The_upload_line_names_the_ring_and_each_fan_first_led()
    {
        var frame = new byte[96 * 3];
        frame[0] = 1;
        frame[24 * 3 + 1] = 2;
        frame[48 * 3 + 2] = 3;
        frame[72 * 3] = 0xAB;

        Assert.Equal("ring upload answered: 1 frames x 96 LEDs, interval 100, 12 B, 7 ms, first LED ring #010000 fan1 #000200 fan2 #000003 fan3 #AB0000",
            HydroShift2Aio.DescribeUpload(frame, 1, 96, 100, 7, 12));
        Assert.EndsWith("first LED ring #010000", HydroShift2Aio.DescribeUpload(frame, 1, 24, 100, 7, 12));
    }

    [Fact]
    public void Fan_leds_are_a_hub_ring_then_two_parallel_bars_in_the_vendor_gradient_order()
    {
        (float U, float V)[] at = Enumerable.Range(0, 24).Select(Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanLedPosition).ToArray();

        // The hub ring's rank along the gradient axis is the vendor capture's rank per LED.
        var rank = Enumerable.Range(0, 8).Select(i => Enumerable.Range(0, 8).Count(j => at[j].U < at[i].U)).ToArray();
        Assert.Equal(new[] { 5, 7, 6, 4, 2, 0, 1, 3 }, rank);
        var hubRadius = Enumerable.Range(0, 8).Select(i => Math.Sqrt(Math.Pow(at[i].U - 0.5, 2) + Math.Pow(at[i].V - 0.5, 2))).ToArray();
        Assert.All(hubRadius, r => Assert.Equal(hubRadius[0], r, 4));
        Assert.True(hubRadius[0] < 0.25);

        // Both bars are straight, run the same way, and sit at opposite edges.
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(at[8 + i].U, at[16 + i].U, 4);
            Assert.Equal(at[8].V, at[8 + i].V, 4);
            Assert.Equal(at[16].V, at[16 + i].V, 4);
            if (i > 0)
            {
                Assert.True(at[8 + i].U > at[8 + i - 1].U);
            }
        }
        Assert.Equal(1f, at[8].V + at[16].V, 4);
        Assert.NotEqual(at[8].V, at[16].V);
    }

    [Fact]
    public void Fans_sit_in_a_row_with_the_last_slot_first_where_the_vendor_gradient_starts()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hs2-layout-" + Guid.NewGuid().ToString("N") + ".json");
        _tempFiles.Add(path);
        var (aio, pipe) = Attached();
        pipe.ParamsHex = ThreeFanParamsHex;
        aio.Tick(10_000);
        aio.Tick(11_500);
        var provider = new Nexus.Service.Lighting.HydroShift2LightingDeviceProvider(aio, new TestableConfigStore(path), new Nexus.Service.Lighting.Np50IdentifyTracker());

        var x = Enumerable.Range(0, 3)
            .Select(slot => provider.BuildFrames(0).Single(f => f.Id == Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanZoneId(slot)).X)
            .ToArray();

        Assert.True(x[2] < x[1] && x[1] < x[0]);
    }

    [Fact]
    public void An_uncontrolled_fan_with_nothing_remembered_still_uploads_with_its_slot_dark()
    {
        var (writer, aio, pipe, settings, _) = WriterWithFans();
        settings.Devices.UncontrolledLightingDevices = new List<string> { Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.FanZoneId(0) };

        writer.RunTick();
        aio.Tick(20_000);

        var frame = FirstFrame(Assert.Single(Uploads(pipe)));
        Assert.Contains(frame[..(24 * 3)], v => v > 0);
        Assert.All(frame[(24 * 3)..(48 * 3)], v => Assert.Equal(0, v));
        Assert.Contains(frame[(48 * 3)..], v => v > 0);
    }

    [Fact]
    public void An_uncontrolled_ring_with_nothing_remembered_uploads_nothing()
    {
        var (writer, aio, pipe, settings, _) = WriterWithFans();
        settings.Devices.UncontrolledLightingDevices = new List<string> { Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId };

        writer.RunTick();
        aio.Tick(20_000);

        Assert.Empty(Uploads(pipe));
        Assert.DoesNotContain(Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId, writer.Sent.Keys);
    }

    [Fact]
    public void What_was_sent_is_remembered_across_ticks_and_an_uncontrolled_ring_then_keeps_it()
    {
        var (writer, aio, pipe, settings, _) = WriterWithFans();
        writer.RunTick();
        aio.Tick(20_000);
        var red = FirstFrame(Assert.Single(Uploads(pipe)));
        Assert.Equal(254, red[0]);
        Assert.Equal(254, writer.Sent[Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId][0]);

        settings.Devices.HydroShift2Lighting = new HydroShift2LightingSettings { Mode = HydroShift2RingEffects.Static, Colors = new List<string> { "#0000FF" } };
        settings.Devices.UncontrolledLightingDevices = new List<string> { Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId };
        writer.RunTick();
        aio.Tick(30_000);

        var second = FirstFrame(Uploads(pipe)[1]);
        Assert.Equal(red[..(24 * 3)], second[..(24 * 3)]);
        Assert.Equal(0, second[24 * 3]);
        Assert.True(second[(24 * 3) + 2] > 0);
    }

    [Fact]
    public void A_ring_alone_with_no_engine_frame_sends_no_upload()
    {
        var (writer, aio, pipe, settings, _) = WriterWithFans(fans: false);
        settings.Devices.HydroShift2Lighting = new HydroShift2LightingSettings { Mode = HydroShift2LightingSettings.CanvasMode };

        writer.RunTick();
        aio.Tick(20_000);

        Assert.Empty(Uploads(pipe));
    }

    [Fact]
    public void A_fan_missing_from_the_engine_still_sends_with_its_slot_dark()
    {
        var (writer, aio, pipe, settings, engine) = WriterWithFans();
        settings.Devices.HydroShift2Lighting = new HydroShift2LightingSettings { Mode = HydroShift2LightingSettings.CanvasMode };
        engine.UpdateDevices(new[] { new Nexus.Service.Lighting.Engine.DeviceFrame(0, Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId, 24, 0, 0, 10, 10, 0) });

        writer.RunTick();
        aio.Tick(20_000);

        var frame = FirstFrame(Assert.Single(Uploads(pipe)));
        Assert.All(frame[(24 * 3)..], v => Assert.Equal(0, v));
    }

    [Fact]
    public void An_upload_the_encoder_refuses_is_dropped_without_a_hold_on_the_next_one()
    {
        var (aio, pipe) = Attached();
        var random = new Random(5);
        var tooBig = new byte[160 * 96 * 3];
        random.NextBytes(tooBig);
        aio.SetRingAnimation(tooBig, 160, 100);

        aio.Tick(10_000);
        aio.Tick(60_000);

        Assert.Empty(Uploads(pipe));
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(62_000);
        Assert.Single(Uploads(pipe));
    }

    [Fact]
    public void Without_a_fan_reporting_the_ring_upload_stays_ring_only()
    {
        var (aio, _) = Attached();

        aio.Tick(10_000);

        Assert.Equal(-1, aio.HighestFanSlot());
        Assert.Equal(HydroShift2Protocol.RingLedCount, HydroShift2Protocol.UploadLedCount(aio.HighestFanSlot()));
    }

    [Fact]
    public void A_ring_and_fan_frame_goes_out_as_one_upload_with_every_led_counted()
    {
        var (aio, pipe) = Attached();
        var frame = new byte[HydroShift2Protocol.UploadLedCount(0) * 3];
        for (int i = HydroShift2Protocol.RingLedCount * 3; i < frame.Length; i += 3)
        {
            frame[i] = 0xEC;
            frame[i + 1] = 0x08;
            frame[i + 2] = 0x0C;
        }

        aio.SetRing(frame);
        aio.Tick(10_000);

        var upload = Assert.Single(pipe.Writes, w => Decrypt(w)[0] == HydroShift2Protocol.CommandPushRgb);
        var payload = upload.AsSpan(512).ToArray();
        Assert.Equal(HydroShift2Protocol.UploadLedCount(2), payload[^1]);
        Assert.Equal(HydroShift2Aio.ExpandStill(frame), TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data);
    }

    [Fact]
    public void A_driven_pump_is_resent_on_the_firmware_cadence_and_stops_on_release()
    {
        var (aio, pipe) = Attached();
        aio.SetPumpDuty(50);

        aio.Tick(10_000);
        aio.Tick(12_000);
        Assert.Single(pipe.SyncPumpFans);
        Assert.Equal(HydroShift2Protocol.PumpTimer(2400), pipe.SyncPumpFans[0].Timer);
        Assert.Equal(new byte[] { 80, 80, 80 }, pipe.SyncPumpFans[0].Fans);

        aio.Tick(13_700);
        Assert.Equal(2, pipe.SyncPumpFans.Count);

        aio.SetPumpDuty(null);
        aio.Tick(20_000);
        aio.Tick(30_000);
        Assert.Equal(3, pipe.SyncPumpFans.Count);
        Assert.Equal(HydroShift2Protocol.PumpTimer(2080), pipe.SyncPumpFans[2].Timer);
        Assert.Equal(new byte[] { 80, 80, 80 }, pipe.SyncPumpFans[2].Fans);
    }

    [Fact]
    public void A_driven_round_head_pump_uses_its_own_range_and_table()
    {
        var (aio, pipe) = Attached(productId: HydroShift2Protocol.ProductIdCircle);
        aio.SetPumpDuty(100);

        aio.Tick(10_000);

        Assert.Equal(HydroShift2Protocol.PumpTimer(2500, round: true), Assert.Single(pipe.SyncPumpFans).Timer);
    }

    [Fact]
    public void A_fan_left_at_zero_is_handed_back_and_reports_what_was_sent()
    {
        var (aio, pipe) = Attached();
        aio.SetFanDuty(0, 0);
        aio.Tick(10_000);
        Assert.Equal(0, aio.SentFanDuty(0));
        Assert.Equal(31, aio.SentFanDuty(1));

        aio.SetFanDuty(0, null);
        aio.Tick(10_250);

        Assert.Equal(new byte[] { 80, 80, 80 }, pipe.SyncPumpFans[^1].Fans);
        Assert.Equal(31, aio.SentFanDuty(0));
    }

    [Fact]
    public void A_new_duty_goes_out_on_the_next_tick()
    {
        var (aio, pipe) = Attached();
        aio.SetFanDuty(1, 100);
        aio.Tick(10_000);

        aio.SetFanDuty(1, 0);
        aio.Tick(10_250);

        Assert.Equal(2, pipe.SyncPumpFans.Count);
        Assert.Equal(new byte[] { 80, 0, 80 }, pipe.SyncPumpFans[1].Fans);
    }

    [Fact]
    public void Ring_uploads_only_changes_and_no_faster_than_the_vendor_half_second()
    {
        var (aio, pipe) = Attached();
        var red = Solid(255, 0, 0);

        aio.SetRing(red);
        aio.Tick(10_000);
        aio.SetRing(red);
        aio.Tick(10_250);
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_499);
        Assert.Equal(1, Pushes(pipe));

        aio.Tick(10_500);
        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(new[] { (byte)255, (byte)0 }, new[] { FirstFrame(Uploads(pipe)[0])[0], FirstFrame(Uploads(pipe)[0])[1] });
        Assert.Equal(new[] { (byte)0, (byte)255 }, new[] { FirstFrame(Uploads(pipe)[1])[0], FirstFrame(Uploads(pipe)[1])[1] });
    }

    [Fact]
    public void An_upload_that_follows_a_live_source_keeps_the_two_second_gap()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);

        aio.SetRingAnimation(Solid(1, 0, 0), 1, 1, userChange: false);
        aio.Tick(10_000);
        aio.SetRingAnimation(Solid(2, 0, 0), 1, 1, userChange: false);
        aio.Tick(11_999);
        Assert.Equal(1, Pushes(pipe));

        aio.Tick(12_000);
        Assert.Equal(2, Pushes(pipe));
    }

    private static int Pushes(FirmwarePipe pipe) => pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb);

    [Fact]
    public void Only_this_units_wireless_binding_takes_it_over()
    {
        var (aio, _) = Attached(mac => mac is null || mac == "AABBCCDDEEFF");
        aio.Tick(10_000);

        Assert.True(aio.IsAvailable);
    }

    [Fact]
    public void An_unanswered_ring_upload_is_tried_again_with_a_growing_backoff()
    {
        var (aio, pipe) = Attached();
        pipe.Silent = true;
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        aio.Tick(14_750);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        aio.Tick(15_000);
        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        pipe.Silent = false;
        aio.Tick(24_750);
        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
        aio.Tick(25_000);
        Assert.Equal(3, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        // An answered upload resets the backoff to its first step.
        pipe.Silent = true;
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(27_000);
        aio.Tick(31_750);
        Assert.Equal(4, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
        aio.Tick(32_000);
        Assert.Equal(5, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_changed_ring_upload_is_not_held_back_by_the_backoff_of_an_unanswered_one()
    {
        var (aio, pipe) = Attached();
        pipe.Silent = true;
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        aio.Tick(15_000);
        aio.Tick(25_000);
        Assert.Equal(3, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        pipe.Silent = false;
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(27_000);

        Assert.Equal(4, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_stream_of_changed_ring_uploads_against_a_silent_pipe_still_backs_off()
    {
        var (aio, pipe) = Attached();
        pipe.Silent = true;
        for (int t = 10_000, i = 0; t <= 70_000; t += 250, i++)
        {
            aio.SetRing(Solid((byte)(i % 250), 1, 2));
            aio.Tick(t);
        }

        Assert.InRange(pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb), 3, 8);
    }

    [Fact]
    public void Ring_retries_stop_growing_at_the_cap()
    {
        var (aio, pipe) = Attached();
        pipe.Silent = true;
        aio.SetRing(Solid(255, 0, 0));
        foreach (var t in new[] { 10_000, 15_000, 25_000, 45_000, 85_000, 124_750 })
        {
            aio.Tick(t);
        }
        Assert.Equal(5, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        aio.Tick(125_000);
        Assert.Equal(6, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_usb_reconnect_after_the_dongle_had_the_unit_uploads_without_a_hold()
    {
        var owned = true;
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(new FirmwarePipe(), null));
        var aio = new HydroShift2Aio(hub, driver, _ => owned);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        hub.Detach();
        aio.Tick(11_000);

        owned = false;
        var pipe = new FirmwarePipe();
        Assert.True(hub.Attach(pipe, null));
        aio.Tick(12_000);

        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    private static (HydroShift2Aio Aio, FirmwarePipe Pipe) AttachedWith(Func<long> mark, Func<long, bool> settledSince)
    {
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        var pipe = new FirmwarePipe();
        Assert.True(hub.Attach(pipe, null));
        return (new HydroShift2Aio(hub, driver, _ => false, ownershipMark: mark, ownershipSettledSince: settledSince), pipe);
    }

    [Fact]
    public void No_ring_goes_out_before_the_dongle_has_reported_but_the_pump_is_never_held()
    {
        var (aio, pipe) = AttachedWith(() => 0, _ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.SetPumpDuty(60);

        aio.Tick(10_000);
        aio.Tick(12_000);
        aio.Tick(10_000 + HydroShift2Aio.OwnershipWaitMaxMs - 1);

        Assert.DoesNotContain(HydroShift2Protocol.CommandPushRgb, pipe.Commands);
        Assert.Contains(HydroShift2Protocol.CommandSyncPumpFan, pipe.Commands);
    }

    [Fact]
    public void A_wired_unit_gets_its_ring_once_ownership_is_settled()
    {
        var settled = false;
        var (aio, pipe) = AttachedWith(() => 0, _ => settled);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        settled = true;

        aio.Tick(10_250);

        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_dongle_that_never_settles_cannot_hold_a_wired_ring_back_for_good()
    {
        var (aio, pipe) = AttachedWith(() => 0, _ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);

        aio.Tick(10_000 + HydroShift2Aio.OwnershipWaitMaxMs);

        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_unit_that_attaches_late_waits_for_a_confirm_window_after_its_own_attach()
    {
        long polls = 100;
        var (aio, pipe) = AttachedWith(() => polls, mark => polls - mark >= 10);
        aio.SetRing(Solid(255, 0, 0));

        aio.Tick(10_000);
        polls = 109;
        aio.Tick(10_250);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushRgb, pipe.Commands);

        polls = 110;
        aio.Tick(10_500);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_driven_pump_keeps_being_resent_while_ownership_is_unsettled()
    {
        var (aio, pipe) = AttachedWith(() => 0, _ => false);
        aio.SetPumpDuty(60);
        aio.Tick(10_000);
        aio.Tick(10_000 + 4_000);
        aio.Tick(10_000 + 8_000);

        Assert.Equal(3, pipe.SyncPumpFans.Count);
    }

    [Fact]
    public void The_ring_is_reuploaded_once_the_firmware_has_left_the_wireless_link()
    {
        var owned = false;
        var (aio, pipe) = Attached(_ => owned);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_000);
        owned = true;
        aio.Tick(12_000);
        owned = false;

        aio.Tick(14_000);
        aio.Tick(33_750);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));

        aio.Tick(34_000);
        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushRgb));
    }

    [Fact]
    public void A_wirelessly_bound_aio_is_left_to_the_dongle()
    {
        var (aio, pipe) = Attached(_ => true);
        aio.SetPumpDuty(100);
        aio.SetRing(Solid(255, 0, 0));

        aio.Tick(10_000);

        Assert.False(aio.IsAvailable);
        Assert.DoesNotContain(HydroShift2Protocol.CommandSyncPumpFan, pipe.Commands);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushRgb, pipe.Commands);
        Assert.Empty(new HydroShift2CoolingProvider(aio).GetFanChannels());
    }

    [Fact]
    public void Cooling_exposes_the_pump_and_the_coolant_probe()
    {
        var (aio, _) = Attached();
        aio.Tick(10_000);
        var cooling = new HydroShift2CoolingProvider(aio);

        var pump = Assert.Single(cooling.GetFanChannels());
        Assert.Equal(FanKinds.Pump, pump.Kind);
        Assert.Equal(2638, pump.Rpm);
        Assert.Equal(FanModes.Auto, pump.Mode);
        var coolant = Assert.Single(cooling.GetTemperatureSources());
        Assert.Equal(32f, coolant.Value);

        cooling.SetFanSpeed(pump.Id, 75);
        Assert.Equal(75, aio.PumpDuty);
        Assert.Equal(HydroShift2Protocol.PumpDutyFloor, cooling.SetFanSpeed(pump.Id, 0));
        Assert.Equal(HydroShift2Protocol.PumpDutyFloor, aio.PumpDuty);
        cooling.ReleaseAll();
        Assert.Null(aio.PumpDuty);
    }

    [Fact]
    public void Each_usb_connect_and_change_of_screen_owner_is_reported_from_a_fresh_reading()
    {
        var widgets = false;
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(new FirmwarePipe(), null));
        var aio = new HydroShift2Aio(hub, driver, _ => true, _ => widgets);
        var owners = new List<(string Mac, bool Own)>();
        aio.ScreenOwnerChanged += (mac, own) => owners.Add((mac, own));

        aio.Tick(1_000);
        aio.Tick(1_250);
        Assert.True(aio.ShowsOwnScreen);
        Assert.Equal(new[] { ("5ED6D8E566E1", true) }, owners);

        widgets = true;
        aio.Tick(1_500);
        Assert.Equal(("5ED6D8E566E1", false), owners[^1]);

        hub.Detach();
        aio.Tick(2_000);
        Assert.Null(aio.Params);
        Assert.True(hub.Attach(new FirmwarePipe(), null));
        aio.Tick(2_250);
        Assert.Equal(3, owners.Count);
    }

    [Fact]
    public void Nexus_widgets_keep_the_glass_unless_the_dongle_owns_a_unit_set_to_its_own_screen()
    {
        var (widgets, _) = Attached(_ => true);
        widgets.Tick(1_000);
        Assert.False(widgets.ShowsOwnScreen);

        var (usbOnly, _) = Attached(_ => false, _ => false);
        usbOnly.Tick(1_000);
        Assert.False(usbOnly.ShowsOwnScreen);
    }

    [Fact]
    public void Nexus_widgets_wipe_the_firmware_screen_when_they_take_the_glass_back_or_after_a_switch()
    {
        var widgets = false;
        var (aio, pipe) = Attached(_ => true, _ => widgets);
        aio.Tick(1_000);
        aio.ClearScreenOverlay();
        aio.Tick(1_250);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushPng, pipe.Commands);

        widgets = true;
        aio.Tick(1_500);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));

        aio.ClearScreenOverlay();
        aio.Tick(1_750);
        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void The_overlay_is_wiped_again_once_after_the_first_reading_for_a_cold_boot()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.Tick(1_000);
        aio.Tick(1_000 + HydroShift2Aio.ConnectRewipeMs - 1);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushPng, pipe.Commands);

        aio.Tick(1_000 + HydroShift2Aio.ConnectRewipeMs);
        aio.Tick(30_000);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void A_resume_wipes_the_overlay_again_once_the_display_settles()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.Tick(1_000);
        aio.Tick(30_000);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));

        aio.OnSystemResumed();
        aio.Tick(40_000);
        aio.Tick(40_000 + HydroShift2Aio.ResumeRewipeMs - 1);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));

        aio.Tick(40_000 + HydroShift2Aio.ResumeRewipeMs);
        aio.Tick(100_000);
        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void A_resume_forces_the_unchanged_ring_to_be_uploaded_again_once_the_display_settles()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(1_000);
        aio.Tick(30_000);
        // The upload and its repeat.
        Assert.Equal(2, Pushes(pipe));

        aio.OnSystemResumed();
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(40_000);
        aio.Tick(40_000 + HydroShift2Aio.ResumeRewipeMs - 1);
        Assert.Equal(2, Pushes(pipe));

        aio.Tick(40_000 + HydroShift2Aio.ResumeRewipeMs);
        aio.Tick(100_000);
        Assert.Equal(4, Pushes(pipe));
    }

    [Fact]
    public void A_resume_ring_upload_waits_for_an_unanswered_wipe_to_be_answered()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(1_000);
        aio.Tick(30_000);
        aio.OnSystemResumed();
        aio.Tick(40_000);

        pipe.Silent = true;
        var t = 40_000 + HydroShift2Aio.ResumeRewipeMs;
        aio.Tick(t);
        aio.Tick(t + HydroShift2Aio.RewipeRetryMs);
        Assert.Equal(2, Pushes(pipe));

        pipe.Silent = false;
        aio.Tick(t + 2 * HydroShift2Aio.RewipeRetryMs);
        Assert.Equal(3, Pushes(pipe));
    }

    [Fact]
    public void A_resume_ring_upload_is_spaced_past_the_last_unanswered_wipe()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(1_000);
        aio.Tick(30_000);
        aio.OnSystemResumed();
        aio.Tick(40_000);

        pipe.Silent = true;
        var t = 40_000 + HydroShift2Aio.ResumeRewipeMs;
        for (var i = 0; i <= HydroShift2Aio.RewipeRetries; i++)
        {
            aio.Tick(t);
            t += HydroShift2Aio.RewipeRetryMs;
        }
        Assert.Equal(2, Pushes(pipe));

        aio.Tick(t);
        Assert.Equal(3, Pushes(pipe));
    }

    [Fact]
    public void A_resume_while_the_unit_is_disconnected_is_covered_by_the_connect_wipe_after_reconnect()
    {
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(new FirmwarePipe(), null));
        var aio = new HydroShift2Aio(hub, driver, _ => false);
        aio.Tick(1_000);
        hub.Detach();
        aio.OnSystemResumed();
        aio.Tick(2_000);

        var pipe = new FirmwarePipe();
        Assert.True(hub.Attach(pipe, null));
        aio.Tick(3_000);
        var before = pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng);
        aio.Tick(3_000 + HydroShift2Aio.ConnectRewipeMs - 1);
        Assert.Equal(before, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));

        aio.Tick(3_000 + HydroShift2Aio.ConnectRewipeMs);
        Assert.Equal(before + 1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void An_unanswered_scheduled_wipe_is_retried_a_bounded_number_of_times()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.Tick(1_000);
        pipe.Silent = true;
        var t = 1_000 + HydroShift2Aio.ConnectRewipeMs;
        for (var i = 0; i <= HydroShift2Aio.RewipeRetries + 2; i++)
        {
            aio.Tick(t);
            t += HydroShift2Aio.RewipeRetryMs;
        }

        Assert.Equal(1 + HydroShift2Aio.RewipeRetries, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void A_retried_wipe_stops_once_it_is_answered()
    {
        var (aio, pipe) = Attached(_ => false);
        aio.Tick(1_000);
        pipe.Silent = true;
        var t = 1_000 + HydroShift2Aio.ConnectRewipeMs;
        aio.Tick(t);
        pipe.Silent = false;
        aio.Tick(t + HydroShift2Aio.RewipeRetryMs);
        aio.Tick(t + 10 * HydroShift2Aio.RewipeRetryMs);

        Assert.Equal(2, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void The_cold_boot_wipe_is_skipped_while_the_unit_shows_its_own_screen()
    {
        var (aio, pipe) = Attached(_ => true, _ => false);
        aio.Tick(1_000);
        aio.Tick(30_000);

        Assert.DoesNotContain(HydroShift2Protocol.CommandPushPng, pipe.Commands);
    }

    [Fact]
    public void A_switch_acknowledged_before_the_first_reading_is_wiped_once_the_unit_is_read()
    {
        var (aio, pipe) = Attached(_ => true);
        aio.ClearScreenOverlay();
        aio.Tick(500);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushPng, pipe.Commands);

        aio.Tick(1_000);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void A_wake_wipe_waits_out_its_settle_then_pushes_once()
    {
        var (aio, pipe) = Attached();
        var start = Environment.TickCount64;
        aio.Tick(start);
        aio.ClearScreenOverlay(HydroShift2Aio.WakeOverlaySettleMs);

        aio.Tick(start + HydroShift2Aio.WakeOverlaySettleMs - 500);
        Assert.DoesNotContain(HydroShift2Protocol.CommandPushPng, pipe.Commands);

        aio.Tick(start + HydroShift2Aio.WakeOverlaySettleMs + 1_000);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));

        aio.Tick(start + HydroShift2Aio.WakeOverlaySettleMs + 2_000);
        Assert.Equal(1, pipe.Commands.Count(c => c == HydroShift2Protocol.CommandPushPng));
    }

    // ── switch E: LCD pacing around ring uploads ──

    private sealed class LcdRig
    {
        public long Now = 1_000;
        public readonly List<(long At, byte Command)> Events = new();
        public readonly List<long> Sleeps = new();
        public readonly HydroShift2LcdDriver Driver = new();
        public readonly BulkPanelHub Hub;
        public readonly FirmwarePipe Pipe = new();
        public readonly HydroShift2Aio Aio;

        public LcdRig(bool pacing)
        {
            Hub = new BulkPanelHub(Driver);
            Assert.True(Hub.Attach(Pipe, null));
            Pipe.Writes.Clear();
            Driver.Pacer = new HydroShift2LcdPacer(() => Now);
            Driver.SwitchSource = () => new HydroShift2Switches(false, false, false, false, pacing);
            Driver.Sleep = ms =>
            {
                Sleeps.Add(ms);
                Now += ms;
            };
            // A frame takes 12 ms to answer and a ring upload 155 ms, as the vendor's capture shows.
            Pipe.OnWrite = command =>
            {
                Events.Add((Now, command));
                Now += command == HydroShift2Protocol.CommandPushRgb ? 155 : command == HydroShift2Protocol.CommandPushJpeg ? 12 : 0;
            };
            Aio = new HydroShift2Aio(Hub, Driver, _ => false) { Switches = new HydroShift2Switches(false, false, false, false, pacing), TickClock = () => Now };
            Aio.RepeatLog = _ => { };
            Aio.UploadLog = _ => { };
        }

        public void Frame() => Assert.True(Hub.SendFrame(new byte[480 * 480 * 4]));
    }

    [Fact]
    public void Switch_F_sends_no_LCD_frames_while_ring_uploads_still_go_out_and_frames_resume_when_it_turns_off()
    {
        var rig = new LcdRig(false);
        var logs = new List<string>();
        rig.Driver.Log = logs.Add;
        var off = new HydroShift2Switches(false, false, false, false, false, true);
        rig.Driver.SwitchSource = () => off;

        rig.Frame();
        rig.Frame();
        Assert.Empty(rig.Events);

        Assert.True(rig.Hub.Exchange(pipe => rig.Driver.PushRing(pipe, Solid(255, 0, 0), 1, 1, switches: off), false));
        Assert.Contains(rig.Events, e => e.Command == HydroShift2Protocol.CommandPushRgb);
        Assert.DoesNotContain(rig.Events, e => e.Command == HydroShift2Protocol.CommandPushJpeg);
        Assert.Single(logs, l => l.Contains("stopped by switch F"));

        rig.Driver.SwitchSource = () => default;
        rig.Frame();
        rig.Frame();
        Assert.Equal(2, rig.Events.Count(e => e.Command == HydroShift2Protocol.CommandPushJpeg));
        Assert.Single(logs, l => l.Contains("resumed by switch F"));
        Assert.Equal(2, logs.Count);
    }

    [Fact]
    public void Turning_F_off_arms_the_overlay_wipe_once()
    {
        var rig = new LcdRig(false);
        rig.Driver.Log = _ => { };
        rig.Aio.Tick(rig.Now);
        rig.Driver.SwitchSource = () => new HydroShift2Switches(false, false, false, false, false, true);
        rig.Frame();
        rig.Aio.Tick(rig.Now + 100);
        Assert.DoesNotContain(rig.Events, e => e.Command == HydroShift2Protocol.CommandPushPng);

        rig.Driver.SwitchSource = () => default;
        rig.Frame();
        rig.Aio.Tick(rig.Now + 200);
        Assert.Equal(1, rig.Events.Count(e => e.Command == HydroShift2Protocol.CommandPushPng));

        rig.Frame();
        rig.Aio.Tick(rig.Now + 300);
        Assert.Equal(1, rig.Events.Count(e => e.Command == HydroShift2Protocol.CommandPushPng));
    }

    [Fact]
    public void Switch_F_skips_the_pacing_wait_even_with_E_on()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Sleeps.Clear();
        rig.Driver.Log = _ => { };
        rig.Driver.SwitchSource = () => new HydroShift2Switches(false, false, false, false, true, true);

        rig.Frame();

        Assert.Empty(rig.Sleeps);
        Assert.Equal(0, rig.Driver.TakePacedMs());
    }

    [Fact]
    public void A_ring_upload_paces_by_the_switches_it_was_encoded_with_not_a_second_read_of_the_source()
    {
        var on = new HydroShift2Switches(false, false, false, false, true);
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Sleeps.Clear();
        rig.Driver.SwitchSource = () => default;

        Assert.True(rig.Hub.Exchange(pipe => rig.Driver.PushRing(pipe, Solid(255, 0, 0), 1, 1, switches: on), false));

        Assert.Single(rig.Sleeps);
        Assert.True(rig.Driver.LastRingLcdWaitedMs > 0);
    }

    [Fact]
    public void A_ring_upload_encoded_with_E_off_does_not_pace_even_if_the_source_has_E_on()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Sleeps.Clear();

        Assert.True(rig.Hub.Exchange(pipe => rig.Driver.PushRing(pipe, Solid(255, 0, 0), 1, 1, switches: default(HydroShift2Switches)), false));

        Assert.Empty(rig.Sleeps);
        Assert.Equal(0, rig.Driver.LastRingLcdWaitedMs);
    }

    [Fact]
    public void With_E_off_frames_and_ring_uploads_go_out_exactly_when_asked_with_no_waits()
    {
        var rig = new LcdRig(false);
        rig.Frame();
        rig.Frame();
        rig.Aio.SetRing(Solid(255, 0, 0));
        rig.Aio.Tick(rig.Now);
        rig.Frame();

        Assert.Empty(rig.Sleeps);
        Assert.Equal(0, rig.Driver.TakePacedMs());
        Assert.Equal(new (long, byte)[]
        {
            (1_000, HydroShift2Protocol.CommandPushJpeg),
            (1_012, HydroShift2Protocol.CommandPushJpeg),
            (1_024, HydroShift2Protocol.CommandGetParams),
            (1_024, HydroShift2Protocol.CommandPushRgb),
            (1_179, HydroShift2Protocol.CommandPushJpeg),
        }, rig.Events.ToArray());
    }

    [Fact]
    public void With_E_the_frame_rate_is_capped_at_the_vendors_spacing()
    {
        var rig = new LcdRig(true);
        for (var i = 0; i < 4; i++)
        {
            rig.Frame();
        }

        var starts = rig.Events.Select(e => e.At).ToArray();
        Assert.Equal(new long[] { 1_000, 1_063, 1_126, 1_189 }, starts);
        Assert.Equal(new long[] { 51, 51, 51 }, rig.Sleeps.ToArray());
        Assert.Equal(153, rig.Driver.TakePacedMs());
        Assert.Equal(0, rig.Driver.TakePacedMs());
    }

    [Fact]
    public void With_E_a_ring_upload_leaves_a_lead_after_the_last_frame_and_the_next_frame_waits_out_the_trail()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Aio.SetRing(Solid(255, 0, 0));
        rig.Aio.Tick(rig.Now);
        var ring = rig.Events.Single(e => e.Command == HydroShift2Protocol.CommandPushRgb);
        // The frame ended at 1012 and the upload starts 16 ms later.
        Assert.Equal(1_028, ring.At);
        Assert.Equal(HydroShift2LcdPacer.RingLeadMs, rig.Sleeps.Single());

        rig.Frame();

        var next = rig.Events[^1];
        Assert.Equal(HydroShift2Protocol.CommandPushJpeg, next.Command);
        // The upload was answered at 1183; the frame goes out 10 ms after.
        Assert.Equal(1_193, next.At);
        Assert.Equal(HydroShift2LcdPacer.RingTrailMs, rig.Sleeps[^1]);
    }

    [Fact]
    public void With_E_a_ring_upload_that_follows_a_quiet_stream_does_not_wait_at_all()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Now += 500;
        rig.Aio.SetRing(Solid(0, 255, 0));
        rig.Aio.Tick(rig.Now);

        Assert.Empty(rig.Sleeps);
    }

    [Fact]
    public void With_E_a_repeat_and_a_loop_upload_get_the_same_lead_and_trail_as_a_still()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        rig.Aio.SetRing(Solid(255, 0, 0));
        rig.Aio.Tick(rig.Now);
        rig.Sleeps.Clear();

        // The repeat of the still, with a frame right before it.
        rig.Now += 600;
        rig.Frame();
        rig.Aio.Tick(rig.Now);
        Assert.Equal(2, rig.Events.Count(e => e.Command == HydroShift2Protocol.CommandPushRgb));
        Assert.Equal(new long[] { HydroShift2LcdPacer.RingLeadMs }, rig.Sleeps.ToArray());

        // A loop right after a frame.
        rig.Now += 800;
        rig.Frame();
        rig.Aio.SetRingAnimation(Frames(4, 7), 4, 8);
        rig.Aio.Tick(rig.Now);
        var loop = rig.Events.Last(e => e.Command == HydroShift2Protocol.CommandPushRgb);
        var frame = rig.Events.Last(e => e.Command == HydroShift2Protocol.CommandPushJpeg);
        Assert.Equal(HydroShift2LcdPacer.RingLeadMs + 12, loop.At - frame.At);
    }

    [Fact]
    public void With_E_a_frame_waits_for_the_spacing_outside_the_hub_lock_so_exchanges_are_not_held_up()
    {
        var rig = new LcdRig(true);
        rig.Frame();
        var exchangeRan = false;
        rig.Driver.Sleep = ms =>
        {
            rig.Now += ms;
            exchangeRan = Task.Run(() => rig.Hub.Exchange(_ => true, false)).Wait(TimeSpan.FromSeconds(5));
        };

        rig.Frame();

        Assert.True(exchangeRan);
    }

    [Fact]
    public void The_ring_upload_bytes_are_the_same_with_E_on_and_off()
    {
        byte[] Body(bool pacing)
        {
            var rig = new LcdRig(pacing);
            rig.Frame();
            rig.Aio.SetRing(Solid(12, 34, 56));
            rig.Aio.Tick(rig.Now);
            return Uploads(rig.Pipe)[0][512..];
        }

        Assert.Equal(Body(false), Body(true));
    }

    [Theory]
    [InlineData(false, "lcd idle before 0 ms, waited 0 ms")]
    [InlineData(true, "lcd idle before 16 ms, waited 16 ms")]
    public void The_upload_line_names_where_it_sat_in_the_lcd_stream_and_when_it_ended(bool pacing, string expected)
    {
        var rig = new LcdRig(pacing);
        var lines = new List<string>();
        rig.Aio.UploadLog = lines.Add;
        rig.Frame();
        rig.Aio.SetRing(Solid(255, 0, 0));

        rig.Aio.Tick(rig.Now);

        var line = Assert.Single(lines);
        Assert.Contains(expected, line);
        Assert.Matches(@", ended \d\d:\d\d:\d\d\.\d{3}Z, lcd idle", line);
    }

    private static byte[] Frames(int count, byte seed)
    {
        var rgb = new byte[count * HydroShift2Protocol.RingLedCount * 3];
        for (var i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)(seed + (i / (HydroShift2Protocol.RingLedCount * 3) * 40) + (i % 7));
        }
        return rgb;
    }

    private static (HydroShift2Aio Aio, FirmwarePipe Pipe) Attached(
        Func<string?, bool>? wirelessOwns = null, Func<string, bool>? nexusWidgets = null,
        int productId = HydroShift2Protocol.ProductIdSquare)
    {
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        var pipe = new FirmwarePipe { ProductId = productId };
        Assert.True(hub.Attach(pipe, null));
        pipe.Writes.Clear();
        return (new HydroShift2Aio(hub, driver, wirelessOwns ?? (_ => false), nexusWidgets), pipe);
    }

    private static byte[] Solid(byte r, byte g, byte b)
    {
        var rgb = new byte[HydroShift2Protocol.RingLedCount * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = r;
            rgb[i + 1] = g;
            rgb[i + 2] = b;
        }
        return rgb;
    }

    private static byte[] Reply(string hex)
    {
        var reply = new byte[512];
        Convert.FromHexString(hex).CopyTo(reply, 0);
        return reply;
    }

    private static byte[] Decrypt(byte[] packet)
    {
#pragma warning disable CA5351 // Device firmware's cipher.
        using var des = DES.Create();
#pragma warning restore CA5351
        des.Key = "slv3tuzx"u8.ToArray();
        des.IV = des.Key;
        des.Mode = CipherMode.CBC;
        des.Padding = PaddingMode.PKCS7;
        using var decryptor = des.CreateDecryptor();
        return decryptor.TransformFinalBlock(packet, 0, 504);
    }

    /// <summary>Stands in for the panel: answers every command with a reply echoing it.</summary>
    // ── reply status, repeat, brightness (alpha 5) ──

    private static byte[] LoopOf(int frames, int shift = 0) =>
        Enumerable.Range(0, frames).SelectMany(f => Solid((byte)(((f + shift) * 10) + 10), 0, 0)).ToArray();

    private static List<byte[]> Payloads(FirmwarePipe pipe) => Uploads(pipe).Select(u => u.AsSpan(512).ToArray()).ToList();

    [Fact]
    public void A_reply_without_the_vendor_acknowledgement_is_refused_logged_with_its_bytes_and_backed_off()
    {
        var (aio, pipe) = Attached();
        var warns = new List<string>();
        var lines = new List<string>();
        aio.WarnLog = warns.Add;
        aio.UploadLog = lines.Add;
        pipe.RingStatusHex = "00AABBCCDD";
        aio.Tick(10_000);

        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        Assert.Equal(1, Pushes(pipe));
        Assert.Empty(lines);
        var warn = Assert.Single(warns);
        Assert.Contains("refused with reply status 00 AA BB CC DD", warn);

        // The retry is the same upload, spaced by the backoff and not before it.
        aio.Tick(10_100 + 4_900);
        Assert.Equal(1, Pushes(pipe));
        aio.Tick(10_100 + 5_000);
        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(2, warns.Count);
        Assert.Equal(Payloads(pipe)[0], Payloads(pipe)[1]);
    }

    [Fact]
    public void A_unit_that_keeps_refusing_is_retried_on_a_growing_backoff_that_stops_growing_at_the_cap()
    {
        var (aio, pipe) = Attached();
        aio.WarnLog = _ => { };
        pipe.RingStatusHex = "00";
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));

        var times = new List<long>();
        var seen = 0;
        for (var t = 10_100L; t < 10_100 + 600_000; t += 100)
        {
            aio.Tick(t);
            if (Pushes(pipe) != seen)
            {
                seen = Pushes(pipe);
                times.Add(t);
            }
        }

        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
        Assert.Equal(new long[] { 5_000, 10_000, 20_000, 40_000 }, gaps.Take(4));
        Assert.All(gaps.Skip(4), g => Assert.Equal(40_000, g));
        Assert.InRange(times.Count, 10, 20);
    }

    [Fact]
    public void An_upload_that_is_acknowledged_again_after_a_refusal_is_logged_with_the_acknowledgement()
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.WarnLog = _ => { };
        pipe.RingStatusHex = "00";
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        pipe.RingStatusHex = "C8";
        aio.Tick(15_100);

        var line = Assert.Single(lines);
        Assert.Contains("reply C8 00 00 00 00, first LED ring #FF0000", line);
    }

    [Fact]
    public void The_upload_line_names_the_reply_bytes_only_when_there_was_a_reply()
    {
        var frame = new byte[24 * 3];
        Assert.Contains("12 ms, reply C8 38 2D 5B 09, first LED", HydroShift2Aio.DescribeUpload(frame, 1, 24, 100, 12, 7, new byte[] { 0xC8, 0x38, 0x2D, 0x5B, 0x09 }));
        Assert.DoesNotContain("reply", HydroShift2Aio.DescribeUpload(frame, 1, 24, 100, 12, 7));
        Assert.StartsWith("ring upload repeated and answered:", HydroShift2Aio.DescribeUpload(frame, 1, 24, 100, 12, 7, null, repeat: true));
    }

    [Fact]
    public void A_changed_upload_is_sent_once_more_identically_half_a_second_later_and_never_again()
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        var repeats = new List<string>();
        aio.UploadLog = lines.Add;
        aio.RepeatLog = repeats.Add;
        aio.Tick(10_000);

        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.Tick(10_599);
        Assert.Equal(1, Pushes(pipe));
        aio.Tick(10_600);

        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(Payloads(pipe)[0], Payloads(pipe)[1]);
        Assert.Single(lines);
        Assert.Contains("repeated and answered", Assert.Single(repeats));

        // Dedupe still holds, and nothing else is sent however long it runs.
        Assert.False(aio.SetRingAnimation(Solid(255, 0, 0), 1, 1));
        Run(aio, 10_700, 120_000);
        Assert.Equal(2, Pushes(pipe));
    }

    [Fact]
    public void A_repeat_is_not_a_new_change_and_does_not_enter_a_stream_count()
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.RepeatLog = _ => { };
        aio.Tick(10_000);
        var now = Stream(aio, 10_000, 60_000, 700);
        var before = lines.Count;

        aio.SetRing(Solid(0, 200, 0));
        now = Run(aio, now, 3_000);

        Assert.Equal(before + 1, lines.Count);
        Assert.Contains("first LED ring #00C800", lines[^1]);
        // Every push is a logged line or counted as skipped, plus the one repeat of the pick: the repeat is in neither.
        var skipped = lines.Sum(l => System.Text.RegularExpressions.Regex.Match(l, @"(\d+) earlier stream uploads not logged") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0);
        Assert.Equal(Pushes(pipe), lines.Count + skipped + 1);
        Assert.Equal(2, Payloads(pipe).Count(p => p.AsSpan().SequenceEqual(Payloads(pipe)[^1])));
    }

    [Fact]
    public void With_still_spacing_a_distinct_still_waits_a_second_and_the_latest_pick_wins()
    {
        var (aio, pipe) = Attached();
        aio.Switches = new HydroShift2Switches(false, false, true);
        aio.RepeatLog = _ => { };
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_600);
        aio.SetRing(Solid(0, 0, 255));
        aio.Tick(11_000);

        Assert.Equal(1, Pushes(pipe));
        aio.Tick(11_100);
        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(255, FirstFrame(Uploads(pipe)[1])[2]);
    }

    [Fact]
    public void With_repeat_spacing_a_still_is_sent_again_one_and_two_seconds_after_its_send_started()
    {
        var (aio, pipe) = Attached();
        aio.Switches = new HydroShift2Switches(false, false, false, true, false);
        aio.RepeatLog = _ => { };
        aio.TickClock = () => 0;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        Assert.Equal(1, Pushes(pipe));
        Assert.Equal(1_000, aio.RepeatDueInMs(10_100, out _));

        aio.Tick(10_600);
        aio.Tick(11_000);
        Assert.Equal(1, Pushes(pipe));

        aio.Tick(11_100);
        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(1_000, aio.RepeatDueInMs(11_100, out _));

        aio.Tick(11_600);
        aio.Tick(12_000);
        Assert.Equal(2, Pushes(pipe));

        aio.Tick(12_100);
        Assert.Equal(3, Pushes(pipe));
        Assert.Null(aio.RepeatDueInMs(12_100, out _));

        aio.Tick(15_000);
        Assert.Equal(3, Pushes(pipe));
        var sent = Uploads(pipe);
        Assert.Equal(sent[0][512..], sent[1][512..]);
        Assert.Equal(sent[0][512..], sent[2][512..]);
    }

    [Fact]
    public void Repeat_spacing_counts_from_the_send_start_not_the_tick_start()
    {
        var (aio, pipe) = Attached();
        aio.Switches = new HydroShift2Switches(false, false, false, true, false);
        aio.RepeatLog = _ => { };
        aio.TickClock = () => 0;
        aio.Tick(10_000);
        var clock = new Queue<long>(new long[] { 0, 150, 300 });
        aio.TickClock = () => clock.Count > 0 ? clock.Dequeue() : 0;
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        Assert.Equal(1_150, aio.RepeatDueInMs(10_100, out var at));
        Assert.Equal(11_250, at);
        aio.Tick(11_100);
        Assert.Equal(1, Pushes(pipe));
        aio.Tick(11_250);
        Assert.Equal(2, Pushes(pipe));
    }

    [Fact]
    public void A_new_pick_cancels_the_pending_copies_of_the_old_one_under_repeat_spacing()
    {
        var (aio, pipe) = Attached();
        aio.Switches = new HydroShift2Switches(false, false, false, true, false);
        aio.RepeatLog = _ => { };
        aio.TickClock = () => 0;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_600);
        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(1_000, aio.RepeatDueInMs(10_600, out _));

        aio.Tick(11_100);
        Assert.Equal(2, Pushes(pipe));
        aio.Tick(11_600);
        aio.Tick(12_600);
        Assert.Equal(4, Pushes(pipe));
        var sent = Uploads(pipe);
        Assert.Equal(255, FirstFrame(sent[1])[1]);
        Assert.Equal(sent[1][512..], sent[2][512..]);
        Assert.Equal(sent[1][512..], sent[3][512..]);
    }

    [Fact]
    public void Without_repeat_spacing_the_still_repeat_keeps_the_half_second_rule()
    {
        var (aio, pipe) = Attached();
        aio.RepeatLog = _ => { };
        aio.TickClock = () => 0;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        Assert.Null(aio.RepeatDueInMs(10_100, out _));
        aio.Tick(10_500);
        Assert.Equal(1, Pushes(pipe));
        aio.Tick(10_600);
        Assert.Equal(2, Pushes(pipe));
        aio.Tick(12_100);
        Assert.Equal(2, Pushes(pipe));
    }

    [Fact]
    public void An_upload_log_line_carries_the_fingerprint_of_its_bytes_and_the_switch_state()
    {
        var (aio, _) = Attached();
        var lines = new List<string>();
        var repeats = new List<string>();
        aio.UploadLog = lines.Add;
        aio.RepeatLog = repeats.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.Tick(10_600);

        var line = Assert.Single(lines);
        Assert.Contains(", uz ", line);
        Assert.Contains("hdr 4096 maxdist ", line);
        Assert.Contains("frames 30 interval 100 raw ", line);
        Assert.EndsWith("switches A=off B=off C=off D=off E=off F=off", line);
        Assert.EndsWith("switches A=off B=off C=off D=off E=off F=off", Assert.Single(repeats));
    }

    [Fact]
    public void A_newer_change_goes_out_in_place_of_a_repeat_that_is_due()
    {
        var (aio, pipe) = Attached();
        var repeats = new List<string>();
        aio.RepeatLog = repeats.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_600);

        Assert.Equal(2, Pushes(pipe));
        Assert.Equal(0, FirstFrame(Uploads(pipe)[1])[0]);
        Assert.Empty(repeats);
        // The newer one is repeated in its turn.
        aio.Tick(11_100);
        Assert.Equal(3, Pushes(pipe));
        Assert.Equal(Payloads(pipe)[1], Payloads(pipe)[2]);
    }

    [Fact]
    public void A_repeat_nobody_answers_holds_later_uploads_to_the_backoff()
    {
        var (aio, pipe) = Attached();
        var warns = new List<string>();
        aio.WarnLog = warns.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);

        pipe.Silent = true;
        aio.Tick(10_600);
        Assert.Equal(2, Pushes(pipe));
        Assert.Contains("repeated ring upload unanswered", Assert.Single(warns));

        pipe.Silent = false;
        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(15_599);
        Assert.Equal(2, Pushes(pipe));
        aio.Tick(15_600);
        Assert.Equal(3, Pushes(pipe));
        // A failed repeat is not retried itself.
        Run(aio, 15_700, 3_000);
        Assert.Equal(4, Pushes(pipe));
    }

    [Fact]
    public void An_upload_that_follows_a_live_source_is_not_repeated()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);

        aio.SetRingAnimation(Solid(1, 0, 0), 1, 1, userChange: false);
        Run(aio, 10_000, 30_000);

        Assert.Equal(1, Pushes(pipe));
    }

    [Fact]
    public void A_wireless_takeover_cancels_the_repeat_and_the_handback_uploads_and_repeats_again()
    {
        var owned = false;
        var (aio, pipe) = Attached(_ => owned);
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        Assert.Equal(1, Pushes(pipe));

        owned = true;
        aio.Tick(10_300);
        aio.Tick(10_700);
        Assert.Equal(1, Pushes(pipe));

        owned = false;
        Run(aio, 11_000, 60_000);

        Assert.Equal(3, Pushes(pipe));
    }

    [Fact]
    public void A_loop_marked_to_keep_its_phase_starts_at_the_frame_the_previous_one_has_reached()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        aio.Tick(10_100);

        // 925 ms into a loop of 50 ms frames is mid frame 18, which is frame 2 of a four frame loop.
        aio.SetRingAnimation(LoopOf(4, shift: 1), 4, 80, keepPhase: true);
        aio.Tick(10_100 + 925);

        var next = DecodeUpload(Uploads(pipe)[1]);
        Assert.Equal(LoopOf(4, shift: 1).Skip(2 * 72).Concat(LoopOf(4, shift: 1).Take(2 * 72)).ToArray(), next.Frames);
    }

    [Fact]
    public void A_new_loop_not_marked_to_keep_its_phase_starts_at_its_first_frame()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        aio.Tick(10_100);

        aio.SetRingAnimation(LoopOf(4, shift: 1), 4, 80);
        aio.Tick(10_100 + 925);

        Assert.Equal(LoopOf(4, shift: 1), DecodeUpload(Uploads(pipe)[1]).Frames);
    }

    [Fact]
    public void A_loop_of_another_shape_is_never_rotated_against_the_previous_one()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        aio.Tick(10_100);

        aio.SetRingAnimation(LoopOf(5), 5, 80, keepPhase: true);
        aio.Tick(10_100 + 925);

        Assert.Equal(LoopOf(5), DecodeUpload(Uploads(pipe)[1]).Frames);
    }

    [Theory]
    [InlineData(0, 80, 4, 0)]
    [InlineData(49, 80, 4, 0)]
    [InlineData(50, 80, 4, 1)]
    [InlineData(925, 80, 4, 2)]
    [InlineData(200, 80, 4, 0)]
    [InlineData(-5, 80, 4, 0)]
    public void The_frame_a_loop_has_reached_follows_the_elapsed_time_modulo_its_period(long elapsed, byte interval, int count, int expected)
    {
        Assert.Equal(expected, HydroShift2Aio.LoopFrameAt(elapsed, interval, count));
    }

    [Fact]
    public void Rotating_a_loop_moves_whole_frames_and_keeps_their_order()
    {
        var rotated = HydroShift2Aio.RotateLoop(new byte[] { 1, 1, 2, 2, 3, 3 }, 3, 2, 1);

        Assert.Equal(new byte[] { 2, 2, 3, 3, 1, 1 }, rotated);
    }

    [Fact]
    public async Task With_brightness_settle_a_loop_is_rescaled_only_once_the_level_has_held_for_a_second()
    {
        using var rig = new LiveRig(this, rolling: true);
        rig.Writer.Switches = new HydroShift2Switches(false, true, false);
        await rig.Until(() => rig.Engine.CanRenderAhead(rig.Ids));
        rig.Writer.RunTick();
        rig.ClockMs += Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSettleMs + 1;
        await rig.PumpUntil(() => Pushes(rig.Pipe) > 0);
        var before = Pushes(rig.Pipe);

        rig.Settings.Lighting.GlobalBrightness = 0.5f;
        rig.Writer.RunTick();
        rig.ClockMs += 600;
        rig.Settings.Lighting.GlobalBrightness = 0.4f;
        rig.Writer.RunTick();
        rig.ClockMs += 999;
        rig.Writer.RunTick();
        rig.Now += 5_000;
        rig.Aio.Tick(rig.Now);
        Assert.Equal(before, Pushes(rig.Pipe));

        rig.ClockMs += 1;
        rig.Writer.RunTick();
        rig.Now += 5_000;
        rig.Aio.Tick(rig.Now);

        Assert.Equal(before + 1, Pushes(rig.Pipe));
        Assert.Equal(1, rig.Writer.LoopRenderRequests);
    }

    [Fact]
    public async Task With_brightness_settle_returning_to_the_uploaded_level_forgets_the_pending_one()
    {
        using var rig = new LiveRig(this, rolling: true);
        rig.Writer.Switches = new HydroShift2Switches(false, true, false);
        await rig.Until(() => rig.Engine.CanRenderAhead(rig.Ids));
        rig.Writer.RunTick();
        rig.ClockMs += Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSettleMs + 1;
        await rig.PumpUntil(() => Pushes(rig.Pipe) > 0);
        var before = Pushes(rig.Pipe);

        rig.Settings.Lighting.GlobalBrightness = 0.5f;
        rig.Writer.RunTick();
        rig.ClockMs += 600;
        rig.Settings.Lighting.GlobalBrightness = 1f;
        rig.Writer.RunTick();
        rig.ClockMs += 5_000;
        rig.Settings.Lighting.GlobalBrightness = 0.5f;
        rig.Writer.RunTick();
        rig.Now += 5_000;
        rig.Aio.Tick(rig.Now);

        Assert.Equal(before, Pushes(rig.Pipe));
    }

    [Fact]
    public void An_upload_the_unit_was_never_asked_for_is_not_fingerprinted_or_kept()
    {
        var driver = new HydroShift2LcdDriver();
        var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(new FirmwarePipe(), null));
        var aio = new HydroShift2Aio(hub, driver, _ => false) { Switches = default };
        var warnings = new List<string>();
        aio.WarnLog = warnings.Add;
        var calls = 0;
        // The unit goes away after the tick's connected check and before the exchange.
        aio.TickClock = () =>
        {
            if (++calls == 2)
            {
                hub.Detach();
            }
            return 0;
        };
        aio.SetRing(Solid(10, 20, 30));

        aio.Tick(1_000);

        Assert.Contains(warnings, w => w.Contains("unanswered"));
        Assert.Equal(0, aio.Keeper.Count);
    }

    [Fact]
    public async Task With_brightness_settle_a_still_follows_the_level_only_once_it_has_held_for_a_second()
    {
        using var rig = new LiveRig(this);
        rig.Writer.Switches = new HydroShift2Switches(false, true, false);
        await rig.ShowShade(200);
        // The still and its repeat.
        rig.Tick();
        rig.Tick();
        var before = Pushes(rig.Pipe);

        rig.Settings.Lighting.GlobalBrightness = 0.5f;
        rig.Tick();
        rig.Settings.Lighting.GlobalBrightness = 0.4f;
        rig.Tick();
        var heldBack = Pushes(rig.Pipe);
        rig.ClockMs += Nexus.Service.Lighting.HydroShift2LightingFrameWriter.BrightnessSettleMs;
        rig.Tick();

        Assert.Equal(before, heldBack);
        var last = FirstFrame(Uploads(rig.Pipe)[^1]);
        Assert.Equal((byte)((200 * 0.4) + 0.5), last[0]);
    }

    [Fact]
    public async Task A_brightness_change_rescales_the_loop_it_rendered_without_rendering_again_and_continues_from_its_phase()
    {
        using var rig = new LiveRig(this, rolling: true);
        await rig.Until(() => rig.Engine.CanRenderAhead(rig.Ids));
        rig.Writer.RunTick();
        rig.ClockMs += Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSettleMs + 1;
        await rig.PumpUntil(() => Pushes(rig.Pipe) > 0);
        var sentAt = rig.Now;
        var first = DecodeUpload(Uploads(rig.Pipe)[0]);
        Assert.True(first.Count > 1);
        Assert.Equal(1, rig.Writer.LoopRenderRequests);

        rig.Settings.Lighting.GlobalBrightness = 0.5f;
        rig.Writer.RunTick();
        rig.Now = sentAt + 925;
        rig.Aio.Tick(rig.Now);

        Assert.Equal(1, rig.Writer.LoopRenderRequests);
        Assert.Equal(2, Pushes(rig.Pipe));
        var next = DecodeUpload(Uploads(rig.Pipe)[1]);
        Assert.Equal((first.Count, first.Interval, first.Leds), (next.Count, next.Interval, next.Leds));
        var frameBytes = first.Leds * 3;
        var reached = HydroShift2Aio.LoopFrameAt(925, (byte)first.Interval, first.Count);
        Assert.NotEqual(0, reached);
        for (int f = 0; f < next.Count; f++)
        {
            var source = first.Frames.AsSpan(((f + reached) % first.Count) * frameBytes, frameBytes);
            var expected = new byte[frameBytes];
            for (int i = 0; i < frameBytes; i++)
            {
                expected[i] = (byte)((source[i] * 0.5) + 0.5);
            }
            Assert.True(expected.AsSpan().SequenceEqual(next.Frames.AsSpan(f * frameBytes, frameBytes)), $"frame {f}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_still_and_a_loop_carry_the_same_colour_at_the_same_brightness(bool masterScalesDevices)
    {
        using var rig = new LiveRig(this);
        rig.Settings.Lighting.GlobalBrightness = 0.37f;
        rig.Settings.MasterScalesDevices = masterScalesDevices;
        rig.Settings.Devices.LightingDevicePrefs[rig.Ids[0]] = new LightingDevicePreference { Brightness = 80 };
        await rig.ShowShade(200);
        rig.Tick();

        var still = FirstFrame(Assert.Single(Uploads(rig.Pipe)));

        var blocks = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);
        var devices = rig.Engine.Devices;
        var sources = blocks.Select(b => new Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSource(
            b.Id, b.Offset, b.Leds, new List<byte[]> { devices.First(d => d.Id == b.Id).LedBytes.ToArray() })).ToArray();
        var built = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.BuildLoop(rig.Settings, sources, total, new Nexus.Service.Lighting.MasterLevel(1f, masterScalesDevices));
        var loop = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.ApplyMaster(
            rig.Settings, built, total, blocks, Nexus.Service.Lighting.HydroShift2LightingFrameWriter.QuantizedMaster(rig.Settings));

        Assert.Equal(still, loop.Upload.AsSpan(0, still.Length).ToArray());
        Assert.NotEqual(200, still[0]);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.004f, 0.01f)]
    [InlineData(0.504f, 0.5f)]
    [InlineData(1f, 1f)]
    public void Master_brightness_is_applied_in_one_percent_steps_and_never_rounds_a_lit_ring_to_off(float level, float expected)
    {
        var settings = new NexusSettings();
        settings.Lighting.GlobalBrightness = level;

        Assert.Equal(expected, Nexus.Service.Lighting.HydroShift2LightingFrameWriter.QuantizedMaster(settings).Level, 4);
    }

    [Theory]
    [InlineData(1_000, false, true, false)]
    [InlineData(1_000, true, true, false)]
    [InlineData(1_000, false, false, false)]
    [InlineData(1_000, true, false, true)]
    [InlineData(29_999, true, true, false)]
    [InlineData(30_000, true, true, true)]
    [InlineData(30_000, false, false, true)]
    public void The_user_change_latch_holds_while_the_new_shader_has_not_compiled(long latchedForMs, bool contentMoved, bool compiling, bool releases)
    {
        Assert.Equal(releases, Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LatchReleases(latchedForMs, compiling, contentMoved));
    }

    [Fact]
    public async Task A_host_timeout_with_a_tick_still_in_flight_leaves_the_held_line_to_the_loop_as_it_exits()
    {
        var (aio, pipe) = Attached();
        var lines = new List<string>();
        aio.UploadLog = lines.Add;
        aio.Tick(10_000);
        aio.SetRing(Solid(255, 0, 0));
        aio.Tick(10_100);
        aio.SetRingAnimation(Solid(0, 255, 0), 1, 1, userChange: false);
        aio.Tick(12_200);
        Assert.Single(lines);

        using var hold = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        pipe.HoldWrites = hold;
        pipe.WriteHeld = held;
        await aio.StartAsync(default);
        Assert.True(held.Wait(TimeSpan.FromSeconds(30)));

        using var timeout = new CancellationTokenSource();
        timeout.Cancel();
        await aio.StopAsync(timeout.Token);

        // StopAsync gave up on the loop, so it must not write the line while the tick still runs.
        Assert.Single(lines);

        hold.Set();
        await aio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, lines.Count);
        Assert.Contains("first LED ring #00FF00", lines[1]);
    }

    [Fact]
    public void With_E_a_brightness_command_leaves_the_same_lead_before_a_ring_upload_as_a_frame_does()
    {
        var rig = new LcdRig(true);
        Assert.True(rig.Driver.SetBrightness(rig.Pipe, null, 50));
        rig.Aio.SetRing(Solid(255, 0, 0));
        rig.Aio.Tick(rig.Now);

        Assert.Equal(HydroShift2LcdPacer.RingLeadMs, rig.Sleeps.Single());
    }

    [Fact]
    public void With_E_the_paced_time_is_what_the_waits_actually_took()
    {
        var rig = new LcdRig(true);
        rig.Driver.Sleep = ms =>
        {
            rig.Sleeps.Add(ms);
            rig.Now += ms + 7;
        };
        rig.Frame();
        rig.Frame();

        Assert.Equal(rig.Sleeps.Single() + 7, rig.Driver.TakePacedMs());
    }

    [Fact]
    public async Task Stopping_while_a_repeat_is_awaited_does_not_run_another_tick()
    {
        var (aio, _) = Attached();
        aio.Switches = new HydroShift2Switches(false, false, false, true, false);
        aio.RepeatLog = _ => { };
        aio.UploadLog = _ => { };
        var stopping = false;
        var late = 0;
        var calls = 0;
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        aio.TickClock = () =>
        {
            if (Volatile.Read(ref stopping))
            {
                Interlocked.Increment(ref late);
            }
            // The upload's three reads are the tick start, the send start and the send end. Reporting the send as starting 150 ms
            // before the tick puts the copy 100 ms after the third following tick, well inside the 250 ms tick, so the loop waits for it on its own wake.
            var n = Interlocked.Increment(ref calls);
            var now = Environment.TickCount64;
            if (n == 2)
            {
                return now - 150;
            }
            if (n > 3 && aio.RepeatDueInMs(now, out _) is { } due && due is > 30 and < 200)
            {
                armed.TrySetResult();
            }
            return now;
        };
        aio.SetRing(Solid(255, 0, 0));
        await aio.StartAsync(default);
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Volatile.Write(ref stopping, true);
        await aio.StopAsync(default);

        Assert.Equal(0, Volatile.Read(ref late));
    }

    [Fact]
    public void A_loop_is_never_repeated()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);

        Run(aio, 10_100, 60_000);

        Assert.Equal(1, Pushes(pipe));
    }

    [Fact]
    public void Consecutive_phase_keeping_loops_continue_from_the_rotation_of_the_one_the_unit_is_playing()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        aio.Tick(10_100);

        // 575 ms is mid frame 11 of a four frame loop of 50 ms frames, so each step advances three frames.
        var now = 10_100L;
        var expected = new[] { 3, 2, 1 };
        for (var i = 0; i < expected.Length; i++)
        {
            var next = LoopOf(4, shift: i + 1);
            aio.SetRingAnimation(next, 4, 80, keepPhase: true);
            now += 575;
            aio.Tick(now);

            var rotated = next.Skip(expected[i] * 72).Concat(next.Take(expected[i] * 72)).ToArray();
            Assert.Equal(rotated, DecodeUpload(Uploads(pipe)[i + 1]).Frames);
        }
        Assert.True(aio.TryGetLoopPhase(aio.QueuedLineage, 4, 24, 80, out var first, out _));
        Assert.Equal(1, first);
    }

    [Fact]
    public void A_new_loop_of_the_same_shape_is_not_the_one_the_unit_is_playing_until_it_is_answered()
    {
        var (aio, _) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        var playing = aio.QueuedLineage;
        aio.Tick(10_100);
        Assert.True(aio.TryGetLoopPhase(playing, 4, 24, 80, out _, out _));

        aio.SetRingAnimation(LoopOf(4, shift: 1), 4, 80);
        var queued = aio.QueuedLineage;

        Assert.NotEqual(playing, queued);
        Assert.False(aio.TryGetLoopPhase(queued, 4, 24, 80, out _, out _));
        aio.Tick(10_100 + 1_000);
        Assert.True(aio.TryGetLoopPhase(queued, 4, 24, 80, out _, out _));
        Assert.False(aio.TryGetLoopPhase(playing, 4, 24, 80, out _, out _));

        // A brightness re-upload continues the lineage, so the preview keeps following it before and after its answer.
        aio.SetRingAnimation(LoopOf(4, shift: 2), 4, 80, keepPhase: true);
        Assert.Equal(queued, aio.QueuedLineage);
    }

    [Fact]
    public void A_loop_starts_playing_when_its_send_began_not_when_the_tick_did()
    {
        var (aio, _) = Attached();
        aio.Tick(10_000);
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        // The tick has already run 300 ms (pump and params exchanges) when the ring send starts, and the send itself takes no time.
        var readings = new Queue<long>(new long[] { 0, 300, 300 });
        aio.TickClock = () => readings.Dequeue();
        aio.Tick(10_100);

        Assert.True(aio.TryGetLoopPhase(aio.QueuedLineage, 4, 24, 80, out _, out var at));
        Assert.Equal(10_100 + 300, at);
    }

    [Fact]
    public void A_loop_drag_keeps_the_display_stalled_a_quarter_of_the_time_at_most_and_always_sends_the_final_level()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        long clock = 0;
        aio.TickClock = () => clock += 200;
        var times = new List<long>();
        var now = 10_100L;
        for (var i = 0; i < 100; i++)
        {
            aio.SetRingAnimation(LoopOf(4, shift: i), 4, 80);
            var before = Pushes(pipe);
            aio.Tick(now);
            if (Pushes(pipe) != before)
            {
                times.Add(now);
            }
            now += 100;
        }
        var last = LoopOf(4, shift: 99);
        aio.SetRingAnimation(last, 4, 80);
        for (var end = now + 5_000; now < end; now += 100)
        {
            aio.Tick(now);
        }

        // Each answer took 200 ms, so the next loop waits three times that after the answer.
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a);
        Assert.All(gaps, g => Assert.True(g >= 800, $"gap {g}"));
        Assert.Equal(last, DecodeUpload(Uploads(pipe)[^1]).Frames);
    }

    [Fact]
    public void A_still_is_not_held_by_the_loop_gate()
    {
        var (aio, pipe) = Attached();
        aio.Tick(10_000);
        long clock = 0;
        aio.TickClock = () => clock += 400;
        aio.SetRingAnimation(LoopOf(4), 4, 80);
        aio.Tick(10_100);

        aio.SetRing(Solid(0, 255, 0));
        aio.Tick(10_600);

        Assert.Equal(2, Pushes(pipe));
    }

    [Fact]
    public async Task Consecutive_brightness_changes_on_a_rendered_loop_stay_in_phase_and_the_preview_follows()
    {
        using var rig = new LiveRig(this, rolling: true);
        await rig.Until(() => rig.Engine.CanRenderAhead(rig.Ids));
        rig.Writer.RunTick();
        rig.ClockMs += Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSettleMs + 1;
        await rig.PumpUntil(() => Pushes(rig.Pipe) > 0);
        var first = DecodeUpload(Uploads(rig.Pipe)[0]);
        var frameBytes = first.Leds * 3;
        var frameMs = first.Interval * HydroShift2Protocol.RingTickMs;
        var rotation = 0;
        var at = rig.Now;

        foreach (var (level, index) in new[] { (0.5f, 1), (0.4f, 2), (0.3f, 3) })
        {
            rig.Settings.Lighting.GlobalBrightness = level;
            rig.Writer.RunTick();
            at += 925;
            rig.Aio.Tick(at);
            rotation = (rotation + HydroShift2Aio.LoopFrameAt(925, (byte)first.Interval, first.Count)) % first.Count;

            var next = DecodeUpload(Uploads(rig.Pipe)[index]);
            for (int f = 0; f < next.Count; f++)
            {
                var source = first.Frames.AsSpan(((f + rotation) % first.Count) * frameBytes, frameBytes);
                for (int i = 0; i < frameBytes; i++)
                {
                    Assert.Equal((byte)((source[i] * level) + 0.5), next.Frames[(f * frameBytes) + i]);
                }
            }
        }

        // The preview reads the same unrotated loop, at the frame the unit has reached.
        var elapsed = rig.Writer.PreviewElapsedMs(at + 250);
        Assert.Equal((long)(rotation * frameMs) + 250, elapsed);
    }

    [Fact]
    public async Task The_loop_handed_to_the_uploader_is_never_the_cached_one()
    {
        using var rig = new LiveRig(this);
        var blocks = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);
        await rig.ShowShade(100);
        var devices = rig.Engine.Devices;
        var sources = blocks.Select(b => new Nexus.Service.Lighting.HydroShift2LightingFrameWriter.LoopSource(
            b.Id, b.Offset, b.Leds, new List<byte[]> { devices.First(d => d.Id == b.Id).LedBytes.ToArray() })).ToArray();
        var built = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.BuildLoop(rig.Settings, sources, total, new Nexus.Service.Lighting.MasterLevel(1f, false));

        var sent = Nexus.Service.Lighting.HydroShift2LightingFrameWriter.ApplyMaster(rig.Settings, built, total, blocks, new Nexus.Service.Lighting.MasterLevel(1f, false));

        Assert.NotSame(built.Upload, sent.Upload);
        Assert.Equal(built.Upload, sent.Upload);
    }

    private sealed class FirmwarePipe : IBulkUsbPipe
    {
        public List<byte[]> Writes { get; } = new();
        public Queue<byte[]> Pending { get; } = new();
        public bool Silent { get; set; }
        public int ProductId { get; set; } = HydroShift2Protocol.ProductIdSquare;
        public bool ThrowOnFirstRead { get; set; }
        public string ParamsHex { get; set; } = ParamsReplyHex;
        public int ReadsBeforeFirstWrite { get; private set; }

        /// <summary>Reply bytes after the command byte for a ring upload; the vendor's acknowledgement is C8.</summary>
        public string RingStatusHex { get; set; } = "C8";

        /// <summary>While set, a write waits here, so a test can hold a tick in flight.</summary>
        public ManualResetEventSlim? HoldWrites { get; set; }
        public ManualResetEventSlim? WriteHeld { get; set; }

        /// <summary>Called with the command byte once a write has been taken, so a test can advance its clock by what the command would cost.</summary>
        public Action<byte>? OnWrite { get; set; }

        public byte[] Commands => Writes.Select(w => Decrypt(w)[0]).ToArray();

        public List<(int Timer, byte[] Fans)> SyncPumpFans => Writes
            .Select(Decrypt)
            .Where(p => p[0] == HydroShift2Protocol.CommandSyncPumpFan)
            .Select(p => ((p[12] << 8) | p[13], p[14..17]))
            .ToList();

        public bool Write(ReadOnlySpan<byte> data)
        {
            var packet = data.ToArray();
            if (HoldWrites is { } hold)
            {
                WriteHeld?.Set();
                hold.Wait(TimeSpan.FromSeconds(30));
            }
            Writes.Add(packet);
            OnWrite?.Invoke(Decrypt(packet)[0]);
            if (!Silent)
            {
                var command = Decrypt(packet)[0];
                Pending.Enqueue(command switch
                {
                    HydroShift2Protocol.CommandGetVersion => Reply(VersionReplyHex),
                    HydroShift2Protocol.CommandGetParams => Reply(ParamsHex),
                    HydroShift2Protocol.CommandPushRgb => Reply("FC" + RingStatusHex),
                    _ => Reply(command.ToString("X2") + "C8"),
                });
            }
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => Write(data);

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (Writes.Count == 0)
            {
                ReadsBeforeFirstWrite++;
            }
            if (ThrowOnFirstRead)
            {
                ThrowOnFirstRead = false;
                throw new InvalidOperationException("transport fault");
            }
            if (!Pending.TryDequeue(out var reply))
            {
                return 0;
            }
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public void Dispose() { }
    }
}
