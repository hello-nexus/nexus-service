using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.LianLi;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.LianLi;

/// <summary>
/// Drives one writer tick against a transport spy and pins the per-family wire
/// sequence, which no hardware on the bench can.
/// </summary>
public class LianLiLightingFrameWriterTests
{
    private readonly LianLiHub _hub = new();
    private readonly HubTransportSpy _spy = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly LightingEngine _engine = new();
    private readonly LianLiLightingFrameWriter _writer;

    public LianLiLightingFrameWriterTests()
    {
        _writer = new LianLiLightingFrameWriter(_engine, _hub, _store, new Np50IdentifyTracker())
        {
            SlV2SettleMs = 0,
        };
    }

    private static LianLiFanProfile Profile(int pid)
    {
        Assert.True(LianLiFanProfiles.TryGet(pid, out var p));
        return p;
    }

    private void Attach(int pid, int port, int fans)
    {
        _hub.Attach(_spy, Profile(pid));
        _hub.State.FirmwareVersion = "0.7";
        _store.Update(s =>
        {
            for (var p = 0; p < LianLiProtocol.PortCount; p++) s.Devices.LianLi.SetFans(p, p == port ? fans : 0);
        });
        // The writer only runs once the engine has a device set.
        _engine.UpdateDevices(new[] { new DeviceFrame(0, "lianli:port" + port, 16, 0, 0, 1, 1, 0) });
    }

    private void SetMode(string mode) => _store.Update(s => s.Devices.LianLiLighting.Mode = mode);

    private List<HubTransportSpy.Call> Calls => _spy.Calls;

