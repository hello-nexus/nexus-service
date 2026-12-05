using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class HydroShift2LoopTests
{
    private const int FrameBytes = HydroShift2Protocol.RingLedCount * 3;
    private static readonly int Total = HydroShift2LightingFrameWriter.LoopMatchFrames + HydroShift2LightingFrameWriter.LoopMaxFrames;

    private static List<byte[]> Render(Func<int, int, byte> channel) =>
        Enumerable.Range(0, Total)
            .Select(f => Enumerable.Range(0, FrameBytes).Select(c => channel(f, c)).ToArray())
            .ToList();

    [Fact]
    public void A_render_waits_until_the_context_has_held_still()
    {
        string? pending = null;
        long since = 0;
        const int settle = HydroShift2LightingFrameWriter.LoopSettleMs;

        Assert.False(HydroShift2LightingFrameWriter.HasSettled(ref pending, ref since, "a", 1_000));
        Assert.False(HydroShift2LightingFrameWriter.HasSettled(ref pending, ref since, "b", 1_000 + settle - 1));
        Assert.False(HydroShift2LightingFrameWriter.HasSettled(ref pending, ref since, "b", 1_000 + (2 * settle) - 2));
        Assert.True(HydroShift2LightingFrameWriter.HasSettled(ref pending, ref since, "b", 1_000 + (2 * settle) - 1));
    }

    [Fact]
    public void A_repeating_effect_loops_on_its_own_period()
    {
        var frames = Render((f, c) => (byte)(((f % 37) * 7) + c));

        var (packed, count) = HydroShift2LightingFrameWriter.FitLoop(frames);

        Assert.Equal(37, count);
        Assert.Equal(frames[HydroShift2LightingFrameWriter.LoopMatchFrames], packed[..FrameBytes]);
    }

    [Fact]
    public void An_effect_that_never_repeats_fades_its_end_into_the_pre_roll()
    {
        var frames = Render((f, c) => (byte)Math.Min(255, f + c));

        var (packed, count) = HydroShift2LightingFrameWriter.FitLoop(frames);

        Assert.Equal(HydroShift2LightingFrameWriter.LoopMaxFrames, count);
        var last = packed[^FrameBytes..];
        var preRollEnd = frames[HydroShift2LightingFrameWriter.LoopMatchFrames - 1];
        Assert.True(Math.Abs(last[0] - preRollEnd[0]) <= 1 + (frames[^1][0] - preRollEnd[0]) / HydroShift2LightingFrameWriter.LoopMatchFrames);
    }

    [Fact]
    public void A_slow_drift_is_not_taken_for_a_short_period()
    {
        var frames = Render((f, c) => (byte)(f / 3));

        var (_, count) = HydroShift2LightingFrameWriter.FitLoop(frames);

        Assert.Equal(HydroShift2LightingFrameWriter.LoopMaxFrames, count);
    }

    [Fact]
    public void A_dim_repeating_effect_is_matched_on_its_raw_colours()
    {
        var source = Render((f, c) => (byte)(((f % 37) * 7) + c));
        var dimmed = source.Select(fr => fr.Select(b => (byte)(b / 16)).ToArray()).ToList();

        var (_, count) = HydroShift2LightingFrameWriter.FitLoop(source, dimmed);

        Assert.Equal(37, count);
    }

    [Fact]
    public void A_loop_too_big_for_one_upload_halves_its_frame_rate()
    {
        var packed = new byte[320 * FrameBytes];
        new Random(3).NextBytes(packed);

        var (frames, count, interval) = HydroShift2LightingFrameWriter.FitUpload(packed, 320, HydroShift2LightingFrameWriter.LoopIntervalTicks);

        Assert.True(count < 320);
        Assert.Equal(count * FrameBytes, frames.Length);
        var lengthTicks = 320 * HydroShift2LightingFrameWriter.LoopIntervalTicks;
        Assert.InRange(count * interval, lengthTicks, lengthTicks + interval);
        HydroShift2Protocol.EncodeRing(frames, count, interval, 1);
    }

    [Fact]
    public void A_follower_is_decimated_with_the_loop_and_stays_frame_aligned()
    {
        const int total = 320;
        var packed = new byte[total * FrameBytes];
        new Random(3).NextBytes(packed);
        // Each follower frame is filled with its own index, so any misalignment shows.
        byte[]? follower = new byte[total * FrameBytes];
        for (var k = 0; k < total; k++)
        {
            Array.Fill(follower, (byte)(k % 251), k * FrameBytes, FrameBytes);
        }
        var original = (byte[])follower.Clone();
        var alone = HydroShift2LightingFrameWriter.FitUpload((byte[])packed.Clone(), total, HydroShift2LightingFrameWriter.LoopIntervalTicks);

        var (frames, count, interval) = HydroShift2LightingFrameWriter.FitUpload((byte[])packed.Clone(), total, HydroShift2LightingFrameWriter.LoopIntervalTicks, ref follower);

        Assert.True(count < total);
        Assert.Equal(alone.Frames, frames);
        Assert.Equal(alone.Count, count);
        Assert.Equal(alone.IntervalTicks, interval);
        Assert.NotNull(follower);
        Assert.Equal(frames.Length, follower!.Length);
        var stride = interval / HydroShift2LightingFrameWriter.LoopIntervalTicks;
        for (var k = 0; k < count; k++)
        {
            Assert.Equal(original[(k * stride * FrameBytes)..(((k * stride) + 1) * FrameBytes)], follower[(k * FrameBytes)..((k + 1) * FrameBytes)]);
            Assert.Equal(packed[(k * stride * FrameBytes)..(((k * stride) + 1) * FrameBytes)], frames[(k * FrameBytes)..((k + 1) * FrameBytes)]);
        }
    }

    [Fact]
    public void A_follower_of_the_wrong_length_is_dropped_without_throwing()
    {
        var packed = new byte[320 * FrameBytes];
        new Random(3).NextBytes(packed);
        byte[]? follower = new byte[FrameBytes];

        var (_, count, _) = HydroShift2LightingFrameWriter.FitUpload(packed, 320, HydroShift2LightingFrameWriter.LoopIntervalTicks, ref follower);

        Assert.True(count < 320);
        Assert.Null(follower);
    }

    private static NexusSettings HalfBrightness(string id)
    {
        var settings = new NexusSettings();
        settings.Devices.LightingDevicePrefs[id] = new LightingDevicePreference { Brightness = 50 };
        return settings;
    }

    [Fact]
    public void A_loop_built_with_no_dashboard_open_previews_undimmed_once_one_opens()
    {
        const string id = "ring";
        var settings = HalfBrightness(id);
        var source = Render((f, c) => (byte)(200 - (c % 3)));

        var built = HydroShift2LightingFrameWriter.BuildLoop(settings, id, source, MasterBrightness.Resolve(settings));

        var sink = new LiveLedSink { Enabled = true };
        HydroShift2LightingFrameWriter.ReportLoopFrame(sink, id, built.Driven, built.Plain, built.Count, 50, 0);
        var shown = sink.TryGetFresh(id)!;
        Assert.Equal(FrameBytes, shown.Length);
        var (_, plain) = Fetch(sink, id);
        Assert.Equal(200, plain[0]);
        Assert.True(shown[0] < 200);
    }

    private static (byte[] Driven, byte[] Plain) Fetch(LiveLedSink sink, string id)
    {
        var driven = new byte[FrameBytes];
        var plain = new byte[FrameBytes];
        Assert.Equal(FrameBytes, sink.CopyFresh(id, driven, plain));
        return (driven, plain);
    }

    [Fact]
    public void A_preview_whose_plain_copy_does_not_line_up_falls_back_to_the_driven_bytes()
    {
        var frames = new byte[3 * FrameBytes];
        Array.Fill(frames, (byte)9);
        var sink = new LiveLedSink { Enabled = true };

        HydroShift2LightingFrameWriter.ReportLoopFrame(sink, "ring", frames, new byte[FrameBytes], 3, 50, 120);

        var (driven, plain) = Fetch(sink, "ring");
        Assert.All(driven, v => Assert.Equal(9, v));
        Assert.All(plain, v => Assert.Equal(9, v));
    }

    [Fact]
    public void The_longest_loop_of_random_colours_fits_one_upload()
    {
        var random = new Random(7);
        var packed = new byte[HydroShift2LightingFrameWriter.LoopMaxFrames * FrameBytes];
        random.NextBytes(packed);

        var packet = HydroShift2Protocol.EncodeRing(packed, HydroShift2LightingFrameWriter.LoopMaxFrames, HydroShift2LightingFrameWriter.LoopIntervalTicks, 1);

        Assert.True(packet.Length > 512);
    }

    [Fact]
    public async Task A_media_global_stays_live_on_the_ring_though_the_engine_could_roll_it()
    {
        var id = HydroShift2LightingDeviceProvider.RingZoneId;
        var media = new Nexus.Service.Lighting.Engine.Effects.MediaFramesEffect(new byte[5 * 12], 2, 2, 10, null, 0);
        using var engine = new Nexus.Service.Lighting.Engine.LightingEngine { FrameIntervalMs = 10 };
        engine.UpdateDevices(new[] { new Nexus.Service.Lighting.Engine.DeviceFrame(0, id, 4, x: 0, y: 100) });
        engine.SetEffect(media);
        var ids = new[] { id };
        var end = Environment.TickCount64 + 5000;
        while (!engine.CanRenderAhead(ids) && Environment.TickCount64 < end)
        {
            await Task.Delay(10);
        }
        Assert.True(engine.CanRenderAhead(ids));
        Assert.False(HydroShift2LightingFrameWriter.RollsAhead(engine, ids));
    }

    private sealed class PinnedClock : Nexus.Service.Lighting.Engine.Effects.IClockOnlyEffect
    {
        public string Name => "pinnedclock";
        public void RenderFrame(Nexus.Service.Lighting.Engine.CanvasBuffer canvas, double tickMs) => canvas.Fill((byte)(tickMs % 256), 0, 0);
        public void Dispose() { }
    }

    [Fact]
    public async Task A_ring_pinned_to_a_clock_only_effect_still_rolls_under_a_media_global()
    {
        var id = HydroShift2LightingDeviceProvider.RingZoneId;
        var media = new Nexus.Service.Lighting.Engine.Effects.MediaFramesEffect(new byte[5 * 12], 2, 2, 10, null, 0);
        var pins = new DevicePinTracker();
        using var engine = new Nexus.Service.Lighting.Engine.LightingEngine
        {
            Pins = pins,
            FrameIntervalMs = 10,
            PinLookTag = _ => "t",
            PinEffectFactory = (_, _) => new PinnedClock(),
        };
        engine.UpdateDevices(new[] { new Nexus.Service.Lighting.Engine.DeviceFrame(0, id, 4, x: 0, y: 100) });
        engine.SetEffect(media);
        pins.Set(id, new DevicePin { Kind = DevicePinKinds.Animate, Effect = "plasma" });
        var ids = new[] { id };
        var end = Environment.TickCount64 + 5000;
        while (!HydroShift2LightingFrameWriter.RollsAhead(engine, ids) && Environment.TickCount64 < end)
        {
            await Task.Delay(10);
        }
        Assert.False(engine.NeedsGlobal(ids));
        Assert.True(HydroShift2LightingFrameWriter.RollsAhead(engine, ids));
    }

    [Fact]
    public async Task A_ring_pinned_to_media_stays_live_under_a_clock_only_global_and_not_when_pinned_elsewhere()
    {
        var id = HydroShift2LightingDeviceProvider.RingZoneId;
        var pins = new DevicePinTracker();
        using var engine = new Nexus.Service.Lighting.Engine.LightingEngine
        {
            Pins = pins,
            FrameIntervalMs = 10,
            PinLookTag = _ => "t",
            PinEffectFactory = (key, _) => key == Nexus.Service.Lighting.Engine.LightingEngine.MediaPinKey
                ? new Nexus.Service.Lighting.Engine.Effects.MediaFramesEffect(new byte[5 * 12], 2, 2, 10, null, 0)
                : new PinnedClock(),
        };
        engine.UpdateDevices(new[] { new Nexus.Service.Lighting.Engine.DeviceFrame(0, id, 4, x: 0, y: 100) });
        engine.SetEffect(new PinnedClock());
        pins.Set(id, new DevicePin { Kind = DevicePinKinds.Media });
        var ids = new[] { id };
        var end = Environment.TickCount64 + 5000;
        while (!engine.CanRenderAhead(ids) && Environment.TickCount64 < end)
        {
            await Task.Delay(10);
        }
        Assert.True(engine.CanRenderAhead(ids));
        Assert.False(HydroShift2LightingFrameWriter.RollsAhead(engine, ids));

        pins.Set(id, new DevicePin { Kind = DevicePinKinds.Animate, Effect = "plasma" });
        end = Environment.TickCount64 + 5000;
        while (!HydroShift2LightingFrameWriter.RollsAhead(engine, ids) && Environment.TickCount64 < end)
        {
            await Task.Delay(10);
        }
        Assert.True(HydroShift2LightingFrameWriter.RollsAhead(engine, ids));
    }
}
