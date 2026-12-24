using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Strimer;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Lighting;

public sealed class StrimerLightingFrameWriter : IHostedService, IDisposable
{
    // ~90ms tick matches the OpenRGB FPS gate for this device family. Source: OpenRGB.
    private const int TickPeriodMs = 90;

    // Custom mode resends the frame at this interval even when nothing changed: no resume signal reaches this
    // writer, and an interrupt write the controller drops still reports success.
    internal const long FullRefreshMs = 2000;

    private const long TimingLogMs = 60_000;

    /// <summary>Milliseconds on a monotonic clock; tests replace it.</summary>
    internal Func<long> NowMs { get; set; } = () => Environment.TickCount64;

    private readonly LightingEngine _engine;
    private readonly StrimerUnits _units;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly StrimerLightingDeviceProvider _provider;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Per-controller send state, indexed by unit slot.
    private sealed class UnitState
    {
        // Separate segment buffers for ATX (6 segments) and GPU (4 or 6 segments).
        public RgbColor[][] AtxSegBuf = Array.Empty<RgbColor[]>();
        public RgbColor[][] GpuSegBuf = Array.Empty<RgbColor[]>();
        // Last firmware-mode signature committed; null forces re-commit on next tick.
        public int? LastFirmwareSig;
        // Sync state the controller last accepted; false after attach, so a cable never put on sync sees no extra write.
        public bool ArgbSyncSent;
        public long ArgbRetryAtMs;
        public int Generation = -1;
        // Custom mode: this tick's LED bytes per wire zone, and the bytes of the last frame the controller took
        // whole; null marks a zone that is not driven.
        public readonly byte[]?[] FrameLeds = new byte[]?[StrimerProtocol.ZoneCount];
        public readonly byte[]?[] SentLeds = new byte[]?[StrimerProtocol.ZoneCount];
        public bool SentValid;
        public int SentCommitKey = -1;
        public int SentGpuZones = -1;
        public long RefreshAtMs;
        // Frame write timing since the last timing line.
        public long TimingSinceMs = -1;
        public int TimedFrames;
        public int SlowFrames;
        public long MaxFrameMs;

        public void ResetCustom() => SentValid = false;
    }

    private readonly Dictionary<int, UnitState> _states = new();

    private UnitState StateFor(StrimerHub hub)
    {
        if (!_states.TryGetValue(hub.Unit, out var st))
        {
            st = new UnitState();
            _states[hub.Unit] = st;
        }
        return st;
    }

    private const long ArgbRetryMs = 1000;

    private readonly FeatureGates _gates;

