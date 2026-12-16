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
/// debounces one SaveMode (flash, byte 289 = 0x01) after the last change settles.
/// Never flash-writes per slider step, on startup, or on shutdown.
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

    private readonly object _lock = new();
    private CancellationTokenSource? _saveDebounceCts;
    private bool _pendingApply;
    private bool _pendingFlashSave;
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
        TimeSpan? saveDebounce = null)
    {
        _store = store;
        _controller = controller;
        _hid = hid;
        _bridge = bridge;
        _gate = gate;
        _mux = mux;
        _saveDebounce = saveDebounce ?? DefaultSaveDebounce;

        _gate?.Changed += OnControlGateChanged;
        _bridge?.AttachMsiMysticLight(this);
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
        if (!OpenRgbGamepadDefaults.IsAllowed(settings, OpenRgbGamepadDefaults.Msi761Detector))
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
                RemoveHeldOffCard(s);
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
                    _bridge?.RequestMsi761BuiltInWakeup();
                }
            }
        }

        if (_mux is not null)
        {
            PanelTopics.BroadcastLighting(_mux);
        }
        return (GetState(), null);
    }

    private void OnControlGateChanged(string handlerId, bool enabled)
    {
        if (!string.Equals(handlerId, MsiMysticLightHandler.HandlerId, StringComparison.OrdinalIgnoreCase))
            return;
        _ = SetNexusControlAsync(enabled);
    }

    /// <summary>
    /// Switches the MSI 761 board into or out of Nexus Control streaming.
    /// Turning off returns the board to the selected built-in effect (live), or
    /// releases the detector so the fork destructor restores the board's pre-Nexus state.
    /// </summary>
    public async Task SetNexusControlAsync(bool enabled, CancellationToken ct = default)
    {
        CancelPendingFlashSave();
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
            _bridge?.RequestTopologyRefresh();
        }
        else
        {
            var effect = _store.Load().Devices.MsiMysticLightLighting.Effect;
            var hasEffect = MsiMysticLightLightingModes.Find(effect) is not null;
            _store.Update(s =>
            {
                s.Devices.MsiMysticLightLighting.HardwareModeActive = hasEffect;
                if (live is not null)
                {
                    MarkBoardUncontrolled(s, live);
                }
            });

            if (live is not null)
            {
                _bridge?.ReleaseMsi761DirectMode(live.Address);
            }

            if (hasEffect)
            {
                if (live is not null && _controller.IsConnected)
                {
                    await ApplyLiveModeAndScheduleSaveAsync(live, _store.Load().Devices.MsiMysticLightLighting, scheduleFlashSave: false, ct).ConfigureAwait(false);
                }
                else
                {
                    lock (_lock)
                    {
                        _pendingApply = true;
                        _pendingFlashSave = false;
                    }
                    _bridge?.RequestMsi761BuiltInWakeup();
                }
            }
            else
            {
                // No built-in effect selected: trigger topology refresh so detector exclusion
                // releases the controller and the fork destructor restores pre_init_setup_.
                _bridge?.RequestTopologyRefresh();
            }
        }

        if (_mux is not null)
        {
            PanelTopics.BroadcastLighting(_mux);
        }
    }

    /// <summary>
    /// Called when a user toggles a lighting card via POST /devices/lighting-devices/controlled
    /// on the Lighting page so built-in mode and Nexus Control stay synchronized.
    /// </summary>
    public void OnLightingCardControlledChanged(string cardId, bool controlled)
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
            if (_store.Load().Devices.MsiMysticLightLighting.HardwareModeActive)
            {
                _store.Update(s => s.Devices.MsiMysticLightLighting.HardwareModeActive = false);
            }
            return;
        }

        // Turning off: only transition when every card of the board is now uncontrolled.
        var settings = _store.Load();
        if (live is null || !OpenRgbZoneSupport.IsFullyUncontrolled(live, settings))
            return;

        CancelPendingFlashSave();
        _bridge?.ReleaseMsi761DirectMode(live.Address);

        if (MsiMysticLightLightingModes.Find(settings.Devices.MsiMysticLightLighting.Effect) is not null)
        {
            _store.Update(s => s.Devices.MsiMysticLightLighting.HardwareModeActive = true);
            _ = ApplyLiveModeAndScheduleSaveAsync(live, _store.Load().Devices.MsiMysticLightLighting, scheduleFlashSave: false, CancellationToken.None);
        }
    }

    /// <summary>
    /// Invoked by RgbBridge after a device-list refresh. Keeps the board's cards uncontrolled
    /// while in hardware mode and flushes any pending built-in effect apply (for example after
    /// waking from held-off state or recovering from a disconnect during a change).
    /// Never writes on a normal startup or settled reconnect.
    /// </summary>
    public async Task OnBridgeDevicesUpdatedAsync(IReadOnlyList<RgbDevice> devices, CancellationToken ct = default)
    {
        var live = FindLiveBoard(devices);
        if (live is null)
            return;

        var settings = _store.Load();
        if (!settings.Devices.MsiMysticLightLighting.HardwareModeActive)
            return;

        if (!OpenRgbZoneSupport.IsFullyUncontrolled(live, settings))
        {
            _store.Update(s => MarkBoardUncontrolled(s, live));
        }

        bool apply;
        bool flashSave;
        lock (_lock)
        {
            apply = _pendingApply;
            flashSave = _pendingFlashSave;
            _pendingApply = false;
            _pendingFlashSave = false;
        }

        if (apply && _controller.IsConnected)
        {
            await ApplyLiveModeAndScheduleSaveAsync(live, _store.Load().Devices.MsiMysticLightLighting, scheduleFlashSave: flashSave, ct).ConfigureAwait(false);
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

        var ok = await _controller.UpdateModeAsync(device.Address, patched, ct).ConfigureAwait(false);
        if (!ok)
        {
            ServiceLog.Warn($"[msi-mystic-light] live UpdateModeAsync failed for effect '{ls.Effect}'");
            return;
        }

        if (scheduleFlashSave)
        {
            ScheduleDebouncedFlashSave();
        }
    }

    private void ScheduleDebouncedFlashSave()
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_disposed)
                return;
            _saveDebounceCts?.Cancel();
            _saveDebounceCts?.Dispose();
            cts = new CancellationTokenSource();
            _saveDebounceCts = cts;
        }

        _ = RunDebouncedFlashSaveAsync(cts);
    }

    private async Task RunDebouncedFlashSaveAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_saveDebounce, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var settings = _store.Load();
        if (!settings.Devices.MsiMysticLightLighting.HardwareModeActive)
            return;

        var live = FindLiveBoard();
        if (live is null || !_controller.IsConnected)
            return;

        var patched = MsiMysticLightLightingModes.BuildPatchedMode(live, settings.Devices.MsiMysticLightLighting);
        if (patched is null)
            return;

        var saved = false;
        try
        {
            saved = await _controller.SaveModeAsync(live.Address, patched, cts.Token).ConfigureAwait(false);
            if (!saved)
            {
                ServiceLog.Warn($"[msi-mystic-light] debounced SaveModeAsync failed for effect '{settings.Devices.MsiMysticLightLighting.Effect}'");
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_saveDebounceCts, cts))
                {
                    _saveDebounceCts = null;
                }
            }
            cts.Dispose();
        }
        OnFlashSaveCompleted?.Invoke(saved);
    }

    private void CancelPendingFlashSave()
    {
        lock (_lock)
        {
            _saveDebounceCts?.Cancel();
            _saveDebounceCts?.Dispose();
            _saveDebounceCts = null;
        }
    }

    private static void RemoveHeldOffCard(NexusSettings s)
    {
        var key = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
        if (s.Devices.OpenRgbDetectorExclusions.ContainsKey(key))
        {
            var next = new Dictionary<string, OpenRgbDetectorExclusion>(s.Devices.OpenRgbDetectorExclusions);
            next.Remove(key);
            s.Devices.OpenRgbDetectorExclusions = next;
        }
        if (s.Devices.UncontrolledLightingDevices.Contains(key))
        {
            s.Devices.UncontrolledLightingDevices = s.Devices.UncontrolledLightingDevices.FindAll(id => id != key);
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
                var drop = toRemove.Contains(id);
                if (!drop && device is not null && id.StartsWith(device.StableId, StringComparison.Ordinal))
                    drop = true;
                if (!drop)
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
            _saveDebounceCts?.Cancel();
            _saveDebounceCts?.Dispose();
            _saveDebounceCts = null;
        }
    }
}
