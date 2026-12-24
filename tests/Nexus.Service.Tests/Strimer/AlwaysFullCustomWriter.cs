using System;
using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Strimer;
using Nexus.Service.Persistence;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Tests.Strimer;

/// <summary>The custom-mode frame writer as it was before change detection: every tick writes every driven zone's color/commit pair, then the latch.</summary>
internal sealed class AlwaysFullCustomWriter
{
    private readonly InMemoryConfigStore _store;
    private readonly StrimerHub _hub;
    private readonly StrimerLightingDeviceProvider _provider;
    private readonly Np50IdentifyTracker _identify = new();
    private readonly LightingEngine _engine = new();
    private readonly byte[] _ledBuf = new byte[StrimerProtocol.MaxLedsPerZone * 3];
    private RgbColor[][] _atxSegBuf = Array.Empty<RgbColor[]>();
    private RgbColor[][] _gpuSegBuf = Array.Empty<RgbColor[]>();

    public AlwaysFullCustomWriter(InMemoryConfigStore store, StrimerHub hub)
    {
        _store = store;
        _hub = hub;
        _provider = new StrimerLightingDeviceProvider(new StrimerUnits(hub), store, _identify);
    }

    public void Tick(DeviceFrame[] devices)
    {
        var settings = _store.Load();
        var globalBrightness = new MasterLevel(1f, false);
        var hub = _hub;
        var ls           = settings.Devices.StrimerLighting;
        var speedByte    = StrimerLightingModes.SpeedCodes[Math.Clamp(ls.Speed, 0, 4)];
        var dirByte      = StrimerLightingModes.DirectionByte(ls.Direction);
        var brightnessByte = StrimerLightingFrameWriter.ComputeBrightnessByte(ls.Brightness, globalBrightness);

        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var prefs    = settings.Devices.LightingDevicePrefs;
        var nowTicks = DateTime.UtcNow.Ticks;

        var structures = _provider.BuildStructures(hub);

        var atxStructure = structures[0];
        var atxZones     = ZoneResolution.Resolve(atxStructure, settings);
        SegmentFrameComposer.EnsureBuffers(atxStructure, ref _atxSegBuf);
        SegmentFrameComposer.Compose(
            atxStructure, atxZones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _atxSegBuf, _engine.Live, segmentGated: true);
        for (var s = 0; s < StrimerProtocol.AtxZoneCount; s++)
        {
            if (uncontrolled.Count > 0 && uncontrolled.Contains($"{hub.IdPrefix}atx:z{s}")) continue;
            var zone = StrimerProtocol.AtxZone(s);
            FillLedBuf(_atxSegBuf[s], StrimerProtocol.AtxLedsPerZone);
            hub.SendColorData(zone, _ledBuf.AsSpan(0, StrimerProtocol.AtxLedsPerZone * 3));
            hub.SendEffectCommit(zone, StrimerProtocol.ModeDirect, speedByte, dirByte, brightnessByte);
        }

        var gpuStructure = structures[1];
        var gpuZones     = ZoneResolution.Resolve(gpuStructure, settings);
        SegmentFrameComposer.EnsureBuffers(gpuStructure, ref _gpuSegBuf);
        SegmentFrameComposer.Compose(
            gpuStructure, gpuZones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _gpuSegBuf, _engine.Live, segmentGated: true);
        var gpuZoneCount = StrimerProtocol.NormalizeGpuZoneCount(settings.Devices.StrimerGpuZones);
        for (var s = 0; s < gpuZoneCount; s++)
        {
            if (uncontrolled.Count > 0 && uncontrolled.Contains($"{hub.IdPrefix}gpu:z{s}")) continue;
            var zone = StrimerProtocol.GpuZone(s);
            FillLedBuf(_gpuSegBuf[s], StrimerProtocol.GpuLedsPerZone);
            hub.SendColorData(zone, _ledBuf.AsSpan(0, StrimerProtocol.GpuLedsPerZone * 3));
            hub.SendEffectCommit(zone, StrimerProtocol.ModeDirect, speedByte, dirByte, brightnessByte);
        }

        hub.SendApplyLatch(gpuZoneCount);
    }

    private void FillLedBuf(RgbColor[] src, int count)
    {
        var n = Math.Min(src.Length, count);
        for (var i = 0; i < n; i++)
        {
            _ledBuf[i * 3]     = src[i].R;
            _ledBuf[i * 3 + 1] = src[i].G;
            _ledBuf[i * 3 + 2] = src[i].B;
        }
        Array.Clear(_ledBuf, n * 3, (count - n) * 3);
    }
}
