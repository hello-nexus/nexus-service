using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Routes;
using Nexus.Service.Sockets;

namespace Nexus.Service.Lighting;

/// <summary>
/// Owns built-in hardware effect control for MSI 761-byte Mystic Light motherboards
/// (0DB0:0076, HID usage 0xFF00:0x01, OpenRGB detector "MSI Mystic Light X870").
/// Applies changes immediately via OpenRGB UpdateMode (RAM, byte 289 = 0x00) and
/// debounces one SaveMode (flash, byte 289 = 0x01) after the last change settles,
/// flushing any pending save within the budget on graceful exit.
/// </summary>
public sealed class MsiMysticLightService : IDisposable
{
    public static readonly TimeSpan DefaultSaveDebounce = TimeSpan.FromSeconds(2);

    private readonly IConfigStore _store;
    private readonly IRgbController _controller;
    private readonly IHidEnumerator? _hid;
    private readonly RgbBridge? _bridge;
    private readonly DeviceControlGate? _gate;
    private readonly MultiplexHub? _mux;
    private readonly TimeSpan _saveDebounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _lock = new();
    private CancellationTokenSource? _saveDebounceCts;
    private bool _savePending;
    private string? _saveInFlightSig;
    private bool _pendingApply;
    private bool _pendingFlashSave;
    private bool _hasWrittenModeToBoard;
    private bool _startReapplyUnsaved;
    private (int ConnectionGen, int Address, string Signature)? _failedReconcileKey;
    private bool? _desiredControlState;
    private bool _controlWorkerRunning;
    private bool _disposed;

    /// <summary>Optional test seam for injecting a device list without a running RgbBridge.</summary>
    internal Func<IReadOnlyList<RgbDevice>>? DevicesProvider { get; set; }

    /// <summary>Optional test seam for injecting a detector map.</summary>
    internal IReadOnlyDictionary<string, string>? DetectorMapOverride { get; set; }

    /// <summary>Optional test seam invoked when a debounced flash save completes.</summary>
    internal Action<bool>? OnFlashSaveCompleted { get; set; }

    public MsiMysticLightService(
        IConfigStore store,
        IRgbController controller,
        IHidEnumerator? hid = null,
        RgbBridge? bridge = null,
        DeviceControlGate? gate = null,
        MultiplexHub? mux = null,
        TimeSpan? saveDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _store = store;
        _controller = controller;
        _hid = hid;
        _bridge = bridge;
        _gate = gate;
        _mux = mux;
        _saveDebounce = saveDebounce ?? DefaultSaveDebounce;
        _delayAsync = delayAsync ?? Task.Delay;

        _gate?.Changed += OnControlGateChanged;
        _bridge?.AttachMsiMysticLight(this);
    }

    /// <summary>
    /// Marks that Nexus has written Direct mode to the MSI 761 board since startup,
    /// preventing any subsequent mode readback from being captured as a pre-Nexus baseline.
    /// </summary>
    internal void NoteDirectModeWritten()
    {
        lock (_lock)
        {
            _hasWrittenModeToBoard = true;
        }
    }

    private void MarkModeWritten()
    {
        lock (_lock)
        {
            _hasWrittenModeToBoard = true;
        }
    }

    private bool HasWrittenModeToBoard()
    {
        lock (_lock)
        {
            return _hasWrittenModeToBoard;
        }
    }

    private IReadOnlyList<RgbDevice> GetLiveDevices() =>
        DevicesProvider?.Invoke() ?? _bridge?.Devices ?? Array.Empty<RgbDevice>();

    private RgbDevice? FindLiveBoard(IReadOnlyList<RgbDevice>? devices = null)
    {
        var list = devices ?? GetLiveDevices();
        foreach (var d in list)
        {
            if (MsiMysticLightLightingModes.IsMsi761Device(d, DetectorMapOverride))
                return d;
        }
        return null;
    }

