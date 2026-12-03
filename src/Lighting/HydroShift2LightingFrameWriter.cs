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
/// Drives the HydroShift II ring and its radiator fans: a ring effect, or the Lighting page.
/// L-Connect sends them as one loop upload (the ring's LEDs, then each fan slot's), so this
/// writer builds that one buffer and never uploads the blocks separately. The unit plays the
/// loop on its own clock, which the USB link cannot read, so a Lighting page effect that can be
/// rendered ahead is captured as one seamless loop (its repeat, or a crossfaded seam) and
/// uploaded once; anything else streams as rate-limited single frames.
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

    /// <summary>One zone's LEDs inside the upload: the ring first, then a block per fan slot that reports a speed.</summary>
    internal readonly record struct Block(string Id, int Offset, int Leds);

    /// <summary>One zone's rendered frames, from the engine's raw colors.</summary>
    internal readonly record struct LoopSource(string Id, int Offset, int Leds, IReadOnlyList<byte[]> Frames);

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

    /// <summary>The ring and every fan slot up to the highest that reports a speed, with the LED count of the upload that reaches them (the ring alone until a fan reports).</summary>
    private Block[] CurrentBlocks(out int total)
    {
        var highest = _aio.HighestFanSlot();
        var blocks = new List<Block>(1 + HydroShift2Protocol.FanSlots)
        {
            new(HydroShift2LightingDeviceProvider.RingZoneId, 0, HydroShift2Protocol.RingLedCount),
        };
        for (int slot = 0; slot <= highest; slot++)
        {
            if (_aio.FanPresent(slot))
            {
                blocks.Add(new Block(HydroShift2LightingDeviceProvider.FanZoneId(slot),
                    HydroShift2Protocol.RingLedCount + (HydroShift2Protocol.FanLedCount * slot), HydroShift2Protocol.FanLedCount));
            }
        }
        total = HydroShift2Protocol.UploadLedCount(highest);
        return blocks.ToArray();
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
        var blocks = CurrentBlocks(out var total);
        var id = HydroShift2LightingDeviceProvider.RingZoneId;
        // Uncontrolled: stop writing so the ring keeps whatever it last showed.
        if (settings.Devices.UncontrolledLightingDevices.Contains(id))
        {
            _effectSignature = null;
            DropLoop();
            return;
        }
        // Uploads are rate-limited, so identify holds solid white rather than flashing.
        var identifying = false;
        var identify = new byte[total * 3];
        foreach (var block in blocks)
        {
            if (_identify.TryGetActive(block.Id, DateTime.UtcNow.Ticks, out _))
            {
                identifying = true;
                identify.AsSpan(block.Offset * 3, block.Leds * 3).Fill(255);
                _engine.Live.ReportSolid(block.Id, 255, 255, 255, block.Leds);
            }
        }
        if (identifying)
        {
            _effectSignature = null;
            DropLoop();
            _aio.SetRing(identify);
            return;
        }
        var ls = settings.Devices.HydroShift2Lighting;
        if (ls.Mode != HydroShift2LightingSettings.CanvasMode)
        {
            DropLoop();
            TickEffect(settings, ls, blocks, total);
            return;
        }
        _effectSignature = null;

        var ids = new string[blocks.Length];
        var anyDisabled = false;
        for (int i = 0; i < blocks.Length; i++)
        {
            ids[i] = blocks[i].Id;
            anyDisabled |= settings.Devices.DisabledLightingDevices.Contains(ids[i]);
        }
        if (anyDisabled || !_engine.CanRenderAhead(ids))
        {
            DropLoop();
            TickLive(settings, blocks, total);
            return;
        }
        TickLoop(settings, blocks, total, ids);
    }

    private void TickLive(NexusSettings settings, Block[] blocks, int total)
    {
        var sources = new DeviceFrame[blocks.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            var id = blocks[i].Id;
            sources[i] = Array.Find(_engine.Devices, d => d.Id == id)!;
            // A block the engine does not list yet (a fan that just reported) waits for its frame, so the wider upload goes out once.
            if (sources[i] is null)
            {
                return;
            }
        }
        var upload = new byte[total * 3];
        for (int i = 0; i < blocks.Length; i++)
        {
            var (id, offset, leds) = blocks[i];
            var slice = upload.AsSpan(offset * 3, leds * 3);
            if (!settings.Devices.DisabledLightingDevices.Contains(id))
            {
                ToRing(settings, id, sources[i].LedBytes, slice);
                if (_engine.Live.Enabled)
                {
                    settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
                    _engine.Live.Report(id, sources[i].LedBytes, leds,
                        MasterBrightness.Resolve(settings).Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0), DeviceColorAdjust.For(pref), LiveScale.Adjust);
                }
            }
            else if (_engine.Live.Enabled)
            {
                _engine.Live.ReportSolid(id, 0, 0, 0, leds);
            }
        }
        _aio.SetRing(upload);
    }

    /// <summary>Renders the effect ahead once per change of effect, layout or colour settings, and uploads it as a loop.</summary>
    private void TickLoop(NexusSettings settings, Block[] blocks, int total, string[] ids)
    {
        ReportLoop(blocks);
        var context = LoopContext(settings, blocks);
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
            var raws = new List<byte[]>[blocks.Length];
            for (int b = 0; b < blocks.Length; b++)
            {
                raws[b] = new List<byte[]>(request.Frames.Length);
            }
            foreach (var rendered in request.Frames)
            {
                for (int b = 0; b < blocks.Length; b++)
                {
                    var id = blocks[b].Id;
                    var device = Array.Find(rendered, d => d.Id == id);
                    if (device is null)
                    {
                        // A zone left the engine's device list mid-render; the next tick asks again.
                        return;
                    }
                    raws[b].Add(device.LedBytes.ToArray());
                }
            }
            var loopSources = new LoopSource[blocks.Length];
            for (int b = 0; b < blocks.Length; b++)
            {
                loopSources[b] = new LoopSource(blocks[b].Id, blocks[b].Offset, blocks[b].Leds, raws[b]);
            }
            var built = BuildLoop(settings, loopSources, total, LoopMasterBrightness(settings));
            ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: {built.Count} frames from {raws[0].Count} rendered over {blocks.Length} zone(s)");
            var queued = _aio.SetRingAnimation(built.Upload, built.Count, built.Interval);
            var hadLoop = _loopLive is not null;
            _loopLive = built.Driven;
            _loopLivePlain = built.Plain;
            _loopLiveCount = built.Count;
            _loopLiveFrameMs = built.Interval * HydroShift2Protocol.RingTickMs;
            _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
            _loopBlocks = blocks;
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
        // A render requested before the engine lists a zone would come back without it.
        foreach (var block in blocks)
        {
            if (Array.Find(_engine.Devices, d => d.Id == block.Id) is null)
            {
                return;
            }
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

    private Block[]? _loopBlocks;

    /// <summary>Single-zone form of <see cref="BuildLoop(NexusSettings, IReadOnlyList{LoopSource}, int, MasterLevel)"/>: the ring alone.</summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) BuildLoop(
        NexusSettings settings, string id, IReadOnlyList<byte[]> source, MasterLevel master) =>
        BuildLoop(settings, new[] { new LoopSource(id, 0, HydroShift2Protocol.RingLedCount, source) }, HydroShift2Protocol.RingLedCount, master);

    /// <summary>Fits the rendered frames of every zone into one upload of <paramref name="totalLeds"/> LEDs a frame, plus the preview copies indexed by playback time: what the unit plays before the channel swap, and the same without brightness, decimated exactly as the upload. Gaps between zones stay black.</summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) BuildLoop(
        NexusSettings settings, IReadOnlyList<LoopSource> sources, int totalLeds, MasterLevel master)
    {
        var frameBytes = totalLeds * 3;
        var frameCount = sources[0].Frames.Count;
        var raws = new List<byte[]>(frameCount);
        var frames = new List<byte[]>(frameCount);
        var plainFrames = new List<byte[]>(frameCount);
        for (int f = 0; f < frameCount; f++)
        {
            var raw = new byte[frameBytes];
            var bytes = new byte[frameBytes];
            var plainBytes = new byte[frameBytes];
            foreach (var source in sources)
            {
                var src = source.Frames[f];
                src.AsSpan(0, Math.Min(src.Length, source.Leds * 3)).CopyTo(raw.AsSpan(source.Offset * 3));
                ToRing(settings, source.Id, src, bytes.AsSpan(source.Offset * 3, source.Leds * 3), master);
                ToRing(settings, source.Id, src, plainBytes.AsSpan(source.Offset * 3, source.Leds * 3), master, false);
            }
            raws.Add(raw);
            frames.Add(bytes);
            plainFrames.Add(plainBytes);
        }
        var (packed, count) = FitLoop(raws, frames);
        // The plain copy is never uploaded; it follows the driven loop's decimation frame for frame.
        byte[]? plainUpload = FitLoop(raws, plainFrames).Frames;
        var (upload, uploadCount, interval) = FitUpload(packed, count, LoopIntervalTicks, ref plainUpload);
        var driven = (byte[])upload.Clone();
        UnorderBlocks(settings, sources, frameBytes, driven);
        // A follower that did not survive decimation leaves the preview on the driven bytes.
        var plain = plainUpload is null ? driven : (byte[])plainUpload.Clone();
        if (plainUpload is not null)
        {
            UnorderBlocks(settings, sources, frameBytes, plain);
        }
        return (upload, uploadCount, interval, driven, plain);
    }

    private static void UnorderBlocks(NexusSettings settings, IReadOnlyList<LoopSource> sources, int frameBytes, byte[] frames)
    {
        for (int f = 0; f * frameBytes < frames.Length; f++)
        {
            foreach (var source in sources)
            {
                settings.Devices.LightingDevicePrefs.TryGetValue(source.Id, out var pref);
                Unorder(pref?.ColorOrder, frames.AsSpan((f * frameBytes) + (source.Offset * 3), source.Leds * 3));
            }
        }
    }

    private long _loopPreviewWarnedMs = long.MinValue;

    // The unit loops the uploaded frames from the upload on; the phase is the upload time, since the unit does not report where it is in the loop.
    private void ReportLoop(Block[] blocks)
    {
        if (_loopLive is not { } frames || !_engine.Live.Enabled || _loopBlocks is not { } playing)
        {
            return;
        }
        try
        {
            var elapsed = Environment.TickCount64 - _loopLiveStartMs;
            foreach (var block in playing)
            {
                ReportLoopFrame(_engine.Live, block.Id, frames, _loopLivePlain, _loopLiveCount, _loopLiveFrameMs, elapsed, block.Offset, block.Leds);
            }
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

    /// <summary>Reports the loop frame playing at <paramref name="elapsedMs"/> for the zone at <paramref name="offsetLeds"/> (the whole frame when <paramref name="blockLeds"/> is 0).</summary>
    internal static void ReportLoopFrame(LiveLedSink live, string id, byte[] frames, byte[]? plainFrames, int count, double frameMs, long elapsedMs, int offsetLeds = 0, int blockLeds = 0)
    {
        var size = frames.Length / count;
        var index = count <= 1 ? 0 : (int)(elapsedMs / frameMs % count);
        var length = blockLeds > 0 ? blockLeds * 3 : size;
        var start = (index * size) + (offsetLeds * 3);
        var driven = frames.AsSpan(start, length);
        if (plainFrames is not null && plainFrames.Length == frames.Length)
        {
            live.ReportPair(id, driven, plainFrames.AsSpan(start, length), length / 3);
        }
        else
        {
            live.Report(id, driven, length / 3, 1.0, DeviceColorAdjust.Identity, LiveScale.Direct);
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
        _loopBlocks = null;
        _settlingContext = null;
        _loopRequest?.Abandon();
        _loopRequest = null;
        _loopContext = null;
    }

    /// <summary>What a rendered loop depends on beyond the effect's own parameters, whose changes pause render-ahead and so restart it.</summary>
    private string LoopContext(NexusSettings settings, Block[] blocks)
    {
        var hc = new HashCode();
        hc.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_engine.CurrentEffect));
        hc.Add(LoopMasterBrightness(settings));
        foreach (var block in blocks)
        {
            var id = block.Id;
            hc.Add(id);
            hc.Add(block.Offset);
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

    private static void ToRing(NexusSettings settings, string id, ReadOnlySpan<byte> src, Span<byte> ring) =>
        ToRing(settings, id, src, ring, MasterBrightness.Resolve(settings));

    private static void ToRing(NexusSettings settings, string id, ReadOnlySpan<byte> src, Span<byte> ring, MasterLevel master, bool dimmed = true)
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

    /// <summary>Renders the chosen effect once per settings change, on the ring and on every fan from that fan's own card level; the pump head then loops it without further uploads.</summary>
    private void TickEffect(NexusSettings settings, HydroShift2LightingSettings ls, Block[] blocks, int total)
    {
        var colors = new List<(byte R, byte G, byte B)>(ls.Colors.Count);
        foreach (var hex in ls.Colors)
        {
            if (hex.Length == 7 && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, null, out var rgb))
            {
                colors.Add(((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            }
        }
        var signature = new System.Text.StringBuilder($"{ls.Mode}|{ls.Speed}|{ls.Direction}|{string.Join(',', ls.Colors)}|{total}");
        var modes = new string[blocks.Length];
        var levels = new int[blocks.Length];
        for (int b = 0; b < blocks.Length; b++)
        {
            var id = blocks[b].Id;
            modes[b] = settings.Devices.DisabledLightingDevices.Contains(id) ? HydroShift2RingEffects.Off : ls.Mode;
            settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
            // The card and master brightness (and the blackouts that zero it) cap the effect's own
            // level, rounded up so a dim setting dims the zone rather than switching it off.
            var cap = MasterBrightness.Resolve(settings).Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0);
            levels[b] = Math.Min(ls.Brightness, (int)Math.Ceiling(cap * HydroShift2RingEffects.MaxLevel));
            signature.Append($"|{id}:{modes[b]}:{levels[b]}:{pref?.ColorOrder}");
        }
        var sig = signature.ToString();
        if (sig == _effectSignature)
        {
            return;
        }
        _effectSignature = sig;

        var rendered = new List<byte[]>[blocks.Length];
        byte interval = 0;
        var count = 1;
        for (int b = 0; b < blocks.Length; b++)
        {
            settings.Devices.LightingDevicePrefs.TryGetValue(blocks[b].Id, out var pref);
            var (frames, ticks) = HydroShift2RingEffects.Render(modes[b], colors, levels[b], ls.Speed, ls.Direction == 1);
            // Permute the rendered output so generated colors (rainbow, twinkle, the
            // default palette) follow the order too; the renderer is channel-symmetric.
            if (DeviceColorAdjust.NormalizeOrder(pref?.ColorOrder) is not (null or "RGB"))
            {
                foreach (var frame in frames)
                {
                    for (var i = 0; i + 2 < frame.Length; i += 3)
                    {
                        DeviceColorAdjust.ReorderChannels(pref!.ColorOrder, ref frame[i], ref frame[i + 1], ref frame[i + 2]);
                    }
                }
            }
            rendered[b] = frames;
            // A zone that is off renders one still frame, so the loop takes its timing from a zone that plays.
            if (modes[b] != HydroShift2RingEffects.Off || interval == 0)
            {
                interval = ticks;
            }
            count = Math.Max(count, frames.Count);
        }

        var frameBytes = total * 3;
        var packed = new byte[count * frameBytes];
        for (int f = 0; f < count; f++)
        {
            for (int b = 0; b < blocks.Length; b++)
            {
                var source = rendered[b][f % rendered[b].Count];
                source.AsSpan(0, Math.Min(source.Length, blocks[b].Leds * 3)).CopyTo(packed.AsSpan((f * frameBytes) + (blocks[b].Offset * 3)));
            }
        }
        // More LEDs per frame than the ring alone can outgrow the unit's decompressor; the loop then halves its frame rate.
        var (upload, uploadCount, uploadInterval) = FitUpload(packed, count, interval);
        _aio.SetRingAnimation(upload, uploadCount, uploadInterval);
    }
}
