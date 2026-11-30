using System;
using System.IO;
using Nexus.Service.Peripherals.CorsairLink;
using Nexus.Service.Peripherals.JpegPanels;

namespace Nexus.Service.Tests.Panel.Streams;

public class CorsairLinkLcdWedgeMitigationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wedge-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static byte[] NoisyJpeg(int seed)
    {
        var rng = new Random(seed);
        var frame = new byte[CorsairLinkLcd.PanelWidth * CorsairLinkLcd.PanelHeight * 4];
        rng.NextBytes(frame);
        using var encoder = new BgraJpegEncoder(CorsairLinkLcd.PanelWidth, CorsairLinkLcd.PanelHeight);
        return encoder.Encode(frame).ToArray();
    }

    private (CorsairLinkLcd lcd, CorsairLinkLcdPanelTests.RecordingHidDevice device, long[] clock) Attach()
    {
        var (lcd, device) = CorsairLinkLcdPanelTests.AttachLcd();
        var clock = new long[] { 1000 };
        lcd.NowMs = () => clock[0];
        lcd.WedgeDirectory = _dir;
        return (lcd, device, clock);
    }

    [Fact]
    public void Identical_frame_is_skipped_until_the_keepalive_interval_passes()
    {
        var (lcd, device, clock) = Attach();
        var jpeg = NoisyJpeg(1);

        Assert.True(lcd.SendFrame(jpeg));
        var afterFirst = device.Writes.Count;
        Assert.True(afterFirst > 0);

        clock[0] += CorsairLinkLcd.KeepaliveResendMs - 1;
        Assert.True(lcd.SendFrame(jpeg));
        Assert.Equal(afterFirst, device.Writes.Count);

        clock[0] += 1;
        Assert.True(lcd.SendFrame(jpeg));
        Assert.Equal(afterFirst * 2, device.Writes.Count);
    }

    [Fact]
    public void Changed_frame_is_always_sent()
    {
        var (lcd, device, _) = Attach();

        lcd.SendFrame(NoisyJpeg(1));
        var afterFirst = device.Writes.Count;
        lcd.SendFrame(NoisyJpeg(2));

        Assert.True(device.Writes.Count > afterFirst);
    }

    [Fact]
    public void Screen_select_forgets_the_last_frame_so_the_repaint_goes_out()
    {
        var (lcd, device, _) = Attach();
        var jpeg = NoisyJpeg(1);
        lcd.SendFrame(jpeg);
        var afterFirst = device.Writes.Count;

        lcd.SelectHandBackScreen(false);
        lcd.SendFrame(jpeg);

        Assert.Equal(afterFirst * 2, device.Writes.Count);
    }

    [Fact]
    public void Failed_frame_is_re_encoded_and_the_failing_bytes_are_never_resent()
    {
        var (lcd, device, _) = Attach();
        var jpeg = NoisyJpeg(1);

        device.FailWrites = true;
        Assert.False(lcd.SendFrame(jpeg));
        device.FailWrites = false;

        Assert.True(lcd.SendFrame(jpeg));
        var wire = Reassemble(device);
        Assert.NotEqual(CorsairLinkLcd.HashFrame(jpeg), CorsairLinkLcd.HashFrame(wire));
        Assert.Equal(0xFF, wire[0]);
        Assert.Equal(0xD8, wire[1]);
    }

    [Fact]
    public void A_failed_retry_steps_the_quality_down_again()
    {
        var (lcd, device, _) = Attach();
        var jpeg = NoisyJpeg(1);

        device.FailWrites = true;
        lcd.SendFrame(jpeg);
        device.FailWrites = false;
        lcd.SendFrame(NoisyJpeg(2));
        device.FailWrites = true;
        lcd.SendFrame(jpeg);
        device.FailWrites = false;
        lcd.SendFrame(jpeg);

        var wire = Reassemble(device);
        var q80 = JpegRequality.Reencode(jpeg, CorsairLinkLcd.RetryQualities[0])!;
        var q75 = JpegRequality.Reencode(jpeg, CorsairLinkLcd.RetryQualities[1])!;
        Assert.NotEqual(CorsairLinkLcd.HashFrame(q80), CorsairLinkLcd.HashFrame(wire));
        Assert.Equal(CorsairLinkLcd.HashFrame(q75), CorsairLinkLcd.HashFrame(wire));
    }

    [Fact]
    public void Failing_frames_are_saved_and_capped()
    {
        var (lcd, device, _) = Attach();

        for (var i = 0; i < CorsairLinkLcd.MaxSavedFrames + 3; i++)
        {
            device.FailWrites = true;
            lcd.SendFrame(NoisyJpeg(100 + i));
            device.FailWrites = false;
            lcd.SendFrame(NoisyJpeg(500 + i));
        }

        var files = Directory.GetFiles(_dir, CorsairLinkLcd.WedgeFilePattern);
        Assert.Equal(CorsairLinkLcd.MaxSavedFrames, files.Length);
        var name = Path.GetFileName(files[0]);
        Assert.Contains("B-qsrc-", name);
        Assert.NotEmpty(Convert.FromBase64String(File.ReadAllText(files[0])));
    }

    private static byte[] Reassemble(CorsairLinkLcdPanelTests.RecordingHidDevice device)
    {
        // The last frame on the wire is the trailing run of chunks that starts at chunk index 0.
        var start = device.Writes.FindLastIndex(w => w[4] == 0);
        var bytes = new System.Collections.Generic.List<byte>();
        for (var i = start; i < device.Writes.Count; i++)
        {
            var w = device.Writes[i];
            var len = w[6] | (w[7] << 8);
            bytes.AddRange(w.AsSpan(8, len).ToArray());
        }
        return bytes.ToArray();
    }
}

public class CorsairLinkLcdWedgeFollowupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wedge-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Writes_failing_on_a_gone_handle_do_not_poison_the_frames_behind_the_first_failure()
    {
        var (lcd, device) = CorsairLinkLcdPanelTests.AttachLcd();
        lcd.WedgeDirectory = _dir;
        device.FailWrites = true;

        lcd.SendFrame(new byte[] { 0xFF, 0xD8, 0x01 });
        lcd.SendFrame(new byte[] { 0xFF, 0xD8, 0x02 });
        lcd.SendFrame(new byte[] { 0xFF, 0xD8, 0x03 });

        Assert.Single(Directory.GetFiles(_dir, CorsairLinkLcd.WedgeFilePattern));
    }

    [Fact]
    public void A_poisoned_frame_that_cannot_be_re_encoded_is_never_resent()
    {
        var (lcd, device) = CorsairLinkLcdPanelTests.AttachLcd();
        lcd.WedgeDirectory = _dir;
        var junk = new byte[] { 0xFF, 0xD8, 0x01 };
        device.FailWrites = true;
        lcd.SendFrame(junk);
        device.FailWrites = false;
        var before = device.Writes.Count;

        Assert.True(lcd.SendFrame(junk));

        Assert.Equal(before, device.Writes.Count);
    }
}
