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

    private const int Pre = HydroShift2LightingFrameWriter.LoopMatchFrames;
    private const int Search = HydroShift2LightingFrameWriter.LoopSearchFrames;

    /// <summary>Frames of a smooth effect repeating every <paramref name="period"/> frames, as the search render samples it.</summary>
    private static List<byte[]> Periodic(double period, int noise = 0, int seed = 1)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, Pre + Search)
            .Select(f =>
            {
                var frame = new byte[FrameBytes];
                for (int c = 0; c < FrameBytes; c++)
                {
                    var phase = (2 * Math.PI * f / period) + (c * 0.37);
                    var value = 128 + (90 * Math.Sin(phase)) + (30 * Math.Sin(3 * phase));
                    frame[c] = (byte)Math.Clamp(value + (noise == 0 ? 0 : random.Next(-noise, noise + 1)), 0, 255);
                }
                return frame;
            })
            .ToList();
    }

    private static readonly double ToleranceTicks = 0.05 * HydroShift2LightingFrameWriter.LoopIntervalTicks;

    private static HydroShift2LightingFrameWriter.LoopSource[] Ring(List<byte[]> frames) =>
        new[] { new HydroShift2LightingFrameWriter.LoopSource("ring", 0, HydroShift2Protocol.RingLedCount, frames) };

    [Fact]
    public void A_fractional_period_is_found_to_a_fraction_of_a_frame_and_planned_within_the_detection_noise()
    {
        const double period = 479.4;

        var found = HydroShift2LightingFrameWriter.FindRepeat(Periodic(period), Pre, Search);

        Assert.InRange(found, period - 0.05, period + 0.05);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];
        Assert.InRange(chosen.ErrorTicks, 0, ToleranceTicks);
        Assert.True(chosen.Ticks > HydroShift2LightingFrameWriter.LoopIntervalTicks);
        Assert.False(HydroShift2LightingFrameWriter.OnSearchGrid(chosen));
    }

    [Fact]
    public void A_noisy_dip_still_gives_the_period()
    {
        var found = HydroShift2LightingFrameWriter.FindRepeat(Periodic(311.6, noise: 3), Pre, Search);

        Assert.InRange(found, 311.6 - 0.5, 311.6 + 0.5);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(157)]
    [InlineData(161)]
    public void A_period_in_the_old_gap_or_of_prime_length_uploads_whole_at_the_search_step(int period)
    {
        var frames = Periodic(period);
        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];

        Assert.Equal(period, chosen.Count);
        Assert.Equal(HydroShift2LightingFrameWriter.LoopIntervalTicks, chosen.Ticks);
        Assert.True(HydroShift2LightingFrameWriter.OnSearchGrid(chosen));
        var settings = new NexusSettings();
        var composed = HydroShift2LightingFrameWriter.Compose(settings, Ring(frames), HydroShift2Protocol.RingLedCount, MasterBrightness.Resolve(settings));
        var loop = HydroShift2LightingFrameWriter.BuildPeriod(settings, Ring(frames), composed, Pre, 1, chosen, HydroShift2Protocol.RingLedCount);
        Assert.NotNull(loop);
        Assert.Equal(period, loop!.Value.Count);
        Assert.Equal(period * FrameBytes, loop.Value.Upload.Length);
    }

    [Theory]
    [InlineData(37.4)]
    [InlineData(53.8)]
    [InlineData(90.5)]
    public void A_short_fractional_period_keeps_as_many_frames_as_its_uncertainty_allows(double period)
    {
        var all = HydroShift2LightingFrameWriter.PlanCandidates(period);
        var chosen = all[0];

        Assert.InRange(chosen.ErrorTicks, 0, ToleranceTicks);
        Assert.Equal(all.Where(c => c.ErrorTicks <= ToleranceTicks).Max(c => c.Count), chosen.Count);
    }

    [Fact]
    public void A_period_the_search_grid_carries_is_cut_from_the_search_frames_with_no_second_render()
    {
        var frames = Periodic(40);
        var settings = new NexusSettings();
        var composed = HydroShift2LightingFrameWriter.Compose(settings, Ring(frames), HydroShift2Protocol.RingLedCount, MasterBrightness.Resolve(settings));
        var candidate = new HydroShift2LightingFrameWriter.LoopCandidate(20, 2 * HydroShift2LightingFrameWriter.LoopIntervalTicks, 0);

        var loop = HydroShift2LightingFrameWriter.BuildPeriod(settings, Ring(frames), composed, Pre, 2, candidate, HydroShift2Protocol.RingLedCount);

        Assert.True(HydroShift2LightingFrameWriter.OnSearchGrid(candidate));
        Assert.Equal(composed.Frames[Pre + 6], loop!.Value.Upload[(3 * FrameBytes)..(4 * FrameBytes)]);
    }

    [Fact]
    public void An_integer_period_uploads_the_same_bytes_as_before()
    {
        var frames = Render((f, c) => (byte)(((f % 37) * 7) + c));

        AssertSameAsSeamPath(frames);
    }

    [Fact]
    public void A_still_effect_uploads_the_same_bytes_as_before()
    {
        AssertSameAsSeamPath(Render((_, c) => (byte)(c * 3)));
    }

    /// <summary>BuildLoop's repeat path is the pre-period code (shortest repeat, one frame each search step), so the period planner must match it byte for byte.</summary>
    private static void AssertSameAsSeamPath(List<byte[]> frames)
    {
        var settings = new NexusSettings();
        var master = MasterBrightness.Resolve(settings);
        var before = HydroShift2LightingFrameWriter.BuildLoop(settings, "ring", frames, master);
        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, frames.Count - Pre);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];
        var composed = HydroShift2LightingFrameWriter.Compose(settings, Ring(frames), HydroShift2Protocol.RingLedCount, master);

        var after = HydroShift2LightingFrameWriter.BuildPeriod(settings, Ring(frames), composed, Pre, 1, chosen, HydroShift2Protocol.RingLedCount)!.Value;

        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Interval, after.Interval);
        Assert.Equal(before.Upload, after.Upload);
        Assert.Equal(before.Driven, after.Driven);
        Assert.Equal(before.Plain, after.Plain);
    }

    [Fact]
    public void A_loop_that_misses_the_decompressor_tries_fewer_frames()
    {
        var candidates = HydroShift2LightingFrameWriter.PlanCandidates(400);
        var max = int.MaxValue;
        var tried = new List<int>();

        var chosen = HydroShift2LightingFrameWriter.ChooseCandidate(candidates, ref max, c =>
        {
            tried.Add(c.Count);
            return c.Count <= 250;
        });

        Assert.NotNull(chosen);
        Assert.True(chosen!.Value.Count <= 250);
        Assert.True(tried.Count < 20);
    }

    [Fact]
    public void A_loop_the_ring_would_refuse_is_not_sent_and_remembers_nothing()
    {
        var writer = new HydroShift2LightingFrameWriter(null!, null!, null!, null!);
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => false, out var total);
        var random = new Random(5);
        var upload = new byte[300 * total * 3];
        random.NextBytes(upload);

        var queued = writer.SendLoop(upload, 300, 80, total, blocks, new HashSet<string>(), out var refused);

        Assert.True(refused);
        Assert.False(queued);
        Assert.Empty(writer.Sent);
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
    public void A_fan_loop_cut_short_at_the_longest_interval_eases_into_its_first_frame()
    {
        var size = HydroShift2Protocol.UploadLedCount(2) * 3;
        var packed = new byte[100 * size];
        new Random(7).NextBytes(packed);
        var original = (byte[])packed.Clone();

        var (frames, count, interval) = HydroShift2LightingFrameWriter.FitUpload(packed, 100, 160);

        Assert.True(count < 100);
        Assert.Equal(160, interval);
        Assert.Equal(original.AsSpan(0, size).ToArray(), frames.AsSpan(0, size).ToArray());
        var fade = Math.Min(HydroShift2LightingFrameWriter.LoopMatchFrames, count / 2);
        var start = original.AsSpan(0, size).ToArray();
        var previous = long.MaxValue;
        for (int i = 0; i < fade; i++)
        {
            var frame = frames.AsSpan((count - fade + i) * size, size);
            long distance = 0;
            for (int c = 0; c < size; c++)
            {
                distance += Math.Abs(frame[c] - start[c]);
            }
            Assert.True(distance < previous);
            previous = distance;
        }
        Assert.NotEqual(start, frames.AsSpan((count - 1) * size, size).ToArray());
    }

    [Fact]
    public void A_ring_only_loop_cut_short_is_left_as_cut()
    {
        const int size = HydroShift2Protocol.RingLedCount * 3;
        var packed = new byte[200 * size];
        new Random(7).NextBytes(packed);
        var original = (byte[])packed.Clone();

        var (frames, count, _) = HydroShift2LightingFrameWriter.FitUpload(packed, 200, 160);

        Assert.True(count < 200);
        Assert.Equal(original.AsSpan((count - 1) * size, size).ToArray(), frames.AsSpan((count - 1) * size, size).ToArray());
    }
}
