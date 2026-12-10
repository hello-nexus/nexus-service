#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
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

    private readonly HelperRegistry _helpers;
    private readonly ITouchMapSnapshotSource _snapshots;
    private readonly TouchPresenceTracker _tracker;
    private readonly DeviceBroadcaster _broadcaster;
    private readonly Timer _timer;
    private readonly object _timerLock = new();
    private DateTime? _dueUtc;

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
        TouchPresenceSignal.Changed += OnBusChange;
        stoppingToken.Register(() =>
        {
            _helpers.InboundEnvelope -= OnEnvelope;
            _helpers.Connected -= OnHelperEdge;
            TouchPresenceSignal.Changed -= OnBusChange;
            _timer.Dispose();
        });
        ArmAt(TimeSpan.FromMilliseconds(EventDebounceMs));
        return Task.CompletedTask;
    }

    private void OnEnvelope(HelperConnection _, HelperEnvelope env)
    {
        if (env.Type == DisplayTopologyCommands.ChangedType) ArmAt(TimeSpan.FromMilliseconds(EventDebounceMs));
    }

    private void OnHelperEdge(HelperConnection _) => ArmAt(TimeSpan.FromMilliseconds(EventDebounceMs));

    // HID/USB churn is constant on a busy desktop; only a known catalog panel
    // is worth a snapshot. A panel attaching arrives through displays.changed.
    private void OnBusChange()
    {
        if (_tracker.HasAttachedPanel()) ArmAt(TimeSpan.FromMilliseconds(EventDebounceMs));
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

    private void Evaluate()
    {
        lock (_timerLock) _dueUtc = null;
        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = await _snapshots.GetSnapshotAsync().ConfigureAwait(false);
                var (changed, recheck) = _tracker.Observe(snapshot, DateTime.UtcNow);
                if (changed.Count > 0)
                {
                    foreach (var family in changed)
                    {
                        ServiceLog.Info($"[touch-presence] {family} touch is now {_tracker.StateFor(family) ?? "n/a"}");
                    }
                    _broadcaster.BroadcastNow();
                }
                if (recheck is { } delay) ArmAt(delay + TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex) { Console.Error.WriteLine($"[touch-presence] check failed: {ex.Message}"); }
        });
    }
}
#endif
