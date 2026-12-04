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

    private static double HourDriftMs(double truePeriodFrames, HydroShift2LightingFrameWriter.LoopCandidate chosen)
    {
        var trueTicks = truePeriodFrames * HydroShift2LightingFrameWriter.LoopIntervalTicks;
        var perCycleMs = Math.Abs((chosen.Count * chosen.Ticks) - trueTicks) * HydroShift2Protocol.RingTickMs;
        return 3_600_000 / (trueTicks * HydroShift2Protocol.RingTickMs) * perCycleMs;
    }

    [Fact]
    public void A_fractional_period_is_found_to_a_fraction_of_a_frame_and_planned_to_stay_in_step_for_an_hour()
    {
        const double period = 479.4;
        var frames = Periodic(period);

        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search);

        Assert.InRange(found, period - 0.05, period + 0.05);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];
        Assert.InRange(HourDriftMs(period, chosen), 0, 50);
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

        Assert.Equal(period, Math.Round(found));
        Assert.Equal(new HydroShift2LightingFrameWriter.LoopCandidate(period, HydroShift2LightingFrameWriter.LoopIntervalTicks, chosen.ErrorTicks), chosen);
        Assert.InRange(chosen.ErrorTicks, 0, 1);
        var sources = new[] { new HydroShift2LightingFrameWriter.LoopSource("ring", 0, HydroShift2Protocol.RingLedCount, frames) };
        var settings = new NexusSettings();
        var composed = HydroShift2LightingFrameWriter.Compose(settings, sources, HydroShift2Protocol.RingLedCount, MasterBrightness.Resolve(settings));
        var loop = HydroShift2LightingFrameWriter.BuildPeriod(settings, sources, composed, Pre, chosen, HydroShift2Protocol.RingLedCount, 0);
        Assert.NotNull(loop);
        Assert.Equal(period, loop!.Count);
        Assert.Equal(period * FrameBytes, loop.Upload.Length);
    }

    [Fact]
    public void A_fractional_period_picks_the_interval_that_lands_nearest_it_not_a_stride_of_the_search_step()
    {
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(479.4)[0];

        Assert.True(chosen.Ticks > HydroShift2LightingFrameWriter.LoopIntervalTicks);
        Assert.True(chosen.Ticks <= byte.MaxValue);
        Assert.InRange(chosen.ErrorTicks, 0, 1);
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
    public void A_loop_starts_at_the_frame_the_live_devices_are_showing_when_it_begins()
    {
        var frames = Enumerable.Range(0, 5).SelectMany(f => new byte[] { (byte)f, (byte)f, (byte)f }).ToArray();

        var shift = HydroShift2LightingFrameWriter.LoopShift(1_000 + 240, 1_000, 100, 5);
        var rotated = HydroShift2LightingFrameWriter.RotateFrames(frames, 5, shift);

        Assert.Equal(2, shift);
        Assert.Equal(new byte[] { 2, 2, 2, 3, 3, 3, 4, 4, 4, 0, 0, 0, 1, 1, 1 }, rotated);
        Assert.Equal(4, HydroShift2LightingFrameWriter.LoopShift(1_000 - 100, 1_000, 100, 5));
        Assert.Equal(2, HydroShift2LightingFrameWriter.LoopShift(1_000 + (7 * 100), 1_000, 100, 5));
        Assert.Equal(-1, HydroShift2LightingFrameWriter.PhaseError(4, 0, 5));
        Assert.Equal(2, HydroShift2LightingFrameWriter.PhaseError(2, 0, 5));
    }

    [Theory]
    [InlineData(50.0, 0, 29_000, 0, false)]
    [InlineData(50.0, 0, 30_000, 0, true)]
    [InlineData(159.0, 0, 40_000, 0, false)]
    [InlineData(159.0, 0, 80_000, 0, true)]
    [InlineData(50.0, 3, 1_000, 0, true)]
    [InlineData(50.0, 3, 1_000, 2, false)]
    [InlineData(50.0, 1, 1_000, 0, false)]
    public void A_loop_is_uploaded_again_when_the_phase_is_out_or_the_clock_could_have_drifted(
        double intervalMs, int errorFrames, long elapsedMs, int corrections, bool due)
    {
        Assert.Equal(due, HydroShift2LightingFrameWriter.ResyncDue(10_000 + elapsedMs, 10_000, intervalMs, errorFrames, corrections));
    }

    [Fact]
    public void Finding_a_repeat_over_the_whole_search_window_is_timed()
    {
        var frames = Periodic(479.4);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search);
        watch.Stop();
        Console.WriteLine($"FindRepeat 24 LEDs: {watch.ElapsedMilliseconds} ms");
        Assert.True(watch.ElapsedMilliseconds < 5_000);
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