    [Fact]
    public void Sl_v1_first_tick_clears_merge_and_sets_every_port_quantity_once()
    {
        Attach(0xA100, port: 2, fans: 3);
        SetMode("rainbowWave");

        _writer.Tick();
        var firstTick = Calls.Count;
        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x34, 0x00, 0x00, 0x00, 0x00 }, Calls[0].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x32, 0x00, 0x00, 0x00, 0x00 }, Calls[1].Bytes); // port 0, 0 fans
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x32, 0x10, 0x00, 0x00, 0x00 }, Calls[2].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x32, 0x23, 0x00, 0x00, 0x00 }, Calls[3].Bytes); // port 2, 3 fans
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x32, 0x30, 0x00, 0x00, 0x00 }, Calls[4].Bytes);
        Assert.All(Calls.Take(5), c => Assert.Equal(HubTransportSpy.CallKind.Feature, c.Kind));
        // The second tick re-sends nothing: same sig, hub already initialised.
        Assert.Equal(firstTick, Calls.Count);
    }

    [Fact]
    public void Sl_v1_firmware_mode_commits_one_channel_per_port_without_a_per_frame_start()
    {
        Attach(0xA100, port: 2, fans: 3);
        SetMode("rainbowWave");

        _writer.Tick();
        var calls = Calls.Skip(5).ToList(); // after merge-off + 4 quantities

        // colour (interrupt-OUT) -> commit (feature) -> frame sync (feature)
        Assert.Equal(3, calls.Count);
        Assert.Equal(HubTransportSpy.CallKind.Write, calls[0].Kind);
        Assert.Equal(0x32, calls[0].Bytes[1]); // 0x30 | channel 2 == port 2
        Assert.Equal(HubTransportSpy.CallKind.Feature, calls[1].Kind);
        Assert.Equal(0x12, calls[1].Bytes[1]); // 0x10 | channel 2
        Assert.Equal(0x05, calls[1].Bytes[2]); // rainbow
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x01, 0x00, 0x00, 0x00 }, calls[2].Bytes);
    }

    [Fact]
    public void Sl_v1_static_fills_each_fan_ring_with_its_colour_cycling_the_list()
    {
        Attach(0xA100, port: 0, fans: 3);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "static";
            s.Devices.LianLiLighting.Colors = new List<string> { "#FF0000", "#00FF00" };
        });

        _writer.Tick();

        var colour = Calls.Single(c => c.Kind == HubTransportSpy.CallKind.Write).Bytes;
        // wire R,B,G per LED; fan 0 red, fan 1 green, fan 2 red again, 16 LEDs each
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, colour[2..5]);
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, colour[(2 + 15 * 3)..(2 + 16 * 3)]);
        Assert.Equal(new byte[] { 0x00, 0x00, 0xFF }, colour[(2 + 16 * 3)..(2 + 17 * 3)]);
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, colour[(2 + 32 * 3)..(2 + 33 * 3)]);
        Assert.Equal(0x00, colour[2 + 48 * 3]); // fan 3 absent
    }

    [Fact]
    public void Sl_infinity_firmware_mode_commits_inner_and_outer_channels_per_port()
    {
        Attach(0xA102, port: 1, fans: 2);
        SetMode("rainbowWave");

        _writer.Tick();

        // merge-off + two channels x (start, colour, commit) + one frame sync
        Assert.Equal(8, Calls.Count);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x34, 0x00, 0x00, 0x00, 0x00 }, Calls[0].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x02, 0x02, 0x00, 0x00 }, Calls[1].Bytes);
        Assert.Equal(HubTransportSpy.CallKind.OutputReport, Calls[2].Kind);
        Assert.Equal(0x32, Calls[2].Bytes[1]); // 0x30 | inner channel 2
        Assert.Equal(0x33, Calls[5].Bytes[1]); // 0x30 | outer channel 3
        Assert.Equal(0x13, Calls[6].Bytes[1]); // 0x10 | outer channel 3
        Assert.Equal(0x60, Calls[7].Bytes[1]);
    }

    [Fact]
    public void Al_whole_fan_mode_commits_the_inner_channel_only()
    {
        Attach(0xA101, port: 1, fans: 2);
        SetMode("taichi");

        _writer.Tick();

        var commits = Calls.Where(c => c.IsSetFeature && (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] == 0x2C).ToList();
        Assert.Single(commits);
        Assert.Equal(0x12, commits[0].Bytes[1]); // inner channel 2 of port 1
        Assert.DoesNotContain(Calls, c => c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[1] == 0x33);
    }

    [Fact]
    public void Al_split_ring_mode_commits_both_channels()
    {
        Attach(0xA101, port: 0, fans: 2);
        SetMode("runway");

        _writer.Tick();

        var commits = Calls.Where(c => c.IsSetFeature && c.Bytes[2] == 0x1A && (c.Bytes[1] & 0xF0) == 0x10).Select(c => c.Bytes[1]).ToArray();
        Assert.Equal(new byte[] { 0x10, 0x11 }, commits);
    }

    [Theory]
    [InlineData(0xA103, "colorCycle", 5)]
    [InlineData(0xA105, "tide", 5)]
    [InlineData(0xA105, "custom", 0)]
    [InlineData(0xA102, "rainbowWave", 0)]
    [InlineData(0xA100, "rainbowWave", 0)]
    public void Only_an_sl_v2_outside_custom_mode_gets_a_hub_write_gap(int pid, string mode, int expectedGapMs)
    {
        Attach(pid, port: 0, fans: 3);
        SetMode(mode);

        _writer.Tick();

        Assert.Equal(expectedGapMs, _hub.MinWriteGapMs);
    }

    [Fact]
    public void Leaving_the_sl_v2_firmware_modes_for_custom_drops_the_gap_and_detach_clears_it()
    {
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();
        Assert.Equal(5, _hub.MinWriteGapMs);

        SetMode("custom");
        _writer.Tick();
        Assert.Equal(0, _hub.MinWriteGapMs);

        SetMode("tide");
        _writer.Tick();
        _hub.Detach();
        Assert.Equal(0, _hub.MinWriteGapMs);
    }

    [Fact]
    public void Hub_writes_keep_the_gap_whoever_sends_them()
    {
        Attach(0xA105, port: 0, fans: 3);
        _hub.MinWriteGapMs = 5;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < 5; i++)
        {
            // the poll and fan control write through the same hub as the lighting writer
            Assert.True(i % 2 == 0 ? _hub.SendFrameSync() : _hub.SetDuty(0, 40));
        }

        // four gaps lie between five writes; load can only lengthen them
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 4 * 5 * 0.9);
    }

    [Fact]
    public void Hub_writes_are_not_delayed_without_a_gap()
    {
        Attach(0xA105, port: 0, fans: 3);

        for (var i = 0; i < 50; i++) _hub.SendFrameSync();

        Assert.Equal(50, Calls.Count);
    }

    [Fact]
    public void Sl_v2_commits_one_channel_per_port_and_latches_on_four()
    {
        Attach(0xA103, port: 2, fans: 6);
        SetMode("tide");

        _writer.Tick();

        Assert.Contains(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x60 && c.Bytes[3] == 0x26);
        Assert.Contains(Calls, c => c.IsSetFeature && c.Bytes[1] == 0x12 && c.Bytes[2] == 0x1A);
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[1] is 0x14 or 0x15);
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void An_empty_palette_falls_back_to_the_mode_defaults()
    {
        Attach(0xA102, port: 0, fans: 1);
        _store.Update(s => { s.Devices.LianLiLighting.Mode = "runway"; s.Devices.LianLiLighting.Colors.Clear(); });

        _writer.Tick();

        var colour = Calls.First(c => c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[1] == 0x30).Bytes;
        // Default runway palette red then blue, on the R,B,G wire.
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, colour[2..5]);
        Assert.Equal(new byte[] { 0x00, 0xFF, 0x00 }, colour[5..8]);
    }

    [Fact]
    public void A_system_resume_recommits_an_unchanged_firmware_mode()
    {
        Attach(0xA102, port: 0, fans: 2);
        SetMode("rainbowWave");
        _writer.Tick();
        var afterFirst = Calls.Count;
        _writer.Tick();
        Assert.Equal(afterFirst, Calls.Count);

        _hub.OnSystemResumed();
        _writer.Tick();

        Assert.True(Calls.Count > afterFirst);
        Assert.Equal(0x60, Calls[^1].Bytes[1]);
    }

    [Fact]
    public void Sl_v1_falls_back_to_static_for_a_persisted_sl_infinity_only_mode()
    {
        Attach(0xA100, port: 0, fans: 1);
        SetMode("voice");

        _writer.Tick();

        var commit = Calls.Single(c => c.Kind == HubTransportSpy.CallKind.Feature && (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] is not (0x32 or 0x34));
        Assert.Equal(0x01, commit.Bytes[2]); // static, not 0x26
    }

    [Fact]
    public void Sl_v1_custom_mode_streams_port_3_on_channel_3()
    {
        Attach(0xA100, port: 3, fans: 4);
        SetMode("custom");

        _writer.Tick();
        var calls = Calls.Skip(5).ToList();

        Assert.Equal(3, calls.Count);
        Assert.Equal(HubTransportSpy.CallKind.Write, calls[0].Kind);
        Assert.Equal(0x33, calls[0].Bytes[1]); // 0x30 | channel 3, not channel 1
        Assert.Equal(LianLiProtocol.OutputReportSize, calls[0].Bytes.Length);
        Assert.Equal(0x13, calls[1].Bytes[1]);
        Assert.Equal(0x01, calls[1].Bytes[2]); // static latches the streamed frame
        Assert.Equal(0x60, calls[2].Bytes[1]);
    }

    [Fact]
    public void Sl_infinity_custom_mode_sends_merge_off_once_per_run()
    {
        Attach(0xA102, port: 1, fans: 2);
        SetMode("custom");

        _writer.Tick();
        Assert.Single(Calls, c => c.Bytes[1] == 0x10 && c.Bytes[2] == 0x34);

        _spy.Calls.Clear();
        _writer.Tick();
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x10 && c.Bytes[2] == 0x34);
    }

    // ── Merge (one animation across every port) ──

    private void AttachMerged(int pid, string mode)
    {
        _hub.Attach(_spy, Profile(pid));
        _hub.State.FirmwareVersion = "0.7";
        _store.Update(s =>
        {
            s.Devices.LianLi.SetFans(0, 3);
            s.Devices.LianLi.SetFans(1, 3);
            s.Devices.LianLi.SetFans(2, 2);
            s.Devices.LianLi.SetFans(3, 0);
            s.Devices.LianLiLighting.Mode = mode;
            s.Devices.LianLiLighting.Merge = true;
            s.Devices.LianLiLighting.Colors = new List<string> { "#FF0000", "#0000FF" };
        });
        _engine.UpdateDevices(new[] { new DeviceFrame(0, "lianli:port0", 16, 0, 0, 1, 1, 0) });
    }

    [Fact]
    public void Sl_infinity_merged_runway_parks_channels_7_to_1_then_runs_the_merge_on_channel_0()
    {
        AttachMerged(0xA102, "runway");

        _writer.Tick();

        Assert.Equal(14, Calls.Count);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x63, 0x00, 0x01, 0x02, 0x03, 0x08 }, Calls[0].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x01, 0x03, 0x00, 0x00 }, Calls[1].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x02, 0x03, 0x00, 0x00 }, Calls[2].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x03, 0x02, 0x00, 0x00 }, Calls[3].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x04, 0x00, 0x00, 0x00 }, Calls[4].Bytes);
        for (var i = 0; i < 7; i++)
        {
            // idle effect at brightness off, channel 7 first
            Assert.Equal(new byte[] { 0xE0, (byte)(0x17 - i), 0x32, 0x00, 0x00, 0x08, 0x00 }, Calls[5 + i].Bytes);
        }
        var colour = Calls[12];
        Assert.Equal(HubTransportSpy.CallKind.OutputReport, colour.Kind);
        Assert.Equal(0x30, colour.Bytes[1]);
        // wire R,B,G: fan 0 slot 0 red, slot 1 blue, slots 2-3 black; fan 1 repeats
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00, 0x00, 0xFF, 0x00, 0, 0, 0, 0, 0, 0 }, colour.Bytes[2..14]);
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, colour.Bytes[14..17]);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x46, 0x00, 0x00, 0x00, 0x00 }, Calls[13].Bytes);
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x60);
    }

    [Fact]
    public void Merged_animation_follows_the_saved_port_order()
    {
        AttachMerged(0xA102, "runway");
        _store.Update(s => s.Devices.LianLiLighting.MergeOrder = new List<int> { 3, 2, 1, 0 });

        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x63, 0x03, 0x02, 0x01, 0x00, 0x08 }, Calls[0].Bytes);
    }

    [Theory]
    [InlineData(0xA103)]
    [InlineData(0xA105)]
    public void Sl_v2_merged_runway_sends_order_quantities_then_channel_0_and_writes_no_other_port(int pid)
    {
        AttachMerged(pid, "runway");

        _writer.Tick();

        Assert.Equal(7, Calls.Count);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x63, 0x00, 0x01, 0x02, 0x03, 0x08 }, Calls[0].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x03, 0x00, 0x00, 0x00 }, Calls[1].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x13, 0x00, 0x00, 0x00 }, Calls[2].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x22, 0x00, 0x00, 0x00 }, Calls[3].Bytes);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x60, 0x30, 0x00, 0x00, 0x00 }, Calls[4].Bytes);
        var color = Calls[5];
        Assert.Equal(HubTransportSpy.CallKind.OutputReport, color.Kind);
        Assert.Equal(0x30, color.Bytes[1]);
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00, 0x00, 0xFF, 0x00, 0, 0, 0, 0, 0, 0 }, color.Bytes[2..14]);
        Assert.Equal(new byte[] { 0xE0, 0x10, 0x2B, 0x00, 0x00, 0x00, 0x00 }, Calls[6].Bytes);
        Assert.DoesNotContain(Calls, c => c.Bytes[2] is 0x34 or 0x32);
        Assert.DoesNotContain(Calls, c => c.Bytes[1] is 0x11 or 0x12 or 0x13);
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x60);
    }

    [Theory]
    [InlineData("meteor", 0x2A)]
    [InlineData("runway", 0x2B)]
    [InlineData("tide", 0x2C)]
    [InlineData("mixing", 0x2D)]
    [InlineData("stackMultiColor", 0x2E)]
    public void Sl_v2_merged_effects_commit_their_merged_byte_on_channel_0(string mode, byte expected)
    {
        AttachMerged(0xA103, mode);

        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, expected, 0x00, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void Sl_v2_merged_commit_carries_speed_direction_and_brightness()
    {
        AttachMerged(0xA103, "stackMultiColor");
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Speed = 4;
            s.Devices.LianLiLighting.Direction = 1;
            s.Devices.LianLiLighting.Brightness = 2;
        });

        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x2E, 0xFE, 0x01, 0x02, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void Sl_v2_merged_animation_follows_the_saved_port_order()
    {
        AttachMerged(0xA103, "tide");
        _store.Update(s => s.Devices.LianLiLighting.MergeOrder = new List<int> { 3, 2, 1, 0 });

        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x63, 0x03, 0x02, 0x01, 0x00, 0x08 }, Calls[0].Bytes);
    }

    private static bool IsDarkParkOf(HubTransportSpy.Call color, HubTransportSpy.Call commit, int port) =>
        color.Kind == HubTransportSpy.CallKind.OutputReport
        && color.Bytes[1] == (0x30 | port)
        && color.Bytes[2..].All(b => b == 0)
        && commit.Bytes.AsSpan().SequenceEqual(new byte[] { 0xE0, (byte)(0x10 | port), 0x01, 0x00, 0x00, 0x08, 0x00 });

    [Fact]
    public void Sl_v2_turning_merge_off_parks_only_the_port_without_fans_then_recommits_the_rest()
    {
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.LianLiLighting.Merge = false);
        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] is 0x34 or 0x63);
        Assert.True(IsDarkParkOf(Calls[0], Calls[1], 3));
        Assert.Equal(new byte[] { 0x10, 0x11, 0x12 }, Calls.Skip(2).Where(c => c.IsSetFeature && c.Bytes[2] == 0x1C).Select(c => c.Bytes[1]).ToArray());
        var commits = Calls.Skip(2).Where(c => c.IsSetFeature && (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] == 0x1C).ToArray();
        Assert.Equal(3, commits.Length);
        foreach (var commit in commits)
        {
            var at = Calls.IndexOf(commit);
            Assert.Equal(HubTransportSpy.CallKind.OutputReport, Calls[at - 1].Kind);
            Assert.Equal(0x30 | (commit.Bytes[1] & 0x0F), Calls[at - 1].Bytes[1]);
        }
        Assert.Single(Calls, c => c.Bytes[1] == 0x60 && c.Bytes[2] == 0x00 && c.Bytes[3] == 0x04);
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void Sl_v2_startup_with_every_port_controlled_sends_no_exit_commits()
    {
        Attach(0xA103, port: 0, fans: 3);
        _store.Update(s =>
        {
            for (var p = 0; p < 4; p++) s.Devices.LianLi.SetFans(p, 3);
        });
        _engine.UpdateDevices(new[] { new DeviceFrame(0, "lianli:port0", 16, 0, 0, 1, 1, 0) });
        SetMode("tide");

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);
        Assert.DoesNotContain(Calls, c => c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[2..].All(b => b == 0));
    }

    [Fact]
    public void Sl_v2_leaving_merge_for_custom_parks_every_controlled_port_dark_then_latches()
    {
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();

        SetMode("custom");
        _writer.Tick();

        for (var p = 0; p < 3; p++)
        {
            Assert.True(IsDarkParkOf(Calls[2 * p], Calls[2 * p + 1], p));
        }
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[6].Bytes);
        Assert.DoesNotContain(Calls, c => c.Bytes[2] == 0x34);
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x33);
    }

    [Fact]
    public void Sl_v2_assumes_a_merge_at_attach_and_after_resume_so_custom_exits_it()
    {
        Attach(0xA103, port: 0, fans: 3);
        SetMode("custom");
        _writer.Tick();
        Assert.True(IsDarkParkOf(Calls[0], Calls[1], 0));

        _spy.Calls.Clear();
        _writer.Tick();
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);

        _hub.OnSystemResumed();
        _spy.Calls.Clear();
        _writer.Tick();
        Assert.Contains(Calls, c => c.IsSetFeature && c.Bytes[1] == 0x10 && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);
    }

    [Fact]
    public void Sl_v2_rejected_custom_exit_backs_off_and_keeps_the_flag()
    {
        UseFakeClock();
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();
        SetMode("custom");
        _spy.RejectAfter = 0;

        _writer.Tick();
        Assert.Equal(HubTransportSpy.CallKind.OutputReport, Calls[0].Kind);
        Assert.All(Calls[0].Bytes[2..], b => Assert.Equal(0, b));
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);

        _spy.Calls.Clear();
        _writer.Tick();
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);

        _spy.RejectAfter = -1;
        _spy.Calls.Clear();
        Advance(5000);
        _writer.Tick();
        Assert.True(IsDarkParkOf(Calls[0], Calls[1], 0));
    }

    private void AttachTwoPorts(string mode)
    {
        Attach(0xA103, port: 0, fans: 3);
        _store.Update(s =>
        {
            s.Devices.LianLi.SetFans(1, 3);
            s.Devices.LianLiLighting.Mode = mode;
            s.Devices.UncontrolledLightingDevices.Add("lianli:port1");
        });
    }

    private bool TouchesPort(int port) => Calls.Any(c =>
        (c.IsSetFeature && c.Bytes[1] == (0x10 | port) && c.Bytes[2] != 0x60)
        || (c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[1] == (0x30 | port)));

    [Theory]
    [InlineData("tide")]
    [InlineData("custom")]
    public void Sl_v2_never_writes_an_uncontrolled_port_at_start_or_resume(string mode)
    {
        AttachTwoPorts(mode);

        _writer.Tick();
        Assert.False(TouchesPort(1));
        Assert.True(TouchesPort(0));

        _hub.OnSystemResumed();
        _spy.Calls.Clear();
        _writer.Tick();
        Assert.False(TouchesPort(1));
    }

    [Fact]
    public void Sl_v2_resume_in_a_firmware_mode_parks_the_ports_without_fans_only()
    {
        Attach(0xA103, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();

        _hub.OnSystemResumed();
        _spy.Calls.Clear();
        _writer.Tick();

        var parks = Calls.Select((c, i) => (c, i)).Where(x => x.c.Kind == HubTransportSpy.CallKind.OutputReport && x.c.Bytes[2..].All(b => b == 0)).ToArray();
        Assert.Equal(new[] { 0x31, 0x32, 0x33 }, parks.Select(x => (int)x.c.Bytes[1]).ToArray());
        foreach (var (color, at) in parks)
        {
            Assert.True(IsDarkParkOf(color, Calls[at + 1], color.Bytes[1] & 0x0F));
        }
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void Sl_v2_a_commit_rejected_after_the_park_keeps_the_exit_pending_for_custom()
    {
        UseFakeClock();
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();
        _store.Update(s => s.Devices.LianLiLighting.Merge = false);
        _spy.RejectAfter = 2;

        _writer.Tick();
        Assert.True(IsDarkParkOf(Calls[0], Calls[1], 3));
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x60 && c.Bytes[2] == 0x00 && c.Bytes[3] == 0x04);

        _spy.RejectAfter = -1;
        _spy.Calls.Clear();
        SetMode("custom");
        Advance(5000);
        _writer.Tick();

        for (var p = 0; p < 3; p++)
        {
            Assert.True(IsDarkParkOf(Calls[2 * p], Calls[2 * p + 1], p));
        }
    }

    [Fact]
    public void Sl_v2_changing_the_merge_order_sends_no_exit_commits()
    {
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.LianLiLighting.MergeOrder = new List<int> { 3, 2, 1, 0 });
        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x63, 0x03, 0x02, 0x01, 0x00, 0x08 }, Calls[0].Bytes);
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);
    }

    [Fact]
    public void Sl_infinity_never_takes_the_port_commit_exit()
    {
        AttachMerged(0xA102, "runway");
        _writer.Tick();
        _store.Update(s => s.Devices.LianLiLighting.Mode = "custom");
        _spy.Calls.Clear();

        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x34, 0x00, 0x00, 0x00, 0x00 }, Calls[0].Bytes);
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x08);
    }

    [Fact]
    public void Sl_v2_leaving_merge_with_every_port_uncontrolled_parks_only_the_empty_port()
    {
        AttachMerged(0xA103, "runway");
        _writer.Tick();
        _spy.Calls.Clear();

        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Merge = false;
            foreach (var id in new[] { "lianli:port0", "lianli:port1", "lianli:port2" }) s.Devices.UncontrolledLightingDevices.Add(id);
        });
        _writer.Tick();

        Assert.True(IsDarkParkOf(Calls[0], Calls[1], 3));
        Assert.DoesNotContain(Calls, c => c.Bytes[1] is 0x30 or 0x31 or 0x32 or 0x10 or 0x11 or 0x12);
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);
    }

    [Fact]
    public void Sl_v2_merge_on_a_mode_without_a_merged_variant_commits_per_port()
    {
        AttachMerged(0xA103, "staggered");

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] == 0x63);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x10 && c.Bytes[2] == 0x18);
    }

    [Fact]
    public void Sl_v2_static_scales_its_colors_by_the_brightness_step()
    {
        AttachMerged(0xA103, "static");
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Merge = false;
            s.Devices.LianLiLighting.Colors = new List<string> { "#FF8040" };
            s.Devices.LianLiLighting.Brightness = 2;
        });

        _writer.Tick();

        var color = Calls.First(c => c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[1] == 0x30).Bytes;
        Assert.Equal(new byte[] { 0x7F, 0x20, 0x40 }, color[2..5]);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x10 && c.Bytes[2] == 0x01 && c.Bytes[5] == 0x02);
    }

    [Theory]
    [InlineData(0x00, 200)]
    [InlineData(0x01, 150)]
    [InlineData(0x02, 100)]
    [InlineData(0x03, 50)]
    [InlineData(0x08, 0)]
    [InlineData(0x55, 200)]
    public void Brightness_scaling_follows_the_hardware_steps(byte brightnessByte, byte expected)
    {
        var colors = new byte[] { 200 };

        LianLiLightingFrameWriter.ScaleByBrightness(colors, brightnessByte);

        Assert.Equal(expected, colors[0]);
    }

    // ── Per-port and per-ring looks ──

    private static LianLiEffectSettings Effect(string mode, params string[] colors) =>
        new() { Mode = mode, Colors = colors.ToList() };

    // Effect byte committed on each channel, in commit order.
    private Dictionary<int, byte> CommittedEffects() => Calls
        .Where(c => c.IsSetFeature && (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] is not (0x34 or 0x60 or 0x63))
        .ToDictionary(c => c.Bytes[1] & 0x0F, c => c.Bytes[2]);

    private void AttachPorts(int pid, params int[] fansPerPort)
    {
        _hub.Attach(_spy, Profile(pid));
        _store.Update(s =>
        {
            for (var p = 0; p < LianLiProtocol.PortCount; p++) s.Devices.LianLi.SetFans(p, p < fansPerPort.Length ? fansPerPort[p] : 0);
        });
        _engine.UpdateDevices(new[] { new DeviceFrame(0, "lianli:port0", 16, 0, 0, 1, 1, 0) });
    }

    [Fact]
    public void Split_rings_commit_each_ring_its_own_effect()
    {
        AttachPorts(0xA102, 2);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "rainbowWave";
            s.Devices.LianLiLighting.InnerRing = Effect("taichi");
            s.Devices.LianLiLighting.OuterRing = Effect("reflect");
        });

        _writer.Tick();

        Assert.Equal(new Dictionary<int, byte> { [0] = 0x1C, [1] = 0x30 }, CommittedEffects());
    }

    [Fact]
    public void A_port_with_its_own_look_commits_it_and_the_others_keep_the_hubs()
    {
        AttachPorts(0xA102, 2, 2);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "rainbowWave";
            s.Devices.LianLiLighting.Ports = new List<LianLiPortLighting?>
            {
                null,
                new() { Whole = Effect("static"), InnerRing = Effect("meteor"), OuterRing = Effect("static") },
            };
        });

        _writer.Tick();

        Assert.Equal(new Dictionary<int, byte> { [0] = 0x05, [1] = 0x05, [2] = 0x19, [3] = 0x01 }, CommittedEffects());
    }

    [Fact]
    public void Split_rings_on_a_family_without_ring_effects_play_the_whole_fan_mode()
    {
        AttachPorts(0x7750, 1);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "rainbowWave";
            s.Devices.LianLiLighting.InnerRing = Effect("taichi");
            s.Devices.LianLiLighting.OuterRing = Effect("reflect");
        });

        _writer.Tick();

        Assert.All(CommittedEffects().Values, b => Assert.Equal(0x05, b));
    }

    [Fact]
    public void Split_rings_switch_off_merge()
    {
        AttachMerged(0xA102, "runway");
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.InnerRing = Effect("static");
            s.Devices.LianLiLighting.OuterRing = Effect("static");
        });

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] == 0x63);
    }

    [Fact]
    public void A_corner_palette_colours_each_side_of_the_outer_ring()
    {
        AttachPorts(0xA101, 1);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "static";
            s.Devices.LianLiLighting.InnerRing = Effect("static");
            s.Devices.LianLiLighting.OuterRing = Effect("staticColorful", "#FF0000", "#0000FF", "#00FF00", "#800000");
        });

        _writer.Tick();

        var outer = Calls.First(c => c.Kind == HubTransportSpy.CallKind.OutputReport && c.Bytes[1] == 0x31).Bytes;
        // wire R,B,G: each side of the ring holds one palette colour
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, outer[2..5]);
        Assert.Equal(new byte[] { 0xFF, 0x00, 0x00 }, outer[(2 + 2 * 3)..(2 + 3 * 3)]);
        Assert.Equal(new byte[] { 0x00, 0xFF, 0x00 }, outer[(2 + 3 * 3)..(2 + 4 * 3)]);
        Assert.Equal(new byte[] { 0x00, 0x00, 0xFF }, outer[(2 + 6 * 3)..(2 + 7 * 3)]);
        Assert.Equal(new byte[] { 0x80, 0x00, 0x00 }, outer[(2 + 11 * 3)..(2 + 12 * 3)]);
    }

    [Fact]
    public void A_merged_animation_ignores_port_looks_and_does_not_restart_for_them()
    {
        AttachMerged(0xA102, "runway");
        _store.Update(s => s.Devices.LianLiLighting.Ports = new List<LianLiPortLighting?> { new() { Whole = Effect("static") } });
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[2] == 0x63);
        Assert.DoesNotContain(CommittedEffects(), e => e.Value == 0x01);
        Calls.Clear();

        _store.Update(s => s.Devices.LianLiLighting.Ports = new List<LianLiPortLighting?> { new() { Whole = Effect("breathing") } });
        _writer.Tick();

        Assert.Empty(Calls);
    }

    [Fact]
    public void Changing_a_ring_recommits()
    {
        AttachPorts(0xA102, 1);
        _store.Update(s =>
        {
            s.Devices.LianLiLighting.Mode = "static";
            s.Devices.LianLiLighting.InnerRing = Effect("static");
            s.Devices.LianLiLighting.OuterRing = Effect("static");
        });
        _writer.Tick();
        Calls.Clear();

        _store.Update(s => s.Devices.LianLiLighting.OuterRing!.Speed = 4);
        _writer.Tick();

        Assert.NotEmpty(CommittedEffects());
    }

    [Fact]
    public void Merge_on_a_mode_without_a_merged_variant_commits_per_port()
    {
        AttachMerged(0xA102, "rainbowWave");

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] == 0x63);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x60); // frame sync of the per-port path
    }

    [Fact]
    public void Sl_v1_ignores_merge_and_commits_the_per_port_runway()
    {
        AttachMerged(0xA100, "runway");

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] is 0x63 or 0x46);
        Assert.Contains(Calls, c => (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] == 0x1C);
    }

    [Fact]
    public void Turning_merge_off_recommits_every_port()
    {
        AttachMerged(0xA102, "runway");
        _writer.Tick();
        _spy.Calls.Clear();

        _store.Update(s => s.Devices.LianLiLighting.Merge = false);
        _writer.Tick();

        Assert.Equal(new byte[] { 0xE0, 0x10, 0x34, 0x00, 0x00, 0x00, 0x00 }, Calls[0].Bytes);
        Assert.Contains(Calls, c => (c.Bytes[1] & 0xF0) == 0x10 && c.Bytes[2] == 0x1A); // SL-Infinity runway
        Assert.Equal(0x60, Calls[^1].Bytes[1]);
    }

    [Fact]
    public void Merge_is_reported_blocked_only_while_a_port_is_disabled()
    {
        AttachMerged(0xA102, "runway");
        var s = _store.Load();
        var composed = LianLiZoneSupport.Compose(_hub.DeviceId, _hub.Profile, LianLiZoneSupport.ReadComposition(s, _hub.DeviceId), s.Devices.LianLi);
        Assert.False(LianLiLightingFrameWriter.AnyDeviceExcluded(composed, s));

        _store.Update(x => x.Devices.DisabledLightingDevices.Add("lianli:port1"));

        Assert.True(LianLiLightingFrameWriter.AnyDeviceExcluded(composed, _store.Load()));
    }

    [Fact]
    public void A_disabled_port_keeps_the_per_port_commit()
    {
        AttachMerged(0xA102, "runway");
        _store.Update(s => s.Devices.DisabledLightingDevices.Add("lianli:port1"));

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.Bytes[2] == 0x63);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x60);
    }

    // ── Rejected-write retry (a commit the hub drops must not latch) ──

    /// <summary>Drives the writer's backoff clock without sleeping.</summary>
    private long _now;

    private void UseFakeClock() => _writer.NowMs = () => _now;

    private void Advance(long ms) => _now += ms;

    [Fact]
    public void Firmware_commit_rejected_by_the_hub_is_retried_after_the_backoff()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        _writer.Tick();
        var afterFirst = Calls.Count;
        Assert.True(afterFirst > 0, "the first attempt must reach the hub");

        // Inside the 1s window the writer stays off the hub entirely.
        _writer.Tick();
        Assert.Equal(afterFirst, Calls.Count);

        Advance(1000);
        _writer.Tick();
        Assert.True(Calls.Count > afterFirst, "the commit must be retried once the window elapses");
    }

    [Fact]
    public void Firmware_commit_stops_retrying_once_the_hub_accepts_it()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        _writer.Tick();
        Advance(1000);
        _spy.RejectWrites = false;
        _writer.Tick();
        var afterAccepted = Calls.Count;

        // Latched now: no further writes, however long we wait.
        Advance(60_000);
        _writer.Tick();
        _writer.Tick();
        Assert.Equal(afterAccepted, Calls.Count);
    }

    // ── SL V2 settle window: debounce, quiet after a latch, one repeat ──

    private void UseSlV2Settling()
    {
        UseFakeClock();
        _writer.SlV2SettleMs = 150;
        _writer.SlV2RepeatMs = 500;
    }

    [Fact]
    public void Sl_v2_holds_a_settings_change_until_it_has_been_still_for_the_settle_window()
    {
        UseSlV2Settling();
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");

        _writer.Tick();
        Assert.Empty(Calls);

        Advance(149);
        _writer.Tick();
        Assert.Empty(Calls);

        Advance(1);
        _writer.Tick();
        Assert.NotEmpty(Calls);
    }

    [Fact]
    public void Sl_v2_restarts_the_hold_when_the_setting_changes_again_so_only_the_last_value_is_applied()
    {
        UseSlV2Settling();
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();

        Advance(100);
        _store.Update(s => s.Devices.LianLiLighting.Brightness = 1);
        _writer.Tick();
        Advance(100);
        _store.Update(s => s.Devices.LianLiLighting.Brightness = 2);
        _writer.Tick();
        Advance(149);
        _writer.Tick();
        Assert.Empty(Calls);

        Advance(1);
        _writer.Tick();

        // brightness step 2 is the mid byte; the first value (step 1) and the default never reach the hub
        Assert.Contains(Calls, c => c.IsSetFeature && c.Bytes[1] == 0x10 && c.Bytes[2] == 0x1A && c.Bytes[5] == 0x02);
        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes[1] == 0x10 && c.Bytes[2] == 0x1A && c.Bytes[5] is 0x03 or 0x00);
    }

    [Fact]
    public void Sl_v2_hold_is_not_skipped_when_a_value_returns_to_the_applied_one_and_then_changes_again()
    {
        UseSlV2Settling();
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();
        Advance(150);
        _writer.Tick();
        Advance(60_000);
        _writer.Tick();
        _writer.Tick();
        var applied = Calls.Count;

        _store.Update(s => s.Devices.LianLiLighting.Brightness = 1);
        _writer.Tick();
        Advance(60);
        _store.Update(s => s.Devices.LianLiLighting.Brightness = 4);
        _writer.Tick();
        Advance(60_000);
        _writer.Tick();
        Assert.Equal(applied, Calls.Count);

        _store.Update(s => s.Devices.LianLiLighting.Brightness = 1);
        _writer.Tick();
        Assert.Equal(applied, Calls.Count);
        Advance(150);
        _writer.Tick();
        Assert.True(Calls.Count > applied);
    }

    // ── SL V2 applied before the hub had answered ──

    [Fact]
    public void Sl_v2_reapplies_once_the_hub_answers_after_an_apply_it_could_not_have_taken()
    {
        UseFakeClock();
        Attach(0xA105, port: 0, fans: 3);
        _hub.State.FirmwareVersion = "";
        SetMode("tide");

        _writer.Tick();
        var first = Calls.Count;
        Assert.True(first > 0);

        Advance(5000);
        _writer.Tick();
        Assert.Equal(first, Calls.Count);

        _hub.State.FirmwareVersion = "0.7";
        _writer.Tick();
        Assert.True(Calls.Count > first);
        var second = Calls.Count;

        Advance(120_000);
        _writer.Tick();
        _writer.Tick();
        Assert.Equal(second, Calls.Count);
    }

    [Fact]
    public void Sl_v2_treats_the_all_ones_version_as_no_answer()
    {
        UseFakeClock();
        Attach(0xA105, port: 0, fans: 3);
        _hub.State.FirmwareVersion = "0xFF";
        SetMode("tide");
        _writer.Tick();
        var first = Calls.Count;

        _hub.State.FirmwareVersion = "0.7";
        _writer.Tick();

        Assert.True(Calls.Count > first);
    }

    [Fact]
    public void Sl_v2_reapplies_once_after_the_give_up_time_when_the_hub_never_answers()
    {
        UseFakeClock();
        Attach(0xA105, port: 0, fans: 3);
        _hub.State.FirmwareVersion = "";
        SetMode("tide");
        _writer.Tick();
        var first = Calls.Count;

        Advance(29_999);
        _writer.Tick();
        Assert.Equal(first, Calls.Count);

        Advance(1);
        _writer.Tick();
        Assert.True(Calls.Count > first);
        var second = Calls.Count;

        Advance(120_000);
        _writer.Tick();
        Assert.Equal(second, Calls.Count);
    }

    [Fact]
    public void Sl_v2_give_up_time_counts_from_the_apply_not_from_boot()
    {
        UseFakeClock();
        Advance(10_000_000);
        Attach(0xA105, port: 0, fans: 3);
        _hub.State.FirmwareVersion = "";
        SetMode("tide");
        _writer.Tick();
        var first = Calls.Count;

        Advance(1000);
        _writer.Tick();

        Assert.Equal(first, Calls.Count);
    }

    [Fact]
    public void An_answered_hub_is_not_reapplied()
    {
        UseFakeClock();
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();
        var first = Calls.Count;

        Advance(120_000);
        _writer.Tick();

        Assert.Equal(first, Calls.Count);
    }

    [Fact]
    public void Other_families_are_not_reapplied_for_a_missing_answer()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 3);
        _hub.State.FirmwareVersion = "";
        SetMode("rainbowWave");
        _writer.Tick();
        var first = Calls.Count;

        Advance(120_000);
        _writer.Tick();

        Assert.Equal(first, Calls.Count);
    }

    [Fact]
    public void Sl_v2_repeats_a_firmware_apply_once_after_the_repeat_delay()
    {
        UseSlV2Settling();
        Attach(0xA105, port: 0, fans: 3);
        SetMode("tide");
        _writer.Tick();
        Advance(150);
        _writer.Tick();
        var firstApply = Calls.Count;
        Assert.True(firstApply > 0);

        Advance(499);
        _writer.Tick();
        Assert.Equal(firstApply, Calls.Count);

        Advance(1);
        _writer.Tick();
        var afterRepeat = Calls.Count;
        Assert.True(afterRepeat > firstApply);
        // the commit sequence of the one port with fans goes out again, ending on the latch
        Assert.Equal(new byte[] { 0xE0, 0x60, 0x00, 0x04, 0x00, 0x00, 0x00 }, Calls[^1].Bytes);

        Advance(60_000);
        _writer.Tick();
        Assert.Equal(afterRepeat, Calls.Count);
    }

    [Fact]
    public void Sl_v2_does_not_repeat_a_merged_commit()
    {
        UseSlV2Settling();
        AttachMerged(0xA105, "runway");
        _writer.Tick();
        Advance(150);
        _writer.Tick();
        var first = Calls.Count;
        Assert.True(first > 0);

        Advance(60_000);
        _writer.Tick();

        Assert.Equal(first, Calls.Count);
    }

    [Fact]
    public void Other_families_apply_at_once_and_are_not_repeated()
    {
        UseFakeClock();
        _writer.SlV2SettleMs = 150;
        Attach(0xA102, port: 0, fans: 3);
        SetMode("rainbowWave");

        _writer.Tick();
        var first = Calls.Count;
        Assert.True(first > 0);

        Advance(60_000);
        _writer.Tick();

        Assert.Equal(first, Calls.Count);
    }

    [Fact]
    public void Firmware_commit_backoff_widens_and_caps_at_thirty_seconds()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        // 1s, 2s, 4s, 8s, 16s, then pinned at 30s.
        foreach (var expected in new long[] { 1000, 2000, 4000, 8000, 16000, 30000, 30000 })
        {
            var before = Calls.Count;
            _writer.Tick();
            Assert.True(Calls.Count > before, "attempt must reach the hub");

            // One tick short of the window sends nothing.
            Advance(expected - 1);
            var beforeEarly = Calls.Count;
            _writer.Tick();
            Assert.Equal(beforeEarly, Calls.Count);
            Advance(1);
        }
    }

    [Fact]
    public void A_settings_change_cancels_the_backoff_and_applies_at_once()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        _writer.Tick();
        var afterFirst = Calls.Count;
        _writer.Tick();
        Assert.Equal(afterFirst, Calls.Count); // backing off

        // The user picks another mode: their change must not wait out the window.
        SetMode("breathing");
        _writer.Tick();
        Assert.True(Calls.Count > afterFirst, "a settings change must retry immediately");
    }

    [Fact]
    public void Hub_detach_clears_the_backoff_so_a_reconnect_commits_at_once()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        _writer.Tick();
        var afterFirst = Calls.Count;

        _hub.Detach();
        _writer.Tick(); // observes the detach, resets state
        _spy.RejectWrites = false;
        _hub.Attach(_spy, Profile(0xA102));

        _writer.Tick();
        Assert.True(Calls.Count > afterFirst, "a reconnected hub must commit without serving out the old backoff");
    }

    [Fact]
    public void A_rejected_write_abandons_the_rest_of_the_commit()
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");

        _writer.Tick();
        var fullCommit = Calls.Count;
        Assert.Equal(8, fullCommit); // merge-off + 2 channels x (start + colour + commit) + frame sync

        // Same hub, a mode change to force a fresh commit, every write refused:
        // it must stop at the first rejection instead of walking all 8 channels.
        _spy.Calls.Clear();
        _spy.RejectWrites = true;
        SetMode("breathing");
        _writer.Tick();

        Assert.Single(Calls);
    }

    [Theory]
    [InlineData(5)] // mid-sequence: refused on the second channel's colour write
    [InlineData(7)] // only the trailing frame sync refused
    public void A_commit_refused_partway_is_not_latched_and_re_sends_every_channel(int acceptedWrites)
    {
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectAfter = acceptedWrites;

        _writer.Tick();
        Assert.Equal(acceptedWrites + 1, Calls.Count); // stops at the refused write

        // Unlatched, so the retry re-sends the whole sequence, not the remainder.
        _spy.Calls.Clear();
        _spy.RejectAfter = -1;
        Advance(1000);
        _writer.Tick();
        Assert.Equal(8, Calls.Count);
    }

    [Fact]
    public void Sl_infinity_custom_mode_paces_frames_to_the_hub_commit_rate()
    {
        UseFakeClock();
        Attach(0xA102, port: 1, fans: 3);
        SetMode("custom");

        var frame = _engine.Devices[0];
        frame.Fill(255, 0, 0);
        frame.Publish();
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);

        _spy.Calls.Clear();
        frame.Fill(0, 255, 0);
        frame.Publish();
        Advance(50);
        _writer.Tick();
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x32);

        Advance(40);
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);
    }

    [Fact]
    public void Sl_infinity_custom_mode_gives_two_ports_a_longer_frame_interval_than_one()
    {
        UseFakeClock();
        _hub.Attach(_spy, Profile(0xA102));
        _store.Update(s =>
        {
            s.Devices.LianLi.SetFans(0, 1);
            s.Devices.LianLi.SetFans(1, 2);
            s.Devices.LianLi.SetFans(2, 0);
            s.Devices.LianLi.SetFans(3, 0);
        });
        var port0 = new DeviceFrame(0, "lianli:port0", 20, 0, 0, 1, 1, 0);
        var port1 = new DeviceFrame(1, "lianli:port1", 40, 0, 0, 1, 1, 0);
        port0.Fill(255, 0, 0);
        port0.Publish();
        port1.Fill(0, 0, 255);
        port1.Publish();
        _engine.UpdateDevices(new[] { port0, port1 });
        SetMode("custom");

        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x30);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);

        _spy.Calls.Clear();
        port0.Fill(0, 255, 0);
        port0.Publish();
        port1.Fill(255, 255, 0);
        port1.Publish();
        Advance(90);
        _writer.Tick();
        Assert.DoesNotContain(Calls, c => c.Bytes[1] == 0x30);

        Advance(10);
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x30);
    }

    [Fact]
    public void Sl_infinity_custom_mode_skips_unchanged_ports_and_re_emits_after_resume_or_failure()
    {
        UseFakeClock();
        Attach(0xA102, port: 1, fans: 3);
        SetMode("custom");

        // First frame writes StartAction + ColorData + Commit + FrameSync.
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x60);

        // Identical LEDs after pacing interval -> zero USB control transfers!
        _spy.Calls.Clear();
        Advance(250);
        _writer.Tick();
        Assert.Empty(Calls);

        // System resume invalidates cache -> unchanged LEDs are re-committed once.
        _hub.OnSystemResumed();
        Advance(250);
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);

        // Failed write must NOT populate cache -> next tick retries immediately.
        _spy.Calls.Clear();
        _hub.OnSystemResumed();
        _spy.RejectWrites = true;
        Advance(250);
        _writer.Tick();
        _spy.RejectWrites = false;
        _spy.Calls.Clear();
        Advance(250);
        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);
    }

    [Fact]
    public void Sl_infinity_custom_mode_writes_only_changed_port_when_sibling_stays_static()
    {
        UseFakeClock();
        _hub.Attach(_spy, Profile(0xA102));
        _store.Update(s =>
        {
            s.Devices.LianLi.SetFans(0, 1);
            s.Devices.LianLi.SetFans(1, 2);
            s.Devices.LianLi.SetFans(2, 0);
            s.Devices.LianLi.SetFans(3, 0);
        });
        var port0 = new DeviceFrame(0, "lianli:port0", 20, 0, 0, 1, 1, 0);
        var port1 = new DeviceFrame(1, "lianli:port1", 40, 0, 0, 1, 1, 0);
        port0.Fill(10, 20, 30);
        port0.Publish();
        port1.Fill(40, 50, 60);
        port1.Publish();
        _engine.UpdateDevices(new[] { port0, port1 });
        SetMode("custom");

        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x30);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);

        // Only port 1 changes; port 0 stays static and must emit zero USB transfers.
        _spy.Calls.Clear();
        port1.Fill(200, 100, 50);
        port1.Publish();
        Advance(250);
        _writer.Tick();

        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x33);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x60);
        // Every USB write in this tick must belong strictly to port 1 (StartAction group=2,
        // channels 2/3 colour & commit, and FrameSync); port 0 emits zero packets.
        Assert.All(Calls, c => Assert.True(
            (c.Bytes[1] == 0x10 && c.Bytes[2] == 0x60 && c.Bytes[3] == 0x02) ||
            c.Bytes[1] is 0x32 or 0x33 ||
            c.Bytes[1] is 0x12 or 0x13 ||
            c.Bytes[1] == 0x60));
    }

    [Fact]
    public void Sl_infinity_custom_mode_prunes_removed_port_so_returning_from_zero_fans_re_commits()
    {
        UseFakeClock();
        _hub.Attach(_spy, Profile(0xA102));
        _store.Update(s =>
        {
            s.Devices.LianLi.SetFans(0, 1);
            s.Devices.LianLi.SetFans(1, 2);
            s.Devices.LianLi.SetFans(2, 0);
            s.Devices.LianLi.SetFans(3, 0);
        });
        var port0 = new DeviceFrame(0, "lianli:port0", 20, 0, 0, 1, 1, 0);
        var port1 = new DeviceFrame(1, "lianli:port1", 40, 0, 0, 1, 1, 0);
        port0.Fill(10, 20, 30);
        port0.Publish();
        port1.Fill(40, 50, 60);
        port1.Publish();
        _engine.UpdateDevices(new[] { port0, port1 });
        SetMode("custom");

        _writer.Tick();
        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);

        // Drop port 1 fan count to 0 (even within the pacing window) -> cache entry must be pruned.
        _spy.Calls.Clear();
        _store.Update(s => s.Devices.LianLi.SetFans(1, 0));
        Advance(20);
        _writer.Tick();
        Assert.Empty(Calls);

        // Restore port 1 fan count with the exact same static color -> first re-commit must NOT be skipped.
        _store.Update(s => s.Devices.LianLi.SetFans(1, 2));
        Advance(250);
        _writer.Tick();

        Assert.Contains(Calls, c => c.Bytes[1] == 0x32);
        Assert.Contains(Calls, c => c.Bytes[1] == 0x33);
        Assert.All(Calls, c => Assert.True(
            (c.Bytes[1] == 0x10 && c.Bytes[2] == 0x60 && c.Bytes[3] == 0x02) ||
            c.Bytes[1] is 0x32 or 0x33 ||
            c.Bytes[1] is 0x12 or 0x13 ||
            c.Bytes[1] == 0x60));
    }

    [Fact]
    public void A_rejected_hub_init_does_not_freeze_custom_mode_streaming()
    {
        UseFakeClock();
        // SL v1 is the family whose init actually writes (merge-off + quantities).
        Attach(0xA100, port: 2, fans: 3);
        SetMode("custom");
        _spy.RejectWrites = true;

        // The tick that attempts the init and has it refused must still stream:
        // SL v1 colour data goes out on interrupt-OUT, so a Write call proves it
        // got past the init block rather than aborting the tick there.
        _writer.Tick();
        Assert.Contains(Calls, c => c.Kind == HubTransportSpy.CallKind.Write);

        // And the next frame, while the init backoff is still running.
        _spy.Calls.Clear();
        _spy.RejectWrites = false;
        Advance(100);
        _writer.Tick();
        Assert.Contains(Calls, c => c.Kind == HubTransportSpy.CallKind.Write);
    }

    private static bool IsArgbSync(HubTransportSpy.Call c, byte on) =>
        c.IsSetFeature && c.Bytes.Length >= 4 && c.Bytes[1] == 0x10 && c.Bytes[2] == 0x61 && c.Bytes[3] == on;

    [Theory]
    [InlineData(0xA101, 0x41)]
    [InlineData(0xA100, 0x30)]
    [InlineData(0xA103, 0x61)]
    public void Argb_sync_switches_every_family_on_its_own_register(int pid, int register)
    {
        UseFakeClock();
        Attach(pid, port: 0, fans: 2);
        SetMode("static");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);

        _writer.Tick();

        Assert.Single(Calls, c => c.IsSetFeature && c.Bytes[1] == 0x10 && c.Bytes[2] == register && c.Bytes[3] == 1);
        Assert.DoesNotContain(Calls, c => c.Bytes.Length > 1 && (c.Bytes[1] & 0xF0) == 0x30);
    }

    [Fact]
    public void Argb_sync_switches_the_hub_once_and_stops_streaming()
    {
        UseFakeClock();
        Attach(0xA102, port: 1, fans: 3);
        SetMode("custom");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);

        _writer.Tick();
        Assert.Single(Calls, c => IsArgbSync(c, 1));
        Assert.DoesNotContain(Calls, c => c.Bytes.Length > 1 && (c.Bytes[1] & 0xF0) == 0x30);

        _spy.Calls.Clear();
        Advance(1000);
        _writer.Tick();
        Assert.Empty(Calls);
    }

    [Fact]
    public void Leaving_argb_sync_switches_the_hub_back_and_recommits_the_firmware_mode()
    {
        UseFakeClock();
        Attach(0xA102, port: 1, fans: 3);
        SetMode("static");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);
        _writer.Tick();

        _spy.Calls.Clear();
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = false);
        Advance(100);
        _writer.Tick();

        Assert.Single(Calls, c => IsArgbSync(c, 0));
        Assert.Contains(Calls, c => c.Bytes.Length > 2 && c.Bytes[1] == 0x12);
        AssertReleasedAfterOff();
    }

    // The off alone leaves the hub on its ARGB input: every channel must take
    // a colour report and a commit, then the frame latch.
    private void AssertReleasedAfterOff()
    {
        var calls = Calls.ToList();
        var off = calls.FindIndex(c => IsArgbSync(c, 0));
        Assert.True(off >= 0);
        var after = calls.Skip(off + 1).ToList();
        for (var ch = 0; ch < 8; ch++)
        {
            Assert.Contains(after, c => !c.IsSetFeature && c.Bytes.Length > 2 && c.Bytes[1] == (0x30 | ch));
            Assert.Contains(after, c => c.IsSetFeature && c.Bytes.Length > 2 && c.Bytes[1] == (0x10 | ch) && c.Bytes[2] == 0x01);
        }
        Assert.Contains(after, c => c.IsSetFeature && c.Bytes.Length > 3 && c.Bytes[1] == 0x60 && c.Bytes[2] == 0x00 && c.Bytes[3] == 0x01);
    }

    [Fact]
    public void A_hub_never_put_on_argb_sync_gets_no_sync_write_even_with_a_source_saved()
    {
        Attach(0xA102, port: 1, fans: 3);
        SetMode("static");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSyncSource = "openrgb-s-1-1");

        _writer.Tick();

        Assert.DoesNotContain(Calls, c => c.IsSetFeature && c.Bytes.Length >= 3 && c.Bytes[1] == 0x10 && c.Bytes[2] == 0x61);
    }

    [Fact]
    public void Leaving_sync_holds_output_then_recommits_the_mode_three_times()
    {
        UseFakeClock();
        Attach(0xA102, port: 1, fans: 3);
        SetMode("static");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);
        _writer.Tick();

        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = false);
        _writer.Tick();
        _spy.Calls.Clear();
        Advance(300);
        _writer.Tick();
        Assert.Empty(Calls);

        var commits = 0;
        foreach (var step in new[] { 400, 1000, 1600 })
        {
            Advance(step);
            _spy.Calls.Clear();
            _writer.Tick();
            if (Calls.Any(c => c.IsSetFeature && c.Bytes.Length > 2 && c.Bytes[1] == 0x12)) commits++;
        }
        Assert.Equal(3, commits);
    }

    // Prefs are keyed by zone id, which differs from the device id once rings are
    // split or the partition is custom; the segment must resolve through its zone.
    [Fact]
    public void OrderForSegment_resolves_through_the_zone_covering_the_segment()
    {
        var zones = new List<Nexus.Service.Lighting.Zones.ResolvedZone>
        {
            new() { Id = "hub:inner", Slices = new[] { new ZoneSlice { Segment = 0, Start = 0, Count = 4 } } },
            new() { Id = "hub:outer", Slices = new[] { new ZoneSlice { Segment = 1, Start = 0, Count = 4 } } },
        };
        var prefs = new Dictionary<string, LightingDevicePreference>
        {
            ["hub"] = new() { ColorOrder = "BGR" },
            ["hub:outer"] = new() { ColorOrder = "GRB" },
        };

        Assert.Null(LianLiLightingFrameWriter.OrderForSegment(prefs, zones, 0));
        Assert.Equal("GRB", LianLiLightingFrameWriter.OrderForSegment(prefs, zones, 1));
        Assert.Equal("GRB", LianLiLightingFrameWriter.FirstOrder(prefs, zones));
    }

    [Fact]
    public void A_dead_hub_on_the_real_backoff_schedule_flags_once_and_stays_flagged_for_minutes()
    {
        var health = new LightingWriteHealth(() => TimeSpan.FromMilliseconds(_now));
        var flips = 0;
        health.Changed += () => flips++;
        _writer.Health = health;
        UseFakeClock();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;

        var flaggedAtMs = -1L;
        for (; _now <= 240_000; _now += 100)
        {
            _writer.Tick();
            health.Sweep();
            if (flaggedAtMs < 0 && health.IsFailing(_hub.DeviceId))
            {
                flaggedAtMs = _now;
            }
            if (flaggedAtMs >= 0)
            {
                Assert.True(health.IsFailing(_hub.DeviceId), $"cleared at {_now} ms");
            }
        }

        Assert.InRange(flaggedAtMs, 15_000, 40_000);
        Assert.Equal(1, flips);
    }

    // ── A retry that is no longer wanted must not keep the hub flagged ──

    private LightingWriteHealth UseHealth()
    {
        var health = new LightingWriteHealth(() => TimeSpan.FromMilliseconds(_now));
        _writer.Health = health;
        UseFakeClock();
        return health;
    }

    private void Run(LightingWriteHealth health, long ms, long assertNotFailingAfterMs = long.MaxValue)
    {
        var start = _now;
        for (var end = _now + ms; _now < end; _now += 100)
        {
            _writer.Tick();
            health.Sweep();
            if (_now - start >= assertNotFailingAfterMs)
            {
                Assert.False(health.IsFailing(_hub.DeviceId), $"flagged at {_now} ms");
            }
        }
    }

    private const long RejectPhaseMs = 20_000;
    private const long SettleMs = 30_000;
    private const long QuietMs = 120_000;

    [Fact]
    public void Argb_sync_rejected_then_turned_off_does_not_leave_the_hub_flagged()
    {
        var health = UseHealth();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);
        _spy.RejectWrites = true;
        Run(health, RejectPhaseMs);
        Assert.True(health.IsFailing(_hub.DeviceId), "the rejecting phase must flag, or the test proves nothing");

        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = false);
        _spy.RejectWrites = false;
        Run(health, QuietMs, SettleMs);
    }

    [Fact]
    public void Firmware_commit_rejected_then_the_old_mode_restored_does_not_leave_the_hub_flagged()
    {
        var health = UseHealth();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        Run(health, 1_000);
        SetMode("static");
        _spy.RejectWrites = true;
        Run(health, RejectPhaseMs);
        Assert.True(health.IsFailing(_hub.DeviceId), "the rejecting phase must flag, or the test proves nothing");

        SetMode("rainbowWave");
        _spy.RejectWrites = false;
        Run(health, QuietMs, SettleMs);
    }

    [Fact]
    public void A_rejected_commit_followed_by_argb_sync_does_not_leave_the_hub_flagged()
    {
        var health = UseHealth();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;
        Run(health, RejectPhaseMs);
        Assert.True(health.IsFailing(_hub.DeviceId), "the rejecting phase must flag, or the test proves nothing");

        _spy.RejectWrites = false;
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);
        Run(health, QuietMs, SettleMs);
    }

    [Fact]
    public void A_rejected_commit_followed_by_an_empty_device_set_does_not_leave_the_hub_flagged()
    {
        var health = UseHealth();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _spy.RejectWrites = true;
        Run(health, RejectPhaseMs);
        Assert.True(health.IsFailing(_hub.DeviceId), "the rejecting phase must flag, or the test proves nothing");

        _spy.RejectWrites = false;
        _engine.UpdateDevices(Array.Empty<DeviceFrame>());
        Run(health, QuietMs, SettleMs);
    }

    private void AssertFlagsOnceAndStaysFlagged(LightingWriteHealth health)
    {
        var flips = 0;
        health.Changed += () => flips++;
        var flaggedAtMs = -1L;
        for (; _now <= 240_000; _now += 100)
        {
            _writer.Tick();
            health.Sweep();
            if (flaggedAtMs < 0 && health.IsFailing(_hub.DeviceId))
            {
                flaggedAtMs = _now;
            }
            if (flaggedAtMs >= 0)
            {
                Assert.True(health.IsFailing(_hub.DeviceId), $"cleared at {_now} ms");
            }
        }

        Assert.InRange(flaggedAtMs, 15_000, 40_000);
        Assert.Equal(1, flips);
    }

    [Fact]
    public void Argb_sync_wanted_and_rejected_forever_flags_once_and_stays_flagged()
    {
        var health = UseHealth();
        Attach(0xA102, port: 0, fans: 4);
        SetMode("rainbowWave");
        _store.Update(s => s.Devices.LianLiLighting.ArgbSync = true);
        _spy.RejectWrites = true;

        AssertFlagsOnceAndStaysFlagged(health);
    }

    [Fact]
    public void Hub_init_rejected_forever_in_custom_mode_flags_once_and_stays_flagged()
    {
        var health = UseHealth();
        // A family whose attach sequence sends commands, so init has something to reject.
        Attach(0xA100, port: 2, fans: 3);
        SetMode("custom");
        _spy.RejectWrites = true;

        AssertFlagsOnceAndStaysFlagged(health);
    }
}
