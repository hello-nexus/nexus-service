using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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

public class Ryujin2ScreenTests
{
    private static byte[] StatusReport(byte rot = 0x01)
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

    [Fact]
    public void Profile_generalizes_s750_without_changing_white_or_extreme()
    {
        var ryujin2 = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdRyujin2);
        var white = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductIdWhite);
        var extreme = RyujinDisplayProfile.For(RyujinCoolingProtocol.ProductId);

        Assert.True(ryujin2.IsS750);
        Assert.True(ryujin2.IsRyujin2);
        Assert.False(ryujin2.IsWhite);
        Assert.True(ryujin2.HasDisplay);
        Assert.True(ryujin2.HasHardwareMonitor);
        Assert.True(ryujin2.PadLastChunk);
        Assert.Equal(320, ryujin2.Width);
        Assert.Equal(240, ryujin2.Height);
        Assert.Equal("gif", ryujin2.Container);
        Assert.Equal(0x01, ryujin2.BulkWritePipe);
        Assert.Equal(0x81, ryujin2.BulkReadPipe);

        Assert.True(white.IsS750);
        Assert.True(white.IsWhite);
        Assert.False(white.PadLastChunk);
        Assert.False(white.HasHardwareMonitor);

        Assert.False(extreme.IsS750);
        Assert.True(extreme.IsExtreme);
        Assert.False(extreme.PadLastChunk);
        Assert.True(extreme.HasHardwareMonitor);
    }

    [Fact]
    public void Rotation_encode_toggles_ec5c_byte5_and_preserves_other_bytes()
    {
        // Matches capture #0795 -> #0800 (0x01 default -> 0x00 flipped) and #0825 -> #0826 (0x00 flipped -> 0x01 default).
        var statusDefault = StatusReport(0x01);
        Assert.Equal(0, RyujinWhiteProtocol.RotationDegrees(statusDefault));

        var toFlipped = RyujinWhiteProtocol.EncodeDisplayStatusWrite(statusDefault, brightnessPercent: null, rotationDegrees: 180);
        Assert.Equal(new byte[] { 0xEC, 0x5C, 0x01, 0x00, 0x64, 0x00, 0x00, 0x64, 0x14 }, toFlipped[..9]);
        Assert.All(toFlipped[9..], b => Assert.Equal(0, b));

        var statusFlipped = StatusReport(0x00);
        Assert.Equal(180, RyujinWhiteProtocol.RotationDegrees(statusFlipped));

        var toDefault = RyujinWhiteProtocol.EncodeDisplayStatusWrite(statusFlipped, brightnessPercent: null, rotationDegrees: 0);
        Assert.Equal(new byte[] { 0xEC, 0x5C, 0x01, 0x00, 0x64, 0x01, 0x00, 0x64, 0x14 }, toDefault[..9]);
        Assert.All(toDefault[9..], b => Assert.Equal(0, b));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RyujinWhiteProtocol.EncodeDisplayStatusWrite(statusFlipped, brightnessPercent: null, rotationDegrees: 90));
    }

    [Fact]
    public void SetRotation_writes_ec5c_and_verifies_readback()
    {
        var link = new ScriptedUploadLink();
        link.EnqueueRead(StatusReport(0x01)); // initial EC DC (default)
        link.EnqueueRead(new byte[] { 0xEC, 0x5C, 0x00 }); // ack EC 5C 00
        link.EnqueueRead(StatusReport(0x00)); // verify EC DC (flipped)

        var display = new RyujinWhiteDisplay(link, _ => { }, _ => { });
        var result = display.SetRotation(180, out int? actual);

        Assert.Equal(RyujinWhiteWrite.Ok, result);
        Assert.Equal(180, actual);
        Assert.Equal(3, link.Reports.Count);
        Assert.Equal(0xDC, link.Reports[0][1]);
        Assert.Equal(new byte[] { 0xEC, 0x5C, 0x01, 0x00, 0x64, 0x00, 0x00, 0x64, 0x14 }, link.Reports[1][..9]);
        Assert.Equal(0xDC, link.Reports[2][1]);
    }

    [Fact]
    public void HwMonitor_slot_encode_matches_captured_ec53_offsets_and_utf8()
    {
        // Capture #0012: EC 53 00 "CPU Package" (bytes 3..38) "69.0℃" (bytes 39..64)
        var tempReport = RyujinWhiteProtocol.EncodeHwMonitorSlot(0, "CPU Package", "69.0℃");
        Assert.Equal(65, tempReport.Length);
        Assert.Equal(new byte[] { 0xEC, 0x53, 0x00 }, tempReport[..3]);
        Assert.Equal(Encoding.UTF8.GetBytes("CPU Package"), tempReport[3..14]);
        Assert.All(tempReport[14..39], b => Assert.Equal(0, b));
        Assert.Equal(new byte[] { 0x36, 0x39, 0x2E, 0x30, 0xE2, 0x84, 0x83 }, tempReport[39..46]);
        Assert.All(tempReport[46..], b => Assert.Equal(0, b));

        // Capture #1084: EC 53 03 "CPU Fan Spe" "880↌"
        var rpmReport = RyujinWhiteProtocol.EncodeHwMonitorSlot(3, "CPU Fan Spe", RyujinWhiteProtocol.FormatRpm(880));
        Assert.Equal(new byte[] { 0xEC, 0x53, 0x03 }, rpmReport[..3]);
        Assert.Equal(new byte[] { 0x38, 0x38, 0x30, 0xE2, 0x86, 0x8C }, rpmReport[39..45]);
        Assert.All(rpmReport[45..], b => Assert.Equal(0, b));

        Assert.Throws<ArgumentOutOfRangeException>(() => RyujinWhiteProtocol.EncodeHwMonitorSlot(4, "X", "1"));
    }

    [Fact]
    public void HwMonitor_layout_and_commit_match_captured_ec52_and_ec5121()
    {
        // Capture #0020 / #0954: theme 0
        var t0 = RyujinWhiteProtocol.EncodeHwMonitorLayout(0);
        Assert.Equal(
            new byte[] { 0xEC, 0x52, 0x00, 0x03, 0x02, 0x02, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0xFF },
            t0[..21]);
        Assert.All(t0[21..], b => Assert.Equal(0, b));

        // Capture #0980: theme 1
        var t1 = RyujinWhiteProtocol.EncodeHwMonitorLayout(1);
        Assert.Equal(
            new byte[] { 0xEC, 0x52, 0x01, 0x03, 0x02, 0x02, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0xFF },
            t1[..21]);
        Assert.All(t1[21..], b => Assert.Equal(0, b));

        // Capture #1006: theme 2
        var t2 = RyujinWhiteProtocol.EncodeHwMonitorLayout(2);
        Assert.Equal(
            new byte[] { 0xEC, 0x52, 0x02, 0x03, 0x02, 0x02, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF },
            t2[..26]);
        Assert.All(t2[26..], b => Assert.Equal(0, b));

        // Capture #0022 / #0956: commit EC 51 21
        var commit = RyujinWhiteProtocol.EncodeHwMonitorCommit();
        Assert.Equal(new byte[] { 0xEC, 0x51, 0x21 }, commit[..3]);
        Assert.All(commit[3..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void HwMonitor_formats_temperature_per_unit_preferences()
    {
        Assert.Equal("38.0℃", RyujinWhiteProtocol.FormatTemperature(38.0, new UnitsSettings { MonitoringTempUnit = "c", NumberFormat = "dot" }));
        Assert.Equal("38,0℃", RyujinWhiteProtocol.FormatTemperature(38.0, new UnitsSettings { MonitoringTempUnit = "c", NumberFormat = "comma" }));
        Assert.Equal("38℃", RyujinWhiteProtocol.FormatTemperature(38.4, new UnitsSettings { MonitoringTempUnit = "c", NumberFormat = "dot", MonitoringWholeNumbers = true }));
        Assert.Equal("100.4F", RyujinWhiteProtocol.FormatTemperature(38.0, new UnitsSettings { MonitoringTempUnit = "f", NumberFormat = "dot" }));
        Assert.Equal("100F", RyujinWhiteProtocol.FormatTemperature(38.0, new UnitsSettings { MonitoringTempUnit = "f", NumberFormat = "dot", MonitoringWholeNumbers = true }));
    }

    [Fact]
    public void SendHwMonitor_sends_four_slots_layout_and_optional_commit()
    {
        var link = new ScriptedUploadLink();
        for (int i = 0; i < 4; i++) link.EnqueueRead(new byte[] { 0xEC, 0x53, 0x00 });
        link.EnqueueRead(new byte[] { 0xEC, 0x52, 0x00 });
        link.EnqueueRead(new byte[] { 0xEC, 0x51, 0x00 });

        var display = new RyujinWhiteDisplay(link, _ => { }, _ => { });
        var frames = RyujinMonitorFrames.BuildS750(
            RyujinMonitorSensors.Ryujin2DefaultSlots,
            new RyujinReadings(62.5f, 54.0f, 30.2f, 2500, 1200),
            new UnitsSettings { MonitoringTempUnit = "c", NumberFormat = "dot" });

        Assert.True(display.SendHwMonitor(frames, RyujinWhiteProtocol.EncodeHwMonitorLayout(1), commit: true));
        Assert.Equal(6, link.Reports.Count);
        Assert.Equal(new byte[] { 0x53, 0x53, 0x53, 0x53, 0x52, 0x51 }, link.Reports.Select(r => r[1]).ToArray());
        Assert.Equal(0x21, link.Reports[5][2]);

        // Periodic refresh omits EC 51 21 commit
        link.Reports.Clear();
        for (int i = 0; i < 4; i++) link.EnqueueRead(new byte[] { 0xEC, 0x53, 0x00 });
        link.EnqueueRead(new byte[] { 0xEC, 0x52, 0x00 });
        Assert.True(display.SendHwMonitor(frames, RyujinWhiteProtocol.EncodeHwMonitorLayout(1), commit: false));
        Assert.Equal(5, link.Reports.Count);
        Assert.Equal(new byte[] { 0x53, 0x53, 0x53, 0x53, 0x52 }, link.Reports.Select(r => r[1]).ToArray());
    }

    [Fact]
    public void Radiator_fan_protocol_encodes_0x21_and_parses_0x20_and_0x21()
    {
        // Matches capture idle writes EC 21 00 00 4F (31%) and EC 21 00 00 96 (59%)
        var d31 = RyujinCoolingProtocol.EncodeSetControllerDuty(31);
        Assert.Equal(new byte[] { 0xEC, 0x21, 0x00, 0x00, 0x4F }, d31[..5]);
        Assert.All(d31[5..], b => Assert.Equal(0, b));

        var d59 = RyujinCoolingProtocol.EncodeSetControllerDuty(59);
        Assert.Equal(new byte[] { 0xEC, 0x21, 0x00, 0x00, 0x96 }, d59[..5]);

        var d100 = RyujinCoolingProtocol.EncodeSetControllerDuty(100);
        Assert.Equal(new byte[] { 0xEC, 0x21, 0x00, 0x00, 0xFF }, d100[..5]);

        var d0 = RyujinCoolingProtocol.EncodeSetControllerDuty(0);
        Assert.Equal(new byte[] { 0xEC, 0x21, 0x00, 0x00, 0x00 }, d0[..5]);

        Assert.Equal(new byte[] { 0xEC, 0xA0 }, RyujinCoolingProtocol.EncodeControllerSpeedRequest()[..2]);
        Assert.Equal(new byte[] { 0xEC, 0xA1 }, RyujinCoolingProtocol.EncodeControllerDutyRequest()[..2]);

        var speedReply = new byte[65];
        speedReply[0] = 0xEC;
        speedReply[1] = 0x20;
        // Port 4 at offset 3 (0 rpm), ports 1..3 at offsets 5, 7, 9 (1200, 1250, 1150)
        speedReply[5] = 0xB0; speedReply[6] = 0x04; // 1200
        speedReply[7] = 0xE2; speedReply[8] = 0x04; // 1250
        speedReply[9] = 0x7E; speedReply[10] = 0x04; // 1150
        Assert.True(RyujinCoolingProtocol.TryParseControllerSpeeds(speedReply, out var rpms, out var effective));
        Assert.Equal(new[] { 1200, 1250, 1150, 0 }, rpms);
        Assert.Equal(1200, effective);

        var dutyReply = new byte[65];
        dutyReply[0] = 0xEC;
        dutyReply[1] = 0x21;
        dutyReply[4] = 0x4F;
        Assert.True(RyujinCoolingProtocol.TryParseControllerDuty(dutyReply, out var duty));
        Assert.Equal(31, duty);
    }

    [Fact]
    public void Radiator_fan_channel_writes_on_change_only_and_hands_back_on_shutdown()
    {
        var fake = new RyujinDeviceFake();
        var hub = new RyujinCoolingHub();
        hub.Attach(fake, RyujinCoolingProtocol.ProductIdRyujin2);
        try
        {
            var provider = new RyujinCoolingProvider(hub);
            provider.SetFanSpeed("asus-ryujin-lcd:radiator-fans", 59);
            Assert.True(hub.Flush());
            Assert.Equal(new byte[] { 0xEC, 0x21, 0x00, 0x00, 0x96 }, Assert.Single(fake.Writes)[..5]);

            // Same duty again must not write
            fake.Writes.Clear();
            provider.DriveFanSpeed("asus-ryujin-lcd:radiator-fans", 59);
            Assert.True(hub.Flush());
            Assert.Empty(fake.Writes);

            // Shutdown hand-back sets safe fan duty
            provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
            Assert.Equal(
                RyujinCoolingProtocol.EncodeSetControllerDuty(ShutdownHandBack.SafeFanDuty)[..5],
                Assert.Single(fake.Writes)[..5]);

            // ReleaseForDisconnect clears _radWritten so a subsequent shutdown hand-back does not write radiator duty
            fake.Writes.Clear();
            provider.SetFanSpeed("asus-ryujin-lcd:radiator-fans", 40);
            Assert.True(hub.Flush());
            fake.Writes.Clear();
            provider.ReleaseForDisconnect();
            provider.HandBackForShutdown(TimeSpan.FromSeconds(1));
            Assert.Empty(fake.Writes);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Theory]
    [InlineData(RyujinCoolingProtocol.ProductId)]
    [InlineData(RyujinCoolingProtocol.ProductIdWhite)]
    public void Ryujin3_models_do_not_expose_radiator_fan_channel_or_poll_a0_a1(int pid)
    {
        var fake = new RyujinDeviceFake();
        var hub = new RyujinCoolingHub();
        hub.Attach(fake, pid);
        try
        {
            var provider = new RyujinCoolingProvider(hub);
            Assert.Equal(2, provider.GetFanChannels().Count);
            Assert.DoesNotContain(provider.GetFanChannels(), c => c.Id == "asus-ryujin-lcd:radiator-fans");

            Assert.True(hub.Poll());
            Assert.DoesNotContain(fake.Writes, w => w[1] is 0xA0 or 0xA1);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void Chunks_pads_last_chunk_to_4096_for_ryujin2_and_leaves_white_short()
    {
        // Capture #1472..#1498: 50,881 bytes -> 13 x 4096 (last chunk padded +2,367 zero bytes)
        var gif = new byte[50881];
        gif[0] = 0x47;
        gif[^1] = 0x3B;

        var padded = RyujinWhiteProtocol.Chunks(gif, padLastChunk: true).ToArray();
        Assert.Equal(13, padded.Length);
        Assert.All(padded, c => Assert.Equal(4096, c.Length));
        Assert.Equal(0x3B, padded[^1][1728]);
        Assert.All(padded[^1][1729..], b => Assert.Equal(0, b));

        var unpadded = RyujinWhiteProtocol.Chunks(gif, padLastChunk: false).ToArray();
        Assert.Equal(13, unpadded.Length);
        Assert.Equal(1729, unpadded[^1].Length);
        Assert.Equal(0x3B, unpadded[^1][^1]);
    }

    [Fact]
    public void Upload_with_pad_last_chunk_declares_exact_gif_size_and_sends_4096_last_chunk()
    {
        var gif = new byte[4096 + 100];
        gif[0] = 0x47;
        gif[^1] = 0x3B;

        var link = new ScriptedUploadLink();
        // Disk info before
        link.EnqueueRead(new byte[] { 0xEC, 0x71, 0x00 });
        link.EnqueueRead(new byte[] { 0xEE, 0x12, 0x00, 0x00 });
        link.EnqueueRead(DiskInfoReply(16040, 16040));
        // Mode check (already off slot 1)
        var mode = new byte[65];
        mode[0] = 0xEC; mode[1] = 0x50; mode[4] = 0x30; mode[5] = 0x14;
        link.EnqueueRead(mode);
        // Select, begin + erase event, size reply
        link.EnqueueRead(new byte[] { 0xEC, 0x72, 0x00 });
        link.EnqueueRead(new byte[] { 0xEC, 0x73, 0x00 });
        link.EnqueueRead(new byte[] { 0xEE, 0x13, 0x00, 0x01 });
        link.EnqueueRead(new byte[] { 0xEC, 0x7F, 0x00, 0x00, 0x10 });
        // 2 chunk acks
        link.EnqueueRead(new byte[] { 0xEE, 0x14, 0x00, 0x00, 0x10 });
        link.EnqueueRead(new byte[] { 0xEE, 0x14, 0x00, 0x00, 0x08 });
        // Commit + event + disk info after (free dropped)
        link.EnqueueRead(new byte[] { 0xEC, 0x73, 0x00 });
        link.EnqueueRead(new byte[] { 0xEE, 0x13, 0x00, 0xFF });
        link.EnqueueRead(new byte[] { 0xEC, 0x71, 0x00 });
        link.EnqueueRead(new byte[] { 0xEE, 0x12, 0x00, 0x00 });
        link.EnqueueRead(DiskInfoReply(16040, 16035));

        var display = new RyujinWhiteDisplay(link, _ => { }, _ => { })
        {
            ModelName = RyujinCoolingProtocol.ModelRyujin2,
            PadLastChunk = true,
        };
        var result = display.Upload(gif, RyujinWhiteProtocol.DefaultSlot, 0, null, CancellationToken.None);

        Assert.True(result.Ok);
        var sizeCmd = Assert.Single(link.Reports, r => r[1] == 0x7F);
        int declared = sizeCmd[3] | (sizeCmd[4] << 8) | (sizeCmd[5] << 16);
        Assert.Equal(gif.Length, declared);
        Assert.Equal(2, link.Chunks.Count);
        Assert.Equal(4096, link.Chunks[0].Length);
        Assert.Equal(4096, link.Chunks[1].Length);
        Assert.Equal(0x3B, link.Chunks[1][99]);
        Assert.All(link.Chunks[1][100..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Route_validation_enforces_ryujin2_rules_without_regressing_white_or_extreme()
    {
        // Ryujin II
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50 }, RyujinDisplayProfile.Ryujin2));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { SensorCount = 3 }, RyujinDisplayProfile.Ryujin2));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, RyujinDisplayProfile.Ryujin2));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Theme = 3 }, RyujinDisplayProfile.Ryujin2));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Slots = new List<string> { "cpu-temp", "gpu-temp", "pump-rpm" } }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 0 }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Theme = 2 }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "monitor" }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "default" }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "image" }, RyujinDisplayProfile.Ryujin2));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Slots = new List<string> { "cpu-temp", "gpu-temp", "liquid-temp", "pump-rpm" } }, RyujinDisplayProfile.Ryujin2));

        // White unchanged
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Theme = 0 }, RyujinDisplayProfile.White));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, RyujinDisplayProfile.White));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "monitor" }, RyujinDisplayProfile.White));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50, ScreenMode = "default" }, RyujinDisplayProfile.White));

        // Extreme unchanged
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Theme = 0 }, RyujinDisplayProfile.Extreme));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 180 }, RyujinDisplayProfile.Extreme));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90, SensorCount = 2 }, RyujinDisplayProfile.Extreme));
    }

    [Fact]
    public async Task Worker_failed_hw_monitor_refresh_pauses_without_tight_loop()
    {
        var fake = new WorkerRyujin2Fake();
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.RyujinDisplay.Ryujin2ScreenMode = RyujinCoolingWorker.ModeMonitor);
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new Ryujin2HidEnumerator(fake), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new SinglePidUsb(0x1988)), store, new StubSensorProvider())
        {
            HwMonitorRefreshIntervalMs = 40,
            WhiteReplyTimeoutMs = 40,
        };
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            // Wait for initial commit (EC 51 21).
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Any(w => w[1] == 0x51 && w[2] == 0x21), 5000));

            // Make subsequent EC 53 writes fail (no reply -> timeout).
            fake.FailHwMonitor = true;
            int ec52Before = fake.Writes.Count(w => w[1] == 0x52);
            int ec53Before = fake.Writes.Count(w => w[1] == 0x53);

            // Wait for the one failing refresh attempt.
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Count(w => w[1] == 0x53) > ec53Before, 5000));
            int cyclesAtFail = worker.Cycles;
            int ec53AfterFail = fake.Writes.Count(w => w[1] == 0x53);

            // Sleep 200ms (5x refresh interval): must NOT tight-loop or retry EC 53.
            await Task.Delay(200);
            Assert.Equal(ec53AfterFail, fake.Writes.Count(w => w[1] == 0x53));
            Assert.Equal(ec52Before, fake.Writes.Count(w => w[1] == 0x52));
            Assert.True(worker.Cycles - cyclesAtFail <= 2, $"Expected no tight loop, saw {worker.Cycles - cyclesAtFail} cycles");

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Worker_leaving_hw_monitor_stops_refresh_even_when_switch_fails()
    {
        var fake = new WorkerRyujin2Fake();
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.RyujinDisplay.Ryujin2ScreenMode = RyujinCoolingWorker.ModeMonitor);
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new Ryujin2HidEnumerator(fake), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new SinglePidUsb(0x1988)), store, new StubSensorProvider())
        {
            HwMonitorRefreshIntervalMs = 40,
            WhiteReplyTimeoutMs = 40,
        };
        gate.SetEnabled("asus-ryujin-extreme", true);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Any(w => w[1] == 0x51 && w[2] == 0x21), 5000));

            // Fail PlayDefault (EC 5D), then leave monitor mode.
            fake.FailPlayDefault = true;
            store.Update(s => s.Devices.RyujinDisplay.Ryujin2ScreenMode = RyujinCoolingWorker.ModeDefault);
            hub.Wake.Release();

            // Wait for the failed EC 5D attempt.
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Any(w => w[1] == 0x5D), 5000));
            int ec53AfterLeave = fake.Writes.Count(w => w[1] == 0x53);

            // Sleep 200ms (5x refresh interval): refresh must stay stopped despite failed switch.
            await Task.Delay(200);
            Assert.Equal(ec53AfterLeave, fake.Writes.Count(w => w[1] == 0x53));

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    private sealed class WorkerRyujin2Fake : IHidDevice
    {
        private readonly ConcurrentQueue<byte[]> _replies = new();
        public ConcurrentQueue<byte[]> Writes { get; } = new();
        public volatile bool FailHwMonitor;
        public volatile bool FailPlayDefault;

        public int VendorId => RyujinCoolingProtocol.VendorId;
        public int ProductId => RyujinCoolingProtocol.ProductIdRyujin2;
        public string Path => @"\\?\hid#vid_0b05&pid_1988&mi_01#fake";
        public string? Serial => "RYUJIN2-WORKER";
        public int UsagePage => RyujinCoolingProtocol.Ryujin2UsagePage;
        public int Usage => RyujinCoolingProtocol.Ryujin2Usage;
        public int LastWriteError => 0;

        public bool Write(ReadOnlySpan<byte> data)
        {
            var copy = data.ToArray();
            Writes.Enqueue(copy);
            if (copy.Length < 2) return true;
            byte cmd = copy[1];
            if (FailHwMonitor && cmd is 0x53 or 0x52) return true; // drop reply
            if (FailPlayDefault && cmd == 0x5D) return true; // drop reply
            byte[]? reply = cmd switch
            {
                0xDC => StatusReport(0x01),
                0xD0 => MakeModeReply(),
                0x82 => MakeFwReply(),
                0x99 => MakeStatusReply(),
                0x9A => MakeDutyReply(),
                0xA0 => new byte[65] { 0xEC, 0x20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                0xA1 => new byte[65] { 0xEC, 0x21, 0, 0, 0x4F, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                0x53 => new byte[] { 0xEC, 0x53, 0x00 },
                0x52 => new byte[] { 0xEC, 0x52, 0x00 },
                0x51 => new byte[] { 0xEC, 0x51, 0x00 },
                0x5D => new byte[] { 0xEC, 0x5D, 0x00 },
                _ => null,
            };
            if (reply is not null) _replies.Enqueue(reply);
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (timeoutMs == 0 || !_replies.TryDequeue(out var next)) return 0;
            next.CopyTo(buffer);
            return next.Length;
        }

        public bool SetFeature(ReadOnlySpan<byte> data) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> data) => true;
        public void Dispose() { }

        private static byte[] MakeModeReply() { var r = new byte[65]; r[0] = 0xEC; r[1] = 0x50; r[3] = 0x01; r[4] = 0x30; r[5] = 0x14; return r; }
        private static byte[] MakeFwReply() { var r = new byte[65]; r[0] = 0xEC; r[1] = 0x02; Encoding.ASCII.GetBytes("AURJ1-S750-0104").CopyTo(r, 3); return r; }
        private static byte[] MakeStatusReply() { var r = new byte[65]; r[0] = 0xEC; r[1] = 0x19; r[3] = 30; r[4] = 5; r[5] = 0x60; r[6] = 0x09; r[7] = 0xB0; r[8] = 0x04; return r; }
        private static byte[] MakeDutyReply() { var r = new byte[65]; r[0] = 0xEC; r[1] = 0x1A; r[4] = 50; r[5] = 30; return r; }
    }

    private sealed class SinglePidUsb : IUsbEnumerator
    {
        private readonly int _pid;
        public SinglePidUsb(int pid) => _pid = pid;
        public List<UsbDeviceEntry> Enumerate() => new() { new() { VendorId = 0x0B05, ProductId = _pid } };
    }

    private sealed class Ryujin2HidEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        public Ryujin2HidEnumerator(IHidDevice device) => _device = device;
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != 0x1988 ? Array.Empty<HidDeviceInfo>() : new[]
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
        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(0x0B05, 0x1988);
        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }

    private static byte[] DiskInfoReply(uint totalKb, uint freeKb)
    {
        var r = new byte[65];
        r[0] = 0xEC;
        r[1] = 0x71;
        r[2] = 0x00;
        r[3] = 0x01;
        BitConverter.TryWriteBytes(r.AsSpan(4, 4), totalKb);
        BitConverter.TryWriteBytes(r.AsSpan(8, 4), freeKb);
        return r;
    }

    private sealed class ScriptedUploadLink : IRyujinUploadLink
    {
        private readonly Queue<byte[]> _reads = new();
        public List<byte[]> Reports { get; } = new();
        public List<byte[]> Chunks { get; } = new();
        public int LastWriteError => 0;
        public int LastBulkError => 0;

        public void EnqueueRead(byte[] report) => _reads.Enqueue(report);

        public bool WriteReport(byte[] report)
        {
            Reports.Add(report.ToArray());
            return true;
        }

        public void Pause(int ms) { }

        public int ReadReport(Span<byte> buffer, int timeoutMs)
        {
            if (timeoutMs == 0 || _reads.Count == 0)
            {
                return 0;
            }
            var next = _reads.Dequeue();
            next.CopyTo(buffer);
            return next.Length;
        }

        public bool WriteChunk(ReadOnlySpan<byte> chunk)
        {
            Chunks.Add(chunk.ToArray());
            return true;
        }
    }
}
