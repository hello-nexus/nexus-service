using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.Hyte.Cnvs;
using Xunit;

namespace Nexus.Service.Tests.Cnvs;

public class CnvsRingLayoutTests
{
    // Zero-based wire index: 21 top (left to right), 3 right (top to bottom),
    // 21 bottom (right to left), 5 left (bottom to top).
    [Theory]
    [InlineData(0, 0.5f / 21f, 0f)]
    [InlineData(10, 10.5f / 21f, 0f)]
    [InlineData(20, 20.5f / 21f, 0f)]
    [InlineData(21, 1f, 0.5f / 3f)]
    [InlineData(22, 1f, 1.5f / 3f)]
    [InlineData(23, 1f, 2.5f / 3f)]
    [InlineData(24, 1f - (0.5f / 21f), 1f)]
    [InlineData(34, 1f - (10.5f / 21f), 1f)]
    [InlineData(44, 0.5f / 21f, 1f)]
    [InlineData(45, 0f, 1f - (0.5f / 5f))]
    [InlineData(49, 0f, 0.5f / 5f)]
    public void Leds_sit_round_the_mat_clockwise_from_the_top_left(int index, float u, float v)
    {
        var (actualU, actualV) = CnvsLightingDeviceProvider.RingPosition(index);
        Assert.Equal(u, actualU, 4);
        Assert.Equal(v, actualV, 4);
    }

    [Fact]
    public void Every_led_has_its_own_position_inside_the_mat()
    {
        var seen = new HashSet<(float, float)>();
        for (var i = 0; i < CnvsHub.LedCount; i++)
        {
            var (u, v) = CnvsLightingDeviceProvider.RingPosition(i);
            Assert.InRange(u, 0f, 1f);
            Assert.InRange(v, 0f, 1f);
            Assert.True(seen.Add((u, v)), $"LED {i} shares a position");
        }
    }
}
