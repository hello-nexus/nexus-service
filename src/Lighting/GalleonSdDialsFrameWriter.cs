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

/// <summary>Pushes engine output to the Galleon 100 SD dial lamps on a timer while a software effect runs; with no effect (or the unit uncontrolled) the lamps are returned to autonomous mode once. With the deck's ring mode Adjusting or Off, or the deck asleep, the lamps are held black instead; while a level meter shows on a ring that ring's lamps keep their last written value so the meter is not painted over.</summary>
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
    private RgbColor[] _lastSent = Array.Empty<RgbColor>();
    private RgbColor[] _outgoing = Array.Empty<RgbColor>();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _wasStreaming;
    private RgbColor[][] _buffers = Array.Empty<RgbColor[]>();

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
        var version = _hub.Version;
        if (version != _lastHubVersion)
        {
            _lastHubVersion = version;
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
            _ring?.ClearColors();
            return;
        }

        if (_ring is { } held && (held.DeckMode is GalleonRingLighting.Adjusting or GalleonRingLighting.Off || (held.DeckMode is not null && held.DeckAsleep)))
        {
            held.ClearColors();
            _wasStreaming = true;
            if (_black.Length != unit.LampCount) _black = new RgbColor[unit.LampCount];
            Write(held, _black);
            return;
        }

        if (_engine.CurrentEffectName == "none")
        {
            ReleaseIfStreaming();
            return;
        }

        var devices = _engine.Devices;
        if (devices.Length == 0)
        {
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
        _wasStreaming = true;

        SegmentFrameComposer.EnsureBuffers(structure, ref _buffers);
        var touched = SegmentFrameComposer.Compose(
            structure, zones, devices, settings.Devices.DisabledLightingDevices, uncontrolled,
            settings.Devices.LightingDevicePrefs, MasterBrightness.Resolve(settings), 1.0,
            DateTime.UtcNow.Ticks, _identify, _buffers, _engine.Live);
        if (!touched[GalleonSdLightingDeviceProvider.DialsSegment])
        {
            _ring?.ClearColors();
            return;
        }
        var frame = _buffers[GalleonSdLightingDeviceProvider.DialsSegment];
        if (_ring is { } ring)
        {
            ring.PublishColors(frame);
            Write(ring, frame);
            return;
        }
        _hub.WriteFrame(frame);
    }

    // A held ring's lamps keep the value last sent; a resend waits until no ring is held, since it re-sends every lamp.
    private void Write(GalleonRingLighting ring, RgbColor[] frame)
    {
        lock (ring.WriteGate)
        {
            if (_outgoing.Length != frame.Length) _outgoing = new RgbColor[frame.Length];
            if (_lastSent.Length != frame.Length) _lastSent = new RgbColor[frame.Length];
            var anyHeld = ApplyHoldsLocked(ring, frame, _lastSent, _hub.TryCopyLastSent(_lastSent), _outgoing);
            if (!anyHeld && ring.TakeResendRequest()) _hub.Resend();
            _hub.WriteFrame(_outgoing);
        }
    }

    /// <summary>The frame to send: each held ring's lamps at <paramref name="lastSent"/>, the rest from <paramref name="frame"/>. True when any lamp was held. Caller holds the ring's WriteGate.</summary>
    internal static bool ApplyHoldsLocked(GalleonRingLighting ring, ReadOnlySpan<RgbColor> frame, ReadOnlySpan<RgbColor> lastSent, bool hasLast, Span<RgbColor> outgoing)
    {
        var anyHeld = false;
        for (var i = 0; i < frame.Length; i++)
        {
            var hold = hasLast && ring.IsLampHeldLocked(i, frame.Length);
            anyHeld |= hold;
            outgoing[i] = hold ? lastSent[i] : frame[i];
        }
        return anyHeld;
    }

    private void ReleaseIfStreaming()
    {
        _ring?.ClearColors();
        if (!_wasStreaming) return;
        _wasStreaming = false;
        _hub.ReleaseToHardware();
        _ring?.BumpEpoch();
    }
}
