using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class AdlxFanCurveTests
{
    private static readonly AdlxFanCurve.Range Percent = new(0, 100, 1);

    [Theory]
    [InlineData(45, 45)]
    [InlineData(-5, 0)]
    [InlineData(130, 100)]
    public void Speed_clamps_to_the_range(int duty, int expected) =>
        Assert.Equal(expected, AdlxFanCurve.Speed(duty, Percent));

    [Fact]
    public void Speed_raises_a_duty_below_the_card_minimum() =>
        Assert.Equal(20, AdlxFanCurve.Speed(5, new AdlxFanCurve.Range(20, 100, 1)));

    [Theory]
    [InlineData(42, 40)]
    [InlineData(43, 45)]
    [InlineData(99, 100)]
    public void Speed_snaps_to_the_step(int duty, int expected) =>
        Assert.Equal(expected, AdlxFanCurve.Speed(duty, new AdlxFanCurve.Range(0, 100, 5)));

    [Fact]
    public void Flat_holds_one_speed_on_increasing_temperatures_inside_the_range()
    {
        var points = AdlxFanCurve.Flat(35, new AdlxFanCurve.Range(25, 100, 1), 5);

        Assert.Equal(5, points.Length);
        Assert.All(points, p => Assert.Equal(35, p.Speed));
        for (var i = 1; i < points.Length; i++)
            Assert.True(points[i].Temp > points[i - 1].Temp);
        Assert.Equal(25, points[0].Temp);
        Assert.True(points[^1].Temp <= 100);
    }

    [Fact]
    public void Flat_keeps_temperatures_on_the_step()
    {
        var points = AdlxFanCurve.Flat(50, new AdlxFanCurve.Range(20, 110, 4), 5);
        Assert.All(points, p => Assert.Equal(0, (p.Temp - 20) % 4));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void FailSafe_matches_flat_across_normal_range_and_ramps_to_100_in_tail(int targetDuty)
    {
        // Matches the RX 9070 XT capability ranges reported in customer logs.
        var speedRange = new AdlxFanCurve.Range(15, 100, 1);
        var tempRange = new AdlxFanCurve.Range(25, 100, 1);
        var speed = AdlxFanCurve.Speed(targetDuty, speedRange);

        var flat = AdlxFanCurve.Flat(speed, tempRange, 5);
        var failSafe = AdlxFanCurve.FailSafe(speed, speedRange, tempRange, 5);

        Assert.Equal(5, failSafe.Length);
        Assert.Equal(25, failSafe[0].Temp);
        Assert.Equal(AdlxFanCurve.FailSafeTailStartC, failSafe[^2].Temp);
        Assert.Equal(AdlxFanCurve.FailSafeTailEndC, failSafe[^1].Temp);
        Assert.Equal(100, failSafe[^1].Speed);

        for (var i = 0; i < failSafe.Length; i++)
        {
            Assert.InRange(failSafe[i].Speed, speedRange.Min, speedRange.Max);
            Assert.InRange(failSafe[i].Temp, tempRange.Min, tempRange.Max);
            if (i > 0)
            {
                Assert.True(failSafe[i].Temp > failSafe[i - 1].Temp);
                Assert.True(failSafe[i].Speed >= failSafe[i - 1].Speed);
            }
        }

        // Effective duty across the normal operating range matches the flat curve at every temperature.
        for (var temp = 0; temp <= AdlxFanCurve.FailSafeTailStartC; temp++)
        {
            Assert.Equal(AdlxFanCurve.Evaluate(flat, temp), AdlxFanCurve.Evaluate(failSafe, temp));
        }

        // High-temperature tail ramps monotonically to max speed (or stays at max speed when already there).
        var prev = AdlxFanCurve.Evaluate(failSafe, AdlxFanCurve.FailSafeTailStartC);
        for (var temp = AdlxFanCurve.FailSafeTailStartC + 1; temp <= 100; temp++)
        {
            var effective = AdlxFanCurve.Evaluate(failSafe, temp);
            Assert.True(effective >= prev);
            if (speed < 100)
            {
                Assert.True(effective > speed);
            }
            else
            {
                Assert.Equal(100.0, effective);
            }
            prev = effective;
        }
        Assert.Equal(100.0, AdlxFanCurve.Evaluate(failSafe, AdlxFanCurve.FailSafeTailEndC));
        Assert.Equal(100.0, AdlxFanCurve.Evaluate(failSafe, 100));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void FailSafe_holds_target_duty_through_normal_range_for_any_point_count(int count)
    {
        var speedRange = new AdlxFanCurve.Range(15, 100, 1);
        var tempRange = new AdlxFanCurve.Range(25, 100, 1);
        var failSafe = AdlxFanCurve.FailSafe(30, speedRange, tempRange, count);

        Assert.Equal(count, failSafe.Length);
        Assert.Equal(AdlxFanCurve.FailSafeTailStartC, failSafe[^2].Temp);
        Assert.Equal(AdlxFanCurve.FailSafeTailEndC, failSafe[^1].Temp);
        Assert.Equal(100, failSafe[^1].Speed);
        for (var i = 1; i < failSafe.Length; i++)
        {
            Assert.True(failSafe[i].Temp > failSafe[i - 1].Temp);
            Assert.True(failSafe[i].Speed >= failSafe[i - 1].Speed);
        }
        for (var temp = 0; temp <= AdlxFanCurve.FailSafeTailStartC; temp++)
        {
            Assert.Equal(30.0, AdlxFanCurve.Evaluate(failSafe, temp));
        }
        Assert.Equal(100.0, AdlxFanCurve.Evaluate(failSafe, AdlxFanCurve.FailSafeTailEndC));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(85)]
    [InlineData(80)]
    public void FailSafe_clamps_tail_inside_card_temp_max_when_below_tail_end(int maxTemp)
    {
        var speedRange = new AdlxFanCurve.Range(15, 100, 1);
        var tempRange = new AdlxFanCurve.Range(25, maxTemp, 1);
        var failSafe = AdlxFanCurve.FailSafe(20, speedRange, tempRange, 5);

        Assert.Equal(5, failSafe.Length);
        Assert.Equal(maxTemp, failSafe[^1].Temp);
        Assert.Equal(100, failSafe[^1].Speed);
        Assert.True(failSafe[^2].Temp < failSafe[^1].Temp);
        for (var i = 1; i < failSafe.Length; i++)
        {
            Assert.InRange(failSafe[i].Temp, tempRange.Min, tempRange.Max);
            Assert.True(failSafe[i].Temp > failSafe[i - 1].Temp);
            Assert.True(failSafe[i].Speed >= failSafe[i - 1].Speed);
        }
        for (var temp = 0; temp <= failSafe[^2].Temp; temp++)
        {
            Assert.Equal(20.0, AdlxFanCurve.Evaluate(failSafe, temp));
        }
        Assert.Equal(100.0, AdlxFanCurve.Evaluate(failSafe, maxTemp));
    }

    [Fact]
    public void FailSafe_respects_coarse_steps_and_single_point_fallback()
    {
        var speedRange = new AdlxFanCurve.Range(20, 100, 5);
        var tempRange = new AdlxFanCurve.Range(20, 110, 4);
        var points = AdlxFanCurve.FailSafe(35, speedRange, tempRange, 5);

        Assert.Equal(5, points.Length);
        Assert.All(points, p => Assert.Equal(0, (p.Temp - 20) % 4));
        Assert.All(points, p => Assert.Equal(0, (p.Speed - 20) % 5));
        for (var i = 1; i < points.Length; i++)
        {
            Assert.True(points[i].Temp > points[i - 1].Temp);
            Assert.True(points[i].Speed >= points[i - 1].Speed);
        }
        Assert.Equal(100, points[^1].Speed);

        var single = AdlxFanCurve.FailSafe(35, speedRange, tempRange, 1);
        Assert.Single(single);
        Assert.Equal((35, 20), single[0]);
    }
}