    public StrimerLightingFrameWriter(
        LightingEngine engine,
        StrimerUnits units,
        IConfigStore store,
        Np50IdentifyTracker identify,
        StrimerLightingDeviceProvider provider,
        FeatureGates? gates = null)
    {
        _engine   = engine;
        _units    = units;
        _store    = store;
        _identify = identify;
        _provider = provider;
        _gates    = gates ?? FeatureGates.AllEnabled;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts  = new CancellationTokenSource();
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
        _cts  = null;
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
                Console.Error.WriteLine($"[strimer-lighting-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void Tick()
    {
        if (!_gates.Lighting) return;
        foreach (var hub in _units.All)
        {
            var st = StateFor(hub);
            if (!hub.IsConnected)
            {
                st.LastFirmwareSig = null;
                st.ArgbSyncSent = false;
                st.ArgbRetryAtMs = 0;
                st.ResetCustom();
                continue;
            }
            var generation = hub.Generation;
            if (st.Generation != generation)
            {
                st.Generation = generation;
                st.LastFirmwareSig = null;
                st.ArgbSyncSent = false;
                st.ArgbRetryAtMs = 0;
                st.ResetCustom();
            }
            TickUnit(hub, st);
        }
    }

    private void TickUnit(StrimerHub hub, UnitState st)
    {
        var settings         = _store.Load();
        var ls               = settings.Devices.StrimerLighting;
        // Under sync the cable has no engine cards, so the switch runs before the device check.
        if (ls.ArgbSync != st.ArgbSyncSent)
        {
            var now = Environment.TickCount64;
            if (now < st.ArgbRetryAtMs) return;
            if (!hub.SendArgbSync(ls.ArgbSync))
            {
                if (st.ArgbRetryAtMs == 0) ServiceLog.Warn($"[strimer-lighting-writer] ARGB sync switch rejected by controller {hub.Unit + 1}; retrying");
                st.ArgbRetryAtMs = now + ArgbRetryMs;
                return;
            }
            st.ArgbRetryAtMs = 0;
            st.ArgbSyncSent = ls.ArgbSync;
            st.LastFirmwareSig = null;
            st.ResetCustom();
        }
        if (ls.ArgbSync) return;

        var devices = _engine.Devices;
        if (devices.Length == 0) return;

        var globalBrightness = MasterBrightness.Resolve(settings);

        if (ls.Mode == "custom")
        {
            st.LastFirmwareSig = null;
            TickCustom(hub, st, settings, devices, globalBrightness);
            return;
        }

        st.ResetCustom();
        if (StrimerLightingModes.Find(ls.Mode) == null) return;

        // The plan walks dictionaries a settings write edits in place, so it is built under the store's lock.
        var gpuZones = StrimerProtocol.NormalizeGpuZoneCount(settings.Devices.StrimerGpuZones);
        List<StrimerZonePlan> plan = new();
        _store.Read(s => plan = StrimerEffectLooks.BuildPlan(s.Devices.StrimerLighting, globalBrightness, gpuZones));
        var sig = ComputeFirmwareSig(plan);
        if (st.LastFirmwareSig.HasValue && sig == st.LastFirmwareSig.Value) return;

        CommitFirmwareMode(hub, plan);
        st.LastFirmwareSig = sig;
    }

    internal void TickCustom(NexusSettings settings, DeviceFrame[] devices, MasterLevel globalBrightness)
    {
        foreach (var hub in _units.Connected()) TickCustom(hub, StateFor(hub), settings, devices, globalBrightness);
    }

    // A partial frame is never latched: any change sends every driven zone's color/commit pair, then one latch.
    // A tick whose frame matches the last one the controller took, inside the refresh interval, sends nothing.
    private void TickCustom(StrimerHub hub, UnitState st, NexusSettings settings, DeviceFrame[] devices, MasterLevel globalBrightness)
    {
        var ls           = settings.Devices.StrimerLighting;
        var speedByte    = StrimerLightingModes.SpeedCodes[Math.Clamp(ls.Speed, 0, 4)];
        var dirByte      = StrimerLightingModes.DirectionByte(ls.Direction);
        var brightnessByte = ComputeBrightnessByte(ls.Brightness, globalBrightness);

        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var prefs    = settings.Devices.LightingDevicePrefs;
        var nowTicks = DateTime.UtcNow.Ticks;

        var gpuZoneCount = StrimerProtocol.NormalizeGpuZoneCount(settings.Devices.StrimerGpuZones);
        var structures = _provider.BuildStructures(hub);

        // ATX: 6 segments, 20 LEDs each.
        var atxStructure = structures[0];
        var atxZones     = ZoneResolution.Resolve(atxStructure, settings);
        SegmentFrameComposer.EnsureBuffers(atxStructure, ref st.AtxSegBuf);
        SegmentFrameComposer.Compose(
            atxStructure, atxZones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, st.AtxSegBuf, _engine.Live, segmentGated: true);
        for (var s = 0; s < StrimerProtocol.AtxZoneCount; s++)
        {
            // A fully uncontrolled strip skips its color/commit pair entirely,
            // so it stops updating rather than going black.
            var driven = !(uncontrolled.Count > 0 && uncontrolled.Contains($"{hub.IdPrefix}atx:z{s}"));
            StageZone(st, StrimerProtocol.AtxZone(s), driven ? st.AtxSegBuf[s] : null, StrimerProtocol.AtxLedsPerZone);
        }

        // GPU: 4 or 6 segments depending on the harness, 27 LEDs each.
        var gpuStructure = structures[1];
        var gpuZones     = ZoneResolution.Resolve(gpuStructure, settings);
        SegmentFrameComposer.EnsureBuffers(gpuStructure, ref st.GpuSegBuf);
        SegmentFrameComposer.Compose(
            gpuStructure, gpuZones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, st.GpuSegBuf, _engine.Live, segmentGated: true);
        for (var s = 0; s < StrimerProtocol.GpuZoneCount; s++)
        {
            var driven = s < gpuZoneCount && !(uncontrolled.Count > 0 && uncontrolled.Contains($"{hub.IdPrefix}gpu:z{s}"));
            StageZone(st, StrimerProtocol.GpuZone(s), driven ? st.GpuSegBuf[s] : null, StrimerProtocol.GpuLedsPerZone);
        }

        var commitKey = speedByte | (dirByte << 8) | (brightnessByte << 16);
        var startMs = NowMs();
        if (st.SentValid && startMs < st.RefreshAtMs && commitKey == st.SentCommitKey && gpuZoneCount == st.SentGpuZones && SameFrame(st))
            return;

        var ok = true;
        for (var zone = 0; zone < StrimerProtocol.ZoneCount; zone++)
        {
            var leds = st.FrameLeds[zone];
            if (leds is null) continue;
            ok &= hub.SendColorData(zone, leds);
            ok &= hub.SendEffectCommit(zone, StrimerProtocol.ModeDirect, speedByte, dirByte, brightnessByte);
        }
        // The latch mask names the zones the controller lights, so it always covers the whole harness.
        ok &= hub.SendApplyLatch(gpuZoneCount);
        var endMs = NowMs();

        // A failed write leaves the cache invalid, so the next tick sends the whole frame again.
        st.SentValid = ok;
        if (ok)
        {
            for (var zone = 0; zone < StrimerProtocol.ZoneCount; zone++)
            {
                var leds = st.FrameLeds[zone];
                if (leds is null) { st.SentLeds[zone] = null; continue; }
                var sent = st.SentLeds[zone];
                if (sent is null || sent.Length != leds.Length) st.SentLeds[zone] = sent = new byte[leds.Length];
                leds.CopyTo(sent, 0);
            }
            st.SentCommitKey = commitKey;
            st.SentGpuZones = gpuZoneCount;
            st.RefreshAtMs = startMs + FullRefreshMs;
        }
        NoteFrameTime(hub, st, endMs - startMs, endMs);
    }

    private static void StageZone(UnitState st, int zone, RgbColor[]? src, int count)
    {
        if (src is null) { st.FrameLeds[zone] = null; return; }
        var buf = st.FrameLeds[zone];
        if (buf is null || buf.Length != count * 3) st.FrameLeds[zone] = buf = new byte[count * 3];
        FillLedBuf(src, buf, count);
    }

    private static bool SameFrame(UnitState st)
    {
        for (var zone = 0; zone < StrimerProtocol.ZoneCount; zone++)
        {
            var frame = st.FrameLeds[zone];
            var sent = st.SentLeds[zone];
            if (frame is null != sent is null) return false;
            if (frame is not null && !frame.AsSpan().SequenceEqual(sent)) return false;
        }
        return true;
    }

    // At most one timing line per interval; WRN when a frame overran the tick period.
    private static void NoteFrameTime(StrimerHub hub, UnitState st, long frameMs, long nowMs)
    {
        if (st.TimingSinceMs < 0) st.TimingSinceMs = nowMs;
        st.TimedFrames++;
        if (frameMs > st.MaxFrameMs) st.MaxFrameMs = frameMs;
        if (frameMs > TickPeriodMs) st.SlowFrames++;
        if (nowMs - st.TimingSinceMs < TimingLogMs) return;

        var prefix = $"[strimer-lighting-writer] controller {hub.Unit + 1}:";
        if (st.SlowFrames > 0)
            ServiceLog.Warn($"{prefix} {st.SlowFrames} of {st.TimedFrames} frame(s) took over {TickPeriodMs} ms, slowest {st.MaxFrameMs} ms");
        else
            ServiceLog.Debug($"{prefix} {st.TimedFrames} frame(s), slowest {st.MaxFrameMs} ms");
        st.TimingSinceMs = nowMs;
        st.TimedFrames = 0;
        st.SlowFrames = 0;
        st.MaxFrameMs = 0;
    }

    // Writes RGB values from src into dst as R,G,B. StrimerProtocol.WriteColorData
    // applies the R,B,G wire swap when the hub sends.
    private static void FillLedBuf(RgbColor[] src, byte[] dst, int count)
    {
        var n = Math.Min(src.Length, count);
        for (var i = 0; i < n; i++)
        {
            var c        = src[i];
            dst[i * 3]     = c.R;
            dst[i * 3 + 1] = c.G;
            dst[i * 3 + 2] = c.B;
        }
        // Zero remainder if src is shorter than the zone size.
        for (var i = n; i < count; i++)
        {
            dst[i * 3]     = 0;
            dst[i * 3 + 1] = 0;
            dst[i * 3 + 2] = 0;
        }
    }

    // Per zone the effect command goes first and its colors after, then one latch for the zones written.
    internal static void CommitFirmwareMode(StrimerHub hub, IReadOnlyList<StrimerZonePlan> plan)
    {
        var mask = 0;
        foreach (var z in plan)
        {
            hub.SendEffectCommit(z.Zone, z.Mode.EffectByte, z.Speed, z.Direction, z.Brightness);
            if (z.Colors.Length > 0) hub.SendColorData(z.Zone, z.Colors);
            mask |= 1 << z.Zone;
        }
        hub.SendApplyLatchMask(mask);
    }

    internal static byte ComputeBrightnessByte(int brightness, MasterLevel globalBrightness)
    {
        if (globalBrightness.Level <= 0f) return StrimerLightingModes.BrightnessCodes[0];
        var idx = (int)Math.Round(globalBrightness.CombineSteps(brightness, 4.0));
        return StrimerLightingModes.BrightnessCodes[Math.Clamp(idx, 0, 4)];
    }

    private static int ComputeFirmwareSig(IReadOnlyList<StrimerZonePlan> plan)
    {
        var hc = new HashCode();
        foreach (var z in plan)
        {
            hc.Add(z.Zone);
            hc.Add(z.Mode.EffectByte);
            hc.Add(z.Speed);
            hc.Add(z.Direction);
            hc.Add(z.Brightness);
            foreach (var b in z.Colors) hc.Add(b);
        }
        return hc.ToHashCode();
    }
}
