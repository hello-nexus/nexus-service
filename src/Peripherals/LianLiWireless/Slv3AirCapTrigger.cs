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

    // Healthy chains on the 5-chain overload bundle echoed 67 to 78 percent of their uploads and the weak chain 29 percent;
    // the engage line sits between them, several standard errors under a healthy chain's rate over a span.
    internal const double EngageEchoBelow = 0.45;

    // Healthy chains reverted 0.08 to 0.38 per minute (under 4 per span); the line sits far above that so chance clusters never reach it. The weak chain's 0.9 per minute is caught by its echo rate; this line catches a chain that echoes well and still reverts.
    internal const int EngageReverts = 12;

    // A clean span: back at the healthy chains' echo rate and no more than their typical reverts. Between the two echo lines nothing changes.
    internal const double ReleaseEchoAtLeast = 0.6;
    internal const int ReleaseRevertsAtMost = 3;

    private sealed class Chain
    {
        public readonly Queue<long> Sent = new();
        public readonly Queue<long> Echoed = new();
        public readonly Queue<long> Reverts = new();
        public bool Engaged;
        public long EngagedAtMs;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Chain> _chains = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _any;
    private volatile string[] _engagedChains = Array.Empty<string>();

    /// <summary>Receives the transition lines.</summary>
    internal Action<string> Log { get; set; } = ServiceLog.Info;

    /// <summary>Whether any chain is engaged; read by the hub and the plan on every upload and tick.</summary>
    internal bool AnyEngaged => _any;

    /// <summary>The engaged chains, for the health line.</summary>
    internal IReadOnlyList<string> EngagedChains => _engagedChains;

    /// <summary>A window upload went out on the chain.</summary>
    internal void NoteUpload(string mac, long nowMs) => Note(mac, nowMs, c => c.Sent.Enqueue(nowMs));

    /// <summary>The chain echoed a window upload.</summary>
    internal void NoteEcho(string mac, long nowMs) => Note(mac, nowMs, c => c.Echoed.Enqueue(nowMs));

    /// <summary>The chain dropped back to a bare effect index.</summary>
    internal void NoteRevert(string mac, long nowMs) => Note(mac, nowMs, c => c.Reverts.Enqueue(nowMs));

    internal void Remove(string mac)
    {
        lock (_gate)
        {
            if (_chains.Remove(mac, out var c) && c.Engaged)
            {
                Publish();
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _chains.Clear();
            Publish();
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
            // The span the release judges starts here, so it measures the chain under the cap, not before it.
            c.Sent.Clear();
            c.Echoed.Clear();
            c.Reverts.Clear();
            return $"[slv3-air-cap] chain {mac} engaged: {echoed}/{sent} window uploads echoed ({rate * 100:F0}%), {reverts} reverts in the last {SpanMs / 60_000} min (engage below {EngageEchoBelow * 100:F0}% echoed with at least {MinUploads} uploads, or {EngageReverts} reverts)";
        }
        if (nowMs - c.EngagedAtMs < SpanMs || sent < MinUploads || rate < ReleaseEchoAtLeast || reverts > ReleaseRevertsAtMost)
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
