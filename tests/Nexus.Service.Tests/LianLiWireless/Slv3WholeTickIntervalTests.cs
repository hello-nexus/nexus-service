using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>
/// The firmware plays only a whole tick interval with a zero fraction byte, so
/// every catalog effect must reach the wire as exactly that.
/// </summary>
public class Slv3WholeTickIntervalTests
{
    private static readonly byte[] FanMac = Convert.FromHexString("112233445566");
    private static readonly byte[] MasterMac = Convert.FromHexString("AABBCCDDEEFF");
    private static readonly byte[] EffectIndex = { 0x01, 0x02, 0x03, 0x04 };

    private static readonly (int Lanes, int LedsPerLane)[] Geometries = { (4, 29), (4, 22), (6, 22), (6, 29) };
    private static readonly Slv3FanFamily[] FanFamilies = { Slv3FanFamily.Slv3Led, Slv3FanFamily.Tlv2Led, Slv3FanFamily.SlInf, Slv3FanFamily.Cl };
    private static readonly int[] FanCounts = { 1, 4 };

    private static void AssertWholeOnTheWire(Slv3StrimerAnimation anim, int ledCount, string label)
    {
        Assert.True(anim.IntervalTicks >= 1, label);
        var compressed = TinyUz.Compress(anim.Frames);
        var header = Slv3RgbFrame.BuildPackets(FanMac, MasterMac, EffectIndex, compressed, ledCount, anim.FrameCount, anim.IntervalTicks)[0];
        Assert.Equal(anim.IntervalTicks, (header[32] << 8) | header[33]);
        Assert.Equal(0, header[34]);
    }

