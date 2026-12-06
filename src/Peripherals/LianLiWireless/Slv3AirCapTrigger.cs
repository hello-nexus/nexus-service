using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Decides per chain whether the air cap (admission, the packet limit and the capped plan) applies. A chain is
/// engaged when its own recent window uploads are mostly not echoed back or it keeps reverting its effect, and released
/// only after a full clean span, so the cap does not flap. Air is shared, so the cap applies while any chain is engaged;
/// with none engaged the hub and the plan behave exactly as they did before the cap existed. Guarded by its own lock.
/// </summary>
internal sealed class Slv3AirCapTrigger
{
    /// <summary>How far back a chain's signals count, and how long an engaged chain is observed before it can release.</summary>
    internal const long SpanMs = 10 * 60_000;

    /// <summary>Window uploads a span needs before its echo rate means anything.</summary>
    internal const int MinUploads = 20;

    // Between the weak chain's echo rate and the healthy chains' in the overload bundle, several standard errors under a healthy rate over a span.
    internal const double EngageEchoBelow = 0.45;

    // Far above a healthy chain's revert count per span so chance clusters never reach it; catches a chain that echoes well and still reverts.
    internal const int EngageReverts = 12;

    // A clean span: back at a healthy chain's echo rate and typical reverts. Between the two echo lines nothing changes.
    internal const double ReleaseEchoAtLeast = 0.6;
    internal const int ReleaseRevertsAtMost = 3;

    private sealed class Chain
    {
        public readonly Queue<long> Sent = new();
        public readonly Queue<long> Echoed = new();
        public readonly Queue<long> Reverts = new();
        // Uploads sent while the receiver was silent but not yet known to be deaf; they count only if the silence turns out to be a short gap.
        public readonly List<long> Tentative = new();
        public bool Engaged;
        // The last time a window did not fit the packet limit under the cap, and whether the link reset since the chain last spoke.
        public long OversizeMs;
        public bool HoldLogged;
        public bool SilentSinceReset;
        public long EngagedAtMs;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Chain> _chains = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _any;
    private volatile bool _anyTentative;
    private volatile string[] _engagedChains = Array.Empty<string>();

    /// <summary>Receives the transition lines.</summary>
    internal Action<string> Log { get; set; } = ServiceLog.Info;

    /// <summary>Whether any chain is engaged; read by the hub and the plan on every upload and tick.</summary>
    internal bool AnyEngaged => _any;

    /// <summary>The engaged chains, for the health line.</summary>
    internal IReadOnlyList<string> EngagedChains => _engagedChains;

    /// <summary>A window upload went out on the chain.</summary>
    internal void NoteUpload(string mac, long nowMs) => Note(mac, nowMs, c => c.Sent.Enqueue(nowMs));

