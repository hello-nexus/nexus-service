using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

/// <summary>
/// Drives the HydroShift II ring: a ring effect, or the Lighting page. The ring plays an
/// uploaded loop on its own clock, which the USB link cannot read, so a Lighting page effect
/// that can be rendered ahead is captured as one seamless loop (its repeat, or a crossfaded
/// seam) and uploaded once; anything else streams as rate-limited single frames.
/// </summary>
public sealed class HydroShift2LightingFrameWriter : BackgroundService
{
    private const int TickMs = 100;

    /// <summary>Loop frame interval in ring clock ticks.</summary>
    internal const int LoopIntervalTicks = 80;
    private const double LoopFrameMs = LoopIntervalTicks * HydroShift2Protocol.RingTickMs;
    /// <summary>Longest loop: past this an effect that never repeats gets a crossfaded seam.</summary>
    internal const int LoopMaxFrames = 160;
    /// <summary>Frames compared to find where an effect repeats, also the crossfade length.</summary>
    internal const int LoopMatchFrames = 12;
    private const int LoopMinFrames = 8;
    /// <summary>Mean per-channel difference, on the engine's raw colours, under which two stretches of frames count as the same.</summary>
    private const double LoopMatchTolerance = 3.0;
    /// <summary>A repeat is a period only if the frames half that length away differ this many times more, which rules out slow drift.</summary>
    private const double LoopHalfPeriodContrast = 4.0;
    /// <summary>Master brightness steps a loop is rendered at, so a brightness schedule re-renders at most once per step rather than once a minute; finer below a tenth, where a coarse step would round a dim ring to off.</summary>
    private const double LoopBrightnessSteps = 20;
    private const double LoopDimBrightnessSteps = 100;
    /// <summary>The ring applies an upload a few hundred ms after the request, so rendering starts past that.</summary>
    private const int LoopLeadMs = 300;
    private const long LoopPreviewWarnIntervalMs = 60_000;

    /// <summary>A render-ahead starts only once the loop context has held this long, so a burst of edits uploads its final state once.</summary>
    internal const int LoopSettleMs = 600;

    private readonly LightingEngine _engine;
    private readonly HydroShift2Aio _aio;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly FeatureGates _gates;
    private readonly byte[] _ring = new byte[HydroShift2Protocol.RingLedCount * 3];
    private string? _effectSignature;
    private AheadRequest? _loopRequest;
    private string? _loopRequestContext;
    private string? _loopContext;
    private string? _settlingContext;
    private long _settlingSince;

    public HydroShift2LightingFrameWriter(
        LightingEngine engine, HydroShift2Aio aio, IConfigStore store, Np50IdentifyTracker identify, FeatureGates? gates = null)
    {
        _engine = engine;
        _aio = aio;
        _store = store;
        _identify = identify;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] lighting tick failed: {ex.Message}");
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Tick()
    {
        if (!_gates.Lighting || !_aio.IsAvailable)
        {
            _effectSignature = null;
            DropLoop();
            return;
        }
        var settings = _store.Load();
        var id = HydroShift2LightingDeviceProvider.RingZoneId;
        // Uncontrolled: stop writing so the ring keeps whatever it last showed.
        if (settings.Devices.UncontrolledLightingDevices.Contains(id))
        {
            _effectSignature = null;
            DropLoop();
            return;
        }
        // Ring uploads are rate-limited, so identify holds solid white rather than flashing.
        if (_identify.TryGetActive(id, DateTime.UtcNow.Ticks, out _))
        {
            _effectSignature = null;
            DropLoop();
            Array.Fill(_ring, (byte)255);
            _engine.Live.ReportSolid(id, 255, 255, 255, _ring.Length / 3);
            _aio.SetRing(_ring);
            return;
        }
        var ls = settings.Devices.HydroShift2Lighting;
        if (ls.Mode != HydroShift2LightingSettings.CanvasMode)
        {
            DropLoop();
            TickEffect(settings, ls, id);
            return;
        }
        _effectSignature = null;

        var ids = new[] { id };
        if (settings.Devices.DisabledLightingDevices.Contains(id) || !RollsAhead(_engine, ids))
        {
            DropLoop();
            TickLive(settings, id);
            return;
        }
        TickLoop(settings, id, ids);
    }

    /// <summary>A media clip rarely repeats on the ring's loop grid, so a ring that follows a media global streams it live instead of looping a fitted excerpt.</summary>
    internal static bool RollsAhead(LightingEngine engine, string[] ids) =>
        (engine.CurrentEffect is not Engine.Effects.MediaFramesEffect || !engine.NeedsGlobal(ids)) && engine.CanRenderAhead(ids);

