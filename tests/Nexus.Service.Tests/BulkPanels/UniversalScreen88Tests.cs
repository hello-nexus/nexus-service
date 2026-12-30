using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.BulkPanels;
using SkiaSharp;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class UniversalScreen88Tests
{
    [Fact]
    public void Connect_runs_the_lconnect_apply_sequence_and_comes_up_landscape()
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();

        var geometry = driver.Connect(pipe, null);

        Assert.Equal((1920, 480), geometry);
        Assert.Equal(
            new byte[]
            {
                UniversalScreen88Protocol.CommandGetVersion,
                UniversalScreen88Protocol.CommandStopPlay,
                UniversalScreen88Protocol.CommandRotate,
                UniversalScreen88Protocol.CommandSetClock,
                UniversalScreen88Protocol.CommandStopClock,
                UniversalScreen88Protocol.CommandPushPng,
            },
            pipe.Commands);
        Assert.Equal(UniversalScreen88Protocol.RotateLandscape, pipe.Params[2][0]);
        Assert.Equal("lianli88_0001_0023", driver.Firmware);
    }

    [Fact]
    public void Portrait_mount_drives_the_native_strip_untouched()
    {
        var driver = new UniversalScreen88Driver();
        driver.BindPortrait(() => true);
        var pipe = new GlassPipe();

        Assert.Equal((480, 1920), driver.Connect(pipe, null));
        Assert.Equal(UniversalScreen88Protocol.RotatePortrait, pipe.Params[2][0]);

        pipe.Clear();
        Assert.True(driver.SendFrame(pipe, null, Quadrants(480, 1920)));
        var shown = DecodeJpeg(pipe.Payloads.Single());
        Assert.Equal((480, 1920), (shown.Width, shown.Height));
        Assert.True(IsRed(shown.GetPixel(10, 10)));
    }

    [Fact]
    public void A_refused_frame_write_clears_the_pipe_halt_and_is_retried_once()
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        driver.Connect(pipe, null);
        pipe.Clear();
        pipe.FailWrites = 1;

        Assert.True(driver.SendFrame(pipe, null, Quadrants(1920, 480)));

        Assert.Equal(1, pipe.HaltsCleared);
        Assert.Single(pipe.Payloads);
    }

    [Fact]
    public void A_frame_write_that_still_fails_after_the_halt_is_cleared_is_rejected()
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        driver.Connect(pipe, null);
        pipe.FailWrites = 2;

        Assert.False(driver.SendFrame(pipe, null, Quadrants(1920, 480)));
    }

    [Fact]
    public void A_glass_that_never_answers_is_not_connected()
    {
        var driver = new UniversalScreen88Driver();

        Assert.Null(driver.Connect(new GlassPipe { Answers = false }, null));
    }

    [Fact]
    public void Landscape_frames_turn_a_quarter_clockwise_into_the_portrait_framebuffer()
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        driver.Connect(pipe, null);
        pipe.Clear();

        Assert.True(driver.SendFrame(pipe, null, Quadrants(1920, 480)));

        var shown = DecodeJpeg(pipe.Payloads.Single());
        Assert.Equal((480, 1920), (shown.Width, shown.Height));
        // The landscape top-left (red) lands top-right once turned clockwise: upright on the glass (camera-checked).
        Assert.True(IsRed(shown.GetPixel(469, 10)));
        Assert.False(IsRed(shown.GetPixel(10, 10)));
    }

    [Theory]
    [InlineData(100, 0x32)]
    [InlineData(50, 0x19)]
    [InlineData(0, 0)]
    public void Brightness_is_sent_as_half_the_percent(int percent, byte wire)
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        driver.Connect(pipe, null);
        pipe.Clear();

        Assert.True(driver.SetBrightness(pipe, null, percent));

        Assert.Equal(UniversalScreen88Protocol.CommandBrightness, pipe.Commands.Single());
        Assert.Equal(wire, pipe.Params.Single()[0]);
    }

    [Fact]
    public void Release_after_a_session_reboots_the_glass_to_its_own_screen()
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        driver.Connect(pipe, null);
        pipe.Clear();

        driver.Disconnect(pipe, null);

        Assert.Equal(new[] { UniversalScreen88Protocol.CommandStopPlay, UniversalScreen88Protocol.CommandReboot }, pipe.Commands);
    }

    [Fact]
    public void A_retired_glass_without_a_session_is_left_alone_and_never_retaken()
    {
        var driver = new UniversalScreen88Driver();
        driver.Retire();
        var pipe = new GlassPipe();

        Assert.Null(driver.Connect(pipe, null));
        driver.Disconnect(pipe, null);

        Assert.Empty(pipe.Commands);
    }

    [Fact]
    public void A_mounting_change_renegotiates_on_the_open_pipe_without_a_reboot()
    {
        var portrait = false;
        var driver = new UniversalScreen88Driver();
        driver.BindPortrait(() => portrait);
        var pipe = new GlassPipe();
        using var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(pipe, null));
        Assert.False(driver.GeometryStale);

        portrait = true;
        Assert.True(driver.GeometryStale);
        pipe.Clear();
        Assert.True(hub.Renegotiate());

        Assert.Equal((480, 1920), (hub.Width, hub.Height));
        Assert.False(driver.GeometryStale);
        Assert.DoesNotContain(UniversalScreen88Protocol.CommandReboot, pipe.Commands);
    }

    [Fact]
    public void Frames_rendered_for_the_old_mounting_are_dropped_until_the_session_is_remade()
    {
        var portrait = false;
        var driver = new UniversalScreen88Driver();
        driver.BindPortrait(() => portrait);
        var pipe = new GlassPipe();
        using var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        var landscape = Quadrants(1920, 480);
        pipe.Clear();

        transport.Write(landscape);
        Assert.Single(pipe.Payloads);

        portrait = true;
        Assert.True(hub.Renegotiate());
        pipe.Clear();
        transport.Write(landscape);

        Assert.Empty(pipe.Payloads);
    }

    // The quarter turn of the strip is its firmware portrait mode, so the frame only ever takes the half turn.
    private static byte[] FramePushedWith(int rotation)
    {
        var driver = new UniversalScreen88Driver();
        var pipe = new GlassPipe();
        using var hub = new BulkPanelHub(driver);
        Assert.True(hub.Attach(pipe, null));
        using var transport = new BulkPanelStreamTransport(hub, "serial");
        transport.BindOrientation(() => (rotation, false));
        pipe.Clear();

        transport.Write(Quadrants(1920, 480));

        return pipe.Payloads.Single().ToArray();
    }

    [Fact]
    public void A_quarter_turn_leaves_the_frame_to_the_firmware_portrait_mode()
    {
        Assert.Equal(FramePushedWith(0), FramePushedWith(90));
        Assert.Equal(FramePushedWith(180), FramePushedWith(270));
        Assert.NotEqual(FramePushedWith(0), FramePushedWith(180));
    }

    [Fact]
    public void Discovery_offers_a_widget_panel_that_can_go_portrait()
    {
        using var hub = new BulkPanelHub(new UniversalScreen88Driver());
        hub.Attach(new GlassPipe(), null);

        var profile = new BulkPanelDiscovery(hub).Discover().Single().Profile;

        Assert.Equal(PanelSurfaces.Monitor, profile.Surface);
        Assert.Equal((1920, 480), (profile.CssWidth, profile.CssHeight));
        Assert.True(profile.SupportsBrightness);
        Assert.True(profile.BuildCapabilities().SupportsPortrait);
        // The real density keeps the grid at four rows; the monitor estimate would give eight.
        Assert.Equal(225, profile.BuildCapabilities().Dpi);
    }

    // ── 8.8 golden output: commands, params and payloads (not timestamps or the clock), from an independent rotation ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Screen88_sends_its_connect_sequence_and_frames_byte_for_byte(bool portrait)
    {
        var driver = new UniversalScreen88Driver();
        driver.BindPortrait(() => portrait);
        var pipe = new GlassPipe();

        driver.Connect(pipe, null);

        using var empty = Nexus.Service.Rendering.RenderKit.NewImage(480, 1920);
        var overlay = Nexus.Service.Rendering.RenderKit.EncodePng(empty);
        Assert.Equal(
            new byte[]
            {
                UniversalScreen88Protocol.CommandGetVersion,
                UniversalScreen88Protocol.CommandStopPlay,
                UniversalScreen88Protocol.CommandRotate,
                UniversalScreen88Protocol.CommandSetClock,
                UniversalScreen88Protocol.CommandStopClock,
                UniversalScreen88Protocol.CommandPushPng,
            },
            pipe.Commands);
        Assert.Equal(overlay, pipe.Payloads.Single());
        Assert.Equal(new byte[32], pipe.Params[0]);
        Assert.Equal(new byte[32], pipe.Params[1]);
        Assert.Equal(Params(portrait ? UniversalScreen88Protocol.RotatePortrait : UniversalScreen88Protocol.RotateLandscape), pipe.Params[2]);
        Assert.Equal(new byte[32], pipe.Params[4]);
        Assert.Equal(Params(BigEndian(overlay.Length)), pipe.Params[5]);

        var (width, height) = portrait ? (480, 1920) : (1920, 480);
        var frame = Gradient(width, height);
        pipe.Clear();
        Assert.True(driver.SendFrame(pipe, null, frame));

        // Landscape turns a quarter clockwise into the native portrait framebuffer; portrait goes as is.
        var native = new byte[480 * 1920 * 4];
        for (int ny = 0; ny < 1920; ny++)
        {
            for (int nx = 0; nx < 480; nx++)
            {
                var src = portrait ? ((ny * 480) + nx) * 4 : (((479 - nx) * 1920) + ny) * 4;
                frame.AsSpan(src, 4).CopyTo(native.AsSpan(((ny * 480) + nx) * 4));
            }
        }
        using var encoder = new Nexus.Service.Peripherals.JpegPanels.BgraJpegEncoder(480, 1920, 85);
        var jpeg = encoder.Encode(native).ToArray();
        Assert.Equal(new[] { UniversalScreen88Protocol.CommandPushJpeg }, pipe.Commands);
        Assert.Equal(Params(BigEndian(jpeg.Length)), pipe.Params.Single());
        Assert.Equal(jpeg, pipe.Payloads.Single());
    }

    private static byte[] Params(params byte[] head)
    {
        var all = new byte[32];
        head.CopyTo(all, 0);
        return all;
    }

    private static byte[] BigEndian(int value) =>
        new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };

    /// <summary>Varies along both axes, so a wrong turn or flip changes the bytes.</summary>
    private static byte[] Gradient(int width, int height)
    {
        var frame = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                frame[i] = (byte)x;
                frame[i + 1] = (byte)y;
                frame[i + 2] = (byte)((x * 7) + (y * 3));
                frame[i + 3] = 255;
            }
        }
        return frame;
    }

    // ── 9.2 LCD Kit (1CBE:A092): the same protocol on its own native portrait glass ──

    [Fact]
    public void Each_model_keeps_its_own_id_pid_and_geometry()
    {
        var us88 = new UniversalScreen88Driver();
        var us92 = new UniversalScreen88Driver(UniversalScreenModel.Screen92);

        Assert.Equal(("lianli-screen88", "Lian Li Universal Screen 8.8", 225d), (us88.HandlerId, us88.Name, us88.Dpi));
        Assert.Equal(new[] { 0xA088 }, us88.ProductIds);
        Assert.Equal((480, 1920), (UniversalScreenModel.Screen88.Width, UniversalScreenModel.Screen88.Height));
        Assert.Equal(("lianli-screen92", "Lian Li 9.2 LCD Kit", 215d), (us92.HandlerId, us92.Name, us92.Dpi));
        Assert.Equal(new[] { 0xA092 }, us92.ProductIds);
        Assert.Equal(us88.VendorId, us92.VendorId);
    }

    [Theory]
    [InlineData(false, 480, 1920)]
    [InlineData(true, 462, 1920)]
    public void Connect_clears_the_overlay_with_a_png_the_size_of_the_glass(bool screen92, int width, int height)
    {
        var driver = screen92 ? new UniversalScreen88Driver(UniversalScreenModel.Screen92) : new UniversalScreen88Driver();
        var pipe = new GlassPipe();

        driver.Connect(pipe, null);

        using var overlay = SKBitmap.Decode(pipe.Payloads.Single());
        Assert.Equal((width, height), (overlay.Width, overlay.Height));
    }

    [Fact]
    public void Screen92_comes_up_landscape_and_turns_frames_a_quarter_counter_clockwise()
    {
        var driver = new UniversalScreen88Driver(UniversalScreenModel.Screen92);
        var pipe = new GlassPipe();

        Assert.Equal((1920, 462), driver.Connect(pipe, null));
        Assert.Equal(UniversalScreen88Protocol.RotateLandscape, pipe.Params[2][0]);
        pipe.Clear();

        Assert.True(driver.SendFrame(pipe, null, Quadrants(1920, 462)));

        // The 8.8's clockwise quarter plus a half turn: the content's top-left lands at the framebuffer's bottom-left.
        var shown = DecodeJpeg(pipe.Payloads.Single());
        Assert.Equal((462, 1920), (shown.Width, shown.Height));
        Assert.True(IsRed(shown.GetPixel(10, 1909)));
        Assert.False(IsRed(shown.GetPixel(451, 10)));
        Assert.False(IsRed(shown.GetPixel(10, 10)));
    }

    [Fact]
    public void Screen92_portrait_mount_half_turns_the_native_glass()
    {
        var driver = new UniversalScreen88Driver(UniversalScreenModel.Screen92);
        driver.BindPortrait(() => true);
        var pipe = new GlassPipe();

        Assert.Equal((462, 1920), driver.Connect(pipe, null));
        Assert.Equal(UniversalScreen88Protocol.RotatePortrait, pipe.Params[2][0]);

        pipe.Clear();
        Assert.True(driver.SendFrame(pipe, null, Quadrants(462, 1920)));
        var shown = DecodeJpeg(pipe.Payloads.Single());
        Assert.Equal((462, 1920), (shown.Width, shown.Height));
        Assert.True(IsRed(shown.GetPixel(451, 1909)));
        Assert.False(IsRed(shown.GetPixel(10, 10)));
    }

    [Fact]
    public void Only_the_screen92_takes_the_half_turn()
    {
        Assert.False(UniversalScreenModel.Screen88.HalfTurned);
        Assert.True(UniversalScreenModel.Screen92.HalfTurned);
    }

    [Fact]
    public void Screen92_discovery_offers_its_own_strip_panel()
    {
        using var hub = new BulkPanelHub(new UniversalScreen88Driver(UniversalScreenModel.Screen92));
        hub.Attach(new GlassPipe(), null);

        var profile = new BulkPanelDiscovery(hub).Discover().Single().Profile;
        var caps = profile.BuildCapabilities();

        Assert.Equal(PanelSurfaces.Monitor, profile.Surface);
        Assert.Equal((1920, 462), (profile.CssWidth, profile.CssHeight));
        Assert.Equal("lianli-screen92", caps.Family);
        Assert.True(caps.SupportsPortrait);
        Assert.Equal(215, caps.Dpi);
        Assert.True(Nexus.Service.Panel.PanelLayoutDefaults.IsStrip(profile.Surface, profile.CssWidth, profile.CssHeight));
    }

    // ── bezel LEDs (OpenRGB "Lian Li Universal Screen") ──

    [Fact]
    public void Ring_positions_follow_the_camera_map()
    {
        var (u, v) = UniversalScreenRing.Positions();

        Assert.Equal(60, u.Length);
        // LED 0 on the top edge 60% across, running left.
        Assert.Equal(0f, v[0]);
        Assert.InRange(u[0], 0.58f, 0.62f);
        Assert.True(u[1] < u[0]);
        // 15-20 down the left edge, 21-44 along the bottom, 45-50 up the right, 51-59 along the top.
        Assert.All(Enumerable.Range(15, 6), i => Assert.Equal(0f, u[i]));
        Assert.All(Enumerable.Range(21, 24), i => Assert.Equal(1f, v[i]));
        Assert.All(Enumerable.Range(45, 6), i => Assert.Equal(1f, u[i]));
        Assert.All(Enumerable.Range(51, 9), i => Assert.Equal(0f, v[i]));
        Assert.True(v[45] > v[50]);
        Assert.Equal(60, u.Zip(v).Distinct().Count());
    }

    [Fact]
    public void Only_the_screen_bezel_gets_the_frame_layout()
    {
        var bezel = new RgbDevice { Name = "Lian Li Universal Screen", LedCount = 60 };
        var strip = new RgbDevice { Name = "Some Strip", LedCount = 60 };

        Assert.Equal(60, LedUvComputer.ComputeDefaults(bezel).ledU.Length);
        Assert.Empty(LedUvComputer.ComputeDefaults(strip).ledU);
        var (_, _, w, h) = OpenRgbLightingDeviceProvider.DefaultCardLayout(0, bezel);
        Assert.Equal(4f, w / h);
        Assert.Equal(OpenRgbLightingDeviceProvider.DefaultCardLayout(0), OpenRgbLightingDeviceProvider.DefaultCardLayout(0, strip));
    }

    internal static byte[] Quadrants(int width, int height)
    {
        var frame = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                var red = x < width / 2 && y < height / 2;
                frame[i] = red ? (byte)0 : (byte)255;
                frame[i + 1] = red ? (byte)0 : (byte)255;
                frame[i + 2] = 255;
                frame[i + 3] = 255;
            }
        }
        return frame;
    }

    private static SKBitmap DecodeJpeg(byte[] jpeg) => TestImages.Decode(jpeg);

    private static bool IsRed(SKColor p) => p.Red > 200 && p.Green < 60 && p.Blue < 60;

    /// <summary>Decrypts each command header, answers it like the glass does, and keeps any payload after the header.</summary>
    internal sealed class GlassPipe : IBulkUsbPipe
    {
        private readonly Queue<byte[]> _pending = new();
        public bool Answers { get; set; } = true;
        public List<byte> Commands { get; } = new();
        public List<byte[]> Params { get; } = new();
        public List<byte[]> Payloads { get; } = new();

        public void Clear()
        {
            Commands.Clear();
            Params.Clear();
            Payloads.Clear();
        }

        public int FailWrites { get; set; }
        public int HaltsCleared { get; private set; }

        public bool ClearHalt(byte pipeId)
        {
            HaltsCleared++;
            return true;
        }

        public bool Write(ReadOnlySpan<byte> data)
        {
            if (FailWrites > 0)
            {
                FailWrites--;
                return false;
            }
#pragma warning disable CA5351 // The glass's own framing.
            using var des = System.Security.Cryptography.DES.Create();
#pragma warning restore CA5351
            des.Key = des.IV = System.Text.Encoding.ASCII.GetBytes("slv3tuzx");
            des.Mode = System.Security.Cryptography.CipherMode.CBC;
            des.Padding = System.Security.Cryptography.PaddingMode.None;
            using var decryptor = des.CreateDecryptor();
            var plain = decryptor.TransformFinalBlock(data[..504].ToArray(), 0, 504);
            Commands.Add(plain[0]);
            Params.Add(plain[8..40]);
            if (data.Length > UniversalScreen88Protocol.PacketLength)
            {
                Payloads.Add(data[UniversalScreen88Protocol.PacketLength..].ToArray());
            }
            if (Answers)
            {
                var reply = new byte[512];
                reply[0] = plain[0];
                reply[1] = 0xC8;
                if (plain[0] == UniversalScreen88Protocol.CommandGetVersion)
                {
                    "lianli88_0001_0023"u8.CopyTo(reply.AsSpan(8));
                }
                _pending.Enqueue(reply);
            }
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => Write(data);

        public int WriteCounted(byte pipeId, ReadOnlySpan<byte> data) => Write(data) ? data.Length : 0;

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (!_pending.TryDequeue(out var reply))
            {
                Thread.Sleep(Math.Min(timeoutMs, 5));
                return 0;
            }
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public void Dispose() { }
    }
}
