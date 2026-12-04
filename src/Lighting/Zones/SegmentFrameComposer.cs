using System;
using System.Collections.Generic;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Zones;

/// <summary>
/// Generic per-segment composition for first-party frame writers: each tick,
/// every zone frame of a device copies its slices into per-segment color
/// buffers (applying the zone card's power / brightness / identify state),
/// and the writer pushes the segment buffers to the hardware. With the
/// default partition this reproduces the legacy one-frame-per-segment writer
/// byte for byte; with custom partitions it composes spanning and partial
/// zones into the same hardware buffers.
/// </summary>
public static class SegmentFrameComposer
{
    private const int IdentifyFlashHalfPeriodMs = 250;

    /// <summary>
    /// Compose all zone frames of <paramref name="structure"/> into
    /// <paramref name="segmentBuffers"/> (one buffer per segment, sized via
    /// <see cref="EnsureBuffers"/>). Returns per-segment flags telling the
    /// writer which hardware surfaces actually had a live zone frame.
    /// </summary>
    public static bool[] Compose(
        DeviceStructure structure,
        IReadOnlyList<ResolvedZone> zones,
        IReadOnlyList<DeviceFrame> frames,
        IReadOnlyList<string> disabled,
        IReadOnlyList<string> uncontrolled,
        IReadOnlyDictionary<string, LightingDevicePreference> prefs,
        MasterLevel globalBrightness,
        double masterMul,
        long nowTicks,
        Np50IdentifyTracker? identify,
        RgbColor[][] segmentBuffers,
        LiveLedSink? live = null,
        bool segmentGated = false,
        bool stageLive = false,
        int? zoneBrightness = null)
    {
        var touched = new bool[structure.Segments.Count];
        for (var s = 0; s < segmentBuffers.Length; s++)
        {
            Array.Clear(segmentBuffers[s], 0, segmentBuffers[s].Length);
        }

        foreach (var zone in zones)
        {
            DeviceFrame? frame = null;
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i].Id == zone.Id)
                { frame = frames[i]; break; }
            }
            if (frame is null)
            {
                continue;
            }

            // masterMul scales the joined level; zoneBrightness replaces the stored per-zone level for a
            // device whose zones share one level carried by masterMul (the keeb), so it is applied once.
            var mul = ComputeBrightnessMul(zone.Id, disabled, uncontrolled, prefs, globalBrightness, out var adjust, zoneBrightness) * masterMul;
            var identifying = false;
            var identifyOn = false;
            long startTicks = 0;
            if (identify is not null && identify.TryGetActive(zone.Id, nowTicks, out startTicks))
            {
                identifying = true;
                var elapsedMs = (nowTicks - startTicks) / TimeSpan.TicksPerMillisecond;
                identifyOn = (elapsedMs / IdentifyFlashHalfPeriodMs) % 2 == 0;
            }

            var src = frame.LedBytes;
            if (live is { Enabled: true })
            {
                var zoneLeds = 0;
                foreach (var slice in zone.Slices)
                {
                    zoneLeds += slice.Count;
                }
                if (segmentGated && SegmentsHandedBack(zone, zones, uncontrolled))
                {
                    // The writer skips a fully uncontrolled segment, so nothing per-LED is sent for it.
                    live.ReportNone(zone.Id);
                }
                else if (stageLive)
                {
                    live.Stage(zone.Id, src, zoneLeds, mul, adjust, identifying, startTicks, nowTicks, IdentifyFlashHalfPeriodMs);
                }
                else
                {
                    live.Report(zone.Id, src, zoneLeds, mul, adjust, identifying, startTicks, nowTicks, IdentifyFlashHalfPeriodMs);
                }
            }
            var zoneLocal = 0;
            foreach (var slice in zone.Slices)
            {
                if (slice.Segment < 0 || slice.Segment >= segmentBuffers.Length)
                {
                    zoneLocal += slice.Count;
                    continue;
                }
                var buf = segmentBuffers[slice.Segment];
                var count = Math.Min(slice.Count, Math.Max(0, buf.Length - slice.Start));
                if (identifying)
                {
                    var c = identifyOn ? new RgbColor(255, 255, 255) : default;
                    for (var i = 0; i < count; i++)
                    {
                        buf[slice.Start + i] = c;
                    }
                }
                else if (!adjust.IsIdentity)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var off = (zoneLocal + i) * 3;
                        if (off + 2 >= src.Length || mul <= 0.0)
                        {
                            buf[slice.Start + i] = default;
                            continue;
                        }
                        adjust.Apply(src[off], src[off + 1], src[off + 2], mul, out var ar, out var ag, out var ab);
                        buf[slice.Start + i] = new RgbColor(ar, ag, ab);
                    }
                }
                else
                {
                    for (var i = 0; i < count; i++)
                    {
                        var off = (zoneLocal + i) * 3;
                        if (off + 2 >= src.Length || mul <= 0.0)
                        {
                            buf[slice.Start + i] = default;
                        }
                        else if (mul >= 0.999)
                        {
                            buf[slice.Start + i] = new RgbColor(src[off], src[off + 1], src[off + 2]);
                        }
                        else
                        {
                            buf[slice.Start + i] = new RgbColor(
                                (byte)(src[off] * mul), (byte)(src[off + 1] * mul), (byte)(src[off + 2] * mul));
                        }
                    }
                }
                touched[slice.Segment] = true;
                zoneLocal += slice.Count;
            }
        }
        return touched;
    }

    private static bool SegmentsHandedBack(ResolvedZone zone, IReadOnlyList<ResolvedZone> zones, IReadOnlyList<string> uncontrolled)
    {
        if (zone.Slices.Count == 0)
        {
            return false;
        }
        foreach (var slice in zone.Slices)
        {
            if (!ZoneResolution.IsSegmentFullyUncontrolled(zones, slice.Segment, uncontrolled))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Allocate / resize one color buffer per segment, sized to the hardware-reported counts.</summary>
    public static void EnsureBuffers(DeviceStructure structure, ref RgbColor[][] buffers)
    {
        if (buffers.Length != structure.Segments.Count)
        {
            buffers = new RgbColor[structure.Segments.Count][];
        }
        for (var s = 0; s < buffers.Length; s++)
        {
            var size = Math.Max(0, structure.Segments[s].FrameLedCount);
            if (buffers[s] is null || buffers[s].Length != size)
            {
                buffers[s] = new RgbColor[size];
            }
        }
    }

    /// <summary>Combined off-switch + per-card brightness joined to the master level
    /// by <see cref="MasterLevel.Combine"/>: capped by it, or multiplied by it when the
    /// master scales devices.
    /// An uncontrolled zone renders black too - the shared hardware transport means
    /// only the whole physical device can be handed back to firmware, so a
    /// zone-level uncontrolled flag on a device with controlled siblings just blacks it.</summary>
    public static double ComputeBrightnessMul(string id,
        IReadOnlyList<string> disabled,
        IReadOnlyList<string> uncontrolled,
        IReadOnlyDictionary<string, LightingDevicePreference> prefs,
        MasterLevel globalBrightness,
        out DeviceColorAdjust adjust,
        int? zoneBrightness = null)
    {
        adjust = DeviceColorAdjust.Identity;
        for (var i = 0; i < disabled.Count; i++)
        {
            if (disabled[i] == id)
            {
                return 0.0;
            }
        }
        for (var i = 0; i < uncontrolled.Count; i++)
        {
            if (uncontrolled[i] == id)
            {
                return 0.0;
            }
        }
        int devBrightness;
        // One lookup feeds both the brightness and the colour trim.
        try
        {
            if (prefs.TryGetValue(id, out var pref) && pref is not null)
            {
                devBrightness = zoneBrightness ?? pref.Brightness;
                adjust = DeviceColorAdjust.For(pref);
            }
            else
            {
                devBrightness = zoneBrightness ?? 100;
            }
        }
        catch (InvalidOperationException) { devBrightness = zoneBrightness ?? 100; }
        return globalBrightness.Combine(Math.Clamp(devBrightness, 0, 100) / 100.0);
    }
}