    private void TickLive(NexusSettings settings, string id)
    {
        DeviceFrame? frame = null;
        foreach (var candidate in _engine.Devices)
        {
            if (candidate.Id == id) { frame = candidate; break; }
        }
        if (frame is null)
        {
            return;
        }
        Array.Clear(_ring);
        if (!settings.Devices.DisabledLightingDevices.Contains(id))
        {
            ToRing(settings, id, frame.LedBytes, _ring);
            if (_engine.Live.Enabled)
            {
                settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
                _engine.Live.Report(id, frame.LedBytes, _ring.Length / 3,
                    MasterBrightness.Resolve(settings).Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0), DeviceColorAdjust.For(pref), LiveScale.Adjust);
            }
        }
        else if (_engine.Live.Enabled)
        {
            _engine.Live.ReportSolid(id, 0, 0, 0, _ring.Length / 3);
        }
        _aio.SetRing(_ring);
    }

    /// <summary>Renders the effect ahead once per change of effect, layout or colour settings, and uploads it as a loop.</summary>
    private void TickLoop(NexusSettings settings, string id, string[] ids)
    {
        ReportLoop(id);
        var context = LoopContext(settings, id);
        if (_loopRequest is { } request)
        {
            if (!request.Done.IsSet)
            {
                return;
            }
            _loopRequest = null;
            if (request.Frames is null || _loopRequestContext != context)
            {
                return;
            }
            var raw = new List<byte[]>(request.Frames.Length);
            foreach (var rendered in request.Frames)
            {
                var ring = Array.Find(rendered, d => d.Id == id);
                if (ring is null)
                {
                    // The ring left the engine's device list mid-render; the next tick asks again.
                    return;
                }
                raw.Add(ring.LedBytes.ToArray());
            }
            var built = BuildLoop(settings, id, raw, LoopMasterBrightness(settings));
            ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: {built.Count} frames from {raw.Count} rendered");
            var queued = _aio.SetRingAnimation(built.Upload, built.Count, built.Interval);
            var hadLoop = _loopLive is not null;
            _loopLive = built.Driven;
            _loopLivePlain = built.Plain;
            _loopLiveCount = built.Count;
            _loopLiveFrameMs = built.Interval * HydroShift2Protocol.RingTickMs;
            _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
            _loopContext = context;
            return;
        }
        if (_loopContext == context)
        {
            _settlingContext = null;
            return;
        }
        if (!HasSettled(ref _settlingContext, ref _settlingSince, context, Environment.TickCount64))
        {
            return;
        }
        // A render requested before the engine lists the ring would come back without it.
        if (Array.Find(_engine.Devices, d => d.Id == id) is null)
        {
            return;
        }
        // The engine renders against Unix-epoch milliseconds.
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + LoopLeadMs;
        var ticks = new long[LoopMatchFrames + LoopMaxFrames];
        for (int k = 0; k < ticks.Length; k++)
        {
            ticks[k] = start + (long)(k * LoopFrameMs);
        }
        _loopRequest = _engine.RequestAhead(ids, ticks);
        _loopRequestContext = context;
    }

    /// <summary>True once <paramref name="context"/> has been seen unchanged for <see cref="LoopSettleMs"/>; any change restarts the wait.</summary>
    internal static bool HasSettled(ref string? pending, ref long since, string context, long now)
    {
        if (pending != context)
        {
            pending = context;
            since = now;
            return false;
        }
        return now - since >= LoopSettleMs;
    }

    /// <summary>An identical upload is not re-sent, so the loop already running keeps its phase; a new loop starts now.</summary>
    internal static long LoopPhaseStart(bool queued, bool hadLoop, long current, long now) => queued || !hadLoop ? now : current;

    private byte[]? _loopLive;
    private byte[]? _loopLivePlain;
    private int _loopLiveCount;
    private double _loopLiveFrameMs;
    private long _loopLiveStartMs;

    /// <summary>Fits the rendered frames into an upload, plus the preview copies indexed by playback time: what the ring plays before the channel swap, and the same without brightness, decimated exactly as the upload.</summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) BuildLoop(
        NexusSettings settings, string id, IReadOnlyList<byte[]> source, MasterLevel master)
    {
        var frames = new List<byte[]>(source.Count);
        var plainFrames = new List<byte[]>(source.Count);
        foreach (var raw in source)
        {
            var bytes = new byte[HydroShift2Protocol.RingLedCount * 3];
            ToRing(settings, id, raw, bytes, master);
            frames.Add(bytes);
            var plainBytes = new byte[bytes.Length];
            ToRing(settings, id, raw, plainBytes, master, false);
            plainFrames.Add(plainBytes);
        }
        var (packed, count) = FitLoop(source, frames);
        // The plain copy is never uploaded; it follows the driven loop's decimation frame for frame.
        byte[]? plainUpload = FitLoop(source, plainFrames).Frames;
        var (upload, uploadCount, interval) = FitUpload(packed, count, LoopIntervalTicks, ref plainUpload);
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        var driven = (byte[])upload.Clone();
        Unorder(pref?.ColorOrder, driven);
        // A follower that did not survive decimation leaves the preview on the driven bytes.
        var plain = plainUpload is null ? driven : (byte[])plainUpload.Clone();
        if (plainUpload is not null)
        {
            Unorder(pref?.ColorOrder, plain);
        }
        return (upload, uploadCount, interval, driven, plain);
    }

    private long _loopPreviewWarnedMs = long.MinValue;

    // The ring loops the uploaded frames from the upload on; the phase is the upload time, since the unit does not report where it is in the loop.
    private void ReportLoop(string id)
    {
        if (_loopLive is not { } frames || !_engine.Live.Enabled)
        {
            return;
        }
        try
        {
            ReportLoopFrame(_engine.Live, id, frames, _loopLivePlain, _loopLiveCount, _loopLiveFrameMs, Environment.TickCount64 - _loopLiveStartMs);
        }
        catch (Exception ex)
        {
            // The dashboard preview must never abort the tick that drives the ring; its warning is throttled.
            var now = Environment.TickCount64;
            if (_loopPreviewWarnedMs == long.MinValue || now - _loopPreviewWarnedMs >= LoopPreviewWarnIntervalMs)
            {
                _loopPreviewWarnedMs = now;
                ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] loop preview failed: {ex.Message}");
            }
        }
    }

    internal static void ReportLoopFrame(LiveLedSink live, string id, byte[] frames, byte[]? plainFrames, int count, double frameMs, long elapsedMs)
    {
        var size = frames.Length / count;
        var index = count <= 1 ? 0 : (int)(elapsedMs / frameMs % count);
        var driven = frames.AsSpan(index * size, size);
        if (plainFrames is not null && plainFrames.Length == frames.Length)
        {
            live.ReportPair(id, driven, plainFrames.AsSpan(index * size, size), size / 3);
        }
        else
        {
            live.Report(id, driven, size / 3, 1.0, DeviceColorAdjust.Identity, LiveScale.Direct);
        }
    }

    /// <summary>Undoes <see cref="DeviceColorAdjust.ReorderChannels"/> for <paramref name="order"/> on packed RGB.</summary>
    internal static void Unorder(string? order, Span<byte> rgb)
    {
        byte a = 0, b = 1, c = 2;
        DeviceColorAdjust.ReorderChannels(order, ref a, ref b, ref c);
        Span<byte> original = stackalloc byte[3];
        for (var i = 0; i + 2 < rgb.Length; i += 3)
        {
            original[a] = rgb[i];
            original[b] = rgb[i + 1];
            original[c] = rgb[i + 2];
            original.CopyTo(rgb.Slice(i, 3));
        }
    }

    private void DropLoop()
    {
        _loopLive = null;
        _loopLivePlain = null;
        _settlingContext = null;
        _loopRequest?.Abandon();
        _loopRequest = null;
        _loopContext = null;
    }

    /// <summary>What a rendered loop depends on beyond the effect's own parameters, whose changes pause render-ahead and so restart it.</summary>
    private string LoopContext(NexusSettings settings, string id)
    {
        var hc = new HashCode();
        hc.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_engine.CurrentEffect));
        hc.Add(LoopMasterBrightness(settings));
        // The LED map (editor save, mapping, import). Hashed by value: bridge rebuilds hand the
        // frame fresh arrays even when nothing in them changed.
        if (Array.Find(_engine.Devices, d => d.Id == id) is { } live)
        {
            foreach (var u in live.LedU ?? Array.Empty<float>()) hc.Add(u);
            foreach (var v in live.LedV ?? Array.Empty<float>()) hc.Add(v);
            foreach (var off in live.LedDisabled ?? Array.Empty<bool>()) hc.Add(off);
        }
        if (settings.Lighting.DeviceLayouts.TryGetValue(id, out var layout))
        {
            hc.Add(layout.X);
            hc.Add(layout.Y);
            hc.Add(layout.W);
            hc.Add(layout.H);
            hc.Add(layout.Rotation);
        }
        if (settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref))
        {
            hc.Add(pref.Brightness);
            hc.Add(pref.AdjustRed);
            hc.Add(pref.AdjustGreen);
            hc.Add(pref.AdjustBlue);
            hc.Add(pref.AdjustTemperature);
            hc.Add(pref.AdjustSaturation);
            hc.Add(pref.ColorOrder);
        }
        if (_engine.LedColorLocks?.TryGet(id, out var locks) == true)
        {
            foreach (var led in locks)
            {
                hc.Add(led);
            }
        }
        return hc.ToHashCode().ToString(CultureInfo.InvariantCulture);
    }

    private static MasterLevel LoopMasterBrightness(NexusSettings settings)
    {
        var resolved = MasterBrightness.Resolve(settings);
        var master = resolved.Level;
        if (master <= 0)
        {
            return resolved with { Level = 0 };
        }
        var steps = master < 0.1 ? LoopDimBrightnessSteps : LoopBrightnessSteps;
        return resolved with { Level = (float)(Math.Max(1, Math.Round(master * steps)) / steps) };
    }

    private static void ToRing(NexusSettings settings, string id, ReadOnlySpan<byte> src, byte[] ring) =>
        ToRing(settings, id, src, ring, MasterBrightness.Resolve(settings));

    private static void ToRing(NexusSettings settings, string id, ReadOnlySpan<byte> src, byte[] ring, MasterLevel master, bool dimmed = true)
    {
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        var level = master.Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0);
        var brightness = dimmed ? level : level > 0.0 ? 1.0 : 0.0;
        var adjust = DeviceColorAdjust.For(pref);
        for (int i = 0; i + 2 < ring.Length && i + 2 < src.Length; i += 3)
        {
            adjust.Apply(src[i], src[i + 1], src[i + 2], brightness, out ring[i], out ring[i + 1], out ring[i + 2]);
        }
    }

    /// <summary>
    /// Turns frames rendered at the loop interval into a seamless loop of <paramref name="output"/>
    /// frames, judged on the engine's raw <paramref name="source"/> colours. The first
    /// <see cref="LoopMatchFrames"/> are a pre-roll; the loop is the shortest period after it,
    /// or, for an effect without one, everything after the pre-roll with its last frames
    /// crossfaded into the pre-roll so the wrap is continuous.
    /// </summary>
    internal static (byte[] Frames, int Count) FitLoop(IReadOnlyList<byte[]> source, IReadOnlyList<byte[]> output)
    {
        const int pre = LoopMatchFrames;
        var body = output.Count - pre;
        if (body < LoopMatchFrames + LoopMinFrames)
        {
            return (Pack(output, 0, output.Count), output.Count);
        }
        var diff = new double[body - LoopMatchFrames + 1];
        var largest = 0.0;
        for (int length = LoopMinFrames / 2; length < diff.Length; length++)
        {
            diff[length] = MeanDifference(source, pre, pre + length, LoopMatchFrames);
            largest = Math.Max(largest, diff[length]);
        }
        var still = largest <= LoopMatchTolerance;
        for (int length = LoopMinFrames; length < diff.Length; length++)
        {
            if (diff[length] <= LoopMatchTolerance
                && (still || diff[length / 2] >= LoopHalfPeriodContrast * Math.Max(diff[length], 1.0)))
            {
                return (Pack(output, pre, length), length);
            }
        }
        var faded = new List<byte[]>(body);
        for (int i = 0; i < body; i++)
        {
            faded.Add(output[pre + i]);
        }
        for (int i = 0; i < LoopMatchFrames; i++)
        {
            // The tail eases into the pre-roll, which runs straight on into the loop's first frame.
            var alpha = (i + 1) / (double)(LoopMatchFrames + 1);
            var tail = faded[body - LoopMatchFrames + i];
            var blended = new byte[tail.Length];
            for (int c = 0; c < tail.Length; c++)
            {
                blended[c] = (byte)Math.Round((tail[c] * (1 - alpha)) + (output[i][c] * alpha));
            }
            faded[body - LoopMatchFrames + i] = blended;
        }
        return (Pack(faded, 0, body), body);
    }

    internal static (byte[] Frames, int Count) FitLoop(IReadOnlyList<byte[]> frames) => FitLoop(frames, frames);

    /// <summary>Halves the frame rate of a loop whose upload would not fit the ring's decompressor, keeping its length in time.</summary>
    internal static (byte[] Frames, int Count, byte IntervalTicks) FitUpload(byte[] frames, int count, int intervalTicks)
    {
        byte[]? none = null;
        return FitUpload(frames, count, intervalTicks, ref none);
    }

    /// <summary>As above, also decimating <paramref name="follower"/> (same frame size and count, never compressed) with the same stride and halving.</summary>
    internal static (byte[] Frames, int Count, byte IntervalTicks) FitUpload(byte[] frames, int count, int intervalTicks, ref byte[]? follower)
    {
        var size = frames.Length / count;
        // A follower that does not line up with the frames is dropped before any copy, so it can never throw here.
        if (follower is not null && follower.Length != frames.Length)
        {
            follower = null;
        }
        while (true)
        {
            try
            {
                TinyUz.Compress(frames);
                return (frames, count, (byte)intervalTicks);
            }
            catch (InvalidOperationException) when (count > 1)
            {
                var halved = (count + 1) / 2;
                var next = new byte[halved * size];
                var nextFollower = follower is null ? null : new byte[halved * size];
                // Past the longest interval a tick byte holds, the loop is cut short instead.
                var stride = intervalTicks * 2 <= byte.MaxValue ? 2 : 1;
                for (int k = 0; k < halved; k++)
                {
                    Array.Copy(frames, k * stride * size, next, k * size, size);
                    if (follower is not null && nextFollower is not null)
                    {
                        Array.Copy(follower, k * stride * size, nextFollower, k * size, size);
                    }
                }
                frames = next;
                follower = nextFollower;
                count = halved;
                intervalTicks *= stride;
            }
        }
    }

    private static double MeanDifference(IReadOnlyList<byte[]> frames, int a, int b, int count)
    {
        long sum = 0;
        long n = 0;
        for (int k = 0; k < count; k++)
        {
            var x = frames[a + k];
            var y = frames[b + k];
            for (int c = 0; c < x.Length; c++)
            {
                sum += Math.Abs(x[c] - y[c]);
                n++;
            }
        }
        return n == 0 ? double.MaxValue : sum / (double)n;
    }

    private static byte[] Pack(IReadOnlyList<byte[]> frames, int first, int count)
    {
        var size = frames[first].Length;
        var packed = new byte[count * size];
        for (int k = 0; k < count; k++)
        {
            frames[first + k].CopyTo(packed, k * size);
        }
        return packed;
    }

    /// <summary>Renders the chosen ring effect once per settings change; the pump head then loops it without further uploads.</summary>
    private void TickEffect(NexusSettings settings, HydroShift2LightingSettings ls, string id)
    {
        var mode = settings.Devices.DisabledLightingDevices.Contains(id) ? HydroShift2RingEffects.Off : ls.Mode;
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        // The card and master brightness (and the blackouts that zero it) cap the effect's own
        // level, rounded up so a dim setting dims the ring rather than switching it off.
        var cap = MasterBrightness.Resolve(settings).Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0);
        var level = Math.Min(ls.Brightness, (int)Math.Ceiling(cap * HydroShift2RingEffects.MaxLevel));
        var signature = $"{mode}|{level}|{ls.Speed}|{ls.Direction}|{string.Join(',', ls.Colors)}|{pref?.ColorOrder}";
        if (signature == _effectSignature)
        {
            return;
        }
        _effectSignature = signature;

        var colors = new List<(byte R, byte G, byte B)>(ls.Colors.Count);
        foreach (var hex in ls.Colors)
        {
            if (hex.Length == 7 && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, null, out var rgb))
            {
                colors.Add(((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            }
        }
        var (frames, interval) = HydroShift2RingEffects.Render(mode, colors, level, ls.Speed, ls.Direction == 1);
        var packed = new byte[frames.Count * _ring.Length];
        for (int f = 0; f < frames.Count; f++)
        {
            frames[f].CopyTo(packed, f * _ring.Length);
        }
        // Permute the rendered output so generated colors (rainbow, twinkle, the
        // default palette) follow the order too; the renderer is channel-symmetric.
        if (DeviceColorAdjust.NormalizeOrder(pref?.ColorOrder) is not (null or "RGB"))
        {
            for (var i = 0; i + 2 < packed.Length; i += 3)
            {
                DeviceColorAdjust.ReorderChannels(pref!.ColorOrder, ref packed[i], ref packed[i + 1], ref packed[i + 2]);
            }
        }
        _aio.SetRingAnimation(packed, frames.Count, interval);
    }
}
