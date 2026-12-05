using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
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
    /// <summary>
    /// Steps master brightness is applied in, for stills and loops alike. Uploads leave at most every half second, so a drag is tracked
    /// as closely as it can be sent, and a nonzero level never rounds to off.
    /// </summary>
    private const double MasterBrightnessSteps = 100;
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
    private string? _liveConfig;

    /// <summary>
    /// After a configuration change the engine, or a cold shader compile, may take a while to render the new look. Uploads stay user
    /// changes until the rendered content moves once the effect has compiled, or until the cap passes if it never does.
    /// </summary>
    private bool _liveLatched;
    private byte[]? _liveLatchBaseline;
    private long _liveLatchedAtMs;
    internal const long LiveLatchCapMs = 30_000;

    /// <summary>Milliseconds clock for the latch cap; tests replace it.</summary>
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;
    /// <summary>Switch B: how long a changed master brightness must hold still before it is uploaded.</summary>
    internal const long BrightnessSettleMs = 1000;

    private HydroShift2Switches? _switchesOverride;

    /// <summary>The upload switches in force, read fresh each time so a reloaded file applies from the next upload; tests pin them.</summary>
    internal HydroShift2Switches Switches
    {
        get => _switchesOverride ?? HydroShift2Switches.Current;
        set => _switchesOverride = value;
    }

    private MasterLevel? _brightnessPending;
    private long _brightnessSince;
    private MasterLevel? _liveMaster;

    /// <summary>
    /// With switch B, a master level other than <paramref name="uploaded"/> goes out only once it has been the same for
    /// <see cref="BrightnessSettleMs"/>; each change of value restarts the wait and the latest value wins.
    /// </summary>
    private bool BrightnessUploadDue(MasterLevel uploaded, MasterLevel target, long now)
    {
        if (!Switches.BrightnessSettle || uploaded == target)
        {
            _brightnessPending = null;
            return true;
        }
        if (_brightnessPending != target)
        {
            _brightnessPending = target;
            _brightnessSince = now;
            return false;
        }
        return now - _brightnessSince >= BrightnessSettleMs;
    }

    /// <summary>How many render-ahead windows this writer has asked the engine for; a brightness change must not add one.</summary>
    internal int LoopRenderRequests { get; private set; }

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

    private static readonly IReadOnlySet<string> NoHold = new HashSet<string>();

    /// <summary>The last frame sent for each zone, so a zone the user took control of keeps showing it.</summary>
    private readonly Dictionary<string, byte[]> _sent = new();
    private bool _heldWarned;
    private readonly HashSet<string> _missingLogged = new();
    private readonly StringBuilder _signature = new();
    private readonly int[] _levels = new int[1 + HydroShift2Protocol.FanSlots];

    /// <summary>
    /// The ring, then a block per fan slot that reports a speed, at that slot's place in the upload. Any fan
    /// widens the upload to every fan slot, so a slot without a fan or a gap between fans stays dark.
    /// </summary>
    internal static Block[] BlocksFor(Func<int, bool> fanPresent, out int total)
    {
        var highest = -1;
        var blocks = new List<Block>(1 + HydroShift2Protocol.FanSlots)
        {
            new(HydroShift2LightingDeviceProvider.RingZoneId, 0, HydroShift2Protocol.RingLedCount),
        };
        for (int slot = 0; slot < HydroShift2Protocol.FanSlots; slot++)
        {
            if (fanPresent(slot))
            {
                highest = slot;
                blocks.Add(new Block(HydroShift2LightingDeviceProvider.FanZoneId(slot),
                    HydroShift2Protocol.RingLedCount + (HydroShift2Protocol.FanLedCount * slot), HydroShift2Protocol.FanLedCount));
            }
        }
        total = HydroShift2Protocol.UploadLedCount(highest);
        return blocks.ToArray();
    }

    private Block[] CurrentBlocks(out int total) => BlocksFor(_aio.FanPresent, out total);

    private static IReadOnlySet<string> HoldSet(NexusSettings settings, Block[] blocks)
    {
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        if (uncontrolled.Count == 0)
        {
            return NoHold;
        }
        var hold = new HashSet<string>();
        foreach (var block in blocks)
        {
            if (uncontrolled.Contains(block.Id))
            {
                hold.Add(block.Id);
            }
        }
        return hold;
    }

    /// <summary>True when the ring is in <paramref name="hold"/> with no remembered frame: nothing may be uploaded then, so a ring that was never written is never written. A fan in that state is simply dark.</summary>
    internal static bool NothingRemembered(IReadOnlyList<Block> blocks, IReadOnlySet<string> hold, IReadOnlyDictionary<string, byte[]> sent)
    {
        foreach (var block in blocks)
        {
            if (block.Id == HydroShift2LightingDeviceProvider.RingZoneId && hold.Contains(block.Id) && !sent.ContainsKey(block.Id))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Gives each zone in <paramref name="hold"/> its last sent frame on every frame of the upload; a zone with none stays dark, and for the ring <see cref="NothingRemembered"/> stops the upload.</summary>
    internal static void FillHeld(
        byte[] upload, int count, int total, IReadOnlyList<Block> blocks, IReadOnlySet<string> hold, IReadOnlyDictionary<string, byte[]> sent)
    {
        var frameBytes = total * 3;
        foreach (var block in blocks)
        {
            if (!hold.Contains(block.Id) || !sent.TryGetValue(block.Id, out var last))
            {
                continue;
            }
            for (int f = 0; f < count; f++)
            {
                last.CopyTo(upload.AsSpan((f * frameBytes) + (block.Offset * 3), block.Leds * 3));
            }
        }
    }

    /// <summary>Remembers each zone's last frame of an upload, except a zone in <paramref name="hold"/>, whose remembered frame is what it keeps showing.</summary>
    internal static void Record(
        byte[] upload, int count, int total, IReadOnlyList<Block> blocks, IReadOnlySet<string> hold, IDictionary<string, byte[]> sent)
    {
        var frameBytes = total * 3;
        foreach (var block in blocks)
        {
            if (!hold.Contains(block.Id))
            {
                sent[block.Id] = upload.AsSpan(((count - 1) * frameBytes) + (block.Offset * 3), block.Leds * 3).ToArray();
            }
        }
    }

    /// <param name="userChange">False only for a live canvas frame whose lighting configuration is unchanged, so the ring upload log can fold it into a stream.</param>
    /// <param name="keepPhase">True for the loop already playing at a different brightness, which the upload then continues rather than restarts.</param>
    private bool Send(byte[] upload, int count, byte interval, int total, Block[] blocks, IReadOnlySet<string> hold, bool userChange = true, bool keepPhase = false)
    {
        if (NothingRemembered(blocks, hold, _sent))
        {
            if (!_heldWarned)
            {
                _heldWarned = true;
                ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] the ring is uncontrolled and has nothing remembered; nothing is uploaded until it does");
            }
            return false;
        }
        _heldWarned = false;
        FillHeld(upload, count, total, blocks, hold, _sent);
        Record(upload, count, total, blocks, hold, _sent);
        return _aio.SetRingAnimation(upload, count, interval, userChange, keepPhase);
    }

    /// <summary>
    /// Which zones a Lighting page render covers and whether it must stream live instead of rendering
    /// ahead. A ring-only unit with its ring disabled streams live; with fans, a disabled zone is left dark inside the loop.
    /// </summary>
    internal static (string[] Ids, bool Live) PlanCanvas(
        NexusSettings settings, IReadOnlyList<Block> blocks, IReadOnlySet<string> hold, Func<IReadOnlyList<string>, bool> canRenderAhead)
    {
        var disabled = settings.Devices.DisabledLightingDevices;
        var ids = new List<string>(blocks.Count);
        var ringDisabled = false;
        var ringOnly = blocks.Count == 1;
        foreach (var block in blocks)
        {
            if (hold.Contains(block.Id))
            {
                continue;
            }
            if (disabled.Contains(block.Id))
            {
                ringDisabled |= ringOnly;
                continue;
            }
            ids.Add(block.Id);
        }
        var result = ids.ToArray();
        return (result, ringDisabled || result.Length == 0 || !canRenderAhead(result));
    }

    /// <summary>Leaving live mode forgets the live config and any brightness level still waiting to settle.</summary>
    private void ResetLiveConfig()
    {
        if (_liveConfig is not null)
        {
            _liveConfig = null;
            _brightnessPending = null;
        }
    }

    private void Tick()
    {
        if (!_gates.Lighting || !_aio.IsAvailable)
        {
            ResetLiveConfig();
            _effectSignature = null;
            DropLoop();
            return;
        }
        var settings = _store.Load();
        var blocks = CurrentBlocks(out var total);
        var hold = HoldSet(settings, blocks);
        // Uncontrolled: stop writing so the zones keep whatever they last showed.
        if (hold.Count == blocks.Length)
        {
            ResetLiveConfig();
            _effectSignature = null;
            DropLoop();
            return;
        }
        // Uploads are rate-limited, so identify holds solid white rather than flashing.
        var identifying = false;
        var identify = new byte[total * 3];
        foreach (var block in blocks)
        {
            if (!hold.Contains(block.Id) && _identify.TryGetActive(block.Id, DateTime.UtcNow.Ticks, out _))
            {
                identifying = true;
                identify.AsSpan(block.Offset * 3, block.Leds * 3).Fill(255);
                _engine.Live.ReportSolid(block.Id, 255, 255, 255, block.Leds);
            }
        }
        if (identifying)
        {
            ResetLiveConfig();
            _effectSignature = null;
            DropLoop();
            Send(identify, 1, 1, total, blocks, hold);
            return;
        }
        var ls = settings.Devices.HydroShift2Lighting;
        if (ls.Mode != HydroShift2LightingSettings.CanvasMode)
        {
            ResetLiveConfig();
            DropLoop();
            TickEffect(settings, ls, blocks, total, hold);
            return;
        }
        _effectSignature = null;

        var (ids, live) = PlanCanvas(settings, blocks, hold, _engine.CanRenderAhead);
        if (live)
        {
            DropLoop();
            TickLive(settings, blocks, total, hold);
            return;
        }
        ResetLiveConfig();
        TickLoop(settings, blocks, total, ids, hold);
    }

    private void TickLive(NexusSettings settings, Block[] blocks, int total, IReadOnlySet<string> hold)
    {
        // One snapshot, so the ring and the fans of an upload come from the same engine frame.
        var devices = _engine.Devices;
        // No ring frame yet: write nothing, as before fans existed. Only a missing fan falls back to its last frame.
        if (!hold.Contains(HydroShift2LightingDeviceProvider.RingZoneId)
            && Array.Find(devices, d => d.Id == HydroShift2LightingDeviceProvider.RingZoneId) is null)
        {
            return;
        }
        var upload = new byte[total * 3];
        var master = QuantizedMaster(settings);
        foreach (var block in blocks)
        {
            var (id, offset, leds) = block;
            if (hold.Contains(id))
            {
                continue;
            }
            var slice = upload.AsSpan(offset * 3, leds * 3);
            var source = Array.Find(devices, d => d.Id == id);
            if (source is null)
            {
                // A zone the engine does not list yet (a fan that just reported) keeps its last frame, or stays dark, and never holds the upload back.
                if (_sent.TryGetValue(id, out var last))
                {
                    last.CopyTo(slice);
                }
                if (_missingLogged.Add(id))
                {
                    ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] {id} is not listed by the engine; its LEDs keep their last colors");
                }
                continue;
            }
            _missingLogged.Remove(id);
            if (!settings.Devices.DisabledLightingDevices.Contains(id))
            {
                ToRing(settings, id, source.LedBytes, slice, FullBrightness(master));
                ScaleBytes(slice, MasterFactor(settings, id, master));
                if (_engine.Live.Enabled)
                {
                    settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
                    _engine.Live.Report(id, source.LedBytes, leds,
                        master.Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0), DeviceColorAdjust.For(pref), LiveScale.Adjust);
                }
            }
            else if (_engine.Live.Enabled)
            {
                _engine.Live.ReportSolid(id, 0, 0, 0, leds);
            }
        }
        if (_liveConfig is not null && _liveMaster is { } uploadedMaster && !BrightnessUploadDue(uploadedMaster, master, Clock()))
        {
            return;
        }
        _liveMaster = master;
        // A change of effect, pins, params, layout or card settings is the user's; a frame that only moved the rendered colors is the live animation.
        var config = LoopContext(settings, blocks, hold, total, Array.ConvertAll(blocks, b => b.Id)) + "|" + master.Level.ToString(CultureInfo.InvariantCulture);
        var changed = config != _liveConfig;
        _liveConfig = config;
        var now = Clock();
        if (changed)
        {
            _liveLatched = true;
            _liveLatchedAtMs = now;
            _liveLatchBaseline = (byte[])upload.Clone();
        }
        var userChange = _liveLatched;
        // Until the new shader has compiled the canvas still shows the look it replaced, and that look moving is not the new one rendering.
        var compiling = _engine.CurrentEffect is ShaderEffect { IsCompiled: false };
        if (_liveLatched && !changed && LatchReleases(now - _liveLatchedAtMs, compiling, !upload.AsSpan().SequenceEqual(_liveLatchBaseline)))
        {
            // This upload still carries the change; the next one is live content again.
            _liveLatched = false;
            _liveLatchBaseline = null;
        }
        Send(upload, 1, 1, total, blocks, hold, userChange);
    }

    /// <summary>True when the user-change latch lets go: the cap has passed, or the content moved and the effect showing it has compiled.</summary>
    internal static bool LatchReleases(long latchedForMs, bool effectCompiling, bool contentMoved) =>
        latchedForMs >= LiveLatchCapMs || (!effectCompiling && contentMoved);

    /// <summary>The zones a render-ahead covers, in upload order: <paramref name="blocks"/> narrowed to <paramref name="ids"/>.</summary>
    internal static List<Block> LoopBlocks(IReadOnlyList<Block> blocks, string[] ids)
    {
        var loopBlocks = new List<Block>(ids.Length);
        foreach (var block in blocks)
        {
            if (Array.IndexOf(ids, block.Id) >= 0)
            {
                loopBlocks.Add(block);
            }
        }
        return loopBlocks;
    }

    internal IReadOnlyDictionary<string, byte[]> Sent => _sent;

    /// <summary>Runs one lighting tick now.</summary>
    internal void RunTick() => Tick();

    /// <summary>Renders the effect ahead once per change of effect, layout or colour settings, and uploads it as a loop.</summary>
    private void TickLoop(NexusSettings settings, Block[] blocks, int total, string[] ids, IReadOnlySet<string> hold)
    {
        var loopBlocks = LoopBlocks(blocks, ids);
        if (_engine.Live.Enabled)
        {
            foreach (var block in blocks)
            {
                if (!hold.Contains(block.Id) && Array.IndexOf(ids, block.Id) < 0)
                {
                    _engine.Live.ReportSolid(block.Id, 0, 0, 0, block.Leds);
                }
            }
        }
        ReportLoop();
        var context = LoopContext(settings, blocks, hold, total, ids);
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
            var raws = new List<byte[]>[loopBlocks.Count];
            for (int b = 0; b < loopBlocks.Count; b++)
            {
                raws[b] = new List<byte[]>(request.Frames.Length);
            }
            foreach (var rendered in request.Frames)
            {
                for (int b = 0; b < loopBlocks.Count; b++)
                {
                    var id = loopBlocks[b].Id;
                    var device = Array.Find(rendered, d => d.Id == id);
                    if (device is null)
                    {
                        // A zone left the engine's device list mid-render; the next tick asks again.
                        return;
                    }
                    raws[b].Add(device.LedBytes.ToArray());
                }
            }
            var loopSources = new LoopSource[loopBlocks.Count];
            for (int b = 0; b < loopBlocks.Count; b++)
            {
                loopSources[b] = new LoopSource(loopBlocks[b].Id, loopBlocks[b].Offset, loopBlocks[b].Leds, raws[b]);
            }
            var master = QuantizedMaster(settings);
            _loopFull = BuildLoop(settings, loopSources, total, FullBrightness(master), blocks, hold, _sent);
            ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: {_loopFull.Count} frames from {raws[0].Count} rendered over {loopBlocks.Count} zone(s)");
            var scaled = ApplyMaster(settings, _loopFull, total, loopBlocks, master);
            var queued = Send(scaled.Upload, scaled.Count, scaled.Interval, total, blocks, hold);
            _loopLiveLineage = _aio.QueuedLineage;
            var hadLoop = _loopLive is not null;
            _loopLive = scaled.Driven;
            _loopLivePlain = scaled.Plain;
            _loopLiveCount = scaled.Count;
            _loopLiveLeds = total;
            _loopLiveInterval = scaled.Interval;
            _loopLiveFrameMs = scaled.Interval * HydroShift2Protocol.RingTickMs;
            _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
            _loopBlocks = loopBlocks.ToArray();
            _loopContext = context;
            _loopMaster = master;
            return;
        }
        if (_loopContext == context)
        {
            _settlingContext = null;
            RescaleLoop(settings, blocks, hold, total);
            return;
        }
        if (!HasSettled(ref _settlingContext, ref _settlingSince, context, Clock()))
        {
            return;
        }
        // A render requested before the engine lists a zone would come back without it.
        foreach (var block in loopBlocks)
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
        LoopRenderRequests++;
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

    private (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) _loopFull;
    private MasterLevel _loopMaster;

    /// <summary>
    /// A change of master brightness (slider, schedule, idle dim) re-scales the loop already rendered and uploads it, continuing from the
    /// frame the unit has reached; nothing is rendered again and nothing settles.
    /// </summary>
    private void RescaleLoop(NexusSettings settings, Block[] blocks, IReadOnlySet<string> hold, int total)
    {
        if (_loopBlocks is not { } playing || _loopFull.Upload is null)
        {
            return;
        }
        var master = QuantizedMaster(settings);
        if (master == _loopMaster)
        {
            _brightnessPending = null;
            return;
        }
        if (!BrightnessUploadDue(_loopMaster, master, Clock()))
        {
            return;
        }
        var scaled = ApplyMaster(settings, _loopFull, total, playing, master);
        Send(scaled.Upload, scaled.Count, scaled.Interval, total, blocks, hold, keepPhase: true);
        _loopMaster = master;
        _loopLive = scaled.Driven;
        _loopLivePlain = scaled.Plain;
        _loopLiveCount = scaled.Count;
        _loopLiveLeds = total;
        _loopLiveInterval = scaled.Interval;
        _loopLiveFrameMs = scaled.Interval * HydroShift2Protocol.RingTickMs;
    }

    /// <summary>
    /// The rendered loop, built at full brightness, carrying <paramref name="master"/>: each zone of the loop scaled by its
    /// <see cref="MasterFactor"/>, then fitted to the ring's decompressor again. Zones outside the loop (held ones) are untouched.
    /// </summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) ApplyMaster(
        NexusSettings settings, (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) full, int total, IReadOnlyList<Block> loopBlocks, MasterLevel master)
    {
        var factors = new double[loopBlocks.Count];
        var unscaled = true;
        for (int b = 0; b < factors.Length; b++)
        {
            factors[b] = MasterFactor(settings, loopBlocks[b].Id, master);
            unscaled &= factors[b] >= 1.0;
        }
        if (unscaled)
        {
            // Send fills held zones into the array it is given, which must never be the cached loop.
            return ((byte[])full.Upload.Clone(), full.Count, full.Interval, full.Driven, full.Plain);
        }
        var frameBytes = total * 3;
        var upload = (byte[])full.Upload.Clone();
        for (int f = 0; f < full.Count; f++)
        {
            for (int b = 0; b < loopBlocks.Count; b++)
            {
                ScaleBytes(upload.AsSpan((f * frameBytes) + (loopBlocks[b].Offset * 3), loopBlocks[b].Leds * 3), factors[b]);
            }
        }
        // The plain copy is the loop without brightness, except that a zone the master turns off stays off.
        var plain = ReferenceEquals(full.Plain, full.Driven) ? null : (byte[])full.Plain.Clone();
        if (plain is not null)
        {
            for (int f = 0; f < full.Count; f++)
            {
                for (int b = 0; b < loopBlocks.Count; b++)
                {
                    if (factors[b] <= 0.0)
                    {
                        plain.AsSpan((f * frameBytes) + (loopBlocks[b].Offset * 3), loopBlocks[b].Leds * 3).Clear();
                    }
                }
            }
        }
        var (fitted, count, interval) = FitUpload(upload, full.Count, full.Interval, ref plain);
        var driven = (byte[])fitted.Clone();
        UnorderBlocks(settings, loopBlocks, frameBytes, driven);
        return (fitted, count, interval, driven, plain ?? driven);
    }

    private byte[]? _loopLive;
    private byte[]? _loopLivePlain;
    private int _loopLiveCount;
    private int _loopLiveLeds;
    private int _loopLiveLineage;
    private byte _loopLiveInterval;
    private double _loopLiveFrameMs;
    private long _loopLiveStartMs;

    private Block[]? _loopBlocks;

    /// <summary>Single-zone form of <see cref="BuildLoop(NexusSettings, IReadOnlyList{LoopSource}, int, MasterLevel)"/>: the ring alone.</summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) BuildLoop(
        NexusSettings settings, string id, IReadOnlyList<byte[]> source, MasterLevel master) =>
        BuildLoop(settings, new[] { new LoopSource(id, 0, HydroShift2Protocol.RingLedCount, source) }, HydroShift2Protocol.RingLedCount, master);

    /// <summary>Fits the rendered frames of every zone into one upload of <paramref name="totalLeds"/> LEDs a frame, plus the preview copies indexed by playback time: what the unit plays before the channel swap, and the same without brightness, decimated exactly as the upload. Gaps between zones stay black.</summary>
    internal static (byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain) BuildLoop(
        NexusSettings settings, IReadOnlyList<LoopSource> sources, int totalLeds, MasterLevel master,
        IReadOnlyList<Block>? blocks = null, IReadOnlySet<string>? hold = null, IReadOnlyDictionary<string, byte[]>? sent = null)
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
            // Held zones are filled before the size check, so it sees the bytes that go out.
            if (blocks is not null && hold is not null && sent is not null)
            {
                FillHeld(bytes, 1, totalLeds, blocks, hold, sent);
                FillHeld(plainBytes, 1, totalLeds, blocks, hold, sent);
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
        var zones = sources.Select(source => new Block(source.Id, source.Offset, source.Leds)).ToArray();
        UnorderBlocks(settings, zones, frameBytes, driven);
        // A follower that did not survive decimation leaves the preview on the driven bytes.
        var plain = plainUpload is null ? driven : (byte[])plainUpload.Clone();
        if (plainUpload is not null)
        {
            UnorderBlocks(settings, zones, frameBytes, plain);
        }
        return (upload, uploadCount, interval, driven, plain);
    }

    private static void UnorderBlocks(NexusSettings settings, IReadOnlyList<Block> sources, int frameBytes, byte[] frames)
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
    private void ReportLoop()
    {
        if (_loopLive is not { } frames || !_engine.Live.Enabled || _loopBlocks is not { } playing)
        {
            return;
        }
        try
        {
            var elapsed = PreviewElapsedMs(Environment.TickCount64);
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

    /// <summary>
    /// Time into the loop as the writer built it, for the preview: from where the unit has actually reached once it has answered a loop of this shape,
    /// which carries the rotation of every brightness re-upload, else from when the loop was queued.
    /// </summary>
    internal long PreviewElapsedMs(long now) =>
        _aio.TryGetLoopPhase(_loopLiveLineage, _loopLiveCount, _loopLiveLeds, _loopLiveInterval, out var first, out var at)
            ? (long)(first * _loopLiveFrameMs) + Math.Max(0, now - at)
            : now - _loopLiveStartMs;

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
        if (_loopBlocks is not null)
        {
            _brightnessPending = null;
        }
        _loopLive = null;
        _loopLivePlain = null;
        _loopBlocks = null;
        _loopFull = default;
        _settlingContext = null;
        _loopRequest?.Abandon();
        _loopRequest = null;
        _loopContext = null;
    }

    /// <summary>What a rendered loop depends on: the effect object, the pins and settings of the zones it covers (the engine's ahead signature), and each zone's layout, LED map and card settings. A change restarts render-ahead.</summary>
    internal string LoopContext(NexusSettings settings, Block[] blocks, IReadOnlySet<string> hold, int total, string[] ids)
    {
        var hc = new HashCode();
        hc.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_engine.CurrentEffect));
        // A pin or the effect's own settings change what a zone shows without replacing the effect object.
        hc.Add(_engine.AheadSignature(ids));
        hc.Add(total);
        foreach (var block in blocks)
        {
            var id = block.Id;
            hc.Add(id);
            hc.Add(block.Offset);
            hc.Add(hold.Contains(id));
            hc.Add(settings.Devices.DisabledLightingDevices.Contains(id));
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

    /// <summary>The master level in <see cref="MasterBrightnessSteps"/>, the one value every upload, still or loop, is scaled by.</summary>
    internal static MasterLevel QuantizedMaster(NexusSettings settings)
    {
        var resolved = MasterBrightness.Resolve(settings);
        var master = resolved.Level;
        if (master <= 0)
        {
            return resolved with { Level = 0 };
        }
        return resolved with { Level = (float)(Math.Max(1, Math.Round(master * MasterBrightnessSteps)) / MasterBrightnessSteps) };
    }

    /// <summary>The level colors are built at before the master is applied, so one build serves every master level.</summary>
    private static MasterLevel FullBrightness(MasterLevel master) => master with { Level = 1f };

    /// <summary>
    /// What a zone's full-brightness bytes are multiplied by to carry <paramref name="master"/>: the zone's level after the master
    /// joins it, over its level before. The one rule stills and loops share.
    /// </summary>
    internal static double MasterFactor(NexusSettings settings, string id, MasterLevel master)
    {
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        var device = Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0;
        return device <= 0 ? 0 : Math.Min(1.0, master.Combine(device) / device);
    }

    /// <summary>Scales packed RGB by <paramref name="factor"/>, rounding to the nearest byte.</summary>
    internal static void ScaleBytes(Span<byte> rgb, double factor)
    {
        if (factor >= 1.0)
        {
            return;
        }
        for (int i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)((rgb[i] * factor) + 0.5);
        }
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
                HydroShift2Protocol.Compress(frames, out _);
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
                if (stride == 1 && size > HydroShift2Protocol.RingLedCount * 3)
                {
                    EaseToStart(next, halved, size);
                    if (nextFollower is not null)
                    {
                        EaseToStart(nextFollower, halved, size);
                    }
                }
                frames = next;
                follower = nextFollower;
                count = halved;
                intervalTicks *= stride;
            }
        }
    }

    /// <summary>A loop cut short at the longest interval no longer closes on itself, so its last frames ease into the first instead of jumping.</summary>
    private static void EaseToStart(byte[] frames, int count, int size)
    {
        var fade = Math.Min(LoopMatchFrames, count / 2);
        for (int i = 0; i < fade; i++)
        {
            var alpha = (i + 1) / (double)(fade + 1);
            var tail = (count - fade + i) * size;
            for (int c = 0; c < size; c++)
            {
                frames[tail + c] = (byte)Math.Round((frames[tail + c] * (1 - alpha)) + (frames[c] * alpha));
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

    private static int EffectLevel(NexusSettings settings, HydroShift2LightingSettings ls, string id)
    {
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        // The card and master brightness (and the blackouts that zero it) cap the effect's own
        // level, rounded up so a dim setting dims the zone rather than switching it off.
        var cap = MasterBrightness.Resolve(settings).Combine(Math.Clamp(pref?.Brightness ?? 100, 0, 100) / 100.0);
        return Math.Min(ls.Brightness, (int)Math.Ceiling(cap * HydroShift2RingEffects.MaxLevel));
    }

    private static string ModeFor(NexusSettings settings, HydroShift2LightingSettings ls, string id) =>
        settings.Devices.DisabledLightingDevices.Contains(id) ? HydroShift2RingEffects.Off : ls.Mode;

    /// <summary>Renders the chosen effect once per settings change, on the ring and on every fan from that fan's own card level; the pump head then loops it without further uploads.</summary>
    private void TickEffect(NexusSettings settings, HydroShift2LightingSettings ls, Block[] blocks, int total, IReadOnlySet<string> hold)
    {
        var levels = _levels;
        for (int b = 0; b < blocks.Length; b++)
        {
            levels[b] = EffectLevel(settings, ls, blocks[b].Id);
        }
        _signature.Clear().Append(ls.Mode).Append('|').Append(ls.Speed).Append('|').Append(ls.Direction).Append('|').Append(total);
        foreach (var color in ls.Colors)
        {
            _signature.Append(',').Append(color);
        }
        for (int b = 0; b < blocks.Length; b++)
        {
            var id = blocks[b].Id;
            settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
            _signature.Append('|').Append(id).Append(':').Append(hold.Contains(id) ? "held" : ModeFor(settings, ls, id))
                .Append(':').Append(levels[b]).Append(':').Append(pref?.ColorOrder);
        }
        if (_effectSignature is not null && _signature.Equals(_effectSignature.AsSpan()))
        {
            return;
        }
        _effectSignature = _signature.ToString();
        var (upload, count, interval) = BuildEffectUpload(settings, ls, blocks, total, hold, _sent, levels);
        Send(upload, count, interval, total, blocks, hold);
    }

    /// <summary>The loop for an effect over every zone: each zone not in <paramref name="hold"/> renders from its own card level and color order, a disabled zone is dark, and a held zone repeats its last sent frame.</summary>
    internal static (byte[] Upload, int Count, byte Interval) BuildEffectUpload(
        NexusSettings settings, HydroShift2LightingSettings ls, IReadOnlyList<Block> blocks, int total, IReadOnlySet<string> hold,
        IReadOnlyDictionary<string, byte[]>? sent = null, int[]? levels = null)
    {
        var colors = new List<(byte R, byte G, byte B)>(ls.Colors.Count);
        foreach (var hex in ls.Colors)
        {
            if (hex.Length == 7 && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, null, out var rgb))
            {
                colors.Add(((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            }
        }
        var rendered = new List<byte[]>?[blocks.Count];
        byte interval = 0;
        var count = 1;
        for (int b = 0; b < blocks.Count; b++)
        {
            var id = blocks[b].Id;
            if (hold.Contains(id))
            {
                continue;
            }
            var mode = ModeFor(settings, ls, id);
            settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
            var (frames, ticks) = HydroShift2RingEffects.Render(mode, colors, levels is null ? EffectLevel(settings, ls, id) : levels[b], ls.Speed, ls.Direction == 1);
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
            if (mode != HydroShift2RingEffects.Off || interval == 0)
            {
                interval = ticks;
            }
            count = Math.Max(count, frames.Count);
        }

        var frameBytes = total * 3;
        var packed = new byte[count * frameBytes];
        for (int f = 0; f < count; f++)
        {
            for (int b = 0; b < blocks.Count; b++)
            {
                if (rendered[b] is not { } zone)
                {
                    continue;
                }
                var source = zone[f % zone.Count];
                source.AsSpan(0, Math.Min(source.Length, blocks[b].Leds * 3)).CopyTo(packed.AsSpan((f * frameBytes) + (blocks[b].Offset * 3)));
            }
        }
        // Held zones are filled before the size check, so it sees the bytes that go out.
        FillHeld(packed, count, total, blocks, hold, sent ?? new Dictionary<string, byte[]>());
        // More LEDs per frame than the ring alone can outgrow the unit's decompressor; the loop then halves its frame rate.
        return FitUpload(packed, count, interval);
    }
}
