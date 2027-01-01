using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Ibp;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

/// <summary>
/// Pushes per-frame engine output to every attached iBUYPOWER keyboard /
/// mouse over HID feature reports. Mirrors <see cref="KeebLightingFrameWriter"/>:
/// a 30 Hz timer composes each unit's zone frames into its single segment
/// buffer (brightness / disabled / identify per card against the shared
/// settings store) and streams it through <see cref="IbpPeripheralHub"/>.
/// Streams only while a software effect is active; otherwise the units are
/// handed back to their onboard animation once. A static-only model composes
/// from engine frames held at the last settled look, so an animated look
/// reaches it as one paused frame.
/// </summary>
public sealed class IbpPeripheralLightingFrameWriter : IHostedService, IDisposable
{
    private const int TickPeriodMs = 33; // 30 Hz, matches the engine + Keeb writer.

    private readonly LightingEngine _engine;
    private readonly IbpPeripheralHub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly FeatureGates _gates;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _wasStreaming;

    // Per-unit segment buffers, keyed by device id; pruned when a unit leaves.
    private readonly Dictionary<string, RgbColor[][]> _buffers = new();

    // Static-only units: copies of the engine frames their zones read, taken at a settled LookVersion.
    private readonly Dictionary<string, HeldLook> _held = new();

    private sealed class HeldLook
    {
        public int Version;
        public int Layout;
        public List<DeviceFrame> Frames = new();
    }

