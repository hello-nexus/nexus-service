using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Strimer;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Strimer;

/// <summary>
/// Verifies the TickCustom call sequence: per changed zone, color data followed immediately
/// by a Direct mode-set, then a single apply-latch; nothing when no zone changed.
/// </summary>
public class StrimerFrameWriterTests
{
    private readonly StrimerTransportSpy _spy = new();
    private readonly StrimerHub _hub = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly StrimerLightingFrameWriter _writer;

    public StrimerFrameWriterTests()
    {
        _hub.Attach(_spy);
        _store.Update(s => s.Devices.StrimerLighting.Mode = "custom");
        var provider = new StrimerLightingDeviceProvider(new StrimerUnits(_hub), _store, new Np50IdentifyTracker());
        _writer = new StrimerLightingFrameWriter(new LightingEngine(), new StrimerUnits(_hub), _store, new Np50IdentifyTracker(), provider);
    }

    [Fact]
    public void TickCustom_emits_25_writes_for_12_zones_plus_latch()
    {
        _writer.TickCustom(_store.Load(), System.Array.Empty<DeviceFrame>(), new MasterLevel(1f, false));
        // 12 zones * 2 (color + effect commit) + 1 apply latch
        Assert.Equal(25, _spy.Calls.Count);
    }

    [Fact]
    public void TickCustom_sends_color_then_direct_mode_commit_per_zone()
    {
        _writer.TickCustom(_store.Load(), System.Array.Empty<DeviceFrame>(), new MasterLevel(1f, false));
        var calls = _spy.Calls;
        for (var zone = 0; zone < 12; zone++)
        {
            var colorIdx  = zone * 2;
            var effectIdx = zone * 2 + 1;

            // color write: report[1] = 0x30 | zone
            Assert.Equal(0xE0, calls[colorIdx].Bytes[0]);
            Assert.Equal((byte)(0x30 | zone), calls[colorIdx].Bytes[1]);

            // effect commit: report[1] = 0x10 | zone, report[2] = ModeDirect
            Assert.Equal(0xE0, calls[effectIdx].Bytes[0]);
            Assert.Equal((byte)(0x10 | zone), calls[effectIdx].Bytes[1]);
            Assert.Equal(StrimerProtocol.ModeDirect, calls[effectIdx].Bytes[2]);
        }
    }

    [Fact]
    public void TickCustom_sends_apply_latch_after_all_zones()
    {
        _writer.TickCustom(_store.Load(), System.Array.Empty<DeviceFrame>(), new MasterLevel(1f, false));
        var last = _spy.Calls[^1].Bytes;
        Assert.Equal(0xE0, last[0]);
        Assert.Equal(0x2C, last[1]);
        Assert.Equal(0x0F, last[2]);
        Assert.Equal(0xFF, last[3]);
    }

    private long _now = 1000;

    private void Custom(DeviceFrame[] frames)
    {
        _writer.NowMs = () => _now;
        _writer.TickCustom(_store.Load(), frames, new MasterLevel(1f, false));
    }

    private static DeviceFrame[] Frames(byte red)
    {
        var frames = new DeviceFrame[12];
        for (var s = 0; s < 6; s++) frames[s] = Lit(s, $"strimer:atx:z{s}", 20, red);
        for (var s = 0; s < 6; s++) frames[6 + s] = Lit(6 + s, $"strimer:gpu:z{s}", 27, red);
        return frames;
    }

    private static DeviceFrame Lit(int index, string id, int leds, byte red)
    {
        var f = new DeviceFrame(index, id, leds);
        for (var i = 0; i < leds; i++) f.SetLed(i, red, 0, 0);
        f.Publish();
        return f;
    }

    [Fact]
    public void An_unchanged_frame_sends_nothing()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        Custom(frames);

