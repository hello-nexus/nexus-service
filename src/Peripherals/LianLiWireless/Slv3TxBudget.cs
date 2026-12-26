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
    // Only lighting waits for the limit. Control frames (bind, fan speed, clock sync, AIO) never wait, so the total can be
    // higher. Bind, fan speed and AIO frames are in the booked count (Count) and take room there from uploads and live
    // frames; clock sync and save frames are not. The count of payloads really written has them all, but looks at lighting
    // only, except near a resend.
    internal const int PayloadsPerSecond = 180;
    internal const int WindowMs = 1000;
    // Room a resend leaves for control frames.
    internal const int ResendReserve = 20;

    private readonly object _lock;
    private readonly Func<long> _nowMs;
    private readonly Queue<(long Ms, int Count)> _sends = new();
    private int _sum;
    // Every admission also counts the lighting payloads really written, plus those started sends still owe. The counts
    // above are booked when a send is decided, so late passes leave them before they leave the air.
    private readonly Queue<(long Ms, bool Control)> _writes = new();
    // The queue head fits the booked count but not the payloads written, so it waits for those to age out.
    private bool _heldByWrites;
    // Write time per payload of the latest bursts. The fastest one is assumed, so a slow spell does not admit too much.
    private readonly Queue<double> _paces = new();
    private const int PacesKept = 8;
    private int _reserved;
    private int _resendReserved;
    private long _lastResendMs = long.MinValue / 2;
    // Frames that waited for room. They go ahead of the queue, oldest first; a caller that stops retrying loses its claim.
    internal const int ClaimMs = 500;
    // Regular uploads that waited out a run of resends are still queued this long after it.
    private const int BacklogMs = 10_000;
    private readonly Dictionary<string, (long Seq, int Cost, long UntilMs)> _claims = new(StringComparer.OrdinalIgnoreCase);
    // New uploads before late passes (the first passes land a window; late passes are extra copies that give up when the
    // air stays full, so a waiting one never holds a window back), then Recovery before Regular, then arrival.
    private readonly SortedSet<Ticket> _queue = new();
    private readonly Dictionary<string, int> _queuedByMac = new(StringComparer.OrdinalIgnoreCase);
    private long _nextSeq;
    // Burst the current head last failed to fit; live frames leave it room.
    private int _headNeed;
    private TaskCompletionSource _headChanged = NewSignal();

    private int _airMax;
    private int _lightingMax;
    private int _controlMax;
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
                _sum -= _sends.Dequeue().Count;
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

    /// <summary>Payloads a started send still has to write.</summary>
    internal sealed class Reservation
    {
        internal int Left;
        internal bool Resend;
    }

    internal Reservation Reserve(int cost, bool resend = false)
    {
        lock (_lock)
        {
            _reserved += cost;
            if (resend) _resendReserved += cost;
            return new Reservation { Left = cost, Resend = resend };
        }
    }

    /// <summary>One payload of the reservation is about to be written.</summary>
    internal void Take(Reservation reservation)
    {
        lock (_lock)
        {
            if (reservation.Left == 0) return;
            reservation.Left--;
            _reserved--;
            if (!reservation.Resend) return;
            _resendReserved--;
            _lastResendMs = _nowMs();
        }
    }

    /// <summary>The send is over; what it did not write is free again.</summary>
    internal void Release(Reservation reservation)
    {
        lock (_lock)
        {
            _reserved -= reservation.Left;
            if (reservation.Resend) _resendReserved -= reservation.Left;
            reservation.Left = 0;
            if (CountsWritesLocked() || _heldByWrites) SignalLocked();
        }
    }

    /// <summary>One RF payload of any kind was handed to the TX.</summary>
    internal void NoteWrite(bool control = false)
    {
        lock (_lock)
        {
            WrittenLocked();
            _writes.Enqueue((_nowMs(), control));
            _lightingMax = Math.Max(_lightingMax, LightingLocked());
            _controlMax = Math.Max(_controlMax, ControlsLocked());
        }
    }

    /// <summary>When the last payload of a resend went out.</summary>
    internal long LastResendMs
    {
        get { lock (_lock) return _lastResendMs; }
    }

    /// <summary>Whether a resend went out within the last second, so every send is held to the stricter count.</summary>
    internal bool ResendRecent
    {
        get { lock (_lock) return ResendRecentLocked(); }
    }

    private int WrittenLocked()
    {
        var cutoff = _nowMs() - WindowMs;
        while (_writes.Count > 0 && _writes.Peek().Ms < cutoff) _writes.Dequeue();
        return _writes.Count;
    }

    private bool ResendRecentLocked() => _resendReserved > 0 || _nowMs() - _lastResendMs <= WindowMs;

    private bool CountsWritesLocked() => ResendRecentLocked() || (_queue.Count > 0 && _queue.Min.Priority == Slv3UploadPriority.Recovery);

    private const int ResendLimit = PayloadsPerSecond - ResendReserve;

    // A burst over the whole budget is admitted once the second holds nothing but room for it.
    private bool FitsLocked(int cost, bool resend = false, bool upload = false, bool latePasses = false)
    {
        if (!resend && !ResendRecentLocked())
        {
            return Count() + Math.Min(cost, PayloadsPerSecond) <= PayloadsPerSecond && WritesFitLocked(Math.Min(cost, ResendLimit), upload, latePasses);
        }
        return WrittenLocked() + _reserved + Math.Min(cost, ResendLimit) + ClaimedLocked(long.MaxValue) <= ResendLimit;
    }

    // Whether lighting stays within the limit in every second while the burst is written: an upload takes time, and older
    // payloads age out meanwhile.
    private bool WritesFitLocked(int cost, bool upload, bool latePasses)
    {
        var room = PayloadsPerSecond - _reserved - ClaimedLocked(long.MaxValue) - LightingLocked();
        if (cost <= room) return true;
        if (!upload || _paces.Count == 0) return false;
        var pace = _paces.Min();
        var aged = 0;
        var k = 0;
        foreach (var write in _writes)
        {
            if (write.Control) continue;
            // The first payload that finds no room must be written after this one has aged out.
            k = room + aged + 1;
            if (k > cost) return true;
            var atMs = _nowMs() + (k - 1) * pace + (latePasses ? Slv3Hub.WindowLateGapMs * (k * 2 > cost ? 2 : 1) : 0);
            if (k < 1 || atMs - write.Ms <= WindowMs) return false;
            aged++;
        }
        return cost <= room + aged;
    }

    /// <summary>An upload's first passes took <paramref name="ms"/> to write.</summary>
    internal void NoteBurst(int payloads, long ms)
    {
        lock (_lock)
        {
            _paces.Enqueue(ms / (double)payloads);
            if (_paces.Count > PacesKept) _paces.Dequeue();
        }
    }

    private int ControlsLocked() => _writes.Count(w => w.Control);

    private int LightingLocked() => WrittenLocked() - ControlsLocked();

    private int ClaimedLocked(long beforeSeq)
    {
        var sum = 0;
        foreach (var claim in _claims.Values)
        {
            if (claim.Seq < beforeSeq && claim.UntilMs >= _nowMs()) sum += claim.Cost;
        }
        return sum;
    }

    /// <summary>
    /// Whether a frame that is sent once (a stored effect, a freeze frame) may go now. A refused one claims the room ahead
    /// of every queued upload and live frame, so a caller that retries waits until enough of the last second has aged out.
    /// </summary>
    internal bool TryFrame(string macHex, int cost)
    {
        lock (_lock)
        {
            var now = _nowMs();
            var known = _claims.TryGetValue(macHex, out var own) && own.UntilMs >= now;
            var seq = known ? own.Seq : _nextSeq++;
            var (written, limit) = ResendRecentLocked() ? (WrittenLocked(), ResendLimit) : (LightingLocked(), PayloadsPerSecond);
            var used = written + _reserved;
            if (used + ClaimedLocked(seq) + cost <= limit || used == 0)
            {
                _claims.Remove(macHex);
                return true;
            }
            _claims[macHex] = (seq, cost, now + ClaimMs);
            return false;
        }
    }

    /// <summary>True while the chain's last <see cref="TryFrame"/> was refused and still holds its place.</summary>
    internal bool HasClaim(string macHex)
    {
        lock (_lock) return _claims.TryGetValue(macHex, out var claim) && claim.UntilMs >= _nowMs();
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
            var fits = FitsLocked(cost, resend, upload: true, ticket.LatePasses);
            _heldByWrites = !fits && Count() + Math.Min(cost, PayloadsPerSecond) <= PayloadsPerSecond;
            if (!fits)
            {
                // Late passes are optional copies that give up on their own, so live frames do not wait for them.
                if (!ticket.LatePasses) _headNeed = Math.Min(cost, PayloadsPerSecond);
                return false;
            }
            var waitedMs = _nowMs() - ticket.EnqueuedMs;
            _waitMaxMs = Math.Max(_waitMaxMs, waitedMs);
            if (resend)
            {
                _lastResendMs = _nowMs();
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

    /// <summary>
    /// Takes the chain's queued uploads out, for content that was just turned off or changed; their callers give up. Only
    /// while resends or the backlog they leave can hold the queue up, so traffic without them stays as it is.
    /// </summary>
    internal void Drop(string macHex)
    {
        lock (_lock)
        {
            if (!QueuedFor(macHex) || !(CountsWritesLocked() || _nowMs() - _lastResendMs <= BacklogMs)) return;
            foreach (var ticket in _queue.Where(t => string.Equals(t.MacHex, macHex, StringComparison.OrdinalIgnoreCase)).ToArray()) Leave(ticket);
            SignalLocked();
        }
    }

    /// <summary>False once the ticket was admitted, left or was dropped.</summary>
    internal bool Queued(Ticket ticket)
    {
        lock (_lock) return _queue.Contains(ticket);
    }

    private void HeadChangedLocked()
    {
        _headNeed = 0;
        SignalLocked();
    }

    private void SignalLocked()
    {
        var signal = _headChanged;
        _headChanged = NewSignal();
        signal.TrySetResult();
    }

    /// <summary>
    /// Completes when something that can admit a waiter happens (the queue head changes, a started send ends, a counted
    /// payload ages out, a claim lapses), or after <paramref name="maxMs"/>.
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
            if (CountsWritesLocked() || _heldByWrites)
            {
                WrittenLocked();
                if (_writes.Count > 0) untilAgeOutMs = Math.Min(untilAgeOutMs, _writes.Peek().Ms + WindowMs + 1 - _nowMs());
                foreach (var claim in _claims.Values)
                {
                    if (claim.UntilMs >= _nowMs()) untilAgeOutMs = Math.Min(untilAgeOutMs, claim.UntilMs + 1 - _nowMs());
                }
            }
        }
        var delayMs = (int)Math.Clamp(untilAgeOutMs, 1, Math.Max(maxMs, 1));
        await Wait(signal, delayMs).ConfigureAwait(false);
    }

    /// <summary>Waits the given ms, or less when the signal completes first; tests replace it with a virtual clock.</summary>
    internal Func<Task?, int, Task> Wait { get; set; } = WaitRealAsync;

    private static async Task WaitRealAsync(Task? signal, int ms)
    {
        if (signal is null)
        {
            await Task.Delay(ms).ConfigureAwait(false);
            return;
        }
        using var cancel = new CancellationTokenSource();
        var delay = Task.Delay(ms, cancel.Token);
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

    /// <summary><c>AirMax</c> counts late passes when they are admitted, so it can read higher than <c>LightingMax</c>, the lighting payloads really handed to the TX in a second. <c>ControlMax</c> counts the control frames, which are not limited.</summary>
    internal readonly record struct Stats(int AirMax, int LightingMax, int ControlMax, long WaitMaxMs, long RecoveryWaitMaxMs, int QueuedMax, int TimedOut, int FramesHeld);

    /// <summary>Peaks since the last take; the air peaks restart from the current second.</summary>
    internal Stats TakeStats()
    {
        lock (_lock)
        {
            var stats = new Stats(_airMax, _lightingMax, _controlMax, _waitMaxMs, _recoveryWaitMaxMs, _queuedMax, _timedOut, _framesHeld);
            _airMax = Count();
            _lightingMax = LightingLocked();
            _controlMax = ControlsLocked();
            _waitMaxMs = _recoveryWaitMaxMs = 0;
            _queuedMax = _queue.Count;
            _timedOut = _framesHeld = 0;
            return stats;
        }
    }
}
