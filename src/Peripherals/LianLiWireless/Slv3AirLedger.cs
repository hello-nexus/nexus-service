namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Every RF payload the host hands to the TX, as a sliding count over <see cref="WindowMs"/>. One instance per hub,
/// guarded by the hub lock. Uploads ask <see cref="WaitMs"/> before they start, so the count in any window stays
/// under the peak limit; the peak seen since the last <see cref="TakeStats"/> is exact (updated on every add).
/// </summary>
internal sealed class Slv3AirLedger
{
    internal const int WindowMs = 1000;

    private readonly Queue<(long Ms, int Count)> _entries = new();
    // Only payloads written by admitted window uploads: what admission paces. Outside traffic is not in it.
    private readonly Queue<(long Ms, int Count)> _admitted = new();
    private int _admittedSum;
    private int _admittedPeak;
    private long _admittedTotal;
    private long _forcedWaitMaxMs;
    private readonly int _limit;

    public Slv3AirLedger(int limit = int.MaxValue)
    {
        _limit = limit;
    }
    private int _sum;
    private int _peak;
    private int _over;
    private int _forced;
    private long _total;
    private long _upload;
    private long _waitMaxMs;

    /// <summary>Payloads since the previous take: all of them, and those sent by uploads, window or live (the rest is the background traffic the plan leaves headroom for).</summary>
    public readonly record struct Stats(int Peak, int Over, long WaitMaxMs, int Forced, long Total, long Upload, int AdmittedPeak, long Admitted, long ForcedWaitMaxMs);

    public void Add(long nowMs, int count, bool upload = false, bool admitted = false)
    {
        if (count <= 0)
        {
            return;
        }
        Expire(nowMs);
        _entries.Enqueue((nowMs, count));
        _sum += count;
        _total += count;
        if (upload)
        {
            _upload += count;
        }
        if (admitted)
        {
            _admitted.Enqueue((nowMs, count));
            _admittedSum += count;
            _admittedTotal += count;
            _admittedPeak = Math.Max(_admittedPeak, _admittedSum);
        }
        _peak = Math.Max(_peak, _sum);
        if (_sum > _limit)
        {
            _over++;
        }
    }

    public int Recent(long nowMs)
    {
        Expire(nowMs);
        return _sum;
    }

    /// <summary>
    /// Milliseconds until <paramref name="need"/> more payloads fit under <paramref name="limit"/> in one window; 0 when they fit now.
    /// A need above the limit waits for an empty window, the least a burst that cannot be split can do.
    /// </summary>
    public long WaitMs(long nowMs, int need, int limit)
    {
        Expire(nowMs);
        var target = Math.Max(limit - need, 0);
        if (_sum <= target)
        {
            return 0;
        }
        var remaining = _sum;
        foreach (var (ms, count) in _entries)
        {
            remaining -= count;
            if (remaining <= target)
            {
                return Math.Max(ms + WindowMs - nowMs + 1, 1);
            }
        }
        return 1;
    }

    /// <summary>The admitted payloads still inside the window, with the times they were written.</summary>
    public void AdmittedEntries(long nowMs, List<(double Ms, int Count)> into)
    {
        Expire(nowMs);
        foreach (var (ms, count) in _admitted)
        {
            into.Add((ms, count));
        }
    }

    /// <summary>Admitted window-upload payloads in the last window.</summary>
    public int AdmittedRecent(long nowMs)
    {
        Expire(nowMs);
        return _admittedSum;
    }

    /// <summary>Milliseconds until <paramref name="need"/> more admitted payloads fit under <paramref name="limit"/> in one window; 0 when they fit now.</summary>
    public long AdmittedWaitMs(long nowMs, int need, int limit)
    {
        Expire(nowMs);
        var target = Math.Max(limit - need, 0);
        if (_admittedSum <= target)
        {
            return 0;
        }
        var remaining = _admittedSum;
        foreach (var (ms, count) in _admitted)
        {
            remaining -= count;
            if (remaining <= target)
            {
                return Math.Max(ms + WindowMs - nowMs + 1, 1);
            }
        }
        return 1;
    }

    /// <summary>A forced upload was started; under the cap it is admitted like any other, behind planned uploads.</summary>
    public void NoteForced() => _forced++;

    public void NoteWait(long waitedMs, bool forced)
    {
        _waitMaxMs = Math.Max(_waitMaxMs, waitedMs);
        if (forced)
        {
            _forcedWaitMaxMs = Math.Max(_forcedWaitMaxMs, waitedMs);
        }
    }

    /// <summary>Peak window count, payloads written while the window held more than the limit and the longest admission wait since the previous call.</summary>
    public Stats TakeStats(long nowMs)
    {
        Expire(nowMs);
        var stats = new Stats(_peak, _over, _waitMaxMs, _forced, _total, _upload, _admittedPeak, _admittedTotal, _forcedWaitMaxMs);
        _peak = _sum;
        _admittedPeak = _admittedSum;
        _admittedTotal = 0;
        _forcedWaitMaxMs = 0;
        _over = 0;
        _forced = 0;
        _total = 0;
        _upload = 0;
        _waitMaxMs = 0;
        return stats;
    }

    private void Expire(long nowMs)
    {
        var cutoff = nowMs - WindowMs;
        while (_entries.Count > 0 && _entries.Peek().Ms < cutoff)
        {
            _sum -= _entries.Dequeue().Count;
        }
        while (_admitted.Count > 0 && _admitted.Peek().Ms < cutoff)
        {
            _admittedSum -= _admitted.Dequeue().Count;
        }
    }
}
