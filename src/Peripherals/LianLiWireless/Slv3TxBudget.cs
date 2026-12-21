namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>How a window upload queues for the TX budget. Recovery goes ahead of Regular; neither skips the budget.</summary>
public enum Slv3UploadPriority
{
    Regular,
    Recovery,
}

/// <summary>
/// The RF air budget of one receiver, over a sliding second, whatever chain a payload is for. Window uploads queue for
/// it, and only the head of the queue is admitted, once its burst fits; live frames go out only beside the head's need.
/// Guarded by the hub lock it is given.
/// </summary>
internal sealed class Slv3TxBudget
{
    // The TX accepts writes far faster than the air carries them and drops the excess: two chains sustaining 258/s
    // lost every window, 193/s landed (Y70 USBPcap, 2026-10-04). Seven chains sent 313/s at once after a busy spell
    // and the receiver went deaf (weebba_, 2026-12-09).
    internal const int PayloadsPerSecond = 180;
    internal const int WindowMs = 1000;
    // Late passes are booked at admission and written up to this much later, two gaps and their writes with timer jitter.
    internal const int LateWriteSpanMs = 300;
    // Payloads that go out without queueing: a control frame per chain and the rest of a live frame already started.
    internal const int ResendReserve = 20;

    private readonly object _lock;
    private readonly Func<long> _nowMs;
    private readonly Queue<(long Ms, int Count)> _sends = new();
    private int _sum;
    // Payloads that left the second but whose late passes may have been written inside it.
    private readonly Queue<(long Ms, int Count)> _aged = new();
    private int _agedSum;
    // While a resend is in the last second, every admission counts the late span and leaves the reserve.
    private long _strictUntilMs = long.MinValue;
    // New uploads before late passes (the first passes land a window; late passes are extra copies that give up when the
    // air stays full, so a waiting one never holds a window back), then Recovery before Regular, then arrival.
    private readonly SortedSet<Ticket> _queue = new();
    private readonly Dictionary<string, int> _queuedByMac = new(StringComparer.OrdinalIgnoreCase);
    private long _nextSeq;
    // Burst the current head last failed to fit; live frames leave it room.
    private int _headNeed;
    private TaskCompletionSource _headChanged = NewSignal();

    private int _airMax;
    private long _waitMaxMs;
    private long _recoveryWaitMaxMs;
    private int _queuedMax;
    private int _timedOut;
    private int _framesHeld;

