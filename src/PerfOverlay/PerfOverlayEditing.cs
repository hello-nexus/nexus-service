using System;
using System.Threading;

namespace Nexus.Service.PerfOverlay;

/// <summary>
/// The "Customize is open" lease: held by heartbeats, in memory only. Every transition, expiry included, raises
/// <see cref="Changed"/> so the overlay learns of it at once instead of waiting for its next poll.
/// </summary>
public sealed class PerfOverlayEditing : IDisposable
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);

    private readonly Func<long> _nowMs;
    private readonly object _gate = new();
    private long _untilMs;
    private bool _active;
    private Timer? _sweep;

    public PerfOverlayEditing(Func<long>? nowMs = null)
    {
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public event Action? Changed;

    public bool Active
    {
        get
        {
            lock (_gate) return _active && _nowMs() < _untilMs;
        }
    }

    /// <summary>Opens or renews the lease (true) or ends it (false).</summary>
    public void Set(bool editing)
    {
        bool changed;
        lock (_gate)
        {
            var was = _active && _nowMs() < _untilMs;
            _active = editing;
            _untilMs = editing ? _nowMs() + (long)LeaseDuration.TotalMilliseconds : 0;
            changed = was != editing;
            if (editing) _sweep ??= new Timer(_ => CheckExpiry(), null, SweepEvery, SweepEvery);
            else StopSweepLocked();
        }
        if (changed) Raise();
    }

    /// <summary>Ends a lease whose heartbeat stopped; the sweep timer calls this once a second while one is held.</summary>
    public void CheckExpiry()
    {
        lock (_gate)
        {
            if (!_active || _nowMs() < _untilMs) return;
            _active = false;
            StopSweepLocked();
        }
        Raise();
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
