using System;
using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.PerfOverlay;

/// <summary>
/// The "Customize is open" lease. Every open modal is a holder with its own expiry, kept alive by heartbeats; editing is on while
/// any holder is live, so one dashboard closing never ends another's. Memory only. Every on/off transition, expiry included,
/// raises <see cref="Changed"/> so the overlay learns of it at once.
/// </summary>
public sealed class PerfOverlayEditing : IDisposable
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(15);
    /// <summary>A heartbeat from a client that just closed is a request that overtook its close.</summary>
    public static readonly TimeSpan LateHeartbeatWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);
    private const int MaxHolders = 16;
    public const int MaxClientLength = 64;

    private readonly Func<long> _nowMs;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _until = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _closed = new(StringComparer.Ordinal);
    private Timer? _sweep;
    private bool _reported;

    public PerfOverlayEditing(Func<long>? nowMs = null)
    {
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public event Action? Changed;

    public bool Active
    {
        get
        {
            lock (_gate) return AnyLiveLocked(_nowMs());
        }
    }

    /// <summary>Opens or renews a holder's lease (true) or ends it (false). A client that sends no id is one anonymous holder.</summary>
    public void Set(bool editing, string? client = null)
    {
        var id = client is { Length: > 0 } ? (client.Length > MaxClientLength ? client[..MaxClientLength] : client) : "";
        bool raise;
        lock (_gate)
        {
            var now = _nowMs();
            PruneLocked(now);
            if (editing)
            {
                var lateHeartbeat = _closed.TryGetValue(id, out var closedAt) && now - closedAt < (long)LateHeartbeatWindow.TotalMilliseconds;
                if (!lateHeartbeat && (_until.Count < MaxHolders || _until.ContainsKey(id)))
                {
                    _until[id] = now + (long)LeaseDuration.TotalMilliseconds;
                    _closed.Remove(id);
                    _sweep ??= new Timer(_ => CheckExpiry(), null, SweepEvery, SweepEvery);
                }
            }
            else
            {
                if (_until.Remove(id) || id.Length > 0) _closed[id] = now;
                if (_until.Count == 0) StopSweepLocked();
            }
            raise = TakeTransitionLocked(now);
        }
        if (raise) Raise();
    }

    /// <summary>Drops holders whose heartbeat stopped; the sweep timer calls this once a second while any is held.</summary>
    public void CheckExpiry()
    {
        bool raise;
        lock (_gate)
        {
            var now = _nowMs();
            PruneLocked(now);
            if (_until.Count == 0) StopSweepLocked();
            raise = TakeTransitionLocked(now);
        }
        if (raise) Raise();
    }

    // The last state handed to subscribers, so a holder that lapsed since is seen as the transition it is.
    private bool TakeTransitionLocked(long now)
    {
        var live = AnyLiveLocked(now);
        if (live == _reported) return false;
        _reported = live;
        return true;
    }

    private bool AnyLiveLocked(long now)
    {
        foreach (var until in _until.Values)
        {
            if (now < until) return true;
        }
        return false;
    }

    private void PruneLocked(long now)
    {
        List<string>? gone = null;
        foreach (var (id, until) in _until)
        {
            if (now >= until) (gone ??= new List<string>()).Add(id);
        }
        if (gone is not null)
        {
            foreach (var id in gone) _until.Remove(id);
        }
        List<string>? stale = null;
        foreach (var (id, closedAt) in _closed)
        {
            if (now - closedAt >= (long)LateHeartbeatWindow.TotalMilliseconds) (stale ??= new List<string>()).Add(id);
        }
        if (stale is not null)
        {
            foreach (var id in stale) _closed.Remove(id);
        }
    }

    private void StopSweepLocked()
    {
        _sweep?.Dispose();
        _sweep = null;
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"[perf-overlay-editing] change handler threw: {ex.Message}"); }
    }

    public void Dispose()
    {
        lock (_gate) StopSweepLocked();
    }
}