    /// <summary>A window upload went out while the receiver was silent but the silence was still short enough to be its own periodic gap.</summary>
    internal void NoteTentativeUpload(string mac, long nowMs)
    {
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                c = new Chain();
                _chains[mac] = c;
            }
            c.Tentative.Add(nowMs);
            _anyTentative = true;
        }
    }

    /// <summary>Whether any upload waits to be resolved; a lock-free read so a tick with nothing held takes no other lock.</summary>
    internal bool HasTentatives => _anyTentative;

    /// <summary>The ring slot of a tentative upload was overwritten before its silence resolved, so its echo can never be told apart: it leaves the counts.</summary>
    internal void DropTentative(string mac, long sentMs)
    {
        lock (_gate)
        {
            if (_chains.TryGetValue(mac, out var c))
            {
                c.Tentative.Remove(sentMs);
            }
        }
    }

    /// <summary>
    /// The silence the tentative uploads were sent in ended. A deaf spell (long enough to ease the TX) cannot echo anything, so
    /// those uploads leave the counts; a short gap is a normal receiver pause and its uploads count as any other.
    /// </summary>
    internal void ResolveTentative(bool deaf, long nowMs)
    {
        var lines = new List<string>();
        lock (_gate)
        {
            _anyTentative = false;
            foreach (var (mac, c) in _chains)
            {
                if (c.Tentative.Count == 0)
                {
                    continue;
                }
                if (!deaf)
                {
                    foreach (var t in c.Tentative)
                    {
                        c.Sent.Enqueue(t);
                    }
                }
                c.Tentative.Clear();
                if (!deaf)
                {
                    c.SilentSinceReset = false;
                    Trim(c.Sent, nowMs);
                    Trim(c.Echoed, nowMs);
                    Trim(c.Reverts, nowMs);
                    if (Evaluate(mac, c, nowMs) is { } line)
                    {
                        lines.Add(line);
                    }
                }
            }
            if (lines.Count > 0)
            {
                Publish();
            }
        }
        foreach (var line in lines)
        {
            Log(line);
        }
    }

    /// <summary>The chain echoed a window upload.</summary>
    internal void NoteEcho(string mac, long nowMs) => Note(mac, nowMs, c => c.Echoed.Enqueue(nowMs));

    /// <summary>The chain's window did not fit the packet limit under the cap and it streams live instead: it is being capped, so it is not released for sending no windows.</summary>
    internal void NoteOversize(string mac, long nowMs) => Note(mac, nowMs, c => c.OversizeMs = nowMs);

    /// <summary>The chain dropped back to a bare effect index.</summary>
    internal void NoteRevert(string mac, long nowMs) => Note(mac, nowMs, c => c.Reverts.Enqueue(nowMs));

    /// <summary>The chain left the list: its engagement ends with it.</summary>
    internal void Remove(string mac)
    {
        string? line = null;
        lock (_gate)
        {
            if (_chains.Remove(mac, out var c) && c.Engaged)
            {
                line = $"[slv3-air-cap] chain {mac} released: chain dropped";
                Publish();
            }
        }
        if (line is not null)
        {
            Log(line);
        }
    }

    /// <summary>
    /// The link went down or reopened. Engagement stays (a receiver that overloads is the one that reopens), but the
    /// recorded signals are stale, so each engaged chain's clean span starts again; chains that were not engaged forget theirs.
    /// </summary>
    internal void Reset(long nowMs)
    {
        lock (_gate)
        {
            foreach (var mac in _chains.Keys.ToList())
            {
                var c = _chains[mac];
                if (!c.Engaged)
                {
                    _chains.Remove(mac);
                    continue;
                }
                c.Sent.Clear();
                c.Echoed.Clear();
                c.Reverts.Clear();
                c.Tentative.Clear();
                c.EngagedAtMs = nowMs;
                c.OversizeMs = 0;
                c.SilentSinceReset = true;
            }
            _anyTentative = false;
        }
    }

    private long _nextTickMs;

    /// <summary>
    /// Re-evaluates every chain on the clock, so an engaged chain that stopped sending window uploads (it went live)
    /// still gets its release decision.
    /// </summary>
    internal void Tick(long nowMs)
    {
        if (!_any || nowMs < _nextTickMs)
        {
            return;
        }
        var lines = new List<string>();
        lock (_gate)
        {
            _nextTickMs = nowMs + 1000;
            foreach (var (mac, c) in _chains)
            {
                Trim(c.Sent, nowMs);
                Trim(c.Echoed, nowMs);
                Trim(c.Reverts, nowMs);
                if (Evaluate(mac, c, nowMs) is { } line)
                {
                    lines.Add(line);
                }
            }
            if (lines.Count > 0)
            {
                Publish();
            }
        }
        foreach (var line in lines)
        {
            Log(line);
        }
    }

    private void Note(string mac, long nowMs, Action<Chain> record)
    {
        string? line;
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                c = new Chain();
                _chains[mac] = c;
            }
            record(c);
            c.SilentSinceReset = false;
            Trim(c.Sent, nowMs);
            Trim(c.Echoed, nowMs);
            Trim(c.Reverts, nowMs);
            line = Evaluate(mac, c, nowMs);
            if (line is not null)
            {
                Publish();
            }
        }
        if (line is not null)
        {
            Log(line);
        }
    }

    private static void Trim(Queue<long> q, long nowMs)
    {
        while (q.Count > 0 && q.Peek() < nowMs - SpanMs)
        {
            q.Dequeue();
        }
    }

    // Caller holds _gate. Returns the transition line, or null when the chain stays as it was.
    private static string? Evaluate(string mac, Chain c, long nowMs)
    {
        var sent = c.Sent.Count;
        var rate = sent > 0 ? Math.Min(c.Echoed.Count / (double)sent, 1) : 1;
        var reverts = c.Reverts.Count;
        if (!c.Engaged)
        {
            var lowEcho = sent >= MinUploads && rate < EngageEchoBelow;
            if (!lowEcho && reverts < EngageReverts)
            {
                return null;
            }
            var echoed = c.Echoed.Count;
            c.Engaged = true;
            c.EngagedAtMs = nowMs;
            c.HoldLogged = false;
            // The span the release judges starts here, so it measures the chain under the cap, not before it.
            c.Sent.Clear();
            c.Echoed.Clear();
            c.Reverts.Clear();
            return $"[slv3-air-cap] chain {mac} engaged: {echoed}/{sent} window uploads echoed ({rate * 100:F0}%), {reverts} reverts in the last {SpanMs / 60_000} min (engage below {EngageEchoBelow * 100:F0}% echoed with at least {MinUploads} uploads, or {EngageReverts} reverts)";
        }
        if (nowMs - c.EngagedAtMs < SpanMs || reverts > ReleaseRevertsAtMost)
        {
            return null;
        }
        // A chain that sends hardly any window uploads for a full span (it went live, or idles) loads the air no more than a capped chain would and cannot show a rate, so the cap is not held for it.
        // Its windows are refused under the cap, so it is capped and stays engaged; releasing it would only let the window fit, fail again and re-engage.
        if (c.OversizeMs > 0 && nowMs - c.OversizeMs < SpanMs)
        {
            if (c.HoldLogged)
            {
                return null;
            }
            c.HoldLogged = true;
            return $"[slv3-air-cap] chain {mac} stays engaged: its window is refused by the packet limit under the cap";
        }
        if (sent < MinUploads)
        {
            c.Engaged = false;
            return c.SilentSinceReset && sent == 0
                ? $"[slv3-air-cap] chain {mac} released: not seen since the link reset"
                : $"[slv3-air-cap] chain {mac} released: only {sent} window uploads in {SpanMs / 60_000} min, nothing left to cap";
        }
        if (rate < ReleaseEchoAtLeast)
        {
            return null;
        }
        c.Engaged = false;
        return $"[slv3-air-cap] chain {mac} released: {c.Echoed.Count}/{sent} window uploads echoed ({rate * 100:F0}%), {reverts} reverts over {SpanMs / 60_000} min under the cap (release at {ReleaseEchoAtLeast * 100:F0}% or more echoed and {ReleaseRevertsAtMost} reverts or fewer)";
    }

    // Caller holds _gate.
    private void Publish()
    {
        var engaged = new List<string>();
        foreach (var (mac, c) in _chains)
        {
            if (c.Engaged)
            {
                engaged.Add(mac);
            }
        }
        engaged.Sort(StringComparer.OrdinalIgnoreCase);
        _engagedChains = engaged.ToArray();
        _any = engaged.Count > 0;
    }
}
