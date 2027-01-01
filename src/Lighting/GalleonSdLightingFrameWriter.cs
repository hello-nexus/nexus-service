using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

/// <summary>Pushes engine output to the Galleon 100 SD on a timer while a software effect runs; with no effect (or the unit handed to firmware) the board is returned to hardware mode once.</summary>
public sealed class GalleonSdLightingFrameWriter : IHostedService, IDisposable
{
    private const int TickPeriodMs = 33;

    private readonly LightingEngine _engine;
    private readonly GalleonSdHub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly FeatureGates _gates;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _wasStreaming;
    private bool? _lastSaved;
    private RgbColor[][] _buffers = Array.Empty<RgbColor[]>();

    public GalleonSdLightingFrameWriter(LightingEngine engine, GalleonSdHub hub, IConfigStore store, Np50IdentifyTracker identify, FeatureGates? gates = null)
    {
        _engine = engine;
        _hub = hub;
        _store = store;
        _identify = identify;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); }
            catch { /* shutdown best-effort */ }
        }
        _hub.ReleaseToHardware();
        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }

    public void Dispose() => StopAsync(default).GetAwaiter().GetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickPeriodMs));
        while (!ct.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex)
            {
                ServiceLog.Error($"[galleon-sd-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break; }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void Tick()
    {
        if (!_gates.Lighting) return;
        var unit = _hub.Attached;
        if (unit is null)
        {
            _wasStreaming = false;
            _lastSaved = null;
            return;
        }

        var settings = _store.Load();
        var wanted = settings.Devices.SaveToDeviceLightingDevices.Contains(unit.DeviceId);
        if (!wanted)
        {
            NoteSaved(false, "setting off");
            _hub.SetSavedToDevice(false);
        }
        // Onboard writes cannot run (foreign host, gave up, cap): stream live instead of leaving the board on its own defaults.
        // A write-cap block ends by itself once the transaction window frees; saved mode resumes then.
        if (wanted && _hub.SavedBlockedReason == GalleonSdHub.SavedBlockedWriteCap) _hub.TryClearWriteCap();
        var reason = _hub.SavedBlockedReason;
        var blocked = wanted && reason is not null && reason != GalleonSdHub.SavedBlockedAnimated;
        if (blocked)
        {
            NoteSaved(false, $"blocked: {reason}");
            _hub.FallBackToLive();
        }
        var structure = GalleonSdLightingDeviceProvider.BuildStructure(unit);
        var zones = ZoneResolution.Resolve(structure, settings);
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;

        // An animated look streams live; the keyboard keeps the still the user saved for when Nexus is not driving it.
        var noEffect = _engine.CurrentEffectName == "none" || _engine.Devices.Length == 0;
        var lookAnimates = wanted && !blocked && !noEffect && LookAnimates(zones, settings, uncontrolled);
        if (lookAnimates && reason is null)
        {
            _hub.MarkAnimated();
            reason = _hub.SavedBlockedReason;
        }
        var animated = wanted && reason == GalleonSdHub.SavedBlockedAnimated;
        if (animated && noEffect)
        {
            _hub.EndAnimated();
            animated = false;
        }
        if (animated)
        {
            NoteSaved(false, "animated: streaming live");
            _hub.FallBackToLive();
        }
        var saved = wanted && !blocked && !animated;

        if (!saved && _engine.CurrentEffectName == "none")
        {
            if (_wasStreaming)
            {
                _wasStreaming = false;
                _hub.ReleaseToHardware();
            }
            return;
        }

        var devices = _engine.Devices;
        if (!saved && devices.Length == 0) return;

        if (ZoneResolution.IsFullyUncontrolled(zones, uncontrolled))
        {
            _wasStreaming = false;
            NoteSaved(false, "device uncontrolled");
            _hub.SetSavedToDevice(false, undo: false);
            _hub.ReleaseToHardware();
            return;
        }

        // Saved to the keyboard: the board stays in hardware mode and no live frame is sent. The composed frame
        // goes to the hub, which writes it into onboard layers once it holds still. No effect means no frame, so
        // whatever the keyboard already holds is left alone. A lock or sleep blackout (fade, hold and wake ramp) is
        // not a frame to save: a settled black frame would delete every Nexus layer.
        if (saved)
        {
            _wasStreaming = false;
            var frame = !_engine.Blackout && _engine.CurrentEffectName != "none" && devices.Length > 0
                ? Compose(structure, zones, devices, settings, uncontrolled)
                : null;
            NoteSaved(true, "setting on");
            _hub.SetSavedToDevice(true, frame is null ? default : frame);
            return;
        }
        _wasStreaming = true;

        var live = Compose(structure, zones, devices, settings, uncontrolled);
        if (live is null) return;
        // A blackout frame is neither a still to offer nor a sign the effect stopped.
        if (animated && !_engine.Blackout) _hub.NoteLiveFrame(live, lookAnimates);
        _hub.WriteFrame(live);
    }

    // A pinned zone follows its pin's kind, the others the global effect; a paused animated look still counts.
    private bool LookAnimates(IReadOnlyList<ResolvedZone> zones, NexusSettings settings, IReadOnlyList<string> uncontrolled)
    {
        var pins = _engine.Pins;
        var global = _engine.CurrentEffectName;
        var globalAnimates = global is "screen" or "media" || DevicePinTracker.IsAnimateEffect(global);
        foreach (var zone in zones)
        {
            if (settings.Devices.DisabledLightingDevices.Contains(zone.Id) || uncontrolled.Contains(zone.Id)) continue;
            if (pins is not null && pins.TryGet(zone.Id, out var pin))
            {
                if (pin.Kind != DevicePinKinds.Static) return true;
                continue;
            }
            if (globalAnimates) return true;
        }
        return false;
    }

    private void NoteSaved(bool saved, string cause)
    {
        if (_lastSaved == saved) return;
        _lastSaved = saved;
        ServiceLog.Info($"[galleon-sd-onboard] saved mode -> {(saved ? "on" : "off")} ({cause})");
    }

    private RgbColor[]? Compose(
        DeviceStructure structure,
        IReadOnlyList<ResolvedZone> zones,
        IReadOnlyList<DeviceFrame> devices,
        NexusSettings settings,
        IReadOnlyList<string> uncontrolled)
    {
        SegmentFrameComposer.EnsureBuffers(structure, ref _buffers);
        var touched = SegmentFrameComposer.Compose(
            structure, zones, devices, settings.Devices.DisabledLightingDevices, uncontrolled,
            settings.Devices.LightingDevicePrefs, MasterBrightness.Resolve(settings), 1.0,
            DateTime.UtcNow.Ticks, _identify, _buffers, _engine.Live);
        return touched[GalleonSdLightingDeviceProvider.LedsSegment] ? _buffers[GalleonSdLightingDeviceProvider.LedsSegment] : null;
    }
}