    public static IEnumerable<object[]> StrimerCases()
    {
        foreach (var info in Slv3StrimerEffects.Catalog)
        {
            foreach (var (lanes, leds) in Geometries)
            {
                for (var speed = 0; speed < Slv3StrimerEffects.SpeedLevels; speed++)
                {
                    yield return new object[] { info.Key, lanes, leds, speed };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(StrimerCases))]
    public void Strimer_effect_reaches_the_wire_as_a_whole_interval(string key, int lanes, int leds, int speed)
    {
        var anim = Slv3StrimerEffects.Render(key, lanes, leds, speed, 0, Array.Empty<RgbColor>());
        AssertWholeOnTheWire(anim, lanes * leds, $"{key} {lanes}x{leds} speed {speed}");
    }

    public static IEnumerable<object[]> LaneCases()
    {
        foreach (var (lanes, leds) in Geometries)
        {
            for (var speed = 0; speed < Slv3StrimerEffects.SpeedLevels; speed++)
            {
                yield return new object[] { lanes, leds, speed };
            }
        }
    }

    [Theory]
    [MemberData(nameof(LaneCases))]
    public void Strimer_lane_render_reaches_the_wire_as_a_whole_interval(int lanes, int leds, int speed)
    {
        var settings = Enumerable.Range(0, lanes)
            .Select(i => (Slv3StrimerEffects.LaneEffectKeys[i % Slv3StrimerEffects.LaneEffectKeys.Count], i % 2, new RgbColor(255, 0, 0)))
            .ToArray();
        var anim = Slv3StrimerEffects.RenderPerLane(lanes, leds, speed, settings);
        AssertWholeOnTheWire(anim, lanes * leds, $"lanes {lanes}x{leds} speed {speed}");
    }

    public static IEnumerable<object[]> FanCases()
    {
        foreach (var family in FanFamilies)
        {
            foreach (var info in Slv3FanEffects.CatalogFor(family))
            {
                foreach (var fans in FanCounts)
                {
                    for (var speed = 0; speed < Slv3StrimerEffects.SpeedLevels; speed++)
                    {
                        yield return new object[] { family, info.Key, fans, speed };
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(FanCases))]
    public void Fan_effect_reaches_the_wire_as_a_whole_interval(Slv3FanFamily family, string key, int fans, int speed)
    {
        var anim = Slv3FanEffects.Render(family, key, fans, speed, 0, Array.Empty<RgbColor>());
        AssertWholeOnTheWire(anim, fans * Slv3Protocol.LedsPerFanFor(family), $"{family} {key} x{fans} speed {speed}");
    }

    // The four effects that used a fractional base. Expected loop length is the
    // original frames * fractional base * multiplier, in ticks.
    [Theory]
    [InlineData("contest", 542.4, 0.01)]
    [InlineData("bulletStack", 542.4, 0.01)]
    [InlineData("mixing", 272.0, 0.0)]
    [InlineData("blowUp", 465.0, 0.0)]
    public void Formerly_fractional_effects_keep_their_loop_length(string key, double baseLoopTicks, double tolerance)
    {
        var multipliers = Slv3StrimerEffects.SpeedMultiplier;
        for (var speed = 0; speed < multipliers.Length; speed++)
        {
            var anim = Slv3StrimerEffects.Render(key, 4, 22, speed, 0, Slv3StrimerEffects.DefaultColors);
            var expected = baseLoopTicks * multipliers[speed];
            var actual = (double)anim.FrameCount * anim.IntervalTicks;
            Assert.True(Math.Abs(actual - expected) <= expected * tolerance + 1e-9,
                $"{key} speed {speed}: loop {actual} ticks, intended {expected}");
        }
    }

    [Theory]
    [InlineData(48, 79)]
    [InlineData(48, 56)]
    [InlineData(49, 77)]
    [InlineData(31, 105)]
    [InlineData(34, 56)]
    [InlineData(30, 61)]
    [InlineData(2, 150)]
    [InlineData(3, 150)]
    public void NextFrameCount_shrinks_with_a_whole_interval_and_keeps_the_loop_length(int frameCount, int ticks)
    {
        var (next, nextTicks) = Slv3WirelessEffectMath.NextFrameCount(frameCount, ticks);

        Assert.True(next >= 1 && next < frameCount);
        Assert.True(nextTicks >= 1);
        var before = (double)frameCount * ticks;
        var after = (double)next * nextTicks;
        // Half a tick per frame is the most any whole interval can miss by.
        Assert.True(Math.Abs(before - after) <= next / 2.0 + 1e-9, $"{before} vs {after}");
    }

    [Theory]
    [InlineData(48, 77)]
    [InlineData(34, 56)]
    [InlineData(36, 77)]
    [InlineData(192, 98)]
    [InlineData(32, 77)]
    public void NextFrameCount_keeps_three_quarters_of_the_frames(int frameCount, int ticks)
    {
        Assert.Equal(frameCount * 3 / 4, Slv3WirelessEffectMath.NextFrameCount(frameCount, ticks).FrameCount);
    }

    [Fact]
    public void NextFrameCount_is_exact_when_the_loop_length_divides_evenly()
    {
        var (next, ticks) = Slv3WirelessEffectMath.NextFrameCount(48, 81);

        Assert.Equal(48 * 81, next * ticks);
    }

    [Fact]
    public void Finalize_stretch_path_keeps_a_whole_interval_and_the_loop_length()
    {
        // Incompressible noise forces the size-budget shrink to run several steps.
        const int lanes = 4;
        const int leds = 29;
        const int frameCount = 600;
        const int ticks = 77;
        var rng = new Random(1234);
        var frames = new byte[frameCount * lanes * leds * 3];
        rng.NextBytes(frames);

        var anim = Slv3WirelessEffectMath.Finalize(new RawAnimation(frames, frameCount, ticks), lanes, leds);

        Assert.True(anim.FrameCount < frameCount, "the shrink path did not run");
        Assert.True(anim.IntervalTicks > ticks);
        var before = (double)frameCount * ticks;
        var after = (double)anim.FrameCount * anim.IntervalTicks;
        Assert.True(Math.Abs(before - after) / before < 0.03, $"{before} vs {after}");
        Assert.True(TinyUz.Compress(anim.Frames).Length <= TinyUz.MaxCompressedLength);
    }
}
