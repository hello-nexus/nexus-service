using System;

namespace Nexus.Service.Cooling;

/// <summary>
/// Curve math for ADLX manual fan tuning, which has no direct duty write: a
/// duty is applied as a flat curve up to the high-temperature fail-safe tail.
/// </summary>
public static class AdlxFanCurve
{
    public const int FailSafeTailStartC = 85;
    public const int FailSafeTailEndC = 95;

    public readonly record struct Range(int Min, int Max, int Step);

    /// <summary>The curve speed (%) for a duty: clamped to the card's range and snapped to its step.</summary>
    public static int Speed(int duty, Range range)
    {
        var step = Math.Max(1, range.Step);
        var clamped = Math.Clamp(duty, range.Min, Math.Max(range.Min, range.Max));
        var snapped = range.Min + (int)Math.Round((clamped - range.Min) / (double)step) * step;
        return Math.Min(snapped, Math.Max(range.Min, range.Max));
    }

    /// <summary>Every point at <paramref name="speed"/>, temperatures spread evenly from the range minimum.</summary>
    public static (int Speed, int Temp)[] Flat(int speed, Range temp, int count)
    {
        var points = new (int Speed, int Temp)[count];
        var step = Math.Max(1, temp.Step);
        var stride = count > 0 ? (temp.Max - temp.Min) / count / step * step : 0;
        for (var i = 0; i < count; i++)
            points[i] = (speed, temp.Min + stride * i);
        return points;
    }

    /// <summary>
    /// Holds <paramref name="speed"/> flat through <see cref="FailSafeTailStartC"/> then ramps to
    /// <paramref name="speedRange"/>.Max at <see cref="FailSafeTailEndC"/>, so a crash cannot leave the fan pinned low under load.
    /// </summary>
    public static (int Speed, int Temp)[] FailSafe(int speed, Range speedRange, Range temp, int count)
    {
        if (count <= 1) return Flat(speed, temp, count);
        var step = Math.Max(1, temp.Step);
        var maxTemp = temp.Min + Math.Max(0, (temp.Max - temp.Min) / step) * step;
        var minTailEnd = temp.Min + (count - 1) * step;
        if (maxTemp < minTailEnd) return Flat(speed, temp, count);

        var tailEnd = Math.Max(minTailEnd, SnapTemp(Math.Min(FailSafeTailEndC, maxTemp), temp, step, maxTemp));
        var minTailStart = temp.Min + (count - 2) * step;
        var tailStart = Math.Clamp(SnapTemp(Math.Min(FailSafeTailStartC, tailEnd - step), temp, step, maxTemp), minTailStart, tailEnd - step);

        var points = new (int Speed, int Temp)[count];
        var flatCount = count - 1;
        var flatSpanSteps = (tailStart - temp.Min) / step;
        for (var i = 0; i < flatCount; i++)
        {
            var offsetSteps = flatCount == 1 ? flatSpanSteps : flatSpanSteps * i / (flatCount - 1);
            points[i] = (speed, temp.Min + offsetSteps * step);
        }
        var maxSpeed = Math.Max(speed, Speed(speedRange.Max, speedRange));
        points[count - 1] = (maxSpeed, tailEnd);
        return points;
    }

    /// <summary>Piecewise-linear effective duty (%) of a driver curve at <paramref name="tempC"/>.</summary>
    public static double Evaluate(ReadOnlySpan<(int Speed, int Temp)> points, double tempC)
    {
        if (points.Length == 0) return 0;
        if (tempC <= points[0].Temp) return points[0].Speed;
        for (var i = 1; i < points.Length; i++)
        {
            if (tempC <= points[i].Temp)
            {
                var prev = points[i - 1];
                var next = points[i];
                var span = next.Temp - prev.Temp;
                if (span <= 0) return next.Speed;
                return prev.Speed + (next.Speed - prev.Speed) * ((tempC - prev.Temp) / span);
            }
        }
        return points[^1].Speed;
    }

    private static int SnapTemp(int value, Range temp, int step, int maxTemp)
    {
        var clamped = Math.Clamp(value, temp.Min, maxTemp);
        var snapped = temp.Min + (int)Math.Round((clamped - temp.Min) / (double)step) * step;
        return Math.Min(snapped, maxTemp);
    }
}
