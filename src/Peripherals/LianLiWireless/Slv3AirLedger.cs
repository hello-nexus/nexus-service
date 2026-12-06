namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Every RF payload the host hands to the TX, as sliding counts over <see cref="WindowMs"/>: all of them, those written by
/// admitted window uploads (what admission paces), the rest (outside traffic) and the live pushes among it. One instance per hub,
/// guarded by the hub lock. The peaks seen since the last <see cref="TakeStats"/> are exact (updated on every add).
/// </summary>
internal sealed class Slv3AirLedger
{
    internal const int WindowMs = 1000;

    private sealed class Sliding
    {
        private readonly Queue<(long Ms, int Count)> _entries = new();
        public int Sum;
        public int Peak;
        public long Total;

        public void Add(long nowMs, int count)
        {
            Expire(nowMs);
            _entries.Enqueue((nowMs, count));
            Sum += count;
            Total += count;
            Peak = Math.Max(Peak, Sum);
        }

        public void Expire(long nowMs)
        {
            var cutoff = nowMs - WindowMs;
            while (_entries.Count > 0 && _entries.Peek().Ms < cutoff)
            {
                Sum -= _entries.Dequeue().Count;
            }
        }

        public void Entries(List<(double Lo, double Hi, int Count)> into)
        {
            foreach (var (ms, count) in _entries)
            {
                into.Add((ms, ms, count));
            }
        }

        public void TakePeak(long nowMs)
        {
            Expire(nowMs);
            Peak = Sum;
            Total = 0;
        }
    }

    private readonly Sliding _all = new();
    private readonly Sliding _admitted = new();
    private readonly Sliding _outside = new();
    private readonly Sliding _live = new();
    private readonly int _limit;
    private int _over;
    private int _forced;
    private long _upload;
    private long _waitMaxMs;
    private long _forcedWaitMaxMs;

    public Slv3AirLedger(int limit = int.MaxValue)
    {
        _limit = limit;
    }

    /// <summary>
    /// Payloads since the previous take: the peak window and the payloads over the limit; the uploads' share of the total, window or live;
    /// the admitted window uploads' peak and total; and the peak of everything else in one window, so a short burst of outside traffic shows.
    /// </summary>
    public readonly record struct Stats(int Peak, int Over, long WaitMaxMs, int Forced, long Total, long Upload, int AdmittedPeak, long Admitted, long ForcedWaitMaxMs, int OutsidePeak);

    /// <param name="admitted">Written by a window upload, capped or not: counted in the window admission paces.</param>
    public void Add(long nowMs, int count, bool upload = false, bool admitted = false)
    {
        if (count <= 0)
        {
            return;
        }
        _all.Expire(nowMs);
        _all.Add(nowMs, count);
        if (upload)
        {
            _upload += count;
        }
        if (admitted)
        {
            _admitted.Add(nowMs, count);
        }
        else
        {
            _outside.Add(nowMs, count);
            if (upload)
            {
                _live.Add(nowMs, count);
            }
        }
        if (_all.Sum > _limit)
        {
            _over++;
        }
    }

    public int Recent(long nowMs)
    {
        _all.Expire(nowMs);
        return _all.Sum;
    }

    /// <summary>Live pushes in the last window.</summary>
    public int LiveRecent(long nowMs)
    {
        _live.Expire(nowMs);
        return _live.Sum;
    }

    /// <summary>The admitted payloads still inside the window, with the times they were written.</summary>
    public void AdmittedEntries(long nowMs, List<(double Lo, double Hi, int Count)> into)
    {
        _admitted.Expire(nowMs);
        _admitted.Entries(into);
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

    public Stats TakeStats(long nowMs)
    {
        _all.Expire(nowMs);
        _admitted.Expire(nowMs);
        _outside.Expire(nowMs);
        var stats = new Stats(_all.Peak, _over, _waitMaxMs, _forced, _all.Total, _upload, _admitted.Peak, _admitted.Total, _forcedWaitMaxMs, _outside.Peak);
        _all.TakePeak(nowMs);
        _admitted.TakePeak(nowMs);
        _outside.TakePeak(nowMs);
        _over = 0;
        _forced = 0;
        _upload = 0;
        _waitMaxMs = 0;
        _forcedWaitMaxMs = 0;
        return stats;
    }
}
