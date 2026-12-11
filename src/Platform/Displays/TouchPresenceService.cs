#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Common;
using Nexus.Service.Devices;
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;

namespace Nexus.Service.Platform.Displays;

/// <summary>
/// Keeps TouchPresenceTracker current. Re-reads the helper's digitizer
/// snapshot (read only, no repair, no device I/O) on display changes, helper
/// connect, and any USB/HID interface arrival or removal, and re-checks when
/// a pending absence is due to turn "missing". Pushes the device list so the
/// page updates without a reload.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TouchPresenceService : BackgroundService
{
    private const int EventDebounceMs = 1000;
    private readonly TouchPresenceRetry _retry = new();

    private readonly HelperRegistry _helpers;
    private readonly ITouchMapSnapshotSource _snapshots;
    private readonly TouchPresenceTracker _tracker;
    private readonly DeviceBroadcaster _broadcaster;
    private readonly Timer _timer;
    private readonly object _timerLock = new();
    private DateTime? _dueUtc;
    private bool _running;
    private bool _dirty;

    public TouchPresenceService(
        HelperRegistry helpers, ITouchMapSnapshotSource snapshots, TouchPresenceTracker tracker, DeviceBroadcaster broadcaster)
    {
        _helpers = helpers;
        _snapshots = snapshots;
        _tracker = tracker;
        _broadcaster = broadcaster;
        _timer = new Timer(_ => Evaluate(), null, Timeout.Infinite, Timeout.Infinite);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _helpers.InboundEnvelope += OnEnvelope;
        _helpers.Connected += OnHelperEdge;
        _helpers.Disconnected += OnHelperGone;
        TouchPresenceSignal.Changed += OnBusChange;
        stoppingToken.Register(() =>
        {
            _helpers.InboundEnvelope -= OnEnvelope;
            _helpers.Connected -= OnHelperEdge;
            _helpers.Disconnected -= OnHelperGone;
            TouchPresenceSignal.Changed -= OnBusChange;
            _timer.Dispose();
        });
        Kick();
        return Task.CompletedTask;
    }

    private void OnEnvelope(HelperConnection _, HelperEnvelope env)
    {
        if (env.Type != DisplayTopologyCommands.ChangedType) return;
        // Sleep/wake arrives as a displays change: a digitizer that dropped
        // before it must stay absent a fresh full window after it.
        _tracker.ResetPending();
        Kick();
    }

    private void OnHelperEdge(HelperConnection _)
    {
        _tracker.ResetPending();
        _retry.Reset(helperConnected: true);
        Kick();
    }

    // Disconnect fires per helper connection; whether any helper remains is
    // decided by the next check (a null snapshot with no helper clears).
    private void OnHelperGone(HelperConnection _) => Kick();

    private void PublishChanged(System.Collections.Generic.IReadOnlyList<string> changed)
    {
        if (changed.Count == 0) return;
        foreach (var family in changed)
        {
            ServiceLog.Info($"[touch-presence] {family} touch is now {_tracker.StateFor(family) ?? "n/a"}");
        }
        _broadcaster.BroadcastNow();
    }

    // HID/USB churn is constant on a busy desktop; only a known catalog panel
    // is worth a snapshot. A panel attaching arrives through displays.changed.
    private void OnBusChange()
    {
        if (_tracker.HasAttachedPanel()) Kick();
    }

    /// <summary>Schedules an evaluation unless one is already due sooner.</summary>
    private void ArmAt(TimeSpan delay)
    {
        lock (_timerLock)
        {
            var now = DateTime.UtcNow;
            if (_dueUtc is { } due && due > now && due <= now + delay) return;
            _dueUtc = now + delay;
            try { _timer.Change(delay, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        }
    }

    // An external trigger restarts the retry schedule.
    private void Kick()
    {
        _retry.Reset();
        ArmAt(TimeSpan.FromMilliseconds(EventDebounceMs));
    }

    private void RetryFailed(string reason, int epoch)
    {
        var (delay, first) = _retry.Failed(epoch, _tracker.HasAttachedPanel());
        if (first) ServiceLog.Warn($"[touch-presence] check failed: {reason}");
        if (delay is { } wait) ArmAt(wait);
    }

    // Single-flight: overlapping passes could apply out of order, so a
    // trigger during a pass just marks it dirty and the pass reruns.
    private void Evaluate()
    {
        lock (_timerLock)
        {
            _dueUtc = null;
            if (_running)
            {
                _dirty = true;
                return;
            }
            _running = true;
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var epoch = _retry.Epoch;
                try
                {
                    lock (_timerLock) _dirty = false;
                    var snapshot = await _snapshots.GetSnapshotAsync().ConfigureAwait(false);
                    var stamp = HostClock.MonotonicNow(HostClock.Instance);
                    var helperConnected = _helpers.GetAny() is not null;
                    var (changed, recheck) = _tracker.Observe(snapshot, stamp, helperConnected);
                    PublishChanged(changed);
                    if (recheck is { } delay) ArmAt(delay + TimeSpan.FromMilliseconds(250));
                    if (snapshot is not null) _retry.MarkSuccess();
                    // A failed query leaves the state as is; retry with backoff while a panel is tracked
                    // or nothing has succeeded since the helper connected.
                    else if (helperConnected) RetryFailed("snapshot query failed", epoch);
                }
                catch (Exception ex)
                {
                    RetryFailed(ex.Message, epoch);
                }
                lock (_timerLock)
                {
                    if (!_dirty)
                    {
                        _running = false;
                        return;
                    }
                }
            }
        });
    }
}
#endif
