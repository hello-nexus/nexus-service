using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Panel;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// Owns streamed-panel sessions end to end: polls each registered
/// <see cref="IStreamedPanelDiscovery"/>, allocates/reuses the panel device
/// record per serial, opens the device transport, publishes desired sessions
/// for the overlay's render engine (GET /panel/streams/assignments), binds
/// the overlay's ingest connection, and runs one <see cref="PacedStreamWriter"/>
/// per session. Device presence is runtime state: it never touches
/// NexusSettings, and overlay lifetime is handled here (Start when sessions
/// exist; teardown rides the overlay's idle-exit).
/// </summary>
public sealed class StreamedPanelCoordinator : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    // Absorbs the D213's known bus drops on host power events without
    // tearing down the render host; past this the assignment is unpublished.
    internal const long DetachLingerMs = 60_000;

    private sealed class DeviceSession
    {
        public required StreamSession Session { get; init; }
        public required PacedStreamWriter Writer { get; init; }
        public required IStreamedPanelDiscovery Discovery { get; init; }
        public required StreamedPanelDeviceInfo Info { get; init; }
        public IStreamedPanelTransport? Transport { get; set; }
        public long LastPresentAtMs { get; set; }
        public HttpContext? IngestContext { get; set; }
        public PanelTouchFeed? Touch { get; init; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceSession> _bySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeviceSession> _bySessionId = new(StringComparer.Ordinal);
    // Panel record ids listed as present while their device holds the glass.
    private readonly Dictionary<IStreamedPanelDiscovery, string> _heldByDevice = new();
    private readonly IReadOnlyList<IStreamedPanelDiscovery> _discoveries;
    private readonly List<(IConnectionAwareDiscovery Discovery, Action Handler)> _connectionSubscriptions = new();
    private readonly StreamedPanelStore _store;
    private readonly PanelDeviceRegistry _registry;
    private readonly Func<string, bool> _removePanel;
    private readonly Func<string, bool> _isCustomized;
    private readonly DeviceControlGate _gate;
    private readonly Action? _notifyOverlay;
    private readonly Action<string>? _notifyPanelChanged;
    private readonly Func<long> _nowMs;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly LcdLockState? _lockState;
    // Lock fades in flight, per panel record id. A leaf lock: the brightness getter reads it
    // from frame threads, so nothing else is ever taken while holding it.
    private readonly object _fadeGate = new();
    private readonly Dictionary<string, LcdFade> _fades = new(StringComparer.Ordinal);
    internal LcdFadeRunner FadeRunner { get; }
    // Live slider levels not yet persisted, per panel record id; read lock-free from frame threads.
    // A client holds one by re-posting it while its slider is down; one not refreshed within
    // PreviewIdleMs is persisted to the record by the sweep. The record write also clears it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Percent, long AtMs)> _previews = new(StringComparer.Ordinal);
    internal const long PreviewIdleMs = 5000;
    private readonly LcdLockSleepSet? _lockSleep;

    /// <summary>Backlight percent used only when a panel with no stored value never revealed its pre-lock level.</summary>
    internal const int UnlockDefaultBrightness = 100;

    public StreamedPanelCoordinator(
        IEnumerable<IStreamedPanelDiscovery> discoveries,
        StreamedPanelStore store,
        PanelDeviceRegistry registry,
        DeviceControlGate gate,
        Action? notifyOverlay = null,
        Func<long>? nowMs = null,
        Action<string>? notifyPanelChanged = null,
        LcdLockState? lockState = null,
        Func<string, bool>? removePanel = null,
        Func<string, bool>? isCustomized = null)
    {
        var remove = removePanel ?? registry.Remove;
        _removePanel = id =>
        {
            _previews.TryRemove(id, out _);
            return remove(id);
        };
        _isCustomized = isCustomized ?? registry.IsCustomized;
        _discoveries = discoveries.ToList();
        foreach (var discovery in _discoveries.OfType<IConnectionAwareDiscovery>())
        {
            Action handler = () => OnConnectionChanged(discovery);
            discovery.ConnectionChanged += handler;
            _connectionSubscriptions.Add((discovery, handler));
        }
        _store = store;
        _registry = registry;
        _gate = gate;
        _gate.KeepsDeviceClaimed = KeepsMonitorForHandler;
        // Nexus Control moves the projected panel on and off the virtual monitor without touching the session.
        _gate.Changed += OnGateChanged;
        _notifyOverlay = notifyOverlay;
        _notifyPanelChanged = notifyPanelChanged;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        FadeRunner = new LcdFadeRunner(StepFades, onFault: FaultAllFades);
        if (lockState is not null)
        {
            _lockState = lockState;
            _lockSleep = new LcdLockSleepSet(lockState);
            lockState.Changed += OnLockChanged;
        }
    }

    private void OnGateChanged(string handlerId, bool enabled) => _notifyOverlay?.Invoke();

    public override void Dispose()
    {
        _gate.Changed -= OnGateChanged;
        _lockState?.Changed -= OnLockChanged;
        foreach (var (discovery, handler) in _connectionSubscriptions)
        {
            discovery.ConnectionChanged -= handler;
        }
        base.Dispose();
    }

    private void OnConnectionChanged(IConnectionAwareDiscovery discovery)
    {
        List<string> panels;
        lock (_lock)
        {
            panels = _bySerial.Values
                .Where(ds => !ds.Session.Closed && ReferenceEquals(ds.Discovery, discovery))
                .Select(ds => ds.Session.PanelDeviceId)
                .ToList();
        }
        foreach (var id in panels)
        {
            _notifyPanelChanged?.Invoke(id);
            // A static page sends no frames to carry the backlight to a re-attached panel.
            if (discovery.IsConnected && !discovery.IsRemoved)
            {
                RestoreBacklight(id);
            }
        }
        Wake();
    }

    private void RestoreBacklight(string panelDeviceId)
    {
        var epoch = _lockState?.Epoch ?? 0;
        if (!ApplyBrightness(panelDeviceId) || ActiveFade(panelDeviceId) is not null
            || _registry.Get(panelDeviceId)?.LockRestoreBrightness is null)
        {
            return;
        }
        TestHookBeforeMarkerClear?.Invoke();
        // Runs off the lock path, so a lock that landed since the apply keeps the marker.
        lock (_previewGate)
        lock (_markerGate)
        {
            if ((_lockState?.Epoch ?? 0) == epoch && !IsLockSleeping(panelDeviceId))
            {
                SetMarker(panelDeviceId, null);
            }
        }
    }

    /// <summary>Test seam: runs between the reattach apply and its marker clear.</summary>
    internal Action? TestHookBeforeMarkerClear { get; set; }

    /// <summary>
    /// True while the session lock holds this panel dark. Decided once per lock from the
    /// record's SleepWhenLocked (null = on), only for panels whose profile can dim.
    /// </summary>
    public bool IsLockSleeping(string panelDeviceId)
    {
        if (_lockSleep is null)
        {
            return false;
        }
        // The decision callback runs on frame threads holding a transport's brightness lock,
        // so it must never take the coordinator lock: ApplyBrightness takes that lock first
        // and the transport's second.
        return _lockSleep.IsSleeping(panelDeviceId, () =>
        {
            var record = _registry.Get(panelDeviceId);
            var on = record?.SleepWhenLocked != false && record?.Capabilities?.SupportsBrightness == true;
            if (on)
            {
                ServiceLog.Info($"[lcd-lock] streamed panel {panelDeviceId} sleeping");
            }
            return on;
        });
    }

    /// <summary>Brightness schedule; set by DI. The record, preview and lock-restore values stay the user's slider, only what reaches the panel is scaled.</summary>
    public Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState? ScheduleFollow { get; set; }

    internal static string FollowKey(string panelDeviceId) => Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowKeys.PanelLcdPrefix + panelDeviceId;

    private int Scaled(string panelDeviceId, int slider) => ScheduleFollow?.Scale(FollowKey(panelDeviceId), slider) ?? slider;

    /// <summary>The level the panel last showed (never a dark one), only while no slider is recorded: with one, the glass may hold a capped level and is not the user's.</summary>
    public int? HardwareLevel(string panelDeviceId) =>
        Slider(panelDeviceId) is null && DimmableTransport(panelDeviceId)?.CurrentBrightness is > 0 and var current ? current : null;

    /// <summary>Records the user's slider for a panel without applying it.</summary>
    public void RememberSlider(string panelDeviceId, int percent) =>
        _registry.Patch(panelDeviceId, new PanelDevicePatch { LcdBrightness = percent });

    /// <summary>The user's slider for a streamed panel, null when none is recorded.</summary>
    public int? Slider(string panelDeviceId)
    {
        var record = _registry.Get(panelDeviceId);
        return LivePreview(panelDeviceId) ?? record?.LcdBrightness ?? record?.LockRestoreBrightness;
    }

    /// <summary>Panel device ids of live panels whose backlight the schedule can drive.</summary>
    public List<string> DimmablePanelIds()
    {
        lock (_lock)
        {
            return _bySerial.Values
                .Where(ds => !ds.Session.Closed && ds.Transport is IBrightnessPanelTransport)
                .Select(ds => ds.Session.PanelDeviceId)
                .ToList();
        }
    }

    // Takes no coordinator lock; see IsLockSleeping.
    private int? EffectiveBrightness(string panelDeviceId)
    {
        // A fade in flight answers with its stepped level; a finished one falls through to the
        // settled answer, which is the same number.
        lock (_fadeGate)
        {
            if (_fades.TryGetValue(panelDeviceId, out var fade))
            {
                var now = _nowMs();
                if (!fade.IsDoneAt(now))
                {
                    return fade.LevelAt(now);
                }
            }
        }
        if (IsLockSleeping(panelDeviceId))
        {
            return 0;
        }
        return Slider(panelDeviceId) is int slider ? Scaled(panelDeviceId, slider) : null;
    }

    private IBrightnessPanelTransport? DimmableTransport(string panelDeviceId)
    {
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && string.Equals(ds.Session.PanelDeviceId, panelDeviceId, StringComparison.Ordinal))
                {
                    return ds.Transport as IBrightnessPanelTransport;
                }
            }
        }
        return null;
    }

    private LcdFade? ActiveFade(string panelDeviceId)
    {
        lock (_fadeGate)
        {
            return _fades.TryGetValue(panelDeviceId, out var fade) && !fade.IsDoneAt(_nowMs()) ? fade : null;
        }
    }

    private void RemoveFade(string panelDeviceId)
    {
        lock (_fadeGate) { _fades.Remove(panelDeviceId); }
    }

    private void BeginFade(string panelDeviceId, int from, int to, TimeSpan duration)
    {
        if (from == to)
        {
            RemoveFade(panelDeviceId);
            return;
        }
        lock (_fadeGate) { _fades[panelDeviceId] = new LcdFade(from, to, duration, _nowMs()); }
        FadeRunner.Kick();
    }

    /// <summary>True while the lock holds this panel dark and its fade down has finished: rendering stops only then.</summary>
    public bool IsLockDark(string panelDeviceId) =>
        IsLockSleeping(panelDeviceId) && ActiveFade(panelDeviceId) is not { Down: true };

    /// <summary>One sample of every fade: applies each panel's stepped level, finishes the ones that landed.</summary>
    internal bool StepFades()
    {
        var now = _nowMs();
        List<(string Id, bool Up)> finished = new();
        List<string> ids;
        lock (_fadeGate)
        {
            ids = _fades.Keys.ToList();
            foreach (var id in ids)
            {
                if (_fades[id].IsDoneAt(now))
                {
                    finished.Add((id, !_fades[id].Down));
                    _fades.Remove(id);
                }
            }
        }
        foreach (var id in ids)
        {
            try
            {
                var applied = ApplyBrightness(id);
                foreach (var (doneId, up) in finished)
                {
                    // Cleared only once the panel confirmed the level it was returning to.
                    if (doneId == id && up && applied && !IsLockSleeping(id))
                    {
                        SetMarker(id, null);
                    }
                }
            }
            catch (Exception ex)
            {
                // One panel's failure drops only its own ramp.
                ServiceLog.Warn($"[lcd-lock] fade step failed for panel {id}: {ex.GetType().Name}: {ex.Message}");
                FaultPanelFade(id);
            }
        }
        if (finished.Any(f => !f.Up))
        {
            _notifyOverlay?.Invoke();
        }
        lock (_fadeGate) { return _fades.Count > 0; }
    }

    // The ramp is dropped and the panel gets its settled level (dark while the lock holds it, else the
    // level it was returning to), so a failed step does not leave it lit mid-ramp.
    private void FaultPanelFade(string panelDeviceId)
    {
        RemoveFade(panelDeviceId);
        try
        {
            if (ApplyBrightness(panelDeviceId) && !IsLockSleeping(panelDeviceId))
            {
                SetMarker(panelDeviceId, null);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lcd-lock] settling panel {panelDeviceId} after a failed fade: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void FaultAllFades()
    {
        List<string> ids;
        lock (_fadeGate) { ids = _fades.Keys.ToList(); }
        foreach (var id in ids)
        {
            FaultPanelFade(id);
        }
    }

    // A panel with no stored backlight has no value to return to after the lock, so the
    // level it had before is recorded on its record: restored on unlock, and still there
    // if the service restarts while the glass is dark.
    private readonly object _markerGate = new();

    /// <summary>Test seam: runs between the lock path's dark apply and its marker write.</summary>
    internal Action? TestHookBeforeMarkerWrite { get; set; }

    // Read BEFORE the dark apply, from what the transport last put on the glass. Previous is
    // only a fallback for a decision a frame thread already acted on, and a zero never
    // becomes a restore level.
    private int? CaptureRestoreLevel(string panelDeviceId)
    {
        PanelDeviceRecord? record;
        // Waits out a marker clear in progress, so a marker about to go is not taken as kept.
        lock (_markerGate) { record = _registry.Get(panelDeviceId); }
        if (record is null || record.LcdBrightness is not null || record.LockRestoreBrightness is not null)
        {
            return null;
        }
        // A level still being dragged is not the panel's own; it is never kept as the restore level.
        if (LivePreview(panelDeviceId) is not null)
        {
            return UnlockDefaultBrightness;
        }
        var transport = DimmableTransport(panelDeviceId);
        // With no recorded slider the schedule has never scaled this panel, so the glass level is the user's.
        if (transport?.CurrentBrightness is > 0 and var current)
        {
            return current;
        }
        if (transport?.PreviousBrightness is > 0 and var previous)
        {
            return previous;
        }
        return UnlockDefaultBrightness;
    }

    private void SetMarker(string panelDeviceId, int? level)
    {
        // The preview gate comes first, so a user commit cannot land between the check and the patch.
        lock (_previewGate)
        lock (_markerGate)
        {
            // A marker is the user's level for a panel with no slider. Cleared while the schedule caps it, the
            // glass then holds the capped level, so the marker becomes the slider before it goes.
            if (level is null && ScheduleFollow?.Multiplier(FollowKey(panelDeviceId)) < 1.0
                && _registry.Get(panelDeviceId) is { LcdBrightness: null, LockRestoreBrightness: int restore })
            {
                _registry.Patch(panelDeviceId, new PanelDevicePatch { LcdBrightness = restore });
            }
            _registry.SetLockRestoreBrightness(panelDeviceId, level);
        }
    }

    // The lock path writes only while the lock it started under is still the current one.
    private void WriteMarkerForLock(string panelDeviceId, int? level, int epoch)
    {
        if (level is not > 0)
        {
            return;
        }
        TestHookBeforeMarkerWrite?.Invoke();
        lock (_markerGate)
        {
            if (_lockState is { IsLocked: true } state && state.Epoch == epoch)
            {
                _registry.SetLockRestoreBrightness(panelDeviceId, level);
            }
        }
    }

    internal void OnLockChanged(bool locked)
    {
        List<string> panels;
        lock (_lock)
        {
            panels = _bySerial.Values
                .Where(ds => !ds.Session.Closed && ds.Info.Profile.SupportsBrightness)
                .Select(ds => ds.Session.PanelDeviceId)
                .ToList();
        }
        if (locked)
        {
            foreach (var id in panels)
            {
                if (IsLockSleeping(id))
                {
                    var epoch = _lockState?.Epoch ?? 0;
                    var level = CaptureRestoreLevel(id);
                    // The level to come back to is fixed here, before the first step: an up-fade
                    // caught mid-way reverses from where it is, never from an intermediate level.
                    var remembered = Slider(id) is int sliderNow ? Scaled(id, sliderNow) : Scaled(id, level ?? UnlockDefaultBrightness);
                    var from = ActiveFade(id) is { Down: false } rising ? rising.LevelAt(_nowMs()) : remembered;
                    WriteMarkerForLock(id, level, epoch);
                    if (_lockState is { IsLocked: true } current && current.Epoch == epoch)
                    {
                        BeginFade(id, from, 0, SleepBlackoutCoordinator.LockFadeDuration);
                    }
                    ApplyBrightness(id);
                }
            }
        }
        else
        {
            var woken = _lockSleep?.Drain() ?? new List<string>();
            if (woken.Count > 0)
            {
                ServiceLog.Info($"[lcd-lock] unlocked; waking {woken.Count} streamed panel(s)");
            }
            foreach (var id in woken)
            {
                // A panel that attached mid-lock has no marker yet.
                if (CaptureRestoreLevel(id) is int level)
                {
                    SetMarker(id, level);
                }
            }
            // Only panels this lock slept come back; one it left alone is not touched.
            foreach (var id in woken)
            {
                var target = Slider(id) is int sliderOnWake ? Scaled(id, sliderOnWake) : (int?)null;
                var current = DimmableTransport(id)?.CurrentBrightness;
                // Up from 0, or from wherever a fade down was caught; a panel the lock never dimmed
                // stays where it is.
                var from = ActiveFade(id) is { Down: true } falling ? falling.LevelAt(_nowMs()) : current ?? 0;
                if (target is int wanted && wanted > 0 && from != wanted)
                {
                    BeginFade(id, from, wanted, SleepBlackoutCoordinator.UnlockFadeDuration);
                }
                else
                {
                    RemoveFade(id);
                }
                // Cleared only after the panel confirmed the write; a failed one keeps the marker
                // for the next apply or connect to retry. A fade up clears it when it lands.
                if (ActiveFade(id) is null && ApplyBrightness(id) && !IsLockSleeping(id))
                {
                    SetMarker(id, null);
                }
                else if (ActiveFade(id) is not null)
                {
                    ApplyBrightness(id);
                }
            }
        }
        _notifyOverlay?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_discoveries.Count == 0) return;

        try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
        catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                TickOnce();
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[streamed-panel] tick failed: {ex.GetType().Name}: {ex.Message}");
            }

            try { await _wake.WaitAsync(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        CloseAll("service stopping");
    }

    /// <summary>Runs the next discovery pass now instead of at the end of the poll interval.</summary>
    public void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal void TickOnce()
    {
        SweepLapsedPreviews();
        var changed = false;
        foreach (var discovery in _discoveries)
        {
            var enabled = _gate.IsClaimed(discovery.HandlerId);
            var withheld = enabled && discovery.Withheld;
            TrackHeld(discovery, withheld);
            IReadOnlyList<StreamedPanelDeviceInfo> devices;
            if (!enabled || withheld)
            {
                devices = Array.Empty<StreamedPanelDeviceInfo>();
            }
            else
            {
                try
                {
                    devices = discovery.Discover();
                }
                catch (Exception ex)
                {
                    ServiceLog.Error($"[streamed-panel] discover failed ({discovery.HandlerId}): {ex.GetType().Name}: {ex.Message}");
                    continue;
                }
            }

            var now = _nowMs();
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var info in devices) present.Add(info.Serial);

            foreach (var discovered in devices)
            {
                var found = WithRenderTurn(discovered);
                DeviceSession? existing;
                lock (_lock) _bySerial.TryGetValue(found.Serial, out existing);
                var info = existing is null ? found : WithFpsCap(found, existing.Session.PanelDeviceId, existing);
                string? remintedPanelId = null;
                if (existing is not null && !ProfilesEqual(existing.Info.Profile, info.Profile))
                {
                    // Config changes re-mint the session (fresh sessionId) so
                    // the overlay's reconcile is a pure spawn/close diff. Clients
                    // hear about it once the new session is live: a panel list read
                    // between the two drops the panel and remounts its device page.
                    CloseSession(existing, "profile changed", notifyClients: false);
                    remintedPanelId = existing.Session.PanelDeviceId;
                    existing = null;
                    changed = true;
                }
                if (existing is not null)
                {
                    existing.LastPresentAtMs = now;
                    bool needsReopen;
                    lock (_lock)
                    {
                        var transport = existing.Transport;
                        needsReopen = transport is null || !transport.IsOpen;
                    }
                    if (needsReopen)
                        TryReopenTransport(existing);
                }
                else if (StartSession(discovery, found, now))
                {
                    changed = true;
                }
                else if (remintedPanelId is not null)
                {
                    _notifyPanelChanged?.Invoke(remintedPanelId);
                }
                RememberPanel(discovery.HandlerId, found.Serial);
            }

            List<DeviceSession> absent;
            lock (_lock)
            {
                absent = _bySerial.Values
                    .Where(ds => ReferenceEquals(ds.Discovery, discovery) && !present.Contains(ds.Info.Serial))
                    .ToList();
            }
            foreach (var ds in absent)
            {
                if (!enabled)
                {
                    CloseSession(ds, "control gate off");
                    changed = true;
                }
                else if (withheld)
                {
                    CloseSession(ds, "screen handed to the device");
                    changed = true;
                }
                else if (now - ds.LastPresentAtMs > DetachLingerMs)
                {
                    CloseSession(ds, "detached past linger");
                    changed = true;
                }
            }
        }

        if (changed)
            _notifyOverlay?.Invoke();
    }

    /// <summary>
    /// Panel record ids currently owned by a live stream session of a device still on the
    /// bus, or whose glass their device holds
    /// (<see cref="IStreamedPanelDiscovery.ListedWhileWithheld"/>). GET /panel/devices stamps
    /// these so the dashboard can list a streamed panel: it is backed by neither a curated
    /// device nor a display, so nothing else marks it as present and editable.
    /// </summary>
    public HashSet<string> LivePanelDeviceIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && ds.Discovery is not IConnectionAwareDiscovery { IsRemoved: true })
                    ids.Add(ds.Session.PanelDeviceId);
            }
            ids.UnionWith(_heldByDevice.Values);
        }
        return ids;
    }

    /// <summary>
    /// Puts a live slider level on the display without touching the record, so a drag costs one
    /// device command per step. The level yields to a lock sleep or fade and holds while the
    /// client keeps refreshing it, and the persisted write that ends the drag clears it.
    /// </summary>
    public bool PreviewBrightness(string panelDeviceId, int percent)
    {
        _previews[panelDeviceId] = (Math.Clamp(percent, 0, 100), _nowMs());
        return ApplyBrightness(panelDeviceId);
    }

    // Expiry is decided by the sweep alone, so a preview never flickers back to the record first.
    private int? LivePreview(string panelDeviceId) => _previews.TryGetValue(panelDeviceId, out var entry) ? entry.Percent : null;

    /// <summary>Drops a live slider level so the record's value governs again, and re-applies it.</summary>
    public void ClearBrightnessPreview(string panelDeviceId)
    {
        _previews.TryRemove(panelDeviceId, out _);
        ApplyBrightness(panelDeviceId);
    }

    // Serializes the sweep's record write against a commit. Taken before the registry's own
    // lock; nothing on the store side may take it.
    private readonly object _previewGate = new();
    internal Action? TestHookBeforePreviewPersist { get; set; }

    /// <summary>
    /// Runs a record write that carries a backlight level: the live preview is dropped with it,
    /// so a sweep can never overwrite the committed level, then the level is applied.
    /// </summary>
    public T CommitBrightness<T>(string panelDeviceId, Func<T> write)
    {
        T result;
        lock (_previewGate)
        {
            result = write();
            _previews.TryRemove(panelDeviceId, out _);
        }
        ApplyBrightness(panelDeviceId);
        return result;
    }

    // A preview nobody refreshed was still chosen by the user: it becomes the record's level, so
    // the record and the display agree and the lock path reads the record as it always has.
    private void SweepLapsedPreviews()
    {
        foreach (var entry in _previews.ToArray())
        {
            lock (_previewGate)
            {
                if (_nowMs() - entry.Value.AtMs < PreviewIdleMs
                    || !_previews.TryGetValue(entry.Key, out var current) || current != entry.Value)
                {
                    continue;
                }
                try
                {
                    TestHookBeforePreviewPersist?.Invoke();
                    _registry.Patch(entry.Key, new PanelDevicePatch { LcdBrightness = entry.Value.Percent });
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[streamed-panel] persisting a lapsed backlight preview for {entry.Key} failed: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }
                _previews.TryRemove(entry);
            }
            _notifyPanelChanged?.Invoke(entry.Key);
            ApplyBrightness(entry.Key);
        }
    }

    /// <summary>Applies a persisted panel backlight change without waiting for a frame.</summary>
    public bool ApplyBrightness(string panelDeviceId)
    {
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (ds.Session.Closed || !string.Equals(ds.Session.PanelDeviceId, panelDeviceId, StringComparison.Ordinal))
                    continue;
                if (ds.Transport is not IBrightnessPanelTransport dimmable)
                    return false;
                return dimmable.ApplyBrightness();
            }
        }
        return false;
    }

    /// <summary>
    /// Starts or stops the Windows monitor after a settings edit, then re-publishes the
    /// assignments: a panel showing the desktop gets no render host. Stopping joins the feed's
    /// threads, so it runs off the caller's thread.
    /// </summary>
    public void ApplySecondaryMonitor(string panelDeviceId)
    {
        ISecondaryMonitorTransport? transport = null;
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && string.Equals(ds.Session.PanelDeviceId, panelDeviceId, StringComparison.Ordinal))
                {
                    transport = ds.Transport as ISecondaryMonitorTransport;
                    break;
                }
            }
        }
        _notifyOverlay?.Invoke();
        if (transport is not null)
        {
            _ = Task.Run(transport.ApplySecondaryMonitor);
        }
    }

    // Panel records of the units each handler has served, kept after their session closes so a release does not forget which unit wanted the monitor.
    private readonly Dictionary<string, HashSet<string>> _servedPanels = new(StringComparer.OrdinalIgnoreCase);

    private void RememberPanel(string handlerId, string serial)
    {
        lock (_lock)
        {
            if (!_bySerial.TryGetValue(serial, out var ds) || ds.Session.Closed)
            {
                return;
            }
            if (!_servedPanels.TryGetValue(handlerId, out var ids))
            {
                _servedPanels[handlerId] = ids = new HashSet<string>(StringComparer.Ordinal);
            }
            ids.Add(ds.Session.PanelDeviceId);
        }
    }

    /// <summary>
    /// True while a unit this handler serves has its secondary monitor on, so it stays claimed with Nexus Control off.
    /// Decided on the records of the units served (the live sessions, else every unit served since start);
    /// before any unit was served, the handler's most recently seen record.
    /// </summary>
    private bool KeepsMonitorForHandler(string handlerId)
    {
        var ids = new List<string>();
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && string.Equals(ds.Discovery.HandlerId, handlerId, StringComparison.OrdinalIgnoreCase))
                {
                    ids.Add(ds.Session.PanelDeviceId);
                }
            }
            if (ids.Count == 0 && _servedPanels.TryGetValue(handlerId, out var served))
            {
                ids.AddRange(served);
            }
        }
        if (ids.Count > 0)
        {
            return ids.Any(id => _registry.Get(id)?.SecondaryMonitor == true);
        }
        var last = _registry.List()
            .Where(r => r.Capabilities?.SupportsSecondaryMonitor == true
                && string.Equals(r.Capabilities.Family, handlerId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.LastSeenAt)
            .FirstOrDefault();
        return last?.SecondaryMonitor == true;
    }

    /// <summary>
    /// The device panel whose secondary monitor is up, for naming the virtual display after it;
    /// null when none is. Independent of Nexus Control: the monitor outlives it.
    /// </summary>
    public (string PanelDeviceId, string Name)? MonitorOwner()
    {
        string? id = null;
        lock (_lock)
        {
            // A device refused the monitor passes through starting and failed, so a live one wins.
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && ds.Transport is ISecondaryMonitorTransport { SecondaryMonitorState: { } state }
                    && state != Nexus.Service.Panel.Streams.SecondaryMonitorStates.InUse)
                {
                    if (state == Nexus.Service.Panel.Streams.SecondaryMonitorStates.Active)
                    {
                        id = ds.Session.PanelDeviceId;
                        break;
                    }
                    id ??= ds.Session.PanelDeviceId;
                }
            }
        }
        return id is null ? null : (id, _registry.Get(id)?.DisplayName ?? id);
    }

    /// <summary>
    /// Panel record id to project full-screen on the virtual monitor: the panel whose monitor is up
    /// while its Nexus Control is on. With Nexus Control off the monitor keeps showing the desktop.
    /// </summary>
    public string? MonitorProjectedPanelId()
    {
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed
                    && !_renderingPaused
                    && ds.Transport is ISecondaryMonitorTransport { SecondaryMonitorState: { } monitorState }
                    && monitorState != Nexus.Service.Panel.Streams.SecondaryMonitorStates.InUse
                    && _gate.IsEnabled(ds.Discovery.HandlerId)
                    && !IsLockDark(ds.Session.PanelDeviceId))
                {
                    return ds.Session.PanelDeviceId;
                }
            }
        }
        return null;
    }

    /// <summary>Monitor state per panel record id, for the records whose monitor is on.</summary>
    public Dictionary<string, string> SecondaryMonitorStates()
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!ds.Session.Closed && ds.Transport is ISecondaryMonitorTransport { SecondaryMonitorState: { } state })
                    states[ds.Session.PanelDeviceId] = state;
            }
        }
        return states;
    }

    private bool ShowsSecondaryMonitor(DeviceSession ds) =>
        ds.Info.Profile.SupportsSecondaryMonitor
        && _registry.Get(ds.Session.PanelDeviceId)?.SecondaryMonitor == true;

    /// <summary>Suppresses assignments while a focus mode asks for rendering to stop; the overlay closes its render hosts on the empty list and rebuilds them when it returns.</summary>
    public void SetRenderingPaused(bool paused)
    {
        lock (_lock)
        {
            if (_renderingPaused == paused) return;
            _renderingPaused = paused;
        }
        _notifyOverlay?.Invoke();
    }

    private bool _renderingPaused;

    /// <summary>True while the overlay is assigned to render this session, so an idle repeat must not hold a frame a pause or unassignment gave back to the firmware.</summary>
    private bool RenderingFor(DeviceSession ds)
    {
        lock (_lock)
        {
            return !_renderingPaused && !ds.Session.Closed && !ShowsSecondaryMonitor(ds) && !IsLockDark(ds.Session.PanelDeviceId);
        }
    }

    public StreamAssignmentsResponse GetAssignments()
    {
        var response = new StreamAssignmentsResponse();
        lock (_lock)
        {
            if (_renderingPaused) return response;

            foreach (var ds in _bySerial.Values)
            {
                if (ds.Session.Closed || ShowsSecondaryMonitor(ds)) continue;
                if (IsLockDark(ds.Session.PanelDeviceId)) continue;
                var p = ds.Info.Profile;
                response.Assignments.Add(new StreamAssignmentDto
                {
                    SessionId = ds.Session.SessionId,
                    PanelDeviceId = ds.Session.PanelDeviceId,
                    CssWidth = p.CssWidth,
                    CssHeight = p.CssHeight,
                    Dpr = p.Dpr,
                    Fps = p.Fps,
                    BitrateKbps = p.BitrateKbps,
                    Codec = p.Codec == StreamCodec.RawBgra ? "rawBgra" : "h264",
                    FrameSection = ds.Session.FrameSectionName,
                    FrameSectionBytes = ds.Session.FrameSectionBytes,
                    Touch = ds.Touch is not null,
                });
            }
        }
        return response;
    }

    /// <summary>
    /// Binds an ingest connection to its session. A second connection for a
    /// live session supersedes the first (overlay hard-kill leaves a half-open
    /// socket the new connection must displace). Returns null for unknown or
    /// closed sessions; the overlay treats 404 as "close host and re-reconcile".
    /// </summary>
    public StreamSession? TryBindIngest(string sessionId, HttpContext ctx, string? writerNonce = null, int? callerSession = null)
    {
        HttpContext? superseded = null;
        StreamSession? session = null;
        long generation = 0;
        lock (_lock)
        {
            if (_bySessionId.TryGetValue(sessionId, out var ds) && !ds.Session.Closed)
            {
                superseded = ds.IngestContext;
                ds.IngestContext = ctx;
                generation = ds.Session.ResetForNewIngest();
                session = ds.Session;
            }
        }
        if (superseded is not null)
        {
            try { superseded.Abort(); } catch { }
        }
        if (session is not null)
        {
            BindFrameSection(session, writerNonce, generation, callerSession);
            ServiceLog.Info($"[streamed-panel] ingest bound session={sessionId}{(superseded is not null ? " (superseded previous)" : "")}");
        }
        return session;
    }

    /// <summary>The touch feed of a live session whose glass reports touch, or null.</summary>
    public PanelTouchFeed? TryGetTouchFeed(string sessionId)
    {
        lock (_lock)
        {
            return _bySessionId.TryGetValue(sessionId, out var ds) && !ds.Session.Closed ? ds.Touch : null;
        }
    }

    public void OnIngestClosed(string sessionId, HttpContext ctx)
    {
        lock (_lock)
        {
            if (!_bySessionId.TryGetValue(sessionId, out var ds)) return;
            if (!ReferenceEquals(ds.IngestContext, ctx)) return;
            ds.IngestContext = null;
            ds.Session.SetIngestBound(false);
        }
        ServiceLog.Info($"[streamed-panel] ingest closed session={sessionId}");
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        CloseAll("service stopping");
        return base.StopAsync(cancellationToken);
    }

    private bool StartSession(IStreamedPanelDiscovery discovery, StreamedPanelDeviceInfo info, long now)
    {
        string panelDeviceId;
        try
        {
            panelDeviceId = ResolvePanelDeviceId(info);
        }
        catch (Exception ex)
        {
            ServiceLog.Error($"[streamed-panel] record allocation failed serial={info.Serial}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        info = WithFpsCap(info, panelDeviceId);

        var session = new StreamSession(NewSessionId(), info, panelDeviceId);
        OfferSharedFrames(session);
        var ds = new DeviceSession
        {
            Session = session,
            Writer = new PacedStreamWriter(session, (faulted, ex) => HandleTransportFault(info.Serial, faulted, ex)),
            Discovery = discovery,
            Info = info,
            LastPresentAtMs = now,
            Touch = info.Profile.SupportsTouch ? new PanelTouchFeed() : null,
        };
        lock (_lock)
        {
            _bySerial[info.Serial] = ds;
            _bySessionId[session.SessionId] = ds;
        }
        // The full effective profile, so a stale persisted override (an old
        // fps/bitrate hand-tune in streamed-panels.json) is visible at a
        // glance when a device misbehaves on supposedly-fixed defaults.
        ServiceLog.Info($"[streamed-panel] session started serial={info.Serial} session={session.SessionId} "
            + $"panel={panelDeviceId} profile={info.Profile.Kind} {info.Profile.CssWidth}x{info.Profile.CssHeight}@{info.Profile.Fps} {info.Profile.BitrateKbps}kbps");
        // A record's `streamed` flag follows the session, so clients re-read the panel list.
        _notifyPanelChanged?.Invoke(panelDeviceId);

        TryReopenTransport(ds);
        return true;
    }

    /// <summary>
    /// Keeps a withheld panel listed when its discovery asks, whether the device took the glass
    /// from a live session or before one ever opened (a restart or replug in that mode).
    /// </summary>
    private void TrackHeld(IStreamedPanelDiscovery discovery, bool withheld)
    {
        string? held;
        lock (_lock) _heldByDevice.TryGetValue(discovery, out held);
        string? now = null;
        if (withheld && discovery.ListedWhileWithheld)
        {
            now = held;
            if (now is null && discovery.WithheldSerial is { } serial
                && _store.Load().TryGetValue(serial, out var rec)
                && !string.IsNullOrEmpty(rec.PanelDeviceId)
                && _registry.Get(rec.PanelDeviceId) is not null)
            {
                now = rec.PanelDeviceId;
            }
        }
        if (now == held)
        {
            return;
        }
        lock (_lock)
        {
            if (now is null) _heldByDevice.Remove(discovery);
            else _heldByDevice[discovery] = now;
        }
        _notifyPanelChanged?.Invoke(now ?? held!);
    }

    // The per-serial store keeps the panel record identity stable across
    // restarts/re-attaches so layout and theme survive; a record the user
    // deleted via the API is re-allocated fresh.
    private string ResolvePanelDeviceId(StreamedPanelDeviceInfo info)
    {
        var records = _store.Load();
        if (info.AdoptsFamilyRecords)
        {
            AdoptFamilyRecords(records, info);
        }
        if (records.TryGetValue(info.Serial, out var rec)
            && !string.IsNullOrEmpty(rec.PanelDeviceId)
            && _registry.Get(rec.PanelDeviceId) is { } current
            && !(info.Profile.MultiInstance && HeldByAnotherSession(rec.PanelDeviceId, info.Serial)))
        {
            SplitFromOtherType(records, info, rec, current);
            // Re-stamp: the driver can report a different surface than it did when the
            // record was minted (a Thermalright splits square from wide by model), and a
            // reused record would otherwise keep the old one for the life of the install.
            // A strip with no stored layout (a record older than the strip seed) gets it now.
            var reused = _registry.Patch(rec.PanelDeviceId, new PanelDevicePatch
            {
                Capabilities = info.Profile.BuildCapabilities(),
            });
            if (reused is { Layout: null } && PanelLayoutDefaults.StripSeedFor(reused) is { } seed)
            {
                _registry.Patch(rec.PanelDeviceId, new PanelDevicePatch { Layout = seed });
            }
            if (info.Profile.MultiInstance && !rec.MultiInstance)
            {
                rec.MultiInstance = true;
                _store.Save(records);
            }
            return rec.PanelDeviceId;
        }

        // A multi-screen device's screens never share a record, nor lend one to another panel.
        var multiInstanceIds = records.Values.Where(r => r.MultiInstance).Select(r => r.PanelDeviceId).ToHashSet(StringComparer.Ordinal);
        var shownElsewhere = PanelsShownByOthers(info.Serial);
        var record = _registry.Allocate(
            info.Profile.DisplayName,
            info.Profile.BuildCapabilities(),
            info.Profile.MultiInstance ? _ => false : candidate => !multiInstanceIds.Contains(candidate.Id),
            candidate => shownElsewhere.ContainsKey(candidate.Id) && OtherType(candidate.Capabilities?.Family, info.Profile.Family));
        if (IsStrip(info.Profile) && _registry.Get(record.Id)?.Layout is null)
        {
            _registry.Patch(record.Id, new PanelDevicePatch { Layout = PanelLayoutDefaults.ForStrip(info.Profile.Surface) });
        }
        rec ??= new StreamedPanelRecord();
        rec.PanelDeviceId = record.Id;
        rec.MultiInstance = info.Profile.MultiInstance;
        records[info.Serial] = rec;
        _store.Save(records);
        return record.Id;
    }

    /// <summary>
    /// Gives the device's family one record under the fixed key: the most recently seen
    /// customized one, else the most recently seen, whatever serial or key it was stored under.
    /// Records that are not customized are removed through the same cleanup a delete does; a
    /// customized record is never removed, so two of them both stay (the other under its own key).
    /// Idempotent, so it also tidies a mix left by an earlier build.
    /// </summary>
    private void AdoptFamilyRecords(Dictionary<string, StreamedPanelRecord> records, StreamedPanelDeviceInfo info)
    {
        var family = info.Profile.Family;
        var members = records
            .Select(pair => (Serial: pair.Key, Record: pair.Value, Panel: string.IsNullOrEmpty(pair.Value.PanelDeviceId) ? null : _registry.Get(pair.Value.PanelDeviceId)))
            .Where(m => m.Panel is not null && string.Equals(m.Panel.Capabilities?.Family, family, StringComparison.Ordinal))
            .OrderByDescending(m => m.Panel!.LastSeenAt)
            .ToList();
        if (members.Count == 0 || (members.Count == 1 && members[0].Serial == info.Serial))
        {
            return;
        }
        var customized = members.Where(m => IsCustomized(m.Panel!.Id)).Select(m => m.Panel!.Id).ToHashSet(StringComparer.Ordinal);
        var keep = members.FirstOrDefault(m => customized.Contains(m.Panel!.Id));
        if (keep.Panel is null)
        {
            keep = members[0];
        }
        var changed = false;
        foreach (var m in members)
        {
            if (m.Record.PanelDeviceId == keep.Record.PanelDeviceId)
            {
                changed |= m.Serial != info.Serial && records.Remove(m.Serial);
            }
            else if (!customized.Contains(m.Panel!.Id))
            {
                records.Remove(m.Serial);
                _removePanel(m.Panel.Id);
                changed = true;
            }
            else if (m.Serial == info.Serial)
            {
                // The fixed key goes to the survivor; this customized record keeps a key of its own.
                records.Remove(m.Serial);
                records[$"{info.Serial}~{m.Panel.Id}"] = m.Record;
                changed = true;
            }
        }
        if (!records.TryGetValue(info.Serial, out var current) || current.PanelDeviceId != keep.Record.PanelDeviceId)
        {
            records[info.Serial] = keep.Record;
            changed = true;
        }
        if (changed)
        {
            _store.Save(records);
        }
    }

    /// <summary>Unknown is treated as customized: a check that fails must never lead to a delete, nor escape the session start.</summary>
    private bool IsCustomized(string panelId)
    {
        try
        {
            return _isCustomized(panelId);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[streamed-panel] customized check failed for '{panelId}': {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    /// <summary>
    /// A record that other serials also point at while it carries another device type's stamp (an allocate that
    /// reused it across types left both on it) is split: the device the record is named for keeps it, unless the
    /// other device is showing it now; the device that leaves gets its own record with the shared look. The device
    /// that keeps the record keeps its id, so saved profiles still pair with it.
    /// </summary>
    private void SplitFromOtherType(Dictionary<string, StreamedPanelRecord> records, StreamedPanelDeviceInfo info, StreamedPanelRecord rec, PanelDeviceRecord current)
    {
        var stamped = current.Capabilities?.Family;
        if (!OtherType(stamped, info.Profile.Family))
        {
            return;
        }
        var others = records
            .Where(p => !string.Equals(p.Key, info.Serial, StringComparison.Ordinal) && string.Equals(p.Value.PanelDeviceId, current.Id, StringComparison.Ordinal))
            .Select(p => p.Value)
            .ToList();
        if (others.Count == 0)
        {
            return;
        }
        PanelsShownByOthers(info.Serial).TryGetValue(current.Id, out var liveName);
        var namedForThis = string.Equals(current.DisplayName, info.Profile.DisplayName.Trim(), StringComparison.Ordinal);
        if (namedForThis && liveName is null)
        {
            // The other device allocates again on its next connect, apart from this one while both are connected.
            foreach (var other in others)
            {
                other.PanelDeviceId = "";
            }
            _store.Save(records);
            ServiceLog.Info($"[streamed-panel] record {current.Id} kept by serial={info.Serial}; {others.Count} other serial(s) of type '{stamped}' re-allocate");
            return;
        }
        var split = _registry.SplitOff(current.Id, info.Profile.DisplayName, info.Profile.BuildCapabilities());
        if (split is null)
        {
            return;
        }
        if (namedForThis)
        {
            _registry.Patch(current.Id, new PanelDevicePatch { DisplayName = liveName });
        }
        rec.PanelDeviceId = split.Id;
        _store.Save(records);
        ServiceLog.Info($"[streamed-panel] serial={info.Serial} split from record {current.Id} (type '{stamped}') to {split.Id}");
    }

    /// <summary>Two driver families that are both known and differ; a record stamped by no family matches any device.</summary>
    internal static bool OtherType(string? recordFamily, string? family) =>
        recordFamily is not null && family is not null && !string.Equals(recordFamily, family, StringComparison.Ordinal);

    /// <summary>Panel record id -> profile name of each live session of another serial.</summary>
    private Dictionary<string, string> PanelsShownByOthers(string serial)
    {
        var shown = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var ds in _bySerial.Values)
            {
                if (!string.Equals(ds.Info.Serial, serial, StringComparison.Ordinal))
                {
                    shown.TryAdd(ds.Session.PanelDeviceId, ds.Info.Profile.DisplayName);
                }
            }
        }
        return shown;
    }

    /// <summary>
    /// A multi-instance screen whose stored record another live session renders gets a fresh
    /// one: a build that shared one record across a device's screens left every serial on it.
    /// </summary>
    private bool HeldByAnotherSession(string panelDeviceId, string serial)
    {
        lock (_lock)
        {
            return _bySerial.Values.Any(ds =>
                ds.Session.PanelDeviceId == panelDeviceId && !string.Equals(ds.Info.Serial, serial, StringComparison.Ordinal));
        }
    }

    private void TryReopenTransport(DeviceSession ds)
    {
        IStreamedPanelTransport? old;
        lock (_lock)
        {
            old = ds.Transport;
            ds.Transport = null;
        }
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
        try
        {
            var transport = ds.Discovery.CreateTransport(ds.Info);
            // Mount orientation is applied to the bytes, not the render, so the editor and
            // the preview stay upright. Pushed-frame cooler LCDs only.
            var panelId = ds.Session.PanelDeviceId;
            if (transport is IRepeatGatedPanelTransport gated)
            {
                gated.BindRepeatGate(() => RenderingFor(ds));
            }
            if (transport is IOrientablePanelTransport orientable)
            {
                // Read from the frame thread and the touch reader; the pair is swapped as a whole.
                var gate = new object();
                var known = (Rotation: 0, Mirror: false);
                (int Rotation, bool Mirror) ReadKnown()
                {
                    // A failed or empty read keeps the last answer rather than reading as an upright, unmirrored mount.
                    try
                    {
                        if (_registry.TryGetOrientation(panelId, out var rotation, out var mirror))
                        {
                            lock (gate)
                            {
                                known = (rotation, mirror);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ServiceLog.Warn($"[streamed-panel] orientation read failed for '{panelId}': {ex.GetType().Name}: {ex.Message}");
                    }
                    lock (gate)
                    {
                        return known;
                    }
                }
                ReadKnown();
                orientable.BindOrientation(ReadKnown);
            }
            // The backlight is a device command, so the transport writes it rather than
            // filtering frames with it. Null is passed through for a record that carries no
            // setting; the transport decides what that panel gets.
            if (transport is IBrightnessPanelTransport dimmable)
            {
                dimmable.BindBrightness(() => EffectiveBrightness(panelId));
            }
            if (transport is ISecondaryMonitorTransport monitorable)
            {
                monitorable.BindSecondaryMonitor(() => _registry.Get(panelId)?.SecondaryMonitor == true);
                monitorable.BindFpsCap(() => _registry.Get(panelId)?.FpsCap);
                monitorable.SecondaryMonitorStateChanged += () =>
                {
                    _notifyPanelChanged?.Invoke(panelId);
                    _notifyOverlay?.Invoke();
                };
            }
            if (transport is ITouchPanelTransport touchable && ds.Touch is { } touch)
            {
                touchable.BindTouch(touch.Publish);
            }
            transport.Open();
            transport.StartPlayer();
            var accepted = false;
            lock (_lock)
            {
                // Open() is slow; a session closed meanwhile must not get a
                // resurrected transport.
                if (_bySessionId.ContainsKey(ds.Session.SessionId))
                {
                    ds.Transport = transport;
                    accepted = true;
                }
            }
            if (!accepted)
            {
                try { transport.Dispose(); } catch { }
                return;
            }
            ds.Session.SetTransportUp(true);
            ds.Writer.SetTransport(transport);
            // No frames flow to a panel held dark, so nothing else would carry the dark value to a
            // glass that attached or reconnected mid-lock.
            if (transport is IBrightnessPanelTransport lockDimmable)
            {
                var sleeping = IsLockSleeping(panelId);
                if (sleeping)
                {
                    // Attached mid-lock: dark at once, no ramp.
                    RemoveFade(panelId);
                    var epoch = _lockState?.Epoch ?? 0;
                    var level = CaptureRestoreLevel(panelId);
                    lockDimmable.ApplyBrightness();
                    WriteMarkerForLock(panelId, level, epoch);
                }
                else if (_registry.Get(panelId)?.LockRestoreBrightness is not null)
                {
                    // Left over from a lock that ended while this panel was away, or from a restart.
                    // While a fade up is still running the getter answers with its current step, which
                    // is not the level to keep: the fade clears the marker itself when it lands.
                    if (lockDimmable.ApplyBrightness() && ActiveFade(panelId) is null)
                    {
                        SetMarker(panelId, null);
                    }
                }
            }
            ServiceLog.Info($"[streamed-panel] transport open serial={ds.Info.Serial}");
        }
        catch (Exception ex)
        {
            ds.Session.SetTransportUp(false);
            ServiceLog.Error($"[streamed-panel] transport open failed serial={ds.Info.Serial}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // The faulted instance travels with the callback: a fault landing after a
    // reopen already swapped in a fresh transport must dispose only its own.
    private void HandleTransportFault(string serial, IStreamedPanelTransport faulted, Exception ex)
    {
        ServiceLog.Error($"[streamed-panel] transport fault serial={serial}: {ex.GetType().Name}: {ex.Message}");
        lock (_lock)
        {
            // The flag flips inside the lock so a stale fault can never
            // overwrite a concurrent reopen's transport-up.
            if (_bySerial.TryGetValue(serial, out var ds) && ReferenceEquals(ds.Transport, faulted))
            {
                ds.Transport = null;
                ds.Session.SetTransportUp(false);
            }
        }
        try { faulted.Dispose(); } catch { }
    }

    private void CloseSession(DeviceSession ds, string reason, bool notifyClients = true)
    {
        IStreamedPanelTransport? transport;
        lock (_lock)
        {
            _bySerial.Remove(ds.Info.Serial);
            _bySessionId.Remove(ds.Session.SessionId);
            transport = ds.Transport;
            ds.Transport = null;
        }
        ds.Session.Close();
        ds.Touch?.Close();
        ds.Writer.Dispose();
        if (transport is not null)
        {
            try { transport.Dispose(); } catch { }
        }
        var ingest = ds.IngestContext;
        ds.IngestContext = null;
        if (ingest is not null)
        {
            try { ingest.Abort(); } catch { }
        }
        ServiceLog.Info($"[streamed-panel] session closed serial={ds.Info.Serial} session={ds.Session.SessionId} ({reason})");
        if (notifyClients)
        {
            _notifyPanelChanged?.Invoke(ds.Session.PanelDeviceId);
        }
    }

    private void CloseAll(string reason)
    {
        List<DeviceSession> all;
        lock (_lock) all = _bySerial.Values.ToList();
        foreach (var ds in all) CloseSession(ds, reason);
    }

    internal static bool IsStrip(StreamedPanelProfile p) => PanelLayoutDefaults.IsStrip(p.Surface, p.CssWidth, p.CssHeight);

    // The record's cap is part of the profile, so changing it re-mints live sessions through the "profile changed" path in TickOnce.
    // A session whose record drives the glass as a secondary monitor keeps its rate: re-minting would
    // dispose the transport and recreate the virtual monitor, and the monitor feed re-reads the cap live.
    private StreamedPanelDeviceInfo WithFpsCap(StreamedPanelDeviceInfo info, string panelDeviceId, DeviceSession? existing = null)
    {
        var record = _registry.Get(panelDeviceId);
        var fps = existing is not null && ShowsSecondaryMonitor(existing)
            ? existing.Info.Profile.Fps
            : StreamFpsCap.Effective(info.Profile.Fps, record?.FpsCap);
        return fps == info.Profile.Fps
            ? info
            : new StreamedPanelDeviceInfo { Serial = info.Serial, Profile = info.Profile with { Fps = fps }, AdoptsFamilyRecords = info.AdoptsFamilyRecords };
    }

    /// <summary>
    /// A panel whose record is turned a quarter renders at the swapped size, and the transport turns the
    /// frame back to the glass's layout. Folding that into the profile makes it a profile change, so the
    /// session is re-minted the way a renegotiated 8.8 is: new session id, overlay respawn at the new size.
    /// The glass itself is not touched.
    /// </summary>
    private StreamedPanelDeviceInfo WithRenderTurn(StreamedPanelDeviceInfo info)
    {
        var profile = info.Profile;
        if (!profile.SupportsRenderTurn || profile.RenderTurned || profile.CssWidth == profile.CssHeight)
        {
            return info;
        }
        // A live session already knows its record; the per-serial file is read only for a device with none yet.
        string? panelId;
        lock (_lock)
        {
            panelId = _bySerial.TryGetValue(info.Serial, out var live) ? live.Session.PanelDeviceId : null;
        }
        if (panelId is null)
        {
            if (!_store.Load().TryGetValue(info.Serial, out var stored) || string.IsNullOrEmpty(stored.PanelDeviceId))
            {
                return info;
            }
            panelId = stored.PanelDeviceId;
        }
        var record = _registry.Get(panelId);
        if (record is null || !PanelLayoutSlots.TurnsRender(record))
        {
            return info;
        }
        return new StreamedPanelDeviceInfo
        {
            Serial = info.Serial,
            AdoptsFamilyRecords = info.AdoptsFamilyRecords,
            Profile = profile with { CssWidth = profile.CssHeight, CssHeight = profile.CssWidth, RenderTurned = true },
        };
    }

    internal static bool ProfilesEqual(StreamedPanelProfile a, StreamedPanelProfile b)
        => string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
           && string.Equals(a.Surface, b.Surface, StringComparison.Ordinal)
           && a.CssWidth == b.CssWidth
           && a.CssHeight == b.CssHeight
           && a.RenderTurned == b.RenderTurned
           && a.Dpr.Equals(b.Dpr)
           && a.Fps == b.Fps
           && a.BitrateKbps == b.BitrateKbps
           && a.WriteBatchFrames == b.WriteBatchFrames;

    // Raw BGRA frames are megabytes each, and the loopback HTTP hop costs more than the copy it
    // replaces, so the overlay may hand them over through a shared section instead. The section
    // itself is created per ingest bind (BindFrameSection); until then the session only offers it.
    private static void OfferSharedFrames(StreamSession session)
    {
        if (!OperatingSystem.IsWindows() || session.Info.Profile.Codec != StreamCodec.RawBgra)
            return;
        var profile = session.Info.Profile;
        // FramePixels matches the overlay's even-rounded render size exactly.
        var bytes = StreamedPanelProfile.FramePixels(profile.CssWidth, profile.Dpr)
            * StreamedPanelProfile.FramePixels(profile.CssHeight, profile.Dpr) * 4;
        session.OfferSharedFrames(@"Global\NexusPanelStream-" + session.SessionId, bytes);
    }

    // A rebind replaces the section under the new writer's nonce, so a superseded overlay (another
    // session, or one still shutting down) keeps writing into a section nobody reads. Any failure
    // leaves the session on HTTP ingest.
    private static void BindFrameSection(StreamSession session, string? writerNonce, long generation, int? callerSession)
    {
        if (!OperatingSystem.IsWindows() || session.FrameSectionName is not { } baseName)
            return;
        if (!StreamFrameSection.IsValidNonce(writerNonce))
        {
            session.ReplaceSection(null, generation);
            return;
        }
        try
        {
            var sddl = StreamFrameSection.Sddl(WindowsStreamFrameSection.ResolveOverlayUserSid(callerSession));
            if (sddl is null)
            {
                session.ReplaceSection(null, generation);
                ServiceLog.Warn($"[streamed-panel] no overlay user to scope the shared frame section; HTTP ingest only session={session.SessionId}");
                return;
            }
            var section = WindowsStreamFrameSection.Create(StreamFrameSection.SectionName(baseName, writerNonce!), sddl, session.FrameSectionBytes, (buffer, length) =>
                session.AcceptFrame(new StreamFrame { Flags = StreamFraming.FlagIdr, Payload = buffer, Length = length, Pooled = true }));
            session.ReplaceSection(section, generation);
        }
        catch (Exception ex)
        {
            session.ReplaceSection(null, generation);
            ServiceLog.Warn($"[streamed-panel] shared frame section unavailable session={session.SessionId}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string NewSessionId()
    {
        var bytes = RandomNumberGenerator.GetBytes(9);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
