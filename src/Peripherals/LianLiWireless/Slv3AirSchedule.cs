namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// When a window upload's payloads reach the air, and whether a set of payload times keeps every window of <see cref="Slv3AirLedger.WindowMs"/> inside the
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

    /// <summary>
    /// Whether no window of <see cref="Slv3AirLedger.WindowMs"/> can hold more than <paramref name="budget"/> payloads. Each item may land anywhere
    /// in [Lo, Hi] (a written payload has Lo == Hi); a window counts every item whose interval it can contain, so the answer holds for any
    /// landing times inside the intervals. Closed windows, as the ledger counts. Sorts and reuses <paramref name="events"/>.
    /// </summary>
    internal static bool Fits(List<(double Lo, double Hi, int Count)> items, int budget, List<(double At, int Delta)>? events = null)
    {
        // An item lies inside the window [x, x + WindowMs] for some landing time iff x is in [Lo - WindowMs, Hi].
        events ??= new List<(double, int)>(items.Count * 2);
        events.Clear();
        foreach (var (lo, hi, count) in items)
        {
            events.Add((lo - Slv3AirLedger.WindowMs, count));
            events.Add((hi, -count));
        }
        // Closed intervals: at the same instant an item starts before another ends.
        events.Sort((a, b) => a.At != b.At ? a.At.CompareTo(b.At) : b.Delta.CompareTo(a.Delta));
        var sum = 0;
        foreach (var (_, delta) in events)
        {
            sum += delta;
            if (sum > budget)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The spacing reported when no spacing within the search bound lets a follower fit.</summary>
    internal const double Unfit = 1_000_000;

    private static readonly Dictionary<(int Burst, int Owed, long PayloadUs, long JitterMs), double> SlotCache = new();

    /// <summary>
    /// The least spacing, first payload to first payload, at which an identical upload may follow without any window going over
    /// <paramref name="budget"/>, every payload of both uploads taken anywhere within <paramref name="jitterMs"/> of its planned time.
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
        var offsets = new double[total];
        for (var k = 0; k < total; k++)
        {
            offsets[k] = OffsetMs(k, burst, owed, payloadMs, latePasses, lateGapMs);
        }
        var items = new List<(double, double, int)>(2 * total);
        var events = new List<(double, int)>(4 * total);
        bool FitsAt(double spacing)
        {
            items.Clear();
            for (var k = 0; k < total; k++)
            {
                items.Add((offsets[k] - jitterMs, offsets[k] + jitterMs, 1));
                items.Add((spacing + offsets[k] - jitterMs, spacing + offsets[k] + jitterMs, 1));
            }
            return Fits(items, budget, events);
        }
        // Moving the follower later does not add overlap while the span and allowance stay under about two windows, so halving finds the least
        // fitting spacing. Past that the answer is checked, and found by a scan when halving missed it; no spacing up to the bound means the
        // upload does not fit at any pace the plan could use, which the very large result tells the plan.
        var bound = 4.0 * Slv3AirLedger.WindowMs;
        double found;
        if (!FitsAt(bound))
        {
            found = Unfit;
        }
        else
        {
            var low = 0.0;
            var high = bound;
            while (high - low > 5)
            {
                var mid = (low + high) / 2;
                if (FitsAt(mid))
                {
                    high = mid;
                }
                else
                {
                    low = mid;
                }
            }
            found = Math.Ceiling(high / 5) * 5;
            if (!FitsAt(found))
            {
                found = Unfit;
                for (var spacing = 0.0; spacing <= bound; spacing += 5)
                {
                    if (FitsAt(spacing))
                    {
                        found = spacing;
                        break;
                    }
                }
            }
        }
        lock (SlotCache) SlotCache[key] = found;
        return found;
    }
}
