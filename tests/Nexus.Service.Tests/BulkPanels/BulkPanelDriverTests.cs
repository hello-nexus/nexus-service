using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class BulkPanelDriverTests
{
    private static byte[] Frame(int width, int height, byte blue = 0x40)
    {
        var frame = new byte[width * height * 4];
        for (int i = 0; i < frame.Length; i += 4)
        {
            frame[i] = blue;
            frame[i + 1] = 0x80; // G
            frame[i + 2] = 0xC0; // R
            frame[i + 3] = 0xFF;
        }
        return frame;
    }

    // ── Thermalright: geometry is negotiated, not declared ──

    [Fact]
    public void Thermalright_adopts_the_size_the_panel_reports()
    {
        var driver = new ThermalrightPanelDriver();
        var reply = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(reply);
        reply[24] = 0x41; // TL-M10 Vision, 1920x462
        var pipe = new FakeBulkPipe { Replies = { reply } };

        var geometry = driver.Connect(pipe, null);

        Assert.Equal((1920, 462), geometry);
        Assert.Contains("TL-M10", driver.Name);
    }

    [Theory]
    [InlineData(0x40, "lcd-wide")]   // Wonder Vision 1600x720
    [InlineData(0x01, "lcd-square")] // Grand Vision 480x480
    public void Thermalright_surface_matches_the_shape_of_the_glass(byte model, string surface)
    {
        var driver = new ThermalrightPanelDriver();
        var reply = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(reply);
        reply[24] = model;
        var pipe = new FakeBulkPipe { Replies = { reply } };

        driver.Connect(pipe, null);

        Assert.Equal(surface, driver.Surface);
    }

    [Fact]
    public void Thermalright_retries_while_the_panel_reports_booting()
    {
        var driver = new ThermalrightPanelDriver();
        var booting = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(booting);
        booting[4] = 0xA1; booting[5] = 0xA2; booting[6] = 0xA3; booting[7] = 0xA4;
        var ready = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(ready);
        ready[24] = 0x01; // Grand Vision, 480x480
        var pipe = new FakeBulkPipe { Replies = { booting, booting, ready } };

        Assert.Equal((480, 480), driver.Connect(pipe, null));
        Assert.Equal(3, pipe.Writes.Count);
    }

    /// <summary>
    /// Silence is a positive result for exactly one model - the Frozen Warframe Pro answers
    /// no init at all - so a timeout must not be read as absence.
    /// </summary>
    [Fact]
    public void Thermalright_falls_back_to_the_model_that_never_answers()
    {
        var driver = new ThermalrightPanelDriver();

        var geometry = driver.Connect(new FakeBulkPipe(), null);

        Assert.Equal((320, 320), geometry);
    }

    [Fact]
    public void Thermalright_unknown_model_is_refused_rather_than_guessed()
    {
        var driver = new ThermalrightPanelDriver();
        var reply = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(reply);
        reply[24] = 0xFE;

        Assert.Null(driver.Connect(new FakeBulkPipe { Replies = { reply } }, null));
    }

    [Fact]
    public void Thermalright_sends_header_and_payload_as_one_transfer()
    {
        var driver = new ThermalrightPanelDriver();
        var reply = new byte[64];
        ThermalrightProtocol.Magic.CopyTo(reply);
        reply[24] = 0x01; // 480x480 JPEG
        var pipe = new FakeBulkPipe { Replies = { reply } };
        driver.Connect(pipe, null);
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame(480, 480)));

        // One write, not two: this panel wants them concatenated, unlike the Kraken.
        var packet = Assert.Single(pipe.Writes);
        Assert.True(packet.Length > ThermalrightProtocol.HeaderLength);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78 }, packet[0..4]);
        var declared = BitConverter.ToInt32(packet, 60);
        Assert.Equal(packet.Length - ThermalrightProtocol.HeaderLength, declared);
        // A real JPEG follows the header.
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, packet[64..66]);
    }

    [Fact]
    public void Thermalright_rgb565_panel_sends_raw_pixels_not_jpeg()
    {
        var driver = new ThermalrightPanelDriver();
        // No reply -> the RGB565 fallback model.
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame(320, 320)));

        var packet = Assert.Single(pipe.Writes);
        Assert.Equal(0x03, packet[4]); // RGB565 command
        Assert.Equal(ThermalrightProtocol.HeaderLength + (320 * 320 * 2), packet.Length);
    }

    // ── Ryujin: bulk pixels, HID commit ──

    [Fact]
    public void Ryujin_binds_the_360_only_and_never_the_extreme()
    {
        Assert.Equal(new[] { 0x1AA2 }, new RyujinPanelDriver().ProductIds);
        Assert.DoesNotContain(RyujinProtocol.ProductIdExtreme, new RyujinPanelDriver().ProductIds);
    }

    [Theory]
    [InlineData(0x1AA2)]
    public void Ryujin_hub_reports_the_attached_product_id(int pid)
    {
        using var hub = new BulkPanelHub(new RyujinPanelDriver());
        Assert.Equal(0, hub.ProductId);

        Assert.True(hub.Attach(new FakeBulkPipe(), new FakeHid { Pid = pid }));

        Assert.Equal(pid, hub.ProductId);
    }

    [Fact]
    public void Ryujin_needs_its_hid_channel_to_connect_at_all()
    {
        var driver = new RyujinPanelDriver();

        Assert.Null(driver.Connect(new FakeBulkPipe(), null));
        Assert.Equal((320, 240), driver.Connect(new FakeBulkPipe(), new FakeHid()));
    }

    [Fact]
    public void Ryujin_connect_switches_the_panel_to_live_mode()
    {
        var driver = new RyujinPanelDriver();
        var hid = new FakeHid();

        driver.Connect(new FakeBulkPipe(), hid);

        Assert.Equal(3, hid.Writes.Count);
        Assert.Equal(new byte[] { 0xEC, 0xD0, 0x00 }, hid.Writes[0][0..3]);
        Assert.Equal(new byte[] { 0xEC, 0x51, 0x20, 0x00 }, hid.Writes[1][0..4]);
        Assert.Equal(RyujinProtocol.EncodeCommit(), hid.Writes[2]);
    }

    [Fact]
    public void Ryujin_connect_fails_when_live_mode_is_refused()
    {
        var driver = new RyujinPanelDriver();

        Assert.Null(driver.Connect(new FakeBulkPipe(), new FakeHid { FailWrites = true }));
    }

    [Fact]
    public void Ryujin_chunks_the_frame_then_commits_over_hid()
    {
        var driver = new RyujinPanelDriver();
        var pipe = new FakeBulkPipe();
        var hid = new FakeHid();
        driver.Connect(pipe, hid);
        hid.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, hid, Frame(320, 240)));

        Assert.Equal(RyujinProtocol.FrameBytes, pipe.Writes.Sum(w => w.Length));
        Assert.All(pipe.Writes, w => Assert.True(w.Length <= RyujinProtocol.ChunkBytes));
        // Nothing shows until the commit lands.
        var commit = Assert.Single(hid.Writes);
        Assert.Equal(new byte[] { 0xEC, 0x7F }, commit[0..2]);
    }

    [Fact]
    public void Ryujin_reports_failure_when_the_commit_is_refused()
    {
        var driver = new RyujinPanelDriver();
        var pipe = new FakeBulkPipe();
        var hid = new FakeHid();
        driver.Connect(pipe, hid);
        hid.FailWrites = true;

        Assert.False(driver.SendFrame(pipe, hid, Frame(320, 240)));
    }

    [Fact]
    public void Ryujin_keepalive_resends_the_last_frame_and_its_commit()
    {
        var driver = new RyujinPanelDriver();
        var pipe = new FakeBulkPipe();
        var hid = new FakeHid();
        driver.Connect(pipe, hid);
        hid.Writes.Clear();

        Assert.True(driver.Resend(pipe, hid));
        Assert.Empty(pipe.Writes);

        driver.SendFrame(pipe, hid, Frame(320, 240));
        var sent = pipe.Writes.Select(w => w.ToArray()).ToList();
        pipe.Writes.Clear();
        hid.Writes.Clear();

        Assert.True(driver.Resend(pipe, hid));
        Assert.Equal(sent, pipe.Writes);
        Assert.Equal(RyujinProtocol.EncodeCommit(), Assert.Single(hid.Writes));
    }

    // ── ZMatrices: mode command on its own pipe, then framed JPEGs ──

    [Fact]
    public void ZMatrices_max_e87_streams_its_native_geometry_on_the_shared_protocol()
    {
        var driver = new ZMatricesPanelDriver(ZMatricesModel.MaxE87);
        var pipe = new FakeBulkPipe();

        Assert.Equal((1280, 440), driver.Connect(pipe, null));
        Assert.Equal("zmatrices-max-e87", driver.HandlerId);
        Assert.Equal("ZMatrices MAX E87", driver.Name);
        Assert.Equal(new[] { 0x0032 }, driver.ProductIds);
        Assert.Equal(0x38C1, driver.VendorId);
        Assert.Equal(218, driver.Dpi);
        Assert.Equal(60, driver.Fps);
        Assert.True(driver.HasTouch);
        Assert.Equal(ZMatricesProtocol.InputPipe, driver.ReadPipeId);
        Assert.Equal(ZMatricesProtocol.CommandPipe, Assert.Single(pipe.PipeWrites).Item1);
        Assert.True(driver.SendFrame(pipe, null, Frame(1280, 440)));
    }

    [Fact]
    public void ZMatrices_lmk100_matches_ibp_vid_pid_with_e87_profile_and_lmk100_name()
    {
        var driver = new ZMatricesPanelDriver(ZMatricesModel.Lmk100);
        var pipe = new FakeBulkPipe();

        Assert.Equal((1280, 440), driver.Connect(pipe, null));
        Assert.Equal("lmk100", driver.HandlerId);
        Assert.Equal("iBUYPOWER LMK100", driver.Name);
        Assert.Equal(0x3402, driver.VendorId);
        Assert.Equal(new[] { 0x0C07 }, driver.ProductIds);
        Assert.Equal(218, driver.Dpi);
        Assert.Equal(60, driver.Fps);
        Assert.Equal("keyboard", driver.Category);
        Assert.True(driver.HasTouch);
        Assert.True(driver.SupportsBrightness);
        Assert.True(driver.SupportsSecondaryMonitor);
        Assert.Equal(ZMatricesProtocol.InputPipe, driver.ReadPipeId);
        Assert.Equal(ZMatricesProtocol.CommandPipe, Assert.Single(pipe.PipeWrites).Item1);
        Assert.True(driver.SendFrame(pipe, null, Frame(1280, 440)));
        Assert.True(driver.SetBrightness(pipe, null, 75));

        Assert.False(DeviceControlPolicy.DefaultOn(driver.HandlerId));
        Assert.False(DeviceControlPolicy.IsExperimental(driver.HandlerId));
    }

    [Fact]
    public void ZMatrices_lmk100_does_not_claim_other_0x3402_pids_and_never_sends_forbidden_command()
    {
        var lmk = new ZMatricesPanelDriver(ZMatricesModel.Lmk100);
        var e87 = new ZMatricesPanelDriver(ZMatricesModel.MaxE87);
        var arc = new ZMatricesPanelDriver(ZMatricesModel.Arc);

        // Only claims 0x0C07; never claims LMK100 keyboard (0x0307), MK11 (0x0306), MEK 4 (0x0302), Arc (0x0C08), or Y70 (0x0C00).
        Assert.Equal(new[] { 0x0C07 }, lmk.ProductIds);
        Assert.DoesNotContain(0x0307, lmk.ProductIds);
        Assert.DoesNotContain(0x0306, lmk.ProductIds);
        Assert.DoesNotContain(0x0302, lmk.ProductIds);
        Assert.DoesNotContain(0x0C08, lmk.ProductIds);
        Assert.DoesNotContain(0x0C00, lmk.ProductIds);
        Assert.DoesNotContain(0x0C07, e87.ProductIds);
        Assert.DoesNotContain(0x0C07, arc.ProductIds);
        Assert.DoesNotContain(Nexus.Service.Peripherals.Ibp.IbpPeripheralProtocol.Models, m => m.ProductId == 0x0C07);

        // MONITOR\DELD0E6 ("IBP LMK100") is not auto-promoted as a duplicate monitor panel.
        Assert.Null(Nexus.Service.Platform.Displays.KnownPanelDisplays.Match("DEL", "D0E6", "IBP LMK100", 1280, 440));

        // Hard rule: never send 55 2E A1 04 on connect, frame send, or brightness writes.
        var pipe = new FakeBulkPipe();
        lmk.Connect(pipe, null);
        lmk.SendFrame(pipe, null, Frame(1280, 440));
        lmk.SetBrightness(pipe, null, 50);
        byte[] forbidden = { 0x55, 0x2E, 0xA1, 0x04 };
        foreach (var (_, payload) in pipe.PipeWrites)
        {
            Assert.Equal(-1, payload.AsSpan().IndexOf(forbidden));
        }
        foreach (var payload in pipe.Writes)
        {
            Assert.Equal(-1, payload.AsSpan().IndexOf(forbidden));
        }
    }

    [Fact]
    public void ZMatrices_arc_matches_its_own_vid_and_streams_the_glacier_geometry()
    {
        var driver = new ZMatricesPanelDriver(ZMatricesModel.Arc);
        var pipe = new FakeBulkPipe();

        Assert.Equal((1120, 540), driver.Connect(pipe, null));
        Assert.Equal("arc", driver.HandlerId);
        Assert.Equal(0x3402, driver.VendorId);
        Assert.Equal(new[] { 0x0C08 }, driver.ProductIds);
        Assert.Equal("cooler", driver.Category);
        Assert.False(driver.HasTouch);
        Assert.Equal(30, driver.Fps);
        Assert.Equal(ZMatricesProtocol.CommandPipe, Assert.Single(pipe.PipeWrites).Item1);
        Assert.True(driver.SendFrame(pipe, null, Frame(1120, 540)));
    }

    [Fact]
    public void ZMatrices_arc_defaults_to_nexus_control_on()
    {
        var driver = new ZMatricesPanelDriver(ZMatricesModel.Arc);

        Assert.True(DeviceControlPolicy.DefaultOn(driver.HandlerId));
        Assert.False(DeviceControlPolicy.IsExperimental(driver.HandlerId));
    }

    [Theory]
    [InlineData(false, 44)]
    [InlineData(true, 60)]
    public void ZMatrices_streams_at_its_own_glass_rate(bool maxE87, int fps)
    {
        var driver = new ZMatricesPanelDriver(maxE87 ? ZMatricesModel.MaxE87 : ZMatricesModel.GlacierMatrix);

        Assert.Equal(fps, driver.Fps);
    }

    [Fact]
    public void ZMatrices_connect_sends_picture_mode_on_the_command_pipe()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();

        Assert.Equal((ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height), driver.Connect(pipe, null));

        var (pipeId, command) = Assert.Single(pipe.PipeWrites);
        Assert.Equal(ZMatricesProtocol.CommandPipe, pipeId);
        Assert.Equal(new byte[] { 0xAA, 0x2E, 0x05, 0x01 }, command[0..4]);
        Assert.Empty(pipe.Writes);
    }

    [Fact]
    public void ZMatrices_frame_is_start_then_trans_packets_then_trailer()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);

        Assert.True(driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height)));

        var (start, trans, finish) = (pipe.Writes[^3], pipe.Writes[^2], pipe.Writes[^1]);
        Assert.Equal("Start"u8.ToArray(), start[0..5]);
        int jpegLength = BitConverter.ToInt32(start, 6);
        Assert.Equal(ZMatricesProtocol.TransPacketCount(jpegLength), BitConverter.ToUInt16(start, 12));
        Assert.Equal("Trans"u8.ToArray(), trans[0..5]);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, trans[7..9]);
        Assert.Equal("DCLdfinish"u8.ToArray(), finish);
    }

    [Fact]
    public void ZMatrices_resend_repeats_the_last_frame_byte_for_byte()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height));
        var sent = pipe.Writes.TakeLast(3).ToList();
        pipe.Writes.Clear();

        Assert.True(driver.Resend(pipe, null));

        Assert.Equal(sent, pipe.Writes);
    }

    [Fact]
    public void ZMatrices_every_seventh_picture_after_picture_mode_is_a_copy()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);

        for (int i = 0; i < 12; i++)
        {
            driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height, (byte)(i * 20)));
        }

        var pictures = pipe.Writes.Chunk(3).ToList();
        Assert.Equal(15, pictures.Count);
        Assert.Equal(pictures[1], pictures[0]);
        // The copy for the next discarded slot follows the real picture, not the picture after it.
        Assert.Equal(pictures[7], pictures[6]);
        Assert.NotEqual(pictures[8][0], pictures[7][0]);
        Assert.Equal(pictures[15 - 1], pictures[15 - 2]);
        Assert.NotEqual(pictures[2][0], pictures[1][0]);
    }

    [Fact]
    public void ZMatrices_failed_picture_restarts_picture_mode_and_the_copy_slot()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height));
        pipe.FailWrites = true;
        Assert.False(driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height)));
        pipe.FailWrites = false;
        pipe.Writes.Clear();
        pipe.PipeWrites.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame(ZMatricesModel.GlacierMatrix.Width, ZMatricesModel.GlacierMatrix.Height)));

        var (pipeId, command) = Assert.Single(pipe.PipeWrites);
        Assert.Equal(ZMatricesProtocol.CommandPipe, pipeId);
        Assert.Equal(new byte[] { 0xAA, 0x2E, 0x05, 0x01 }, command[0..4]);
        Assert.Equal(2, pipe.Writes.Chunk(3).Count());
    }

    [Fact]
    public void ZMatrices_resend_before_any_frame_writes_nothing()
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);

        Assert.True(driver.Resend(pipe, null));
        Assert.Empty(pipe.Writes);
    }

    [Theory]
    [InlineData(55, 55)]
    [InlineData(150, 100)]
    [InlineData(-5, 0)]
    public void ZMatrices_brightness_goes_to_the_command_pipe_clamped(int requested, byte expected)
    {
        var driver = new ZMatricesPanelDriver();
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        pipe.PipeWrites.Clear();

        Assert.True(driver.SetBrightness(pipe, null, requested));

        var (pipeId, command) = Assert.Single(pipe.PipeWrites);
        Assert.Equal(ZMatricesProtocol.CommandPipe, pipeId);
        Assert.Equal(new byte[] { 0xAA, 0x2E, 0x04, 0x00, expected, 0x00 }, command);
    }

    [Theory]
    [InlineData("arc")]
    [InlineData("zmatrices-max-e87")]
    [InlineData("zmatrices-lcd")]
    public void ZMatrices_models_other_than_the_lmk100_keep_the_six_byte_backlight_command(string handlerId)
    {
        var model = new[] { ZMatricesModel.GlacierMatrix, ZMatricesModel.MaxE87, ZMatricesModel.Arc }.Single(m => m.HandlerId == handlerId);
        var driver = new ZMatricesPanelDriver(model);
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        pipe.PipeWrites.Clear();

        Assert.True(driver.SetBrightness(pipe, null, 80));

        Assert.Equal(new byte[] { 0xAA, 0x2E, 0x04, 0x00, 80, 0x00 }, Assert.Single(pipe.PipeWrites).Data);
    }

    [Fact]
    public void Lmk100_checksummed_backlight_frame_is_pinned_byte_for_byte()
    {
        var expected = Convert.FromHexString(
            "AA2E040250" + new string('0', 39 * 2) + "5600");

        Assert.Equal(46, expected.Length);
        Assert.Equal(expected, ZMatricesProtocol.EncodeChecksummedBrightnessCommand(80, rotation: 2));
    }

    // Checksum = sum16 of bytes 2-43 (0x04 + rotation + percent), little-endian at 44.
    [Theory]
    [InlineData(0, 0, 0x04)]
    [InlineData(1, 0, 0x05)]
    [InlineData(50, 0, 0x36)]
    [InlineData(80, 0, 0x54)]
    [InlineData(100, 0, 0x68)]
    [InlineData(50, 1, 0x37)]
    [InlineData(80, 2, 0x56)]
    [InlineData(100, 3, 0x6B)]
    [InlineData(0, 3, 0x07)]
    [InlineData(150, 1, 0x69)]
    [InlineData(-5, 2, 0x06)]
    public void Lmk100_checksummed_backlight_frame_carries_rotation_percent_and_sum16(int percent, int rotation, int checksum)
    {
        var command = ZMatricesProtocol.EncodeChecksummedBrightnessCommand(percent, rotation);

        Assert.Equal(46, command.Length);
        Assert.Equal(new byte[] { 0xAA, 0x2E, 0x04, (byte)rotation, (byte)Math.Clamp(percent, 0, 100) }, command[0..5]);
        Assert.All(command[5..44], b => Assert.Equal(0, b));
        Assert.Equal(new byte[] { (byte)checksum, 0x00 }, command[44..46]);
        Assert.Equal(ZMatricesProtocol.Sum16(command.AsSpan(2, 42)), BitConverter.ToUInt16(command, 44));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void Lmk100_checksummed_backlight_frame_rejects_a_rotation_the_firmware_drops(int rotation)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ZMatricesProtocol.EncodeChecksummedBrightnessCommand(50, rotation));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(80)]
    [InlineData(100)]
    public void Lmk100_brightness_sends_the_checksummed_frame_at_the_power_up_rotation(int percent)
    {
        var driver = new ZMatricesPanelDriver(ZMatricesModel.Lmk100);
        var pipe = new FakeBulkPipe();
        driver.Connect(pipe, null);
        pipe.PipeWrites.Clear();

        Assert.True(driver.SetBrightness(pipe, null, percent));

        var (pipeId, command) = Assert.Single(pipe.PipeWrites);
        Assert.Equal(ZMatricesProtocol.CommandPipe, pipeId);
        Assert.Equal(ZMatricesProtocol.EncodeChecksummedBrightnessCommand(percent, rotation: 0), command);
        Assert.Empty(pipe.Writes);
    }

    // ── policy ──

    [Fact]
    public void Every_bulk_driver_defaults_to_nexus_control_off_and_none_reads_as_experimental()
    {
        IBulkPanelDriver[] drivers =
        {
            new ThermalrightPanelDriver(), new TrofeoVisionPanelDriver(), new RyujinPanelDriver(), new UniversalScreen88Driver(),
            new ZMatricesPanelDriver(), new ZMatricesPanelDriver(ZMatricesModel.MaxE87), new HydroShift2LcdDriver(), new HydroShift2CurveLcdDriver(),
        };

        Assert.All(drivers, d =>
        {
            Assert.False(DeviceControlPolicy.DefaultOn(d.HandlerId));
            Assert.False(DeviceControlPolicy.IsExperimental(d.HandlerId));
            Assert.NotEmpty(d.ProductIds);
            Assert.NotEqual(0, d.WritePipeId);
        });
    }

    private sealed class FakeBulkPipe : IBulkUsbPipe
    {
        public List<byte[]> Writes { get; } = new();
        public List<byte[]> Replies { get; } = new();
        private int _replyIndex;

        /// <summary>Bytes a read returns when no scripted reply is queued; 0 means timeout.</summary>
        public int DefaultReadBytes { get; set; }

        /// <summary>Writes that named their pipe.</summary>
        public List<(byte Pipe, byte[] Data)> PipeWrites { get; } = new();

        public bool FailWrites { get; set; }

        public bool Write(ReadOnlySpan<byte> data)
        {
            if (FailWrites)
            {
                return false;
            }
            Writes.Add(data.ToArray());
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data)
        {
            PipeWrites.Add((pipeId, data.ToArray()));
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (_replyIndex < Replies.Count)
            {
                var reply = Replies[_replyIndex++];
                var length = Math.Min(reply.Length, buffer.Length);
                reply.AsSpan(0, length).CopyTo(buffer);
                return length;
            }
            return Math.Min(DefaultReadBytes, buffer.Length);
        }

        public void Dispose() { }
    }

    private sealed class FakeHid : IHidDevice
    {
        public List<byte[]> Writes { get; } = new();
        public bool FailWrites { get; set; }

        public int VendorId => 0x0B05;
        public int Pid { get; set; } = RyujinProtocol.ProductIdWithLcd;
        public int ProductId => Pid;
        public string Path => "/dev/fake-ryujin";
        public string? Serial => "FAKE";
        public int UsagePage => 0xFF01;
        public int Usage => 1;

        public bool Write(ReadOnlySpan<byte> report)
        {
            Writes.Add(report.ToArray());
            return !FailWrites;
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
    }
}