    internal Slv3TxBudget(object hubLock, Func<long> nowMs)
    {
        _lock = hubLock;
        _nowMs = nowMs;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal readonly record struct Ticket(int Rank, long Seq, string MacHex, Slv3UploadPriority Priority, bool LatePasses, long EnqueuedMs) : IComparable<Ticket>
    {
        public int CompareTo(Ticket other) => Rank != other.Rank ? Rank.CompareTo(other.Rank) : Seq.CompareTo(other.Seq);
    }

    /// <summary>Payloads counted over the last <see cref="WindowMs"/>.</summary>
    internal int Count()
    {
        lock (_lock)
        {
            var cutoff = _nowMs() - WindowMs;
            while (_sends.Count > 0 && _sends.Peek().Ms < cutoff)
            {
                var send = _sends.Dequeue();
                _sum -= send.Count;
                _aged.Enqueue(send);
                _agedSum += send.Count;
            }
            while (_aged.Count > 0 && _aged.Peek().Ms < cutoff - LateWriteSpanMs)
            {
                _agedSum -= _aged.Dequeue().Count;
            }
            return _sum;
        }
    }

    /// <summary>Counts payloads handed to the TX, admitted or not.</summary>
    internal void Add(int count)
    {
        lock (_lock)
        {
            Count();
            _sends.Enqueue((_nowMs(), count));
            _sum += count;
            _airMax = Math.Max(_airMax, _sum);
        }
    }

    // A burst over the whole budget is admitted once the second holds nothing but room for it.
    private bool FitsLocked(int cost, bool resend = false)
    {
        var sent = Count();
        if (!resend && _nowMs() >= _strictUntilMs)
        {
            return sent + Math.Min(cost, PayloadsPerSecond) <= PayloadsPerSecond;
        }
        const int limit = PayloadsPerSecond - ResendReserve;
        return sent + _agedSum + Math.Min(cost, limit) <= limit;
    }

    /// <summary>Whether a live frame of <paramref name="cost"/> payloads may go now: it fits and leaves the queue head its burst. Counts the frames held back.</summary>
    internal bool YieldFrame(int cost)
    {
        lock (_lock)
        {
            if (FitsLocked(cost + (_queue.Count > 0 ? _headNeed : 0)))
            {
                return true;
            }
            _framesHeld++;
            return false;
        }
    }

    /// <summary>Joins the queue. <paramref name="latePasses"/> ranks the rest of an admitted upload behind new uploads of the same priority.</summary>
    internal Ticket Enqueue(string macHex, Slv3UploadPriority priority, bool latePasses)
    {
        lock (_lock)
        {
            var rank = (latePasses ? 2 : 0) + (priority == Slv3UploadPriority.Recovery ? 0 : 1);
            var ticket = new Ticket(rank, _nextSeq++, macHex, priority, latePasses, _nowMs());
            var wasHead = _queue.Count == 0 || ticket.CompareTo(_queue.Min) < 0;
            _queue.Add(ticket);
            _queuedByMac[macHex] = _queuedByMac.GetValueOrDefault(macHex) + 1;
            _queuedMax = Math.Max(_queuedMax, _queue.Count);
            if (wasHead) HeadChangedLocked();
            return ticket;
        }
    }

    /// <summary>
    /// Admits the ticket when it heads the queue and <paramref name="cost"/> fits, and leaves the queue then. The caller
    /// writes the burst under the same hold of the hub lock, so no other send slips between the check and the burst.
    /// </summary>
    internal bool TryAdmit(Ticket ticket, int cost)
    {
        lock (_lock)
        {
            if (_queue.Count == 0 || _queue.Min != ticket)
            {
                return false;
            }
            var resend = ticket.Priority == Slv3UploadPriority.Recovery;
            if (!FitsLocked(cost, resend))
            {
                // Late passes are optional copies that give up on their own, so live frames do not wait for them.
                if (!ticket.LatePasses) _headNeed = Math.Min(cost, PayloadsPerSecond);
                return false;
            }
            var waitedMs = _nowMs() - ticket.EnqueuedMs;
            _waitMaxMs = Math.Max(_waitMaxMs, waitedMs);
            if (resend)
            {
                _strictUntilMs = _nowMs() + WindowMs + LateWriteSpanMs;
                _recoveryWaitMaxMs = Math.Max(_recoveryWaitMaxMs, waitedMs);
            }
            Leave(ticket);
            return true;
        }
    }

    /// <summary>Leaves the queue without being admitted (the upload gave up, or the TX went away).</summary>
    internal void Leave(Ticket ticket, bool timedOut = false)
    {
        lock (_lock)
        {
            var wasHead = _queue.Count > 0 && _queue.Min == ticket;
            if (!_queue.Remove(ticket))
            {
                return;
            }
            var left = _queuedByMac.GetValueOrDefault(ticket.MacHex) - 1;
            if (left > 0) _queuedByMac[ticket.MacHex] = left;
            else _queuedByMac.Remove(ticket.MacHex);
            if (timedOut) _timedOut++;
            if (wasHead) HeadChangedLocked();
        }
    }

    private void HeadChangedLocked()
    {
        _headNeed = 0;
        var signal = _headChanged;
        _headChanged = NewSignal();
        signal.TrySetResult();
    }

    /// <summary>
    /// Completes when the queue head changes or the oldest counted payload ages out of the second, or of the late span
    /// after it (the only events that can admit a waiter), or after <paramref name="maxMs"/>.
    /// </summary>
    internal async Task WaitForChangeAsync(int maxMs)
    {
        Task signal;
        long untilAgeOutMs;
        lock (_lock)
        {
            Count();
            signal = _headChanged.Task;
            untilAgeOutMs = _sends.Count > 0 ? _sends.Peek().Ms + WindowMs + 1 - _nowMs() : maxMs;
            if (_aged.Count > 0) untilAgeOutMs = Math.Min(untilAgeOutMs, _aged.Peek().Ms + WindowMs + LateWriteSpanMs + 1 - _nowMs());
        }
        var delayMs = (int)Math.Clamp(untilAgeOutMs, 1, Math.Max(maxMs, 1));
        using var cancel = new CancellationTokenSource();
        var delay = Task.Delay(delayMs, cancel.Token);
        if (await Task.WhenAny(signal, delay).ConfigureAwait(false) == signal)
        {
            cancel.Cancel();
        }
    }

    /// <summary>True while an upload to the chain waits for admission, so a caller does not stack another behind it.</summary>
    internal bool QueuedFor(string macHex)
    {
        lock (_lock) return _queuedByMac.ContainsKey(macHex);
    }

    internal readonly record struct Stats(int AirMax, long WaitMaxMs, long RecoveryWaitMaxMs, int QueuedMax, int TimedOut, int FramesHeld);

    /// <summary>Peaks since the last take; the air peak restarts from the current second.</summary>
    internal Stats TakeStats()
    {
        lock (_lock)
        {
            var stats = new Stats(_airMax, _waitMaxMs, _recoveryWaitMaxMs, _queuedMax, _timedOut, _framesHeld);
            _airMax = Count();
            _waitMaxMs = _recoveryWaitMaxMs = 0;
            _queuedMax = _queue.Count;
            _timedOut = _framesHeld = 0;
            return stats;
        }
    }
}
