namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// When a window upload's payloads reach the air, and whether a set of payload times keeps every one-second window inside the
/// budget. Admission and the plan both use it, so the spacing the plan assumes is the spacing admission enforces.
/// </summary>
internal static class Slv3AirSchedule
{
    /// <summary>Planned time of payload <paramref name="k"/> after admission: the burst back to back, then each late pass after its gap.</summary>
    internal static double OffsetMs(int k, int burst, int owed, double payloadMs, int latePasses, int lateGapMs)
    {
        if (k < burst)
        {
            return k * payloadMs;
        }
        var perPass = Math.Max(owed / Math.Max(latePasses, 1), 1);
        var m = k - burst;
        var pass = m / perPass;
        return burst * payloadMs + (pass + 1) * lateGapMs + pass * perPass * payloadMs + m % perPass * payloadMs;
    }

    /// <summary>Time from admission to the last planned payload.</summary>
    internal static double SpanMs(int burst, int owed, double payloadMs, int latePasses, int lateGapMs) =>
        burst + owed <= 0 ? 0 : OffsetMs(burst + owed - 1, burst, owed, payloadMs, latePasses, lateGapMs);

    /// <summary>Whether no window of <see cref="Slv3AirLedger.WindowMs"/> holds more than <paramref name="budget"/> of the points; sorts them.</summary>
    internal static bool Fits(List<(double Ms, int Count)> points, int budget)
    {
        points.Sort((a, b) => a.Ms.CompareTo(b.Ms));
        var sum = 0;
        var tail = 0;
        for (var head = 0; head < points.Count; head++)
        {
            sum += points[head].Count;
            while (points[head].Ms - points[tail].Ms > Slv3AirLedger.WindowMs)
            {
                sum -= points[tail].Count;
                tail++;
            }
            if (sum > budget)
            {
                return false;
            }
        }
        return true;
    }

    private static readonly Dictionary<(int Burst, int Owed, long PayloadUs, long JitterMs), double> SlotCache = new();

    /// <summary>
    /// The least spacing, first payload to first payload, at which an identical upload may follow without any window going over
    /// <paramref name="budget"/>; the earlier upload's payloads are taken <paramref name="jitterMs"/> later than planned.
    /// </summary>
    internal static double PairSpacingMs(int burst, int owed, double payloadMs, int latePasses, int lateGapMs, int budget, int jitterMs)
    {
        var key = (burst, owed, (long)(payloadMs * 1000), (long)jitterMs);
        lock (SlotCache)
        {
            if (SlotCache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }
        var total = burst + owed;
        var found = 4 * Slv3AirLedger.WindowMs;
        for (var spacing = 0; spacing <= 4 * Slv3AirLedger.WindowMs; spacing += 5)
        {
            var points = new List<(double, int)>(2 * total);
            for (var k = 0; k < total; k++)
            {
                var at = OffsetMs(k, burst, owed, payloadMs, latePasses, lateGapMs);
                points.Add((at + jitterMs, 1));
                points.Add((spacing + at, 1));
            }
            if (Fits(points, budget))
            {
                found = spacing;
                break;
            }
        }
        lock (SlotCache) SlotCache[key] = found;
        return found;
    }
}
