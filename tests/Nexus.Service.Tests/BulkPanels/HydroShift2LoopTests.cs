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
    private static readonly double ToleranceTicks = HydroShift2LightingFrameWriter.LoopPeriodNoiseFrames * HydroShift2LightingFrameWriter.LoopIntervalTicks;

    /// <summary>Frames of a smooth effect repeating every <paramref name="period"/> frames, as the search render samples it.</summary>
    private static List<byte[]> Periodic(double period, int noise = 0, int seed = 1, int amplitude = 90, double channelPhase = 0.37, int frames = Pre + Search)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, frames)
            .Select(f =>
            {
                var frame = new byte[FrameBytes];
                for (int c = 0; c < FrameBytes; c++)
                {
                    var phase = (2 * Math.PI * f / period) + (c * channelPhase);
                    var value = 128 + (amplitude * Math.Sin(phase)) + (amplitude / 3.0 * Math.Sin(3 * phase));
                    frame[c] = (byte)Math.Clamp(value + (noise == 0 ? 0 : random.Next(-noise, noise + 1)), 0, 255);
                }
                return frame;
            })
            .ToList();
    }

    private static HydroShift2LightingFrameWriter.LoopSource[] Ring(List<byte[]> frames) =>
        new[] { new HydroShift2LightingFrameWriter.LoopSource("ring", 0, HydroShift2Protocol.RingLedCount, frames) };

    private static HydroShift2LightingFrameWriter.Composed Composed(List<byte[]> frames)
    {
        var settings = new NexusSettings();
        return HydroShift2LightingFrameWriter.Compose(settings, Ring(frames), HydroShift2Protocol.RingLedCount, MasterBrightness.Resolve(settings));
    }

    [Fact]
    public void A_fractional_period_is_found_to_a_fraction_of_a_frame_and_retimed_within_the_detection_noise()
    {
        const double period = 479.4;

        var found = HydroShift2LightingFrameWriter.FindRepeat(Periodic(period), Pre, Search);

        Assert.InRange(found, period - 0.05, period + 0.05);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];
        Assert.InRange(chosen.ErrorTicks, 0, ToleranceTicks);
        Assert.False(HydroShift2LightingFrameWriter.OnSearchGrid(chosen));
        Assert.True(chosen.Count >= Math.Ceiling(HydroShift2LightingFrameWriter.LoopFrameFloor * 479));
        Assert.True(chosen.Ticks <= HydroShift2LightingFrameWriter.LoopMaxRetimedStepFactor * HydroShift2LightingFrameWriter.LoopIntervalTicks);
    }

    [Fact]
    public void A_noisy_dip_gives_the_period_within_the_noise_the_planner_assumes()
    {
        var found = HydroShift2LightingFrameWriter.FindRepeat(Periodic(311.6, noise: 3), Pre, Search);

        Assert.InRange(found, 311.6 - HydroShift2LightingFrameWriter.LoopPeriodNoiseFrames, 311.6 + HydroShift2LightingFrameWriter.LoopPeriodNoiseFrames);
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
        var composed = Composed(frames);
        var loop = HydroShift2LightingFrameWriter.BuildPeriod(new NexusSettings(), Ring(frames), composed, Pre, 1, chosen, HydroShift2Protocol.RingLedCount);
        Assert.Equal(period, loop.Count);
        Assert.Equal(composed.Frames.Skip(Pre).Take(period).SelectMany(f => f).ToArray(), loop.Upload);
    }

    [Theory]
    [InlineData(37.4)]
    [InlineData(53.8)]
    [InlineData(90.5)]
    [InlineData(100.3)]
    [InlineData(145.87)]
    [InlineData(24.13)]
    public void A_fractional_period_never_drops_to_fewer_slower_frames_than_the_floor_allows(double period)
    {
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(period)[0];
        var grid = (int)Math.Round(period);

        Assert.True(chosen.Count >= Math.Ceiling(HydroShift2LightingFrameWriter.LoopFrameFloor * grid));
        Assert.True(chosen.Ticks <= HydroShift2LightingFrameWriter.LoopMaxRetimedStepFactor * HydroShift2LightingFrameWriter.LoopIntervalTicks);
        Assert.True(chosen.ErrorTicks <= ToleranceTicks || HydroShift2LightingFrameWriter.OnSearchGrid(chosen));
    }

    [Fact]
    public void A_period_the_grid_carries_within_the_noise_stays_on_the_grid()
    {
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(100.1)[0];

        Assert.Equal(new HydroShift2LightingFrameWriter.LoopCandidate(100, HydroShift2LightingFrameWriter.LoopIntervalTicks, chosen.ErrorTicks), chosen);
    }

    [Fact]
    public void A_period_the_search_grid_carries_is_cut_from_the_search_frames_with_no_second_render()
    {
        var frames = Periodic(40);
        var composed = Composed(frames);
        var candidate = new HydroShift2LightingFrameWriter.LoopCandidate(20, 2 * HydroShift2LightingFrameWriter.LoopIntervalTicks, 0);

        var loop = HydroShift2LightingFrameWriter.BuildPeriod(new NexusSettings(), Ring(frames), composed, Pre, 2, candidate, HydroShift2Protocol.RingLedCount);

        Assert.True(HydroShift2LightingFrameWriter.OnSearchGrid(candidate));
        Assert.Equal(composed.Frames[Pre + 6], loop.Upload[(3 * FrameBytes)..(4 * FrameBytes)]);
    }

    [Fact]
    public void An_integer_period_uploads_every_frame_of_one_period_at_the_search_step()
    {
        var frames = Render((f, c) => (byte)(((f % 37) * 7) + c));
        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, frames.Count - Pre);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];
        var composed = Composed(frames);

        var loop = HydroShift2LightingFrameWriter.BuildPeriod(new NexusSettings(), Ring(frames), composed, Pre, 1, chosen, HydroShift2Protocol.RingLedCount);

        Assert.Equal(37, loop.Count);
        Assert.Equal(HydroShift2LightingFrameWriter.LoopIntervalTicks, loop.Interval);
        Assert.Equal(composed.Frames.Skip(Pre).Take(37).SelectMany(f => f).ToArray(), loop.Upload);
    }

    [Fact]
    public void A_still_effect_uploads_its_shortest_loop_at_the_search_step()
    {
        var frames = Render((_, c) => (byte)(c * 3));
        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, frames.Count - Pre);
        var chosen = HydroShift2LightingFrameWriter.PlanCandidates(found)[0];

        var loop = HydroShift2LightingFrameWriter.BuildPeriod(new NexusSettings(), Ring(frames), Composed(frames), Pre, 1, chosen, HydroShift2Protocol.RingLedCount);

        Assert.Equal(8, loop.Count);
        Assert.Equal(HydroShift2LightingFrameWriter.LoopIntervalTicks, loop.Interval);
    }

    /// <summary>The detector before the whole-overlap match: 12 frames compared, first length that matches.</summary>
    private static int TwelveFrameDetector(List<byte[]> frames)
    {
        const int body = HydroShift2LightingFrameWriter.LoopMaxFrames;
        double Diff(int length)
        {
            double sum = 0;
            double n = 0;
            for (int k = 0; k < 12; k++)
            {
                for (int c = 0; c < FrameBytes; c++)
                {
                    sum += Math.Abs(frames[Pre + k][c] - frames[Pre + length + k][c]);
                    n++;
                }
            }
            return sum / n;
        }
        var diff = new double[body - 12 + 1];
        for (int l = 4; l < diff.Length; l++)
        {
            diff[l] = Diff(l);
        }
        var still = diff.Skip(4).Max() <= 3.0;
        for (int l = 8; l < diff.Length; l++)
        {
            if (diff[l] <= 3.0 && (still || diff[l / 2] >= 4.0 * Math.Max(diff[l], 1.0)))
            {
                return l;
            }
        }
        return 0;
    }

    [Fact]
    public void A_slow_low_amplitude_effect_gets_its_true_period_where_the_twelve_frame_match_ended_short()
    {
        var frames = Periodic(100, amplitude: 20, channelPhase: 0.26);

        var old = TwelveFrameDetector(frames.Take(Pre + HydroShift2LightingFrameWriter.LoopMaxFrames).ToList());
        var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search);

        Assert.InRange(old, 90, 99);
        Assert.InRange(found, 100 - 0.05, 100 + 0.05);
    }

    [Fact]
    public void No_effect_the_twelve_frame_match_looped_falls_to_the_seam_now()
    {
        foreach (var period in new[] { 23, 37, 61, 100, 148 })
        {
            foreach (var amplitude in new[] { 20, 60, 127 })
            {
                foreach (var noise in new[] { 0, 1, 2, 3 })
                {
                    var frames = Periodic(period, noise, 1, amplitude, 0.26);
                    var old = TwelveFrameDetector(frames.Take(Pre + HydroShift2LightingFrameWriter.LoopMaxFrames).ToList());
                    if (Math.Abs(old - period) > 5)
                    {
                        continue;
                    }

                    var found = HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search);

                    Assert.True(Math.Abs(found - period) <= HydroShift2LightingFrameWriter.LoopPeriodNoiseFrames, $"period {period} amplitude {amplitude} noise {noise}: old {old}, new {found}");
                }
            }
        }
    }

    /// <summary>The detector with every length's difference computed in full, which the early-exit version must match.</summary>
    private static double ReferenceRepeat(List<byte[]> frames, int body)
    {
        double Mean(int length, int count)
        {
            double sum = 0;
            double n = 0;
            for (int k = 0; k < count; k++)
            {
                for (int c = 0; c < FrameBytes; c++)
                {
                    sum += Math.Abs(frames[Pre + k][c] - frames[Pre + length + k][c]);
                    n++;
                }
            }
            return sum / n;
        }
        var diff = new double[body - 12 + 1];
        var largest = 0.0;
        for (int l = 4; l < diff.Length; l++)
        {
            diff[l] = Mean(l, body - l);
            largest = Math.Max(largest, diff[l]);
        }
        var still = largest <= 3.0;
        for (int l = 8; l < diff.Length; l++)
        {
            if (diff[l] > 3.0 || (!still && diff[l / 2] < 4.0 * Math.Max(diff[l], 1.0)))
            {
                continue;
            }
            if (still)
            {
                return l;
            }
            var best = l;
            for (int k = l + 1; k < diff.Length && diff[k] <= 3.0; k++)
            {
                if (diff[k] < diff[best])
                {
                    best = k;
                }
            }
            if (best < 1 || best + 1 >= diff.Length)
            {
                return best;
            }
            var slope = Math.Max(diff[best - 1], diff[best + 1]) - diff[best];
            return best + (slope <= 1e-9 ? 0 : Math.Clamp(0.5 * (diff[best - 1] - diff[best + 1]) / slope, -0.5, 0.5));
        }
        return 0;
    }

    [Theory]
    [InlineData(37.4, 0)]
    [InlineData(100, 2)]
    [InlineData(311.6, 3)]
    [InlineData(479.4, 0)]
    [InlineData(5000, 0)]
    public void The_early_exit_search_gives_the_result_of_the_full_difference_table(double period, int noise)
    {
        var frames = Periodic(period, noise);

        Assert.Equal(ReferenceRepeat(frames, Search), HydroShift2LightingFrameWriter.FindRepeat(frames, Pre, Search), 9);
    }

    [Fact]
    public void A_ramp_that_never_repeats_and_a_still_effect_give_the_reference_result()
    {
        var ramp = Render((f, c) => (byte)Math.Min(255, f + c));
        var still = Render((_, c) => (byte)(c * 3));

        Assert.Equal(ReferenceRepeat(ramp, ramp.Count - Pre), HydroShift2LightingFrameWriter.FindRepeat(ramp, Pre, ramp.Count - Pre), 9);
        Assert.Equal(ReferenceRepeat(still, still.Count - Pre), HydroShift2LightingFrameWriter.FindRepeat(still, Pre, still.Count - Pre), 9);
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
