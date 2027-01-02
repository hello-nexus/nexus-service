using System;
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

/// <summary>Pushes engine output to the Galleon 100 SD dial lamps on a timer while a software effect runs; with no effect (or the unit uncontrolled) the lamps are returned to autonomous mode once. With the deck's ring mode Adjusting or Off, or the deck asleep, the lamps are held black instead; while a level meter shows on a ring the lamps are handed to the firmware and retaken with the next frame once it ends. Uncontrolled dials are never taken, in any mode; while the engine has no frame for the dials the last frame stays.</summary>
public sealed class GalleonSdDialsFrameWriter : IHostedService, IDisposable
{
    private const int TickPeriodMs = 33;

    private readonly LightingEngine _engine;
    private readonly GalleonSdDialsHub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly FeatureGates _gates;
    private readonly GalleonRingLighting? _ring;
    private int _lastHubVersion;
    private RgbColor[] _black = Array.Empty<RgbColor>();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _wasStreaming;
    private RgbColor[][] _buffers = Array.Empty<RgbColor[]>();
    private RgbColor[] _last = Array.Empty<RgbColor>();
    private bool _hasLast;
    private bool _heldBlack;

    public GalleonSdDialsFrameWriter(LightingEngine engine, GalleonSdDialsHub hub, IConfigStore store, Np50IdentifyTracker identify, FeatureGates? gates = null, GalleonRingLighting? ring = null)
    {
        _engine = engine;
        _hub = hub;
        _store = store;
        _identify = identify;
        _gates = gates ?? FeatureGates.AllEnabled;
        _ring = ring;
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
                ServiceLog.Error($"[galleon-sd-dials-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break; }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void Tick()
    {
        var sawMeter = _ring?.MeterShowing == true;
        try { TickCore(); }
        finally
        {
            if (sawMeter) _ring!.NoteWriterTickSawMeter();
        }
    }

    private void TickCore()
    {
        var version = _hub.Version;
        if (version != _lastHubVersion)
        {
            _lastHubVersion = version;
            _hasLast = false;
            _heldBlack = false;
            _ring?.BumpEpoch();
        }
        if (!_gates.Lighting)
        {
            _ring?.ClearColors();
            return;
        }
        var unit = _hub.Attached;
        if (unit is null)
        {
            _wasStreaming = false;
            _hasLast = false;
            _heldBlack = false;
            _ring?.ClearColors();
            return;
        }

        var settings = _store.Load();
        var structure = GalleonSdLightingDeviceProvider.BuildDialsStructure(unit);
        var zones = ZoneResolution.Resolve(structure, settings);
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        if (ZoneResolution.IsFullyUncontrolled(zones, uncontrolled))
        {
            ReleaseIfStreaming();
            _hub.ReleaseToHardware();
            return;
        }

        // A 0x24 meter stays hidden on hardware while the LampArray holds the lamps (black or engine color); with the lamps autonomous it shows.
        if (_ring?.MeterShowing == true)
        {
            _hub.ReleaseToHardware();
            return;
        }

        if (_ring is { } held && (held.DeckMode is GalleonRingLighting.Adjusting or GalleonRingLighting.Off || (held.DeckMode is not null && held.DeckAsleep)))
        {
            held.ClearColors();
            _wasStreaming = true;
            if (_black.Length != unit.LampCount) _black = new RgbColor[unit.LampCount];
            _heldBlack = true;
            Write(_black, remember: false);
            return;
        }

        if (_engine.CurrentEffectName == "none")
        {
            ReleaseIfStreaming();
            return;
        }

        // A brief engine rebuild has no frame for the dials: the last frame stays rather than the firmware default.
        var devices = _engine.Devices;
        if (devices.Length == 0)
        {
            KeepLast();
            return;
        }
        _wasStreaming = true;

        SegmentFrameComposer.EnsureBuffers(structure, ref _buffers);
        var touched = SegmentFrameComposer.Compose(
            structure, zones, devices, settings.Devices.DisabledLightingDevices, uncontrolled,
            settings.Devices.LightingDevicePrefs, MasterBrightness.Resolve(settings), 1.0,
            DateTime.UtcNow.Ticks, _identify, _buffers, _engine.Live);
        if (!touched[GalleonSdLightingDeviceProvider.DialsSegment])
        {
            KeepLast();
            return;
        }
        var frame = _buffers[GalleonSdLightingDeviceProvider.DialsSegment];
        _ring?.PublishColors(frame);
        Write(frame);
    }

    // Re-offers the last engine frame (the hub skips an unchanged one unless a resend is asked); a black hold with no engine frame behind it hands the lamps to the firmware.
    private void KeepLast()
    {
        if (_hasLast)
        {
            Write(_last);
        }
        else if (_heldBlack && _ring?.MeterShowing != true)
        {
            ReleaseIfStreaming();
        }
    }

    // A meter flag set mid-tick stops the frame here too; a resend waits for the meter to end. Hold frames are not remembered.
    private void Write(RgbColor[] frame, bool remember = true)
    {
        if (_ring is { } ring)
        {
            if (ring.MeterShowing) return;
            if (ring.TakeResendRequest()) _hub.Resend();
        }
        _hub.WriteFrame(frame);
        if (!remember) return;
        _heldBlack = false;
        if (ReferenceEquals(frame, _last)) return;
        if (_last.Length != frame.Length) _last = new RgbColor[frame.Length];
        frame.CopyTo(_last, 0);
        _hasLast = true;
    }

    private void ReleaseIfStreaming()
    {
        _hasLast = false;
        _heldBlack = false;
        _ring?.ClearColors();
        if (!_wasStreaming) return;
        _wasStreaming = false;
        _hub.ReleaseToHardware();
        _ring?.BumpEpoch();
    }
}
