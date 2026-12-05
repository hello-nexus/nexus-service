using System;
using System.Collections.Generic;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

/// <summary>Per-zone driven and plain bytes of one rolling window, so the dashboard shows the frame the chain plays.</summary>
internal sealed class Slv3RollingLoop
{
    public string[] Ids = Array.Empty<string>();
    public int[] Leds = Array.Empty<int>();
    public int[] Offsets = Array.Empty<int>();
    public int Count;
    public int FrameBytes;
    public int Frames;
    public long First;
    public int Divisor = 1;
    public byte[] Driven = Array.Empty<byte>();
    public byte[] Plain = Array.Empty<byte>();
    // LEDs the engine frame actually held, per frame and zone, as the live path reports them.
    public int[] Valid = Array.Empty<int>();

    // Sizes the loop for these zones and frame count, reusing the buffers when they already fit.
    public void Begin(IReadOnlyList<ResolvedZone> zones, DeviceFrame[] firstFrame, int frames)
    {
        if (Ids.Length < zones.Count)
        {
            Ids = new string[zones.Count];
            Leds = new int[zones.Count];
            Offsets = new int[zones.Count];
        }
        Count = 0;
        var bytes = 0;
        foreach (var zone in zones)
        {
            if (Array.IndexOf(Ids, zone.Id, 0, Count) >= 0 || FrameOf(firstFrame, zone.Id) is null)
            {
                continue;
            }
            var leds = 0;
            foreach (var slice in zone.Slices)
            {
                leds += slice.Count;
            }
            Ids[Count] = zone.Id;
            Leds[Count] = leds;
            Offsets[Count] = bytes;
            bytes += leds * 3;
            Count++;
        }
        FrameBytes = bytes;
        Frames = frames;
        if (Valid.Length < frames * Count)
        {
            Valid = new int[frames * Count];
        }
        if (Driven.Length < frames * bytes)
        {
            Driven = new byte[frames * bytes];
            Plain = new byte[frames * bytes];
        }
    }

    // Applies the same brightness and trim the window's wire bytes carry, as the live path does for its dashboard copy.
    public void FillFrame(
        int k, DeviceFrame[] frames, IReadOnlyList<string> disabled, IReadOnlyList<string> uncontrolled,
        IReadOnlyDictionary<string, LightingDevicePreference> prefs, MasterLevel globalBrightness)
    {
        for (var i = 0; i < Count; i++)
        {
            var at = k * FrameBytes + Offsets[i];
            var driven = Driven.AsSpan(at, Leds[i] * 3);
            var plain = Plain.AsSpan(at, Leds[i] * 3);
            driven.Clear();
            plain.Clear();
            var frame = FrameOf(frames, Ids[i]);
            Valid[k * Count + i] = 0;
            if (frame is null)
            {
                continue;
            }
            var mul = SegmentFrameComposer.ComputeBrightnessMul(Ids[i], disabled, uncontrolled, prefs, globalBrightness, out var adjust);
            var src = frame.LedBytes;
            var count = Math.Min(Leds[i], src.Length / 3);
            Valid[k * Count + i] = count;
            LiveLedSink.Compute(driven, src, count, mul, adjust);
            LiveLedSink.Compute(plain, src, count, mul > 0.0 ? 1.0 : 0.0, adjust);
        }
    }

    private static DeviceFrame? FrameOf(DeviceFrame[] frames, string id)
    {
        for (var i = 0; i < frames.Length; i++)
        {
            if (frames[i].Id == id)
            {
                return frames[i];
            }
        }
        return null;
    }

    /// <summary>The window frame the device shows at absolute frame <paramref name="current"/>, as the reduced loop plays it.</summary>
    public int FrameFor(long current)
    {
        var d = Divisor;
        var count = Frames / d;
        var firstGroup = (First + d - 1) / d;
        var rel = (((current / d) - firstGroup) % count + count) % count;
        return (int)Math.Clamp((firstGroup + rel) * d + (d - 1) / 2 - First, 0, Frames - 1);
    }

    public void Report(LiveLedSink live, long current)
    {
        var k = FrameFor(current);
        for (var i = 0; i < Count; i++)
        {
            var at = k * FrameBytes + Offsets[i];
            live.ReportPair(Ids[i], Driven.AsSpan(at, Leds[i] * 3), Plain.AsSpan(at, Leds[i] * 3), Valid[k * Count + i]);
        }
    }
}
