using System;
using System.Collections.Generic;
using System.Threading;
using Nexus.Service.Platform;

namespace Nexus.Service.Monitoring.Events;

/// <summary>Kinds recorded for every automatic action Nexus takes on the
/// user's behalf. The Wingman Home tab counts and lists them, so the strings
/// are a cross-repo contract with nexus-web.</summary>
public static class HandledEventKinds
{
    public const string LightingRestored = "auto.lighting-restored";
    public const string LightsOff = "auto.lights-off";
    public const string IdleDim = "auto.idle-dim";
    public const string RgbRecovered = "auto.rgb-recovered";
    public const string RgbRedetected = "auto.rgb-redetected";
    public const string RgbReclaimed = "auto.rgb-reclaimed";
    public const string ConflictEnded = "auto.conflict-ended";
    public const string DynamicLightingOff = "auto.dynamic-lighting-off";
    public const string SetupRestored = "auto.setup-restored";
    public const string ProfileSwitched = "auto.profile-switched";
    public const string FocusOn = "auto.focus-on";
    public const string FocusOff = "auto.focus-off";
    public const string FanRetaken = "auto.fan-retaken";
    public const string GpuFanHandoff = "auto.gpu-fan-handoff";
    public const string FansWatchdog = "auto.fans-watchdog";
    public const string FanCurveHealed = "auto.fan-curve-healed";
    public const string DeviceReconnected = "auto.device-reconnected";
    public const string SettingsRescued = "auto.settings-rescued";
    public const string Updated = "auto.updated";
    public const string Alert = "auto.alert";
    public const string ScanChecked = "auto.scan-checked";
}

/// <summary>Writes automatic-action events into the monitoring event store.
/// Never throws and never blocks the caller: the same kind and detail inside
/// the coalesce window is dropped synchronously, the append itself runs on the
/// thread pool. Events recorded before the store is attached (settings rescue
/// runs during config load) are held and written on Attach.</summary>
public sealed class HandledEventRecorder
{
    internal static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(60);
    private const int MaxPending = 32;
    private const int PruneAbove = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, long> _lastMs = new(StringComparer.Ordinal);
    private readonly List<(long TMs, string Kind, string Label, string? Detail)> _pending = new();
    private readonly Func<long> _nowMs;
    private readonly Action<Action> _dispatch;
    private IMonitoringEventStore? _store;

    public HandledEventRecorder(Func<long>? nowMs = null, Action<Action>? dispatch = null)
    {
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _dispatch = dispatch ?? (work => ThreadPool.QueueUserWorkItem(static w => ((Action)w!)(), work));
    }

    /// <summary>The first store wins: a second host in one process (tests) cannot take the recorder over.</summary>
    public void Attach(IMonitoringEventStore store)
    {
        List<(long TMs, string Kind, string Label, string? Detail)> flush;
        lock (_gate)
        {
            if (_store is not null)
            {
                return;
            }
            _store = store;
            flush = new(_pending);
            _pending.Clear();
        }
        foreach (var p in flush)
        {
            Write(store, p.TMs, p.Kind, p.Label, p.Detail);
        }
    }

    /// <summary>Releases the store when it is the attached one, so a disposed store is never written to.</summary>
    public void Detach(IMonitoringEventStore store)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_store, store))
            {
                _store = null;
            }
        }
    }

    public void Record(string kind, string label, string? detail = null)
    {
        try
        {
            var now = _nowMs();
            IMonitoringEventStore? store;
            lock (_gate)
            {
                var key = kind + "\u0001" + detail;
                if (_lastMs.TryGetValue(key, out var last) && now - last < (long)CoalesceWindow.TotalMilliseconds)
                {
                    return;
                }
                _lastMs[key] = now;
                if (_lastMs.Count > PruneAbove)
                {
                    PruneLocked(now);
                }
                store = _store;
                if (store is null)
                {
                    if (_pending.Count < MaxPending)
                    {
                        _pending.Add((now, kind, label, detail));
                    }
                    return;
                }
            }
            _dispatch(() => Write(store, now, kind, label, detail));
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[handled-events] record {kind} failed: {ex.Message}");
        }
    }

    private void PruneLocked(long now)
    {
        var window = (long)CoalesceWindow.TotalMilliseconds;
        var stale = new List<string>();
        foreach (var kv in _lastMs)
        {
            if (now - kv.Value >= window)
            {
                stale.Add(kv.Key);
            }
        }
        foreach (var k in stale)
        {
            _lastMs.Remove(k);
        }
    }

    private static void Write(IMonitoringEventStore store, long tMs, string kind, string label, string? detail)
    {
        try
        {
            store.Append(tMs, kind, label, string.IsNullOrEmpty(detail) ? null : detail, custom: false);
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[handled-events] append {kind} failed: {ex.Message}");
        }
    }
}

/// <summary>Process-wide recorder the trigger sites call. Static because the
/// triggers span a couple dozen classes, several built before the event store
/// exists.</summary>
public static class HandledEvents
{
    public static HandledEventRecorder Shared { get; internal set; } = new();

    public static void Record(string kind, string label, string? detail = null) => Shared.Record(kind, label, detail);
}
