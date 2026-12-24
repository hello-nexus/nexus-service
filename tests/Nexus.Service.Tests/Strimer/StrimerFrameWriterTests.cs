using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Strimer;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Strimer;

/// <summary>
/// Verifies the TickCustom call sequence: per-zone color data followed immediately by a Direct mode-set, then a
/// single apply-latch; any change resends the whole frame and an unchanged frame sends nothing.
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
    public void One_changed_zone_resends_the_whole_frame_then_the_latch()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        frames[7] = Lit(7, "strimer:gpu:z1", 27, 10);
        Custom(frames);

        Assert.Equal(25, _spy.Calls.Count);
        for (var zone = 0; zone < 12; zone++)
        {
            Assert.Equal((byte)(0x30 | zone), _spy.Calls[zone * 2].Bytes[1]);
            Assert.Equal((byte)(0x10 | zone), _spy.Calls[zone * 2 + 1].Bytes[1]);
        }
        Assert.Equal(new byte[] { 0xE0, 0x2C, 0x0F, 0xFF }, _spy.Calls[24].Bytes[0..4]);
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

    [Theory]
    [InlineData(0x30 | 4)]
    [InlineData(0x10 | 9)]
    [InlineData(0x2C)]
    public void A_failed_color_commit_or_latch_write_resends_the_whole_frame_next_tick(int rejectedCommand)
    {
        var frames = Frames(200);
        _spy.Reject = b => b[1] == rejectedCommand;
        Custom(frames);
        Assert.Equal(25, _spy.Calls.Count);
        _spy.Reject = null;
        _spy.Calls.Clear();

        Custom(frames);
        Assert.Equal(25, _spy.Calls.Count);
        _spy.Calls.Clear();

        Custom(frames);
        Assert.Empty(_spy.Calls);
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

        Assert.Equal(25, _spy.Calls.Count);
    }

    [Fact]
    public void A_zone_handed_back_sends_the_rest_of_the_frame_without_it()
    {
        var frames = Frames(200);
        Custom(frames);
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.UncontrolledLightingDevices.Add("strimer:atx:z2"));
        Custom(frames);

        Assert.Equal(23, _spy.Calls.Count);
        Assert.DoesNotContain(_spy.Calls, c => c.Bytes[1] == (0x30 | 2) || c.Bytes[1] == (0x10 | 2));
    }

    private System.Collections.Generic.List<string> TimingLines(int ticks, long msPerWrite)
    {
        var lines = new System.Collections.Generic.List<string>();
        void Collect(string l) { if (l.StartsWith("[strimer-lighting-writer] controller 1:")) lock (lines) lines.Add(l); }
        Nexus.Service.Platform.ServiceLog.LineWritten += Collect;
        try
        {
            _spy.OnWrite = () => _now += msPerWrite;
            for (var tick = 0; tick < ticks; tick++) Custom(Frames((byte)(tick % 2 == 0 ? 10 : 20)));
        }
        finally { Nexus.Service.Platform.ServiceLog.LineWritten -= Collect; }
        return lines;
    }

    [Fact]
    public void Slow_frames_log_one_warning_per_interval_with_the_count()
    {
        // Each frame overruns the tick period, and the run spans two timing intervals.
        var lines = TimingLines(1000, 5);

        Assert.Equal(2, lines.Count);
        Assert.Matches(@": (\d+) of \1 frame\(s\) took over 90 ms, slowest 125 ms$", lines[0]);
    }

    [Fact]
    public void Frames_inside_the_period_log_one_summary_per_interval_without_a_warning()
    {
        // Each frame fits the tick period, and the run spans two timing intervals.
        var lines = TimingLines(2000, 3);

        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.DoesNotContain("took over", l));
        Assert.Matches(@": \d+ frame\(s\), slowest 75 ms$", lines[0]);
    }

    [Fact]
    public void Animated_content_writes_exactly_what_the_always_full_writer_wrote()
    {
        var refSpy = new StrimerTransportSpy();
        var refHub = new StrimerHub();
        refHub.Attach(refSpy);
        var reference = new AlwaysFullCustomWriter(_store, refHub);

        _store.Update(s => s.Devices.UncontrolledLightingDevices.Add("strimer:gpu:z3"));
        for (var tick = 0; tick < 30; tick++)
        {
            var frames = Frames((byte)(tick * 7 + 1));
            _now += 90;
            Custom(frames);
            reference.Tick(frames);
            if (tick == 10) _store.Update(s => s.Devices.StrimerLighting.Brightness = 2);
            if (tick == 20) _store.Update(s => s.Devices.StrimerGpuZones = StrimerProtocol.GpuZoneCountDual);
        }

        Assert.Equal(refSpy.Calls.Count, _spy.Calls.Count);
        for (var i = 0; i < refSpy.Calls.Count; i++)
            Assert.Equal(refSpy.Calls[i].Bytes, _spy.Calls[i].Bytes);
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