        Assert.Empty(_spy.Calls);
    }

    [Fact]
    public void Only_the_changed_zone_is_sent_with_its_commit_then_one_whole_harness_latch()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        frames[7] = Lit(7, "strimer:gpu:z1", 27, 10);
        Custom(frames);

        Assert.Equal(3, _spy.Calls.Count);
        Assert.Equal((byte)(0x30 | 7), _spy.Calls[0].Bytes[1]);
        Assert.Equal((byte)(0x10 | 7), _spy.Calls[1].Bytes[1]);
        Assert.Equal(StrimerProtocol.ModeDirect, _spy.Calls[1].Bytes[2]);
        Assert.Equal(new byte[] { 0xE0, 0x2C, 0x0F, 0xFF }, _spy.Calls[2].Bytes[0..4]);
    }

    [Fact]
    public void A_brightness_change_resends_every_zone()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.StrimerLighting.Brightness = 1);
        Custom(frames);

        Assert.Equal(25, _spy.Calls.Count);
    }

    [Fact]
    public void An_unchanged_frame_is_resent_whole_after_the_refresh_interval()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        _now += StrimerLightingFrameWriter.FullRefreshMs;
        Custom(frames);

        Assert.Equal(25, _spy.Calls.Count);
    }

    [Fact]
    public void A_tick_whose_writes_overran_the_period_is_followed_by_a_skipped_tick()
    {
        _spy.OnWrite = () => _now += 5;
        Custom(Frames(200));
        _spy.Calls.Clear();

        Custom(Frames(100));
        Assert.Empty(_spy.Calls);

        Custom(Frames(100));
        Assert.Equal(25, _spy.Calls.Count);
    }

    [Fact]
    public void A_zone_whose_write_failed_is_resent_on_the_next_tick()
    {
        var frames = Frames(200);
        _spy.Reject = b => b[1] == (0x30 | 4);
        Custom(frames);
        _spy.Reject = null;
        _spy.Calls.Clear();

        Custom(frames);

        Assert.Equal(3, _spy.Calls.Count);
        Assert.Equal((byte)(0x30 | 4), _spy.Calls[0].Bytes[1]);
    }

    [Fact]
    public void A_zone_handed_back_and_retaken_is_resent()
    {
        var frames = Frames(200);
        Custom(frames);
        _store.Update(s => s.Devices.UncontrolledLightingDevices.Add("strimer:atx:z2"));
        Custom(frames);
        _store.Update(s => s.Devices.UncontrolledLightingDevices.Remove("strimer:atx:z2"));
        _spy.Calls.Clear();

        Custom(frames);

        Assert.Equal(3, _spy.Calls.Count);
        Assert.Equal((byte)(0x30 | 2), _spy.Calls[0].Bytes[1]);
    }

    [Fact]
    public void A_gpu_harness_change_resends_every_zone()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.StrimerGpuZones = StrimerProtocol.GpuZoneCountDual);
        Custom(frames);

        Assert.Equal(6 * 2 + 4 * 2 + 1, _spy.Calls.Count);
    }

    [Fact]
    public void A_tick_that_fits_the_period_is_not_followed_by_a_skip()
    {
        _spy.OnWrite = () => _now += 1;
        Custom(Frames(200));
        _spy.Calls.Clear();

        Custom(Frames(100));

        Assert.Equal(25, _spy.Calls.Count);
    }
}

public class StrimerArgbSyncTests
{
    private readonly StrimerTransportSpy _spy = new();
    private readonly StrimerHub _hub = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly StrimerLightingDeviceProvider _provider;
    private readonly StrimerLightingFrameWriter _writer;

    public StrimerArgbSyncTests()
    {
        _hub.Attach(_spy);
        _provider = new StrimerLightingDeviceProvider(new StrimerUnits(_hub), _store, new Np50IdentifyTracker());
        _writer = new StrimerLightingFrameWriter(new LightingEngine(), new StrimerUnits(_hub), _store, new Np50IdentifyTracker(), _provider);
    }

    private static bool IsSync(StrimerTransportSpy.Call c, byte on) => c.Bytes[1] == 0x10 && c.Bytes[2] == 0x40 && c.Bytes[3] == on;

    [Fact]
    public void Turning_sync_on_switches_the_controller_once_and_hides_the_cable()
    {
        _store.Update(s => s.Devices.StrimerLighting.ArgbSync = true);

        _writer.Tick();
        _writer.Tick();

        Assert.Single(_spy.Calls, c => IsSync(c, 1));
        Assert.Equal(new byte[] { 0xE0, 0x20, 0x00, 0x00 }, _spy.Calls[1].Bytes[0..4]);
        Assert.Equal(2, _spy.Calls.Count);
        Assert.Empty(_provider.GetStructures());
        Assert.Empty(_provider.BuildFrames(0));
    }

    [Fact]
    public void A_cable_never_put_on_sync_gets_no_sync_write()
    {
        _writer.Tick();

        Assert.DoesNotContain(_spy.Calls, c => c.Bytes[2] == 0x40);
    }

    [Fact]
    public void Turning_sync_off_switches_the_controller_back()
    {
        _store.Update(s => s.Devices.StrimerLighting.ArgbSync = true);
        _writer.Tick();
        _store.Update(s => s.Devices.StrimerLighting.ArgbSync = false);

        _writer.Tick();

        Assert.Single(_spy.Calls, c => IsSync(c, 0));
        Assert.NotEmpty(_provider.GetStructures());
    }
}