    /// <summary>
    /// True when an MSI 761 board is present via HID (0DB0:0076, usage 0xFF00:0x01)
    /// or currently enumerated by OpenRGB. Query-only: never opens the HID handle.
    /// </summary>
    public bool IsConnected()
    {
        if (FindLiveBoard() is not null)
            return true;
        if (_hid is null)
            return false;
        try
        {
            var matches = _hid.Find(OpenRgbGamepadDefaults.Msi761VendorId, OpenRgbGamepadDefaults.Msi761ProductId);
            for (var i = 0; i < matches.Count; i++)
            {
                if (matches[i].UsagePage == OpenRgbGamepadDefaults.Msi761UsagePage
                    && matches[i].Usage == OpenRgbGamepadDefaults.Msi761Usage)
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[msi-mystic-light] HID presence check failed: {ex.Message}");
        }
        return false;
    }

    /// <summary>True when Nexus is actively streaming Direct lighting to the MSI 761 board.</summary>
    public bool IsNexusControlActive(NexusSettings? snapshot = null)
    {
        var settings = snapshot ?? _store.Load();
        if (settings.Devices.MsiMysticLightLighting.HardwareModeActive)
            return false;
        if (OpenRgbGamepadDefaults.IsHeldOffDetector(settings, OpenRgbGamepadDefaults.Msi761Detector))
            return false;

        var live = FindLiveBoard();
        if (live is not null)
            return !OpenRgbZoneSupport.IsFullyUncontrolled(live, settings);

        var heldOffKey = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
        foreach (var kv in settings.Devices.OpenRgbDetectorExclusions)
        {
            if (kv.Key == heldOffKey
                || kv.Value.DetectorName == OpenRgbGamepadDefaults.Msi761Detector
                || kv.Value.ReleasedFromDetector == OpenRgbGamepadDefaults.Msi761Detector)
            {
                if (settings.Devices.UncontrolledLightingDevices.Contains(kv.Key))
                    return false;
            }
        }
        return true;
    }

    public MsiMysticLightLightingResponse GetState()
    {
        var settings = _store.Load();
        var ls = settings.Devices.MsiMysticLightLighting;
        var effects = new MsiMysticLightEffectInfoDto[MsiMysticLightLightingModes.Catalog.Length];
        for (var i = 0; i < MsiMysticLightLightingModes.Catalog.Length; i++)
        {
            var e = MsiMysticLightLightingModes.Catalog[i];
            effects[i] = new MsiMysticLightEffectInfoDto
            {
                Id = e.Id,
                Colors = e.Colors,
                HasSpeed = e.HasSpeed,
                HasBrightness = e.HasBrightness,
                HasRainbow = e.HasRainbow,
                HasDirection = e.HasDirection,
            };
        }

        return new MsiMysticLightLightingResponse
        {
            Connected = IsConnected(),
            NexusControl = IsNexusControlActive(settings),
            Effect = MsiMysticLightLightingModes.Find(ls.Effect)?.Id,
            Colors = ls.Colors.ToArray(),
            Speed = Math.Clamp(ls.Speed, MsiMysticLightLightingModes.SpeedMin, MsiMysticLightLightingModes.SpeedMax),
            Brightness = Math.Clamp(ls.Brightness, MsiMysticLightLightingModes.BrightnessMin, MsiMysticLightLightingModes.BrightnessMax),
            Rainbow = ls.Rainbow,
            Direction = Math.Clamp(ls.Direction, MsiMysticLightLightingModes.DirectionMin, MsiMysticLightLightingModes.DirectionMax),
            Effects = effects,
        };
    }

    /// <summary>
    /// Validates and persists a partial update to the built-in effect settings.
    /// Applies immediately via UpdateModeAsync and schedules a single debounced SaveModeAsync.
    /// </summary>
    public async Task<(MsiMysticLightLightingResponse? Response, string? Error)> ApplyUpdateAsync(
        MsiMysticLightLightingRequest body,
        CancellationToken ct = default)
    {
        string? normalizedEffect = null;
        if (body.Effect is not null)
        {
            var info = MsiMysticLightLightingModes.Find(body.Effect);
            if (info is null)
                return (null, $"unknown effect '{body.Effect}'");
            normalizedEffect = info.Id;
        }
        if (body.Speed.HasValue && (body.Speed.Value < MsiMysticLightLightingModes.SpeedMin || body.Speed.Value > MsiMysticLightLightingModes.SpeedMax))
        {
            return (null, $"speed must be between {MsiMysticLightLightingModes.SpeedMin} and {MsiMysticLightLightingModes.SpeedMax}");
        }
        if (body.Brightness.HasValue && (body.Brightness.Value < MsiMysticLightLightingModes.BrightnessMin || body.Brightness.Value > MsiMysticLightLightingModes.BrightnessMax))
        {
            return (null, $"brightness must be between {MsiMysticLightLightingModes.BrightnessMin} and {MsiMysticLightLightingModes.BrightnessMax}");
        }
        if (body.Direction.HasValue && (body.Direction.Value < MsiMysticLightLightingModes.DirectionMin || body.Direction.Value > MsiMysticLightLightingModes.DirectionMax))
        {
            return (null, $"direction must be {MsiMysticLightLightingModes.DirectionMin} or {MsiMysticLightLightingModes.DirectionMax}");
        }

        List<string>? normalizedColors = null;
        if (body.Colors is not null)
        {
            if (body.Colors.Length > 4)
                return (null, "at most 4 colors are supported");
            normalizedColors = new List<string>(body.Colors.Length);
            for (var i = 0; i < body.Colors.Length; i++)
            {
                if (!MsiMysticLightLightingModes.TryParseHexColor(body.Colors[i], out _, out var norm))
                    return (null, $"invalid color '{body.Colors[i]}', expected #RRGGBB");
                normalizedColors.Add(norm);
            }
        }

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wasNexusControl = IsNexusControlActive();
            var live = FindLiveBoard();
            var needsWakeup = false;

            _store.Update(s =>
            {
                var ls = s.Devices.MsiMysticLightLighting;
                if (normalizedEffect is not null)
                    ls.Effect = normalizedEffect;
                if (body.Speed.HasValue)
                    ls.Speed = body.Speed.Value;
                if (body.Brightness.HasValue)
                    ls.Brightness = body.Brightness.Value;
                if (body.Direction.HasValue)
                    ls.Direction = body.Direction.Value;
                if (body.Rainbow.HasValue)
                    ls.Rainbow = body.Rainbow.Value;
                if (normalizedColors is not null)
                    ls.Colors = normalizedColors;

                if (!wasNexusControl && ls.Effect is not null)
                {
                    ls.HardwareModeActive = true;
                    RemoveMsi761DetectorExclusions(s);
                    if (live is not null)
                    {
                        MarkBoardUncontrolled(s, live);
                    }
                    else
                    {
                        needsWakeup = true;
                    }
                }
            });

            lock (_lock)
            {
                _failedReconcileKey = null;
            }
            var currentSettings = _store.Load();
            if (!wasNexusControl && currentSettings.Devices.MsiMysticLightLighting.Effect is not null)
            {
                if (live is not null && _controller.IsConnected)
                {
                    await ApplyLiveModeAndScheduleSaveAsync(live, currentSettings.Devices.MsiMysticLightLighting, scheduleFlashSave: true, ct).ConfigureAwait(false);
                }
                else
                {
                    lock (_lock)
                    {
                        _pendingApply = true;
                        _pendingFlashSave = true;
                    }
                    if (needsWakeup)
                    {
                        _bridge?.RequestMsi761Redetect("msi-mystic-light-builtin");
                    }
                }
            }

            if (_mux is not null)
            {
                PanelTopics.BroadcastLighting(_mux);
            }
            return (GetState(), null);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private void OnControlGateChanged(string handlerId, bool enabled)
    {
        if (!string.Equals(handlerId, MsiMysticLightHandler.HandlerId, StringComparison.OrdinalIgnoreCase))
            return;

        lock (_lock)
        {
            if (_disposed)
                return;
            _desiredControlState = enabled;
            if (_controlWorkerRunning)
                return;
            _controlWorkerRunning = true;
        }

        _ = DrainControlQueueAsync();
    }

    private async Task DrainControlQueueAsync()
    {
        while (true)
        {
            bool next;
            lock (_lock)
            {
                if (_disposed || !_desiredControlState.HasValue)
                {
                    _controlWorkerRunning = false;
                    return;
                }
                next = _desiredControlState.Value;
                _desiredControlState = null;
            }

            try
            {
                await SetNexusControlAsync(next).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[msi-mystic-light] control transition to {next} failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Switches the MSI 761 board into or out of Nexus Control streaming.
    /// Turning off explicitly applies the persisted built-in effect (or pre-Nexus baseline,
    /// falling back to Wave) via UpdateMode (RAM) so the board never freezes on Direct.
    /// </summary>
    public async Task SetNexusControlAsync(bool enabled, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CancelPendingFlashSave();
            lock (_lock)
            {
                _failedReconcileKey = null;
            }
            var live = FindLiveBoard();

            if (enabled)
            {
                lock (_lock)
                {
                    _pendingApply = false;
                    _pendingFlashSave = false;
                }
                _store.Update(s =>
                {
                    s.Devices.MsiMysticLightLighting.HardwareModeActive = false;
                    OpenRgbGamepadDefaults.AllowDetector(s, OpenRgbGamepadDefaults.Msi761Detector);
                    ClearBoardUncontrolledAndExclusions(s, live);
                });
                if (live is null)
                {
                    _bridge?.RequestMsi761Redetect("msi-mystic-light-control-on");
                }
                else
                {
                    _bridge?.RequestTopologyRefresh();
                }
            }
            else
            {
                var beforeLs = _store.Load().Devices.MsiMysticLightLighting;
                var hasEffect = MsiMysticLightLightingModes.Find(beforeLs.Effect) is not null;
                _store.Update(s =>
                {
                    s.Devices.MsiMysticLightLighting.HardwareModeActive = hasEffect;
                    if (hasEffect)
                    {
                        RemoveMsi761DetectorExclusions(s);
                    }
                    if (live is not null)
                    {
                        MarkBoardUncontrolled(s, live);
                    }
                });

                if (live is not null)
                {
                    _bridge?.ReleaseMsi761DirectMode(live.Address);
                }

                var afterLs = _store.Load().Devices.MsiMysticLightLighting;
                if (live is not null && _controller.IsConnected)
                {
                    await ApplyRestoreModeAsync(live, afterLs, ct).ConfigureAwait(false);
                    var sig = MsiMysticLightLightingModes.ComputeSignature(afterLs);
                    if (hasEffect && sig is not null && !string.Equals(afterLs.LastSavedSignature, sig, StringComparison.Ordinal))
                    {
                        ScheduleDebouncedFlashSave(sig);
                    }
                }

                if (hasEffect)
                {
                    if (live is null || !_controller.IsConnected)
                    {
                        lock (_lock)
                        {
                            _pendingApply = true;
                            _pendingFlashSave = !string.Equals(afterLs.LastSavedSignature, MsiMysticLightLightingModes.ComputeSignature(afterLs), StringComparison.Ordinal);
                        }
                        _bridge?.RequestMsi761Redetect("msi-mystic-light-builtin");
                    }
                }
                else
                {
                    _bridge?.RequestTopologyRefresh();
                }
            }

            if (_mux is not null)
            {
                PanelTopics.BroadcastLighting(_mux);
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task OnLightingCardControlledChangedAsync(string cardId, bool controlled, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var live = FindLiveBoard();
            var heldOffKey = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
            var matchesBoard = string.Equals(cardId, heldOffKey, StringComparison.Ordinal)
                || (live is not null && CardBelongsToDevice(cardId, live, _store.Load()));
            if (!matchesBoard)
                return;

            if (controlled)
            {
                CancelPendingFlashSave();
                lock (_lock)
                {
                    _pendingApply = false;
                    _pendingFlashSave = false;
                }
                var before = _store.Load();
                if (before.Devices.MsiMysticLightLighting.HardwareModeActive)
                {
                    _store.Update(s =>
                    {
                        s.Devices.MsiMysticLightLighting.HardwareModeActive = false;
                        OpenRgbGamepadDefaults.AllowDetector(s, OpenRgbGamepadDefaults.Msi761Detector);
                        ClearBoardUncontrolledAndExclusions(s, live);
                    });
                }
                else if (OpenRgbGamepadDefaults.IsHeldOffDetector(before, OpenRgbGamepadDefaults.Msi761Detector))
                {
                    _store.Update(s =>
                    {
                        OpenRgbGamepadDefaults.AllowDetector(s, OpenRgbGamepadDefaults.Msi761Detector);
                        RemoveMsi761DetectorExclusions(s);
                    });
                }
                return;
            }

            // Turning off: only transition when every card of the board is now uncontrolled.
            var settings = _store.Load();
            if (live is null || !OpenRgbZoneSupport.IsFullyUncontrolled(live, settings))
                return;

            CancelPendingFlashSave();
            _bridge?.ReleaseMsi761DirectMode(live.Address);

            var hasEffect = MsiMysticLightLightingModes.Find(settings.Devices.MsiMysticLightLighting.Effect) is not null;
            if (hasEffect)
            {
                _store.Update(s => s.Devices.MsiMysticLightLighting.HardwareModeActive = true);
            }

            var afterLs = _store.Load().Devices.MsiMysticLightLighting;
            if (_controller.IsConnected)
            {
                await ApplyRestoreModeAsync(live, afterLs, ct).ConfigureAwait(false);
                var sig = MsiMysticLightLightingModes.ComputeSignature(afterLs);
                if (hasEffect && sig is not null && !string.Equals(afterLs.LastSavedSignature, sig, StringComparison.Ordinal))
                {
                    ScheduleDebouncedFlashSave(sig);
                }
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Graceful service shutdown / Lighting feature suspend hook.
    /// When a hardware mode has an unflushed debounced save, commits it to flash within
    /// <paramref name="ct"/>. When the board is under Nexus Control (Direct 0x09), explicitly
    /// switches it back to the persisted built-in effect (or pre-Nexus baseline / Wave) via
    /// UpdateMode (RAM, no flash write) before OpenRGB stops.
    /// </summary>
    public async Task RestoreForShutdownAsync(IReadOnlyList<RgbDevice>? devices = null, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var hadPendingSave = CancelPendingFlashSave();
            var live = FindLiveBoard(devices);
            if (live is null || !_controller.IsConnected)
                return;

            var settings = _store.Load();
            var ls = settings.Devices.MsiMysticLightLighting;
            if (ls.HardwareModeActive)
            {
                var sig = MsiMysticLightLightingModes.ComputeSignature(ls);
                if (sig is not null && (hadPendingSave || !string.Equals(ls.LastSavedSignature, sig, StringComparison.Ordinal)))
                {
                    await CommitFlashSaveLockedAsync(live, ls, sig, ct).ConfigureAwait(false);
                }
                return;
            }

            if (!IsNexusControlActive(settings))
                return;

            await ApplyRestoreModeAsync(live, ls, ct).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Invoked by RgbBridge after a device-list refresh. Captures the board's first non-Direct
    /// pre-Nexus baseline (only before Nexus has written any mode to the board), keeps the board's
    /// cards uncontrolled while in hardware mode, and flushes any pending or unsaved built-in effect.
    /// The written-since-start flag lives for one process only, so a board left on a fallback restore
    /// by a previous process can be captured as the baseline (matching the fallback and harmless).
    /// On a settled reconnect it writes only when the board's readback differs from the saved effect.
    /// </summary>
    public async Task OnBridgeDevicesUpdatedAsync(IReadOnlyList<RgbDevice> devices, int connectionGen = 0, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var live = FindLiveBoard(devices);
            if (live is null)
                return;

            var settings = _store.Load();
            if (settings.Devices.MsiMysticLightLighting.PreNexusBaseline is null && !HasWrittenModeToBoard())
            {
                var baseline = MsiMysticLightLightingModes.TryCapturePreNexusBaseline(live);
                if (baseline is not null)
                {
                    _store.Update(s => s.Devices.MsiMysticLightLighting.PreNexusBaseline ??= baseline);
                    settings = _store.Load();
                }
            }

            if (!settings.Devices.MsiMysticLightLighting.HardwareModeActive)
                return;

            if (!OpenRgbZoneSupport.IsFullyUncontrolled(live, settings))
            {
                _store.Update(s => MarkBoardUncontrolled(s, live));
            }

            var ls = _store.Load().Devices.MsiMysticLightLighting;
            var sig = MsiMysticLightLightingModes.ComputeSignature(ls);

            bool apply;
            bool flashSave;
            bool savePendingOrInFlight;
            bool reconcileAlreadyFailed;
            lock (_lock)
            {
                apply = _pendingApply;
                flashSave = _pendingFlashSave;
                _pendingApply = false;
                _pendingFlashSave = false;
                savePendingOrInFlight = _savePending
                    || (sig is not null && string.Equals(_saveInFlightSig, sig, StringComparison.Ordinal));
                reconcileAlreadyFailed = sig is not null
                    && _failedReconcileKey.HasValue
                    && _failedReconcileKey.Value == (connectionGen, live.Address, sig);
            }

            var needsReconcile = sig is not null
                && !string.Equals(ls.LastSavedSignature, sig, StringComparison.Ordinal)
                && !savePendingOrInFlight;

            // The saved signature says what Nexus last stored, not what the board runs: after a boot or
            // another app's write the readback can differ, so the board is compared and set back.
            var boardDiffers = !apply && !needsReconcile && sig is not null && !savePendingOrInFlight
                && !MsiMysticLightLightingModes.LiveMatches(live, ls);
            if (boardDiffers && _controller.IsConnected)
            {
                await ReapplyDifferingBoardAsync(live, ls, sig!, connectionGen, ct).ConfigureAwait(false);
                return;
            }

            if ((apply || needsReconcile) && _controller.IsConnected)
            {
                if (apply)
                {
                    await ApplyLiveModeAndScheduleSaveAsync(live, ls, scheduleFlashSave: flashSave || needsReconcile, ct).ConfigureAwait(false);
                }
                else if (sig is not null && !reconcileAlreadyFailed)
                {
                    var patched = MsiMysticLightLightingModes.BuildPatchedMode(live, ls);
                    if (patched is not null)
                    {
                        MarkModeWritten();
                        var updated = await _controller.UpdateModeAsync(live.Address, patched, ct).ConfigureAwait(false);
                        var saved = updated && await CommitFlashSaveLockedAsync(live, ls, sig, ct).ConfigureAwait(false);
                        if (saved)
                        {
                            lock (_lock) { _failedReconcileKey = null; }
                        }
                        else
                        {
                            lock (_lock) { _failedReconcileKey = (connectionGen, live.Address, sig); }
                            ServiceLog.Warn($"[msi-mystic-light] connect-time reconcile failed for effect '{ls.Effect}' (conn={connectionGen}, addr={live.Address}); will retry on next connection");
                        }
                    }
                }
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Sets a board whose readback lost the saved effect back to it. The first time in a process the board
    /// came up that way on its own (boot, power loss), so the effect is stored in flash again, retried on later
    /// connections until it succeeds; after that it was another writer while Nexus ran, and a live write is enough.
    /// </summary>
    private async Task ReapplyDifferingBoardAsync(
        RgbDevice live,
        MsiMysticLightLightingSettings ls,
        string sig,
        int connectionGen,
        CancellationToken ct)
    {
        bool alreadyFailed;
        lock (_lock)
        {
            alreadyFailed = _failedReconcileKey.HasValue && _failedReconcileKey.Value == (connectionGen, live.Address, sig);
        }
        if (alreadyFailed)
            return;

        var patched = MsiMysticLightLightingModes.BuildPatchedMode(live, ls);
        if (patched is null)
            return;

        bool cameUpDifferent;
        lock (_lock)
        {
            cameUpDifferent = !_hasWrittenModeToBoard || _startReapplyUnsaved;
        }
        var liveName = live.ActiveMode >= 0 && live.ActiveMode < live.Modes.Count ? live.Modes[live.ActiveMode].Name : "none";
        ServiceLog.Warn($"[msi-mystic-light] board runs '{liveName}', saved effect is '{ls.Effect}' ({(cameUpDifferent ? "at start" : "while running")}): applying it again");

        MarkModeWritten();
        var ok = await _controller.UpdateModeAsync(live.Address, patched, ct).ConfigureAwait(false);
        if (ok && cameUpDifferent)
        {
            ok = await CommitFlashSaveLockedAsync(live, ls, sig, ct).ConfigureAwait(false);
        }
        lock (_lock)
        {
            _failedReconcileKey = ok ? null : (connectionGen, live.Address, sig);
            _startReapplyUnsaved = cameUpDifferent && !ok;
        }
        if (!ok)
        {
            ServiceLog.Warn($"[msi-mystic-light] re-applying effect '{ls.Effect}' failed (conn={connectionGen}, addr={live.Address}); will retry on next connection");
        }
    }

    private async Task ApplyRestoreModeAsync(
        RgbDevice device,
        MsiMysticLightLightingSettings ls,
        CancellationToken ct)
    {
        var patched = MsiMysticLightLightingModes.BuildRestoreMode(device, ls);
        if (patched is null)
            return;

        MarkModeWritten();
        var ok = await _controller.UpdateModeAsync(device.Address, patched, ct).ConfigureAwait(false);
        if (!ok)
        {
            ServiceLog.Warn($"[msi-mystic-light] restore UpdateModeAsync failed for effect '{ls.Effect ?? ls.PreNexusBaseline?.Effect ?? MsiMysticLightLightingModes.DefaultFallbackEffect}'");
        }
    }

    private async Task ApplyLiveModeAndScheduleSaveAsync(
        RgbDevice device,
        MsiMysticLightLightingSettings ls,
        bool scheduleFlashSave,
        CancellationToken ct)
    {
        var patched = MsiMysticLightLightingModes.BuildPatchedMode(device, ls);
        if (patched is null)
            return;

        MarkModeWritten();
        var ok = await _controller.UpdateModeAsync(device.Address, patched, ct).ConfigureAwait(false);
        if (!ok)
        {
            ServiceLog.Warn($"[msi-mystic-light] live UpdateModeAsync failed for effect '{ls.Effect}'");
            return;
        }

        if (scheduleFlashSave)
        {
            var sig = MsiMysticLightLightingModes.ComputeSignature(ls);
            ScheduleDebouncedFlashSave(sig);
        }
    }

    private void ScheduleDebouncedFlashSave(string? targetSig)
    {
        if (targetSig is null)
            return;

        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_disposed)
                return;
            if (string.Equals(_saveInFlightSig, targetSig, StringComparison.Ordinal))
                return;
            if (string.Equals(_store.Load().Devices.MsiMysticLightLighting.LastSavedSignature, targetSig, StringComparison.Ordinal))
                return;

            CancelCtsSafe(_saveDebounceCts);
            cts = new CancellationTokenSource();
            _saveDebounceCts = cts;
            _savePending = true;
        }

        _ = RunDebouncedFlashSaveAsync(cts);
    }

    private async Task RunDebouncedFlashSaveAsync(CancellationTokenSource cts)
    {
        try
        {
            try
            {
                await _delayAsync(_saveDebounce, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await _opLock.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var saved = false;
            var invoked = false;
            try
            {
                var settings = _store.Load();
                var ls = settings.Devices.MsiMysticLightLighting;
                if (!ls.HardwareModeActive)
                    return;

                var live = FindLiveBoard();
                if (live is null || !_controller.IsConnected)
                    return;

                var sig = MsiMysticLightLightingModes.ComputeSignature(ls);
                if (sig is null || string.Equals(ls.LastSavedSignature, sig, StringComparison.Ordinal))
                    return;

                saved = await CommitFlashSaveLockedAsync(live, ls, sig, cts.Token).ConfigureAwait(false);
                invoked = true;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                _opLock.Release();
            }

            if (invoked)
            {
                OnFlashSaveCompleted?.Invoke(saved);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[msi-mystic-light] debounced flash save failed: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_saveDebounceCts, cts))
                {
                    _saveDebounceCts = null;
                    _savePending = false;
                }
            }
            try { cts.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<bool> CommitFlashSaveLockedAsync(
        RgbDevice live,
        MsiMysticLightLightingSettings ls,
        string sig,
        CancellationToken ct)
    {
        var patched = MsiMysticLightLightingModes.BuildPatchedMode(live, ls);
        if (patched is null)
            return false;

        lock (_lock)
        {
            _hasWrittenModeToBoard = true;
            _saveInFlightSig = sig;
        }
        try
        {
            var saved = await _controller.SaveModeAsync(live.Address, patched, ct).ConfigureAwait(false);
            if (saved)
            {
                _store.Update(s => s.Devices.MsiMysticLightLighting.LastSavedSignature = sig);
                ServiceLog.Info($"[msi-mystic-light] effect '{ls.Effect}' saved to the board");
            }
            else
            {
                ServiceLog.Warn($"[msi-mystic-light] SaveModeAsync failed for effect '{ls.Effect}'");
            }
            return saved;
        }
        finally
        {
            lock (_lock)
            {
                if (string.Equals(_saveInFlightSig, sig, StringComparison.Ordinal))
                {
                    _saveInFlightSig = null;
                }
            }
        }
    }

    private bool CancelPendingFlashSave()
    {
        lock (_lock)
        {
            var wasPending = _savePending;
            _savePending = false;
            var cts = _saveDebounceCts;
            _saveDebounceCts = null;
            CancelCtsSafe(cts);
            return wasPending;
        }
    }

    private static void CancelCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static void RemoveMsi761DetectorExclusions(NexusSettings s)
    {
        var heldOffKey = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
        List<string>? toRemove = null;
        foreach (var kv in s.Devices.OpenRgbDetectorExclusions)
        {
            if (kv.Key == heldOffKey
                || kv.Value.DetectorName == OpenRgbGamepadDefaults.Msi761Detector
                || kv.Value.ReleasedFromDetector == OpenRgbGamepadDefaults.Msi761Detector)
            {
                toRemove ??= new List<string>();
                toRemove.Add(kv.Key);
            }
        }
        if (toRemove is not null)
        {
            var next = new Dictionary<string, OpenRgbDetectorExclusion>(s.Devices.OpenRgbDetectorExclusions);
            foreach (var key in toRemove)
                next.Remove(key);
            s.Devices.OpenRgbDetectorExclusions = next;
        }
        if (s.Devices.UncontrolledLightingDevices.Contains(heldOffKey))
        {
            s.Devices.UncontrolledLightingDevices = s.Devices.UncontrolledLightingDevices.FindAll(id => id != heldOffKey);
        }
    }

    internal static List<string> CollectCardIds(RgbDevice device, NexusSettings settings)
    {
        var ids = new List<string>();
        foreach (var port in OpenRgbZoneSupport.BuildStructures(device, settings))
        {
            foreach (var zone in ZoneResolution.Resolve(port, settings))
            {
                if (!ids.Contains(zone.Id))
                    ids.Add(zone.Id);
            }
        }
        if (ids.Count == 0 && !string.IsNullOrEmpty(device.StableId))
        {
            ids.Add(device.StableId);
        }
        return ids;
    }

    private static bool CardBelongsToDevice(string cardId, RgbDevice device, NexusSettings settings)
    {
        if (string.Equals(cardId, device.StableId, StringComparison.Ordinal))
            return true;
        foreach (var id in CollectCardIds(device, settings))
        {
            if (string.Equals(id, cardId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static void MarkBoardUncontrolled(NexusSettings s, RgbDevice device)
    {
        var cardIds = CollectCardIds(device, s);
        var next = new List<string>(s.Devices.UncontrolledLightingDevices);
        var changed = false;
        foreach (var id in cardIds)
        {
            if (!next.Contains(id))
            {
                next.Add(id);
                changed = true;
            }
        }
        if (changed)
        {
            s.Devices.UncontrolledLightingDevices = next;
        }
    }

    private static void ClearBoardUncontrolledAndExclusions(NexusSettings s, RgbDevice? device)
    {
        var heldOffKey = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
        var toRemove = new HashSet<string>(StringComparer.Ordinal) { heldOffKey };
        if (device is not null)
        {
            toRemove.Add(device.StableId);
            foreach (var id in CollectCardIds(device, s))
                toRemove.Add(id);
        }

        foreach (var kv in s.Devices.OpenRgbDetectorExclusions)
        {
            if (kv.Key == heldOffKey
                || kv.Value.DetectorName == OpenRgbGamepadDefaults.Msi761Detector
                || kv.Value.ReleasedFromDetector == OpenRgbGamepadDefaults.Msi761Detector)
            {
                toRemove.Add(kv.Key);
            }
        }

        if (s.Devices.UncontrolledLightingDevices.Count > 0)
        {
            var nextUncontrolled = new List<string>(s.Devices.UncontrolledLightingDevices.Count);
            foreach (var id in s.Devices.UncontrolledLightingDevices)
            {
                if (!toRemove.Contains(id))
                    nextUncontrolled.Add(id);
            }
            s.Devices.UncontrolledLightingDevices = nextUncontrolled;
        }

        if (s.Devices.OpenRgbDetectorExclusions.Count > 0)
        {
            var hasExcl = false;
            foreach (var key in s.Devices.OpenRgbDetectorExclusions.Keys)
            {
                if (toRemove.Contains(key))
                {
                    hasExcl = true;
                    break;
                }
            }
            if (hasExcl)
            {
                var nextExcl = new Dictionary<string, OpenRgbDetectorExclusion>(s.Devices.OpenRgbDetectorExclusions);
                foreach (var key in toRemove)
                    nextExcl.Remove(key);
                s.Devices.OpenRgbDetectorExclusions = nextExcl;
            }
        }
    }

    public void Dispose()
    {
        _gate?.Changed -= OnControlGateChanged;
        lock (_lock)
        {
            _disposed = true;
            _desiredControlState = null;
            _savePending = false;
            var cts = _saveDebounceCts;
            _saveDebounceCts = null;
            CancelCtsSafe(cts);
        }
    }
}
