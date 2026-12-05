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
    private int _sum;
    private int _peak;
    private int _over;
    private int _forced;
    private long _total;
    private long _window;
    private long _waitMaxMs;

    /// <summary>Payloads since the previous take: all of them, and those sent by window uploads (the rest is the non-window traffic the plan leaves headroom for).</summary>
    public readonly record struct Stats(int Peak, int Over, long WaitMaxMs, int Forced, long Total, long Window);

    public void Add(long nowMs, int count, bool window = false)
    {
        if (count <= 0)
        {
            return;
        }
        Expire(nowMs);
        _entries.Enqueue((nowMs, count));
        _sum += count;
        _total += count;
        if (window)
        {
            _window += count;
        }
        _peak = Math.Max(_peak, _sum);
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

    /// <summary>Notes an upload that went out above the limit (a burst larger than the limit, or a wait that ran out).</summary>
    public void NoteOver() => _over++;

    /// <summary>An upload that skipped admission (forced resend, lone chain, infeasible plan); counts it, and as over the limit when it did not fit.</summary>
    public void NoteForced(bool overLimit)
    {
        _forced++;
        if (overLimit)
        {
            _over++;
        }
    }

    public void NoteWait(long waitedMs) => _waitMaxMs = Math.Max(_waitMaxMs, waitedMs);

    /// <summary>Peak window count, uploads that went above the limit and the longest admission wait since the previous call.</summary>
    public Stats TakeStats(long nowMs)
    {
        Expire(nowMs);
        var stats = new Stats(_peak, _over, _waitMaxMs, _forced, _total, _window);
        _peak = _sum;
        _over = 0;
        _forced = 0;
        _total = 0;
        _window = 0;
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
    }
}