    public IbpPeripheralLightingFrameWriter(LightingEngine engine, IbpPeripheralHub hub, IConfigStore store, Np50IdentifyTracker identify, FeatureGates? gates = null)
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
                ServiceLog.Error($"[ibp-lighting-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break; }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One compose/write cycle. Internal so tests can step it.</summary>
    internal void Tick()
    {
        if (!_gates.Lighting) return;
        var attached = _hub.Attached;
        if (attached.Count == 0)
        {
            _wasStreaming = false;
            if (_buffers.Count > 0) _buffers.Clear();
            _held.Clear();
            return;
        }

        // Firmware/software arbitration: stream only while a software effect
        // is active. When none is, hand the LEDs back once so the onboard
        // animation resumes, then stay off the wire.
        if (_engine.CurrentEffectName == "none")
        {
            if (_wasStreaming)
            {
                _wasStreaming = false;
                _hub.ReleaseAllToFirmware();
            }
            _held.Clear();
            return;
        }
        _wasStreaming = true;

        var devices = _engine.Devices;
        if (devices.Length == 0) return;

        var settings = _store.Load();
        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var prefs = settings.Devices.LightingDevicePrefs;
        var globalBrightness = MasterBrightness.Resolve(settings);
        var nowTicks = DateTime.UtcNow.Ticks;

        foreach (var unit in attached)
        {
            var structure = IbpPeripheralLightingDeviceProvider.BuildStructure(unit);
            var zones = ZoneResolution.Resolve(structure, settings);

            // Uncontrolled = the user handed this unit to its firmware: leave
            // the wire alone (idempotent; only sends the handback once).
            if (ZoneResolution.IsFullyUncontrolled(zones, uncontrolled))
            {
                _hub.ReleaseToFirmware(unit.DeviceId);
                continue;
            }

            _buffers.TryGetValue(unit.DeviceId, out var buffers);
            buffers ??= Array.Empty<RgbColor[]>();
            SegmentFrameComposer.EnsureBuffers(structure, ref buffers);
            _buffers[unit.DeviceId] = buffers;

            IReadOnlyList<DeviceFrame> frames = unit.Model.StaticOnly ? HeldFrames(unit.DeviceId, zones, devices, settings) : devices;
            var touched = SegmentFrameComposer.Compose(
                structure, zones, frames, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, buffers, _engine.Live);
            if (touched[IbpPeripheralLightingDeviceProvider.LedsSegment])
            {
                _hub.WriteFrame(unit.DeviceId, buffers[IbpPeripheralLightingDeviceProvider.LedsSegment],
                    IbpPeripheralLightingDeviceProvider.RateCapHz(unit, settings));
            }
        }

        if (_buffers.Count > attached.Count)
        {
            var stale = new List<string>();
            foreach (var key in _buffers.Keys)
            {
                var live = false;
                foreach (var unit in attached)
                {
                    if (unit.DeviceId == key) { live = true; break; }
                }
                if (!live) stale.Add(key);
            }
            foreach (var key in stale) _buffers.Remove(key);
        }
        if (_held.Count > 0)
        {
            List<string>? gone = null;
            foreach (var key in _held.Keys)
            {
                var live = false;
                foreach (var unit in attached)
                {
                    if (unit.DeviceId == key) { live = true; break; }
                }
                if (!live) (gone ??= new List<string>()).Add(key);
            }
            if (gone is not null) foreach (var key in gone) _held.Remove(key);
        }
    }

    /// <summary>
    /// The frames a static-only unit composes from: retaken once the engine has
    /// published the current look settled, or when a zone has a frame the hold
    /// lacks; until the first settled look there are none, so nothing is sent.
    /// </summary>
    private IReadOnlyList<DeviceFrame> HeldFrames(string deviceId, IReadOnlyList<ResolvedZone> zones, DeviceFrame[] devices, NexusSettings settings)
    {
        _held.TryGetValue(deviceId, out var held);
        // Canvas moves and sampling edits change what the unit's frames read without moving LookVersion; a
        // version bump makes the engine settle a frame sampled after the edit.
        var layout = LayoutOf(zones, devices, settings);
        if (held is not null && held.Layout != layout)
        {
            held.Layout = layout;
            _engine.InvalidateLook();
        }
        var version = _engine.LookVersion;
        if (_engine.SettledLookVersion != version)
        {
            return held?.Frames ?? (IReadOnlyList<DeviceFrame>)Array.Empty<DeviceFrame>();
        }
        if (held is not null && held.Version == version && !MissesZone(held.Frames, zones, devices))
        {
            return held.Frames;
        }
        var copies = new List<DeviceFrame>(zones.Count);
        foreach (var zone in zones)
        {
            var frame = Find(devices, zone.Id);
            if (frame is null) continue;
            var copy = new DeviceFrame(frame.Index, frame.Id, frame.LedCount);
            var src = frame.LedBytes;
            var n = Math.Min(src.Length, copy.PaintBuffer.Length);
            src[..n].CopyTo(copy.PaintBuffer);
            // Publish reseeds the buffer it retired, so a copy that raced it differs from the frame now current; retry next tick.
            if (!frame.LedBytes[..n].SequenceEqual(copy.PaintBuffer[..n]))
            {
                return held?.Frames ?? (IReadOnlyList<DeviceFrame>)Array.Empty<DeviceFrame>();
            }
            copy.Publish();
            copies.Add(copy);
        }
        held ??= new HeldLook { Layout = layout };
        held.Version = version;
        held.Frames = copies;
        _held[deviceId] = held;
        return held.Frames;
    }

    private static int LayoutOf(IReadOnlyList<ResolvedZone> zones, DeviceFrame[] devices, NexusSettings settings)
    {
        var h = new HashCode();
        foreach (var zone in zones)
        {
            h.Add(zone.Id);
            settings.Devices.SamplingModes.TryGetValue(zone.Id, out var sampling);
            settings.Devices.ColorSamplingModes.TryGetValue(zone.Id, out var color);
            h.Add(sampling);
            h.Add(color);
            if (Find(devices, zone.Id) is not { } d) continue;
            h.Add(d.X);
            h.Add(d.Y);
            h.Add(d.W);
            h.Add(d.H);
            h.Add(d.Rotation);
            if (d.LedU is { } u) foreach (var x in u) h.Add(x);
            if (d.LedV is { } v) foreach (var y in v) h.Add(y);
            if (d.LedDisabled is { } off) foreach (var b in off) h.Add(b);
        }
        return h.ToHashCode();
    }

    private static bool MissesZone(List<DeviceFrame> held, IReadOnlyList<ResolvedZone> zones, DeviceFrame[] devices)
    {
        foreach (var zone in zones)
        {
            var have = false;
            foreach (var f in held)
            {
                if (f.Id == zone.Id) { have = true; break; }
            }
            if (!have && Find(devices, zone.Id) is not null) return true;
        }
        return false;
    }

    private static DeviceFrame? Find(DeviceFrame[] devices, string id)
    {
        foreach (var d in devices)
        {
            if (d.Id == id) return d;
        }
        return null;
    }
}
