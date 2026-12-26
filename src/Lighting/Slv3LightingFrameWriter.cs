using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiFlex;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Lighting;

/// <summary>
/// Streams engine frames to every bound SLV3 wireless fan chain (and Strimer
/// Wireless cable) as a single-frame RF_RgbSync animation - an "OpenRGB-style
/// / live direct mode". There is no
/// firmware ROM-effect catalog exposed for wireless fans: every tick composes
/// each chain's resolved zone frames into a fan-major buffer (the family's
/// wire LED count per fan; a Strimer's whole cable) and pushes it through
/// <see cref="Slv3Hub.SendRgbFrame"/> only when the buffer content changed,
/// or when the chain's RX-reported effect_index has had time to echo the last
/// push and still disagrees (the push was lost, or the chain reset). L-Connect
/// uploads an effect once and re-sends it only until the echo matches; a
/// static frame here behaves the same, and the air stays quiet between changes.
/// </summary>
public sealed class Slv3LightingFrameWriter : IHostedService, IDisposable
{
    private const int TickPeriodMs = 33;

    // Floor between pushes to one chain: a push is the hub's spaced header
    // repeats plus the data parts, and N chains split the air N ways so the
    // telemetry beacon and the device-list poll keep their share.
    private const int MinPushIntervalMs = 100;

    // How long after a push the RX-reported effect_index is given to catch up
    // (a few device-list polls) before a mismatch counts as a lost push and is
    // re-sent. Comparing before the echo can arrive re-sent every unchanged
    // static frame on every tick (Y70 USBPcap 2026-09-04).
    private const int DriftConfirmWindowMs = 1500;

    // Static single-frame animation: the interval only matters if the
    // firmware were looping multiple frames, which direct mode never sends.
    private const int IntervalTicks = 100;

    // Floor between two upload attempts of a Strimer's pre-rendered animation:
    // a max-size upload is dozens of RF payloads, so a brightness drag sends
    // its settled value instead of every step, and a failing upload retries at
    // this pace instead of every tick.
    private const int PresetMinPushIntervalMs = 500;

    // SegmentFrameComposer already applies the zone's LightingDevicePrefs
    // brightness and the global brightness to the composed colors, so this
    // pass-through leaves Slv3RgbFrame's brightness formula a no-op and lets
    // its power cap alone act on the final wire bytes.
    private const int PassThroughBrightnessPercent = 100;

    private readonly LightingEngine _engine;
    private readonly Slv3Hub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly Slv3LightingDeviceProvider _provider;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    private RgbColor[][] _segmentBuffers = Array.Empty<RgbColor[]>();
    private RgbColor[] _wireBuffer = Array.Empty<RgbColor>();

    // Per-MAC last pushed state: content hash + the effect_index we sent, so
    // a dropped push (RX-reported effect_index drifts from ours) resends
    // even when the desired color content is unchanged.
    private readonly Dictionary<string, (int Hash, string EffectIndexHex)> _lastSent = new();

    // Per-fan tick of the last RGB push. Intermediate frames are dropped, not
    // queued - the next eligible tick sends whatever is current.
    private readonly Dictionary<string, long> _lastPushTicks = new();

    public Slv3LightingFrameWriter(
        LightingEngine engine, Slv3Hub hub, IConfigStore store, Np50IdentifyTracker identify, Slv3LightingDeviceProvider provider,
        Func<long>? nowTicks = null, FeatureGates? gates = null)
    {
        _engine = engine;
        _hub = hub;
        _store = store;
        _identify = identify;
        _provider = provider;
        _nowTicks = nowTicks ?? (() => DateTime.UtcNow.Ticks);
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    private readonly Func<long> _nowTicks;
    private readonly FeatureGates _gates;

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
            try
            {
                var tickStart = Environment.TickCount64;
                Tick();
                _healthTickMaxMs = Math.Max(_healthTickMaxMs, Environment.TickCount64 - tickStart);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[lianli-wireless-lighting-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private enum StreamState { Open, GateOff, Disconnected, NoDevices }

    /// <summary>Whether this writer streams at all right now; the one answer <see cref="Tick"/> and <see cref="IdentifyChain"/> both act on.</summary>
    private StreamState CurrentStreamState() =>
        !_gates.Lighting ? StreamState.GateOff
        : !_hub.IsConnected ? StreamState.Disconnected
        : _engine.Devices.Length == 0 ? StreamState.NoDevices
        : StreamState.Open;

    /// <summary>Whether <see cref="Tick"/> streams this chain, or hands it back to firmware because every zone is uncontrolled.</summary>
    private static bool ChainStreams(IReadOnlyList<ResolvedZone> zones, IReadOnlyList<string> uncontrolled) =>
        !ZoneResolution.IsFullyUncontrolled(zones, uncontrolled);

    /// <summary>
    /// Flashes every zone of a chain through the frames this writer streams, for <paramref name="durationMs"/> counted
    /// from the first pushed frame that carries it; the chain's effect resumes through the normal path when it lapses.
    /// False when this writer will not stream the chain, so the caller never gets a flash that is scheduled but never
    /// shown. A chain accepted here that still cannot be pushed for the lapse (its sends keep failing) is a chain the
    /// radio is not reaching, which RF_Select would not reach either, so no fallback is sent for it.
    /// </summary>
    internal bool IdentifyChain(string macHex, int durationMs)
    {
        if (CurrentStreamState() != StreamState.Open) return false;
        var settings = _store.Load();
        foreach (var structure in _provider.BuildStructures())
        {
            if (!string.Equals(Slv3LightingDeviceProvider.MacFromDeviceId(structure.DeviceId), macHex, StringComparison.OrdinalIgnoreCase)) continue;
            var zones = ZoneResolution.Resolve(structure, settings);
            if (zones.Count == 0 || !ChainStreams(zones, settings.Devices.UncontrolledLightingDevices)) return false;
            foreach (var zone in zones) _identify.Schedule(zone.Id, durationMs, startOnShown: true);
            return true;
        }
        return false;
    }

    internal void Tick()
    {
        var streamState = CurrentStreamState();
        if (streamState == StreamState.GateOff)
        {
            FreezeRollingChains();
            return;
        }
        if (streamState == StreamState.Disconnected)
        {
            _lastSent.Clear();
            _lastPushTicks.Clear();
            _clock.Clear();
            DropSharedWindow();
            _argbRequests.Clear();
            return;
        }
        var settings = _store.Load();
        // A chain on its motherboard input has no engine cards, so this runs before the device check.
        ReconcileMotherboardArgb(settings, _nowTicks() / TimeSpan.TicksPerMillisecond);

        var devices = _engine.Devices;
        if (devices.Length == 0) return;
        // One read per tick: the engine takes its lock for it, and Stop holds that lock while disposing effects.
        var effectActive = _engine.HasActiveEffect;

        var globalBrightness = MasterBrightness.Resolve(settings);
        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var prefs = settings.Devices.LightingDevicePrefs;
        var nowTicks = _nowTicks();

        var structures = _provider.BuildStructures();
        var liveMacs = new HashSet<string>(structures.Count);

        var minPushIntervalMs = MinPushIntervalMs * Math.Max(1, structures.Count);
        var nowMs = UtcNowMs();
        AdvanceSharedWindow(nowMs);
        _rollingIds.Clear();
        _planChains = 0;
        _planLeds = 0;
        _planBytesPerFrame.Clear();
        _liveZones.Clear();
        _liveFlashing.Clear();
        _liveEqual.Clear();
        var rollingChains = 0;
        string? pushMac = null;
        var pushAgeMs = -1L;
        var pushHash = 0;
        var pushLeds = 0;

        foreach (var structure in structures)
        {
            var macHex = Slv3LightingDeviceProvider.MacFromDeviceId(structure.DeviceId);
            if (macHex.Length == 0) continue;
            liveMacs.Add(macHex);

            var zones = ZoneResolution.Resolve(structure, settings);
            if (!ChainStreams(zones, uncontrolled))
            {
                // Every zone of this chain is uncontrolled: stop streaming to it
                // so its reactive/onboard mode can take over.
                FreezeRollingChain(macHex);
                continue;
            }
            // A window still uploading would land after anything sent now and bury it.
            if (_rolling.TryGetValue(macHex, out var uploading) && UploadInFlight(uploading))
            {
                uploading.Visited = true;
                // Keeps the dashboard strip on the last reported colors for the upload's duration.
                _engine.Live.TouchZones(zones);
                // Queued content the user has turned off or changed since would only delay the frame that shows the change.
                if (_engine.Blackout || ChainStateSig(ZoneIds(zones), disabled, uncontrolled, prefs) != uploading.StateSig) _hub.TxBudget.Drop(macHex);
                foreach (var z in zones) _rollingIds.Add(z.Id);
                NotePlanned(macHex, structure);
                rollingChains++;
                continue;
            }
            // A HydroShift II or LANCOOL 217 streams live even under a preset stored before presets excluded it.
            if (!Slv3LightingDeviceProvider.IsHydroShiftStructure(structure)
                && !Slv3LightingDeviceProvider.IsLancool217Structure(structure)
                && settings.Devices.LianLiWireless.Chains.TryGetValue(macHex, out var chainLighting)
                && chainLighting.Mode != LianLiWirelessChainLighting.ModeCustom
                && TickPreset(macHex, structure, zones, disabled, chainLighting, globalBrightness, nowTicks))
            {
                continue;
            }

            if (TickRolling(macHex, structure, zones, disabled, uncontrolled, prefs, globalBrightness, nowTicks, nowMs))
            {
                rollingChains++;
                continue;
            }

            // While an effect is active, a zone with no engine frame or a fresh one it has not painted yet would
            // compose as black; keep what the chain already shows until the engine catches up. With no effect
            // (lighting Off) the frame streams as it always did.
            if (effectActive && !AllZoneFramesRendered(zones, devices))
            {
                // Keeps the dashboard preview on the held frame instead of expiring to the zeroed engine frame.
                _engine.Live.TouchZones(zones);
                LogMembership(macHex, "held", "held back, engine frame missing or not yet rendered", nowMs);
                continue;
            }

            SegmentFrameComposer.EnsureBuffers(structure, ref _segmentBuffers);
            SegmentFrameComposer.Compose(
                structure, zones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _segmentBuffers, _engine.Live, stageLive: true);
            _liveZones[macHex] = zones;
            // Only a flash active in this composed frame is carried by its push; one scheduled later waits for the next.
            foreach (var zone in zones)
            {
                if (!_identify.TryGetActive(zone.Id, nowTicks, out _)) continue;
                if (!_liveFlashing.TryGetValue(macHex, out var flashing)) _liveFlashing[macHex] = flashing = new List<string>();
                flashing.Add(zone.Id);
            }

            var totalLeds = FillWireBuffer(macHex, structure);
            if (totalLeds == 0) continue;

            var frameSpan = _wireBuffer.AsSpan(0, totalLeds);
            var hash = ComputeHash(frameSpan);

            // A dictionary miss defaults the tuple's string component to null,
            // not "" - IsNullOrEmpty covers both the miss and a not-yet-sent state.
            _lastSent.TryGetValue(macHex, out var last);
            var hasLastPush = _lastPushTicks.TryGetValue(macHex, out var lastPush);
            var sinceLastPushMs = hasLastPush ? (nowTicks - lastPush) / TimeSpan.TicksPerMillisecond : long.MaxValue;
            var confirmed = FindConfirmedEffectIndex(macHex);
            var driftedSinceLastConfirm = !string.IsNullOrEmpty(last.EffectIndexHex)
                && confirmed.Length > 0
                && sinceLastPushMs >= DriftConfirmWindowMs
                && !string.Equals(confirmed, last.EffectIndexHex, StringComparison.OrdinalIgnoreCase);
            if (last.Hash == hash && !driftedSinceLastConfirm)
            {
                // Unchanged since the last push, so the chain already shows it.
                _liveEqual.Add(macHex);
                continue;
            }

            if (sinceLastPushMs < minPushIntervalMs)
            {
                continue;
            }

            if (sinceLastPushMs > pushAgeMs)
            {
                pushMac = macHex;
                pushAgeMs = sinceLastPushMs;
                pushHash = hash;
                pushLeds = totalLeds;
                if (_pushBuffer.Length < totalLeds) _pushBuffer = new RgbColor[totalLeds];
                frameSpan.CopyTo(_pushBuffer);
            }
        }

        LogChainMembership(liveMacs, nowMs);
        ApplyWindowPlan(nowMs);
        RequestSharedWindow(nowMs);

        var livePushed = false;
        // A push blocks this thread on its header gaps, so one per tick (oldest
        // first) keeps later ticks inside a window's join range.
        if (pushMac is not null)
        {
            var due = (_rolling.TryGetValue(pushMac, out var pushedChain) && pushedChain.FrameDue) || _engine.Blackout;
            var pushed = _hub.SendRgbFrame(pushMac, _pushBuffer.AsSpan(0, pushLeds), PassThroughBrightnessPercent, IntervalTicks, out var sentEffectIndexHex, yieldToUploads: true, due);
            livePushed = pushed;
            // Stamped on failure too, or a failing chain stays oldest and takes every slot; one that waits with a claim retries before it lapses.
            if (pushed || !_hub.TxBudget.HasClaim(pushMac)) _lastPushTicks[pushMac] = nowTicks;
            if (pushed)
            {
                pushedChain?.FrameDue = false;
                _lastSent[pushMac] = (pushHash, sentEffectIndexHex);
                _presetBaseSent.Remove(pushMac);
                // The send blocks, so the flash it carried started showing at its end, not at tick start.
                if (_liveFlashing.TryGetValue(pushMac, out var carried))
                {
                    var shownTicks = _nowTicks();
                    foreach (var id in carried) _identify.MarkShown(id, shownTicks);
                }
            }
        }
        // Only the chain actually pushed (or already showing the same bytes) publishes; the rest keep their last output on show.
        foreach (var (mac, liveZones) in _liveZones)
        {
            if ((livePushed && mac == pushMac) || _liveEqual.Contains(mac))
            {
                _engine.Live.CommitZones(liveZones);
            }
            else
            {
                _engine.Live.TouchZones(liveZones);
            }
        }
        LogHealth(nowMs, rollingChains);

        // Chains that left rolling this tick (preset, uncontrolled, gone) forget their window.
        List<string>? idle = null;
        foreach (var (mac, st) in _rolling)
        {
            if (st.Visited)
            {
                st.Visited = false;
                continue;
            }
            CollectUpload(mac, st);
            if (st.Upload is null && st.Resend is not { IsCompleted: false }) (idle ??= new()).Add(mac);
        }
        if (idle is not null)
        {
            foreach (var mac in idle) _rolling.Remove(mac);
        }

        if (_lastSent.Count > liveMacs.Count)
        {
            var stale = new List<string>();
            foreach (var mac in _lastSent.Keys)
            {
                if (!liveMacs.Contains(mac)) stale.Add(mac);
            }
            foreach (var mac in stale)
            {
                _lastSent.Remove(mac);
                _lastPushTicks.Remove(mac);
            }
        }
    }

    // Rolling windows. Longer loops hitched the chain's frame decoder.
    internal const int WindowFrames = 30;
    // Plans that stretch the frame interval roll longer windows, so each chain takes fewer uploads: a chain stalls playback while it receives one.
    internal const int LongWindowFrames = 60;
    internal const int WindowIntervalTicks = 53;
    private const int WindowPeriodMs = 450;
    private int PendingTimeoutMs => 3 * WindowPeriodMs * Frames / WindowFrames;
    // Share of the TX budget a round of uploads, late passes included, may average; the rest absorbs a recovery resend and control frames.
    internal const double WindowAirShare = 0.8;
    // Share of the TX budget the worst-case 1-second burst may reach, leaving room for live frames and resends.
    internal const double WindowPeakShare = 0.9;
    // Observed writer tick jitter bound (tickMax in wa3c log) and first-pass USB write spread before late passes are booked (PlanUploadMs less two 60 ms late-pass gaps).
    private const int ObservedTickJitterMs = 220;
    private const int WindowPassSpreadMs = 80;
    internal const int UploadTimingSlackMs = TickPeriodMs + ObservedTickJitterMs + WindowPassSpreadMs;
    // Compressed bytes per LED per frame of a neonrain window, for a chain that has not uploaded yet.
    internal const double EstimatedBytesPerLedFrame = 1.72;
    // A chain's size estimate falls this much per upload after a larger window, so one large window does not settle the plan.
    private const double BytesPerFrameDecay = 0.9;
    private const double MinRenderPeriodMs = 150;
    // A round of uploads must finish within this much of one window's playback.
    private const double WindowCycleMs = 750;
    private const int MaxWindowStretch = 6;
    // Upload time a plan assumes, and the least a long window may keep playing after its replacement lands.
    private const double PlanUploadMs = 200;
    private const double MinPlanMarginMs = 1000;
    private const int HealthLogPeriodMs = 60_000;
    // A lower plan must hold this long, so a chain missing from one poll does not reset every chain.
    private const int StretchDownHoldMs = 10_000;
    // Live frames until a chain's brightness, prefs or power have settled, so a
    // window never bakes a change in late.
    private const int StateSettleMs = 300;

    // RF clock fit over recent GetMac samples. The RX clock runs near 1.6 ticks
    // per ms; a slope outside the bounds or a sample off the fit by more than
    // the residual limit means a reset clock or a stepped host clock.
    private const int ClockSampleMs = 250;
    private const int ClockSamples = 24;
    private const int MinClockSamples = 4;
    private const double MinTicksPerMs = 1.5;
    private const double MaxTicksPerMs = 1.7;
    private const double MaxClockResidualTicks = 64;

    // Last-frame margin: a chain goes live this many frames before its window would wrap.
    private const int WindowWrapMarginFrames = 2;
    // Render starts ahead of the request. An upload must wait until this first
    // frame is already playing: before that, the fan's loop index points at the
    // window's last (future) frames. Both margins are time, so they shrink in
    // frames as the interval stretches and a render stays usable within its period.
    private const double WindowLeadMs = 100;
    // Allow for clock-fit error at the boundary before replacing the old loop.
    private const double WindowStartSafetyMs = 66;
    private const double BaseFrameMs = WindowIntervalTicks / 1.6;
    internal static int LeadFramesFor(int stretch) => Math.Max(1, (int)Math.Round(WindowLeadMs / (BaseFrameMs * stretch)));
    internal static int SafetyFramesFor(int stretch) => Math.Max(1, (int)Math.Ceiling(WindowStartSafetyMs / (BaseFrameMs * stretch)));
    private int WindowLeadFrames => LeadFramesFor(_windowStretch);
    private int WindowStartSafetyFrames => SafetyFramesFor(_windowStretch);
    // A clock sample off the fit counts as an outlier; this many in a row mean the clock itself moved.
    private const int ClockOutliersToReset = 3;

    // Per chain: what it plays and the upload in flight.
    internal sealed class ChainRolling
    {
        public int StateSig;
        // What the learned divisor was learned for, and when the divisor-reset and live-interlude lines last went out.
        public SizeInputs? Size;
        public double NextDivisorLogMs;
        public double NextInterludeLogMs;
        public bool InInterlude;
        public double LiveUntilMs;
        public long WindowFirstFrame = long.MinValue;
        public long UploadedWindowId;
        public Task<bool>? Upload;
        public long UploadFirstFrame;
        public byte[]? UploadPayload;
        public int UploadLedCount;
        public byte[]? WindowPayload;
        // Dashboard bytes of the window playing, the one uploading, and a recycled buffer set.
        public Slv3RollingLoop? Loop, UploadLoop, SpareLoop;
        public int WindowLedCount;
        public bool Failing;
        public bool Visited;
        public double LastUploadStartMs;
        public bool Joinable;
        public int UploadStretch;
        public int UploadFrames = WindowFrames;
        public int DiagUploads;
        public double DiagUpMsSum;
        public double DiagUpMsMax;
        public long DiagLandMin = long.MaxValue;
        public long DiagLandMax = long.MinValue;
        public int DiagLate;
        public int DiagGapTicks;
        public int DiagLeds;
        public int DiagFailed;
        public int DiagReverts;

        public void ResetDiag()
        {
            DiagUploads = DiagLate = DiagGapTicks = DiagFailed = DiagReverts = 0;
            DiagUpMsSum = DiagUpMsMax = 0;
            DiagLandMin = long.MaxValue;
            DiagLandMax = long.MinValue;
        }
        // Written by the upload task, read after it completes.
        public Slv3Hub.WindowUploadResult UploadResult;
        public int UploadDivisor = 1;
        public double RetryAtMs;
        // Set when the device reverted this chain's effect: the next window goes up even if this chain already took one, ahead of the turn order.
        public bool ForceResend;
        // Set with ForceResend by a revert only; a stall-end replay reorders the turn but queues for the air as a regular upload.
        public bool ForcePriority;
        // A revert put the chain in recovery: a Recovery-priority window goes up each window until DeviceWatch sees one echoed.
        public bool Recovering;
        public double RecoveryStartMs;
        public int RecoveryWindows;
        public int RecoveryEchoBase;
        public int RecoveryReturnBase;
        public double RecoverySentMs;
        // Sent recovery windows since entry; an echo ends recovery, so this only counts unechoed ones.
        public int RecoverySent;
        public int RecoveryLoggedSent;
        public double RecoveryLoggedMs;
        public long RecoveryWindowId;
        public int RecoveryIntentGen;
        // Carried by the upload started for a forced resend, so it queues for the TX budget ahead of regular uploads.
        public Slv3UploadPriority UploadPriority;
        public double ProbeAtMs;
        // Set while the upload being started is a divisor probe, so its outcome can back the next probe off.
        public bool Probing;
        public int ProbeFailures;
        public double ProbeStartedMs;
        // Set while the hub eases the TX and this chain's window has time left, so its turn goes to chains that need it more.
        public bool BusyDeferred;
        // Whether the upload hold was logged for the current busy spell.
        public bool BusyHoldLogged;
        // Set when the chain went through a live interlude (an effect, setting or identify change), cleared when its next upload starts.
        public bool IntentPending
        {
            get => IntentGen != IntentClearedGen;
            set
            {
                if (value) IntentGen++;
                else IntentClearedGen = IntentGen;
            }
        }
        // Bumped on every intent; an upload clears intent only if none arrived since it started.
        public int IntentGen;
        public int IntentClearedGen;
        public int UploadIntentGen;
        // Whether the master level was zero on the last rolling tick; a change either way is user intent, not a brightness step.
        public bool MasterWasZero;
        // Compressed size of the last window this chain fit, to tell a hopeless probe before compressing for it.
        public int LastCompressedBytes;
        // Compressed bytes per uploaded frame of the chain's recent windows, peak-held; 0 until one lands.
        public double BytesPerFrame;
        public int WindowDivisor = 1;
        // Frames, stretch and frame interval of the playing window, so the stored window can be sent again as it is.
        public int WindowFramesPlayed;
        public int WindowStretchPlayed;
        // A rescue of the stored window in flight. Never overlaps an upload of the chain.
        public Task? Resend;
        // Hub-clock send time of the upload a rescue already answered, so one upload is rescued once.
        public long RescuedSentMs = long.MinValue;
        // Set by a revert or a user change until a live frame shows it: that frame does not wait behind the resends of other chains.
        public bool FrameDue;
        // The freeze frame of a chain that stops being streamed, while it waits for room.
        public RgbColor[]? HeldFreeze;
    }

    // Echo wait before an unechoed upload is rescued: regular echoes later than this are rare, so earlier would mostly be spurious.
    internal const long RescueMinAgeMs = 1500;
    // The firmware reverts a fixed time after a lost upload, so a rescue later than this lands after the revert.
    // A single upload over 43 data packets (a 24-pin Strimer on a busy effect) gets no rescue: its late passes wait for the next second, so its loss is proven only after this.
    internal const long RescueMaxAgeMs = 2300;

    /// <summary>Sees each upload task as it starts; tests wait on it.</summary>
    internal Action<Task> Started { get; set; } = _ => { };

    /// <summary>
    /// Sends the chain's stored window once more when its newest upload is unechoed past the rescue age. The resend
    /// queues for the TX budget like any upload and gives up when it could no longer land before the revert or the window's end.
    /// </summary>
    internal void UpdateStoredResend(string macHex, ChainRolling st, double nowMs)
    {
        if (st.Resend is { IsCompleted: true })
        {
            st.Resend = null;
        }
        if (_hub.TxThrottled || st.Resend is not null || st.Upload is not null || st.Recovering || st.ForceResend || st.IntentPending
            || st.WindowPayload is null || st.WindowFirstFrame == long.MinValue)
        {
            return;
        }
        var watch = _hub.DeviceWatch;
        if (!watch.TryGetUnechoedRegular(macHex, out var sentMs, out var idx) || sentMs == st.RescuedSentMs)
        {
            return;
        }
        var age = _hub.NowMs - sentMs;
        if (age < RescueMinAgeMs || age > RescueMaxAgeMs || !watch.RescueAllowed(macHex)
            || st.WindowStretchPlayed != _windowStretch || !TryCurrentFrame(nowMs, out var current))
        {
            return;
        }
        var remainingMs = (st.WindowFirstFrame + st.WindowFramesPlayed - WindowWrapMarginFrames - current) * BaseFrameMs * _windowStretch;
        var spareMs = remainingMs - Math.Max(st.DiagUpMsMax, PlanUploadMs);
        if (spareMs <= 0)
        {
            return;
        }
        st.RescuedSentMs = sentMs;
        watch.NoteRescueStart(macHex, idx, sentMs);
        var payload = st.WindowPayload;
        var leds = st.WindowLedCount;
        var frames = st.WindowFramesPlayed / st.WindowDivisor;
        var interval = WindowInterval * st.WindowDivisor;
        var maxQueueMs = (int)Math.Min(spareMs, RescueMaxAgeMs - age);
        st.Resend = Task.Run(() => ResendStoredWindowAsync(macHex, payload, leds, frames, interval, maxQueueMs, (int)spareMs));
        Started(st.Resend);
    }

    private async Task ResendStoredWindowAsync(string macHex, byte[] payload, int ledCount, int frames, int interval, int maxQueueMs, int lateWithinMs)
    {
        try
        {
            var result = await _hub.SendRgbWindowResultAsync(macHex, payload, ledCount, frames, interval, PassThroughBrightnessPercent, -1, Slv3UploadPriority.Recovery, maxQueueMs, rescue: true, lateWithinMs).ConfigureAwait(false);
            // Its queue time must not be taken off the next regular upload's time.
            _hub.TakeAdmitWaitMs(macHex);
            if (result == Slv3Hub.WindowUploadResult.NotAdmitted)
            {
                _hub.DeviceWatch.NoteRescueNotAdmitted(macHex, _hub.NowMs, ServiceLog.Info);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[slv3-rescue] chain {macHex} stored window resend failed: {ex.Message}");
        }
    }

    // A window upload or a rescue is on the air: anything sent to the chain now would be buried by it or bury it.
    internal static bool UploadInFlight(ChainRolling st) => st.Upload is { IsCompleted: false } || st.Resend is { IsCompleted: false };

    // While the RX reports busy a chain skips its upload turn until its window has no more than the deadline left. The
    // deadline leaves one full retry: a render to join (its period plus lead), the upload itself (the larger of the
    // observed worst and the plan's assumption), one turn behind another chain, and the plan's minimum margin. A window too short
    // to leave any room beyond that is never deferred.
    internal static double BusyDeferDeadlineMs(double renderPeriodMs, double uploadMs, double turnMs) =>
        renderPeriodMs + WindowLeadMs + Math.Max(uploadMs, PlanUploadMs) + turnMs + MinPlanMarginMs;

    /// <summary>Whether the chain's upload can wait while the hub throttles the TX: its window still plays past the deadline.</summary>
    internal bool ShouldDeferForBusy(ChainRolling st, double nowMs) =>
        _hub.TxThrottled && st.WindowFirstFrame != long.MinValue && TryCurrentFrame(nowMs, out var current)
        && WindowOutlastsBusyDeadline(st.WindowFirstFrame, current, Frames, _windowStretch,
            BusyDeferDeadlineMs(_windowRequestPeriodMs, st.DiagUpMsMax, _planChains > 0 ? _planCycleMs / _planChains : _planCycleMs));

    internal static bool WindowOutlastsBusyDeadline(long windowFirstFrame, long currentFrame, int frames, int stretch, double deadlineMs) =>
        (windowFirstFrame + frames - WindowWrapMarginFrames - currentFrame) * BaseFrameMs * stretch > deadlineMs;

    // Frame-count divisors a chain may step down through when its window compresses past the firmware cap.
    internal const int MaxWindowDivisor = 3;
    /// <summary>The ladder reaches the shortest loop a short-window plan can fall back to, so longer windows never fit less content.</summary>
    internal static int MaxDivisorFor(int frames) => Math.Max(1, frames / (WindowFrames / MaxWindowDivisor));
    // A chain that cannot fit even at the floor is not retried for this long.
    private const double OversizeRetryMs = 10000;
    // A reduced chain tries one divisor lower this often, so it recovers when the content gets simpler.
    private const double DivisorProbeMs = 60000;
    // Chains probe at offsets within this span, so the larger uploads of a probe do not all land in the same seconds.
    private const double DivisorProbeStaggerMs = 7500;
    private const int DivisorProbeStaggerSlots = 8;
    // A failed probe doubles the wait, up to this many doublings.
    private const int MaxProbeBackoffDoublings = 3;
    // A probe is skipped when the size at one divisor lower, scaled from the last fit, exceeds the cap by more than this factor.
    private const double ProbeHopelessFactor = 1.25;
    private readonly Dictionary<string, int> _windowDivisors = new();
    private readonly HashSet<string> _oversizeLogged = new();

    /// <summary>
    /// Resamples a full window (loop slot = absolute frame mod the window's frame count, first absolute frame
    /// <paramref name="firstFrame"/>) to frames / divisor frames, each playing divisor times longer,
    /// so the loop still spans the same wall-clock time. Loop slot = (frame / divisor) mod frame count.
    /// </summary>
    internal static byte[] ReduceWindow(byte[] full, int ledCount, long firstFrame, int divisor, int frames = WindowFrames)
    {
        var count = frames / divisor;
        var stride = ledCount * 3;
        var reduced = new byte[count * stride];
        var firstGroup = (firstFrame + divisor - 1) / divisor;
        for (var i = 0; i < count; i++)
        {
            var group = firstGroup + i;
            var j = (int)Math.Clamp(group * divisor + (divisor - 1) / 2 - firstFrame, 0, frames - 1);
            Buffer.BlockCopy(full, WindowSlot(firstFrame + j, frames) * stride, reduced, (int)(group % count) * stride, stride);
        }
        return reduced;
    }

    /// <summary>
    /// The latest frame any divisor an upload may step to starts its loop on, so the safety margin
    /// holds whichever divisor the upload settles on.
    /// </summary>
    internal static long LatestLoopStart(long firstFrame, int frames = WindowFrames)
    {
        var latest = firstFrame;
        for (var d = 2; d <= MaxDivisorFor(frames); d++)
        {
            latest = Math.Max(latest, (firstFrame + d - 1) / d * d);
        }
        return latest;
    }

    /// <summary>Everything that decides how big a chain's window compresses; the learned divisor is only valid for these.</summary>
    internal readonly record struct SizeInputs(int Sig, int Leds, int Frames, int Stretch, bool Identifying);

    private const double RollingLogPeriodMs = 10_000;

    /// <summary>
    /// Relearns the chain's window divisor only when an input to the window size differs from the one it was learned for;
    /// a settling or no-look-ahead pass with the same inputs keeps it. Returns whether it reset.
    /// </summary>
    internal bool ResetDivisorIfSizeChanged(string macHex, ChainRolling st, SizeInputs now, double nowMs)
    {
        if (st.Size is { } was && was == now)
        {
            return false;
        }
        var reason = st.Size is not { } w ? "first"
            : w.Sig != now.Sig ? "sig"
            : w.Leds != now.Leds ? "leds"
            : w.Frames != now.Frames ? "frames"
            : w.Stretch != now.Stretch ? "stretch"
            : "identify";
        st.Size = now;
        ResetWindowDivisor(macHex, st);
        // New content is priced afresh by its first window; a plan change keeps the estimate so the plan does not swing back.
        if (reason is "sig" or "leds") st.BytesPerFrame = 0;
        if (nowMs >= st.NextDivisorLogMs)
        {
            st.NextDivisorLogMs = nowMs + RollingLogPeriodMs;
            ServiceLog.Info($"[slv3-divisor-reset] chain {macHex} reason={reason}");
        }
        return true;
    }

    /// <summary>Forgets what a chain learned about its window size, so new content is tried at full length.</summary>
    internal void ResetWindowDivisor(string macHex, ChainRolling st)
    {
        _windowDivisors.Remove(macHex);
        _oversizeLogged.Remove(macHex);
        st.RetryAtMs = 0;
        st.ProbeAtMs = 0;
        st.Probing = false;
        st.ProbeFailures = 0;
        st.LastCompressedBytes = 0;
    }

    /// <summary>A stable slot per chain, so periodic per-chain work spreads over a period instead of firing together.</summary>
    internal static int StaggerSlot(string macHex, int slots)
    {
        var sum = 0;
        foreach (var c in macHex) sum = sum * 31 + c;
        return (int)((uint)sum % (uint)slots);
    }

    private static double ProbePeriodMs(ChainRolling st) =>
        DivisorProbeMs * (1 << Math.Min(st.ProbeFailures, MaxProbeBackoffDoublings));

    // Same period for every chain, a fixed phase per chain, applied when a chain first schedules a probe.
    private static double ProbePhaseMs(string macHex) => StaggerSlot(macHex, DivisorProbeStaggerSlots) * DivisorProbeStaggerMs;

    /// <summary>One divisor lower holds about d/(d-1) times the slots, so a chain whose last fit was already near the cap cannot fit there.</summary>
    internal static bool ProbeCannotFit(ChainRolling st, int divisor) =>
        divisor > 1 && st.LastCompressedBytes > 0
        && (double)st.LastCompressedBytes * divisor / (divisor - 1) > TinyUz.MaxCompressedLength * ProbeHopelessFactor;

    /// <summary>The divisor an upload starts at: the remembered one, or one lower when the periodic probe is due.</summary>
    internal int StartDivisor(string macHex, ChainRolling st, double nowMs)
    {
        var divisor = Math.Min(_windowDivisors.GetValueOrDefault(macHex, 1), MaxDivisorFor(Frames));
        st.Probing = false;
        if (divisor > 1 && nowMs >= st.ProbeAtMs)
        {
            st.ProbeStartedMs = nowMs;
            st.ProbeAtMs = nowMs + ProbePeriodMs(st);
            // A probe that cannot fit would compress a full window only to be refused.
            if (ProbeCannotFit(st, divisor)) return divisor;
            st.Probing = true;
            return divisor - 1;
        }
        return divisor;
    }

    // Starts at the chain's remembered divisor and steps down while the firmware cap refuses the payload.
    internal async Task<bool> UploadWindowAsync(string macHex, ChainRolling st, byte[] full, int ledCount, long firstFrame, int startDivisor, int interval, long windowId = -1, int frames = WindowFrames, int maxQueueMs = Slv3Hub.AdmitMaxWaitMs)
    {
        var result = Slv3Hub.WindowUploadResult.TooLarge;
        var used = startDivisor;
        for (var d = startDivisor; d <= MaxDivisorFor(frames); d++)
        {
            used = d;
            var payload = d == 1 ? full : ReduceWindow(full, ledCount, firstFrame, d, frames);
            st.UploadPayload = payload;
            result = await _hub.SendRgbWindowResultAsync(macHex, payload, ledCount, frames / d, interval * d, PassThroughBrightnessPercent, windowId, st.UploadPriority, maxQueueMs).ConfigureAwait(false);
            if (result != Slv3Hub.WindowUploadResult.TooLarge) break;
        }
        st.UploadResult = result;
        st.UploadDivisor = used;
        return result == Slv3Hub.WindowUploadResult.Sent;
    }

    // One look-ahead render per window serves every chain: all chains play on
    // the same RX clock and frame grid.
    internal AheadRequest? _windowPending;
    private long _windowPendingFirstFrame;
    private double _windowRequestedAtMs;
    private double _nextWindowRequestMs;
    private DeviceFrame[][]? _windowFrames;
    private string[] _windowIds = Array.Empty<string>();
    private long _windowFirstFrame;
    private long _windowId;
    private long _windowStartedId;
    private int _windowStretch = 1;
    private int _planFrames = WindowFrames;
    private double _planCycleMs = WindowPeriodMs;
    private double _windowRequestPeriodMs = WindowPeriodMs;
    private readonly Dictionary<string, IReadOnlyList<ResolvedZone>> _liveZones = new();
    private readonly Dictionary<string, List<string>> _liveFlashing = new();
    private readonly HashSet<string> _liveEqual = new();
    private int _planChains;
    private int _planLeds;
    private readonly List<double> _planBytesPerFrame = new();
    private RgbColor[] _pushBuffer = Array.Empty<RgbColor>();
    private double _healthNextLogMs;
    private int _healthUploadsOk;
    private int _healthUploadsFailed;
    private int _healthRenders;
    private int _healthUntaken;
    private double _stretchDownSinceMs;
    private long _healthTickMaxMs;
    private readonly HashSet<string> _rollingIds = new();

    internal readonly Dictionary<string, ChainRolling> _rolling = new();
    internal readonly List<(double Utc, double Rf)> _clock = new();
    private double _nextClockSampleMs;
    private int _clockOutliers;

    /// <summary>Wall clock in Unix ms for the window grid; tests replace it.</summary>
    internal Func<double> UtcNowMs { get; set; } = () => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>Least-squares rf = a + b * utcMs; false until enough samples give a plausible slope.</summary>
    internal static bool TryFitClock(IReadOnlyList<(double Utc, double Rf)> samples, out double a, out double b)
    {
        a = 0;
        b = 0;
        if (samples.Count < MinClockSamples) return false;
        double mx = 0, my = 0;
        foreach (var (u, r) in samples) { mx += u; my += r; }
        mx /= samples.Count;
        my /= samples.Count;
        double sxy = 0, sxx = 0;
        foreach (var (u, r) in samples) { sxy += (u - mx) * (r - my); sxx += (u - mx) * (u - mx); }
        if (sxx <= 0) return false;
        b = sxy / sxx;
        a = my - b * mx;
        return b > MinTicksPerMs && b < MaxTicksPerMs;
    }

    /// <summary>Compressed bytes of a chain's window after the divisor ladder clamps it to the firmware cap.</summary>
    internal static double ClampedCompressedBytes(double bytesPerFrame, int frames)
    {
        var maxDivisor = MaxDivisorFor(frames);
        for (var d = 1; d <= maxDivisor; d++)
        {
            var size = bytesPerFrame * (frames / d);
            if (size <= TinyUz.MaxCompressedLength) return size;
        }
        return TinyUz.MaxCompressedLength;
    }

    /// <summary>Worst-case TX budget payloads in one sliding second under round-robin spacing.</summary>
    internal static int PlanPeakAir(IReadOnlyList<double> bytesPerFrame, int frames, double cycleMs, bool latePasses)
    {
        if (bytesPerFrame.Count == 0) return 0;
        var costs = new int[bytesPerFrame.Count];
        var sum = 0;
        for (var i = 0; i < bytesPerFrame.Count; i++)
        {
            costs[i] = Slv3Hub.WindowAirCost(ClampedCompressedBytes(bytesPerFrame[i], frames), latePasses);
            sum += costs[i];
        }
        Array.Sort(costs);
        Array.Reverse(costs);
        var turnMs = cycleMs / bytesPerFrame.Count;
        var uploadsInSecond = (int)Math.Floor((Slv3TxBudget.WindowMs + UploadTimingSlackMs) / turnMs) + 1;
        return MaxBurst(costs, sum, uploadsInSecond);
    }

    private static int MaxBurst(int[] costsDescending, int sum, int uploads)
    {
        var n = costsDescending.Length;
        var total = (uploads / n) * sum;
        var rem = uploads % n;
        for (var i = 0; i < rem; i++) total += costsDescending[i];
        return total;
    }

    /// <summary>Frame stretch and ms per round of uploads, so the round stays under its share of the TX budget in both average and per-second peak, and inside one window.</summary>
    /// <param name="bytesPerFrame">Each planned chain's compressed bytes per uploaded frame.</param>
    internal static (int Stretch, double CycleMs, int Frames, bool LatePasses) WindowPlan(IReadOnlyList<double> bytesPerFrame)
    {
        var shortPlan = WindowPlanFor(bytesPerFrame, WindowFrames, latePasses: true);
        if (shortPlan.Stretch <= 1) return shortPlan;
        var longPlan = WindowPlanFor(bytesPerFrame, LongWindowFrames, latePasses: true);
        var peakBudget = Slv3TxBudget.PayloadsPerSecond * WindowPeakShare;
        // Keep short windows when doubling the frame count would push a single upload burst over the peak budget and the short plan still fits without extra stretch.
        if (PlanPeakAir(bytesPerFrame, longPlan.Frames, longPlan.CycleMs, longPlan.LatePasses) > peakBudget
            && PlanPeakAir(bytesPerFrame, shortPlan.Frames, shortPlan.CycleMs, shortPlan.LatePasses) <= peakBudget
            && shortPlan.Stretch <= longPlan.Stretch
            && shortPlan.CycleMs <= WindowCycleMs * shortPlan.Stretch)
        {
            return shortPlan;
        }
        return KeepsMargin(longPlan) ? longPlan : WindowPlanFor(bytesPerFrame, LongWindowFrames, latePasses: false);
    }

    private static bool KeepsMargin((int Stretch, double CycleMs, int Frames, bool LatePasses) plan) =>
        WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, PlanUploadMs) >= MinPlanMarginMs;

    private static (int Stretch, double CycleMs, int Frames, bool LatePasses) WindowPlanFor(IReadOnlyList<double> bytesPerFrame, int frames, bool latePasses)
    {
        var scale = frames / (double)WindowFrames;
        var avgBudget = Slv3TxBudget.PayloadsPerSecond * WindowAirShare;
        var peakBudget = Slv3TxBudget.PayloadsPerSecond * WindowPeakShare;
        var costs = new int[bytesPerFrame.Count];
        var payloads = 0;
        for (var i = 0; i < bytesPerFrame.Count; i++)
        {
            costs[i] = Slv3Hub.WindowAirCost(ClampedCompressedBytes(bytesPerFrame[i], frames), latePasses);
            payloads += costs[i];
        }
        var airMs = payloads * 1000 / avgBudget;
        var burstCycleMs = 0.0;
        if (costs.Length > 0)
        {
            Array.Sort(costs);
            Array.Reverse(costs);
            var maxUploads = 1;
            while (MaxBurst(costs, payloads, maxUploads + 1) <= peakBudget) maxUploads++;
            // +1 ms clears Slv3TxBudget's inclusive <= WindowMs window so the oldest upload ages out before the (maxUploads+1)th starts.
            burstCycleMs = costs.Length * (double)(Slv3TxBudget.WindowMs + UploadTimingSlackMs + 1) / maxUploads;
        }
        var cycleMs = Math.Max(Math.Max(WindowPeriodMs, Math.Max(airMs, burstCycleMs)), MinRenderPeriodMs * bytesPerFrame.Count);
        var stretch = Math.Clamp((int)Math.Ceiling(cycleMs / (WindowCycleMs * scale)), 1, MaxWindowStretch);
        while (frames > WindowFrames && stretch < MaxWindowStretch && WindowMarginMs(stretch, frames, cycleMs, PlanUploadMs) < MinPlanMarginMs)
        {
            stretch++;
        }
        return (stretch, cycleMs, frames, latePasses);
    }

    /// <summary>
    /// Time a chain's window keeps playing after its replacement has landed: the window's frames less the wrap
    /// margin, less the frames the next upload waits to start, less one round and the upload itself.
    /// </summary>
    internal static double WindowMarginMs(int stretch, int frames, double cycleMs, double uploadMs) =>
        (frames - WindowWrapMarginFrames - SafetyFramesFor(stretch)) * BaseFrameMs * stretch - cycleMs - uploadMs;

    private void NotePlanned(string macHex, DeviceStructure structure)
    {
        _planChains++;
        var leds = 0;
        foreach (var segment in structure.Segments) leds += segment.LedCount;
        _planLeds += leds;
        _planBytesPerFrame.Add(_rolling.TryGetValue(macHex, out var st) && st.BytesPerFrame > 0 ? st.BytesPerFrame : leds * EstimatedBytesPerLedFrame);
    }

    private void ApplyWindowPlan(double nowMs)
    {
        if (_planChains == 0) return;
        var plan = WindowPlan(_planBytesPerFrame);
        var (stretch, cycleMs, frames, latePasses) = plan;
        // Ordered by stretch, then length: a lower plan must hold before it applies.
        var level = stretch * 1000 + frames;
        var current = _windowStretch * 1000 + _planFrames;
        if (level >= current) _stretchDownSinceMs = 0;
        if (level == current)
        {
            _windowRequestPeriodMs = cycleMs / _planChains;
            _planCycleMs = cycleMs;
            _hub.WindowLatePassesPlanned = latePasses;
            return;
        }
        if (level < current)
        {
            if (_stretchDownSinceMs == 0) _stretchDownSinceMs = nowMs;
            if (nowMs - _stretchDownSinceMs < StretchDownHoldMs) return;
            _stretchDownSinceMs = 0;
        }
        _windowRequestPeriodMs = cycleMs / _planChains;
        _hub.WindowLatePassesPlanned = latePasses;
        if (plan.Frames == LongWindowFrames && !KeepsMargin(plan))
        {
            ServiceLog.Warn($"[lianli-wireless] plan does not fit: {_planChains} chains need a {cycleMs:F0} ms round at the longest frame interval, windows may run out before replacement");
        }
        ServiceLog.Info($"[lianli-wireless] plan stretch={stretch} frames={frames} cycleMs={cycleMs:F0} windowMs={frames * BaseFrameMs * stretch:F0} chains={_planChains} leds={_planLeds} latePasses={(latePasses ? "planned" : "leftover")}");
        _windowStretch = stretch;
        _planFrames = frames;
        // Divisors learned at the old length no longer mean the same loop.
        _windowDivisors.Clear();
        _oversizeLogged.Clear();
        foreach (var chain in _rolling.Values)
        {
            chain.RetryAtMs = 0;
            chain.ProbeAtMs = 0;
            chain.Probing = false;
            chain.ProbeFailures = 0;
            chain.LastCompressedBytes = 0;
        }
        _planCycleMs = cycleMs;
        DropSharedWindow();
        // Frame numbers and coverage are in units of the old interval.
        foreach (var st in _rolling.Values) st.WindowFirstFrame = long.MinValue;
    }

    private void LogHealth(double nowMs, int rollingChains)
    {
        if (_planChains == 0) return;
        LogChainDiag(nowMs);
        if (nowMs < _healthNextLogMs) return;
        var rx = _hub.TakeReception();
        var air = _hub.TxBudget.TakeStats();
        // A first call or a return from idle has no full period to report.
        if (_healthNextLogMs > 0 && nowMs - _healthNextLogMs < HealthLogPeriodMs)
        {
            ServiceLog.Info($"[lianli-wireless] health chains={_planChains} rolling={rollingChains} live={_planChains - rollingChains} uploads ok={_healthUploadsOk} fail={_healthUploadsFailed} renders={_healthRenders} untaken={_healthUntaken} airLightingMax={air.LightingMax} airControlMax={air.ControlMax} airBookedMax={air.AirMax} airWaitMaxMs={air.WaitMaxMs} recoveryWaitMaxMs={air.RecoveryWaitMaxMs} queuedMax={air.QueuedMax} airTimeouts={air.TimedOut} framesHeld={air.FramesHeld} tickMax={_healthTickMaxMs} rx heard={rx.Heard} nodata={rx.NoData} other={rx.Other} chainsHeard={rx.ChainsHeard} stalledMs={rx.StalledMs}");
        }
        _healthNextLogMs = nowMs + HealthLogPeriodMs;
        _healthUploadsOk = _healthUploadsFailed = _healthRenders = _healthUntaken = 0;
        _healthTickMaxMs = 0;
    }

    // One line per bound chain per period, so uploads per period, upload time, landing margin, late-pass use and echo counts read straight from the bundle.
    private const double ChainDiagMs = 60_000;
    private const int ChainDiagStaggerSlots = 8;
    // Per chain, offset by a stable slot, so the lines and their reads do not all fire in one tick.
    private readonly Dictionary<string, double> _chainDiagNextMs = new();

    private void LogChainDiag(double nowMs)
    {
        var hubNow = Environment.TickCount64;
        foreach (var fan in _hub.State.Fans)
        {
            if (!fan.BoundToUs) continue;
            if (!_chainDiagNextMs.TryGetValue(fan.Mac, out var due))
            {
                _chainDiagNextMs[fan.Mac] = nowMs + ChainDiagMs + StaggerSlot(fan.Mac, ChainDiagStaggerSlots) * (ChainDiagMs / ChainDiagStaggerSlots);
                continue;
            }
            if (nowMs < due) continue;
            _chainDiagNextMs[fan.Mac] = nowMs + ChainDiagMs;
            var path = "live";
            var upload = "uploads=0";
            var anomaly = _hub.TxThrottled;
            if (_rolling.TryGetValue(fan.Mac, out var chain))
            {
                var n = chain.DiagUploads;
                var avg = n > 0 ? chain.DiagUpMsSum / n : 0;
                var landMin = n > 0 ? chain.DiagLandMin : 0;
                var landMax = n > 0 ? chain.DiagLandMax : 0;
                path = chain.WindowFirstFrame != long.MinValue ? "roll" : "live";
                var margin = n > 0 ? WindowMarginMs(_windowStretch, Frames, _planCycleMs, chain.DiagUpMsMax) : 0;
                upload = $"leds={chain.DiagLeds} frames={Frames} stretch={_windowStretch} uploads={n} upMs avg={avg:F0} max={chain.DiagUpMsMax:F0} land min={landMin} max={landMax} late={chain.DiagLate} gapTicks={chain.DiagGapTicks} marginMs={margin:F0}";
                var late = _hub.TakeLatePassCounts(fan.Mac);
                upload += $" latePasses done={late.Done} skipped={late.Skipped}";
                var rescue = _hub.DeviceWatch.TakeRescueStats(fan.Mac);
                if (RescueStatsLine(fan.Mac, rescue) is { } rescueLine) ServiceLog.Info(rescueLine);
                anomaly |= chain.DiagFailed > 0 || chain.DiagReverts > 0 || late.Skipped > 0;
                chain.ResetDiag();
            }
            var summary = _hub.DeviceWatch.Take(fan.Mac, hubNow);
            var deviceAnomaly = summary is { } sw && (sw.Unconfirmed > 0 || sw.StuckEvents > 0 || sw.SendFailed > 0);
            var dev = summary is { } w
                ? $"dev sent={w.Sent} confirmed={w.Confirmed} unconfirmed={w.Unconfirmed} confMs avg={w.LatencyAvgMs} max={w.LatencyMaxMs} reports={w.Reports} idxChanges={w.IdxChanges} idx={w.LastReportedIdx} sinceConfirmMs={w.SinceConfirmMs} pendingMs={w.PendingMs} stuck={w.StuckEvents} suppressed={w.Suppressed} sendFail={w.SendFailed} stale={fan.Stale}"
                : "dev none";
            anomaly |= deviceAnomaly;
            if (anomaly)
            {
                ServiceLog.Info($"[lianli-wireless] chain {fan.Mac} path={path} {upload} {dev}");
            }
        }
    }

    private int WindowInterval => WindowIntervalTicks * _windowStretch;

    private int Frames => _planFrames;

    /// <summary>Wall-clock ms at the middle of each window frame, first frame <paramref name="firstFrame"/>.</summary>
    internal static long[] WindowTickTimes(double a, double b, long firstFrame, double intervalTicks = WindowIntervalTicks, int frames = WindowFrames)
    {
        var ticks = new long[frames];
        for (var k = 0; k < frames; k++)
        {
            ticks[k] = (long)Math.Round(((firstFrame + k + 0.5) * intervalTicks - a) / b);
        }
        return ticks;
    }

    /// <summary>The loop slot a chain plays for absolute frame <paramref name="frame"/>.</summary>
    internal static int WindowSlot(long frame, int frames = WindowFrames) => (int)(frame % frames);

    private bool TryCurrentFrame(double nowMs, out long frame)
    {
        frame = 0;
        if (!TryFitClock(_clock, out var a, out var b)) return false;
        frame = (long)Math.Floor((a + b * nowMs) / WindowInterval);
        return true;
    }

    private void SampleClock(double nowMs)
    {
        if (nowMs < _nextClockSampleMs) return;
        _nextClockSampleMs = nowMs + ClockSampleMs;
        if (!_hub.TryReadRfClock(out var rf, out var utc)) return;
        if (_clock.Count > 0 && rf < _clock[^1].Rf)
        {
            // Frame numbers from the old clock would never reach a join range.
            _clock.Clear();
            DropSharedWindow();
        }
        else if (TryFitClock(_clock, out var a, out var b) && Math.Abs(rf - (a + b * utc)) > MaxClockResidualTicks)
        {
            if (++_clockOutliers < ClockOutliersToReset) return;
            _clock.Clear();
            DropSharedWindow();
        }
        _clockOutliers = 0;
        _clock.Add((utc, rf));
        if (_clock.Count > ClockSamples) _clock.RemoveAt(0);
    }

    /// <summary>Null when nothing happened. An outcome can fall in the minute after its rescue, so any counter prints the line.</summary>
    internal static string? RescueStatsLine(string mac, (int Rescues, int Saved, int Spurious, int Lost, int Unknown) s) =>
        s == default ? null : $"[slv3-rescue-stats] chain {mac} rescues={s.Rescues} saved={s.Saved} spurious={s.Spurious} lost={s.Lost} unknown={s.Unknown}";

    private static List<string> ZoneIds(IReadOnlyList<ResolvedZone> zones)
    {
        var ids = new List<string>(zones.Count);
        foreach (var z in zones)
        {
            if (!ids.Contains(z.Id)) ids.Add(z.Id);
        }
        return ids;
    }

    private static int ChainStateSig(
        IReadOnlyList<string> ids, List<string> disabled, List<string> uncontrolled,
        Dictionary<string, LightingDevicePreference> prefs)
    {
        var hc = new HashCode();
        foreach (var id in ids)
        {
            hc.Add(disabled.Contains(id));
            hc.Add(uncontrolled.Contains(id));
            if (prefs.TryGetValue(id, out var p))
            {
                hc.Add(p.Brightness);
                hc.Add(p.Hue);
                hc.Add(p.Saturation);
                hc.Add(p.AdjustRed);
                hc.Add(p.AdjustGreen);
                hc.Add(p.AdjustBlue);
                hc.Add(p.AdjustTemperature);
                hc.Add(p.AdjustSaturation);
                hc.Add(p.ColorOrder);
            }
        }
        return hc.ToHashCode();
    }

    // Publishes a finished look-ahead render as the current shared window. A
    // render whose first half already played is dropped (its slots would be
    // stale once the loop wraps) and re-requested at once.
    private void AdvanceSharedWindow(double nowMs)
    {
        var req = _windowPending;
        if (req is null) return;
        if (!req.Done.IsSet)
        {
            if (nowMs - _windowRequestedAtMs > PendingTimeoutMs) DropSharedWindow();
            return;
        }
        _windowPending = null;
        if (req.Frames is null || !TryCurrentFrame(nowMs, out var current)
            || current - _windowPendingFirstFrame > Frames / 2)
        {
            _nextWindowRequestMs = 0;
            return;
        }
        _windowFrames = req.Frames;
        _windowIds = req.DeviceIds;
        _windowFirstFrame = _windowPendingFirstFrame;
        _windowId++;
    }

    // Asks for the next window over every zone that rolled this tick.
    private void RequestSharedWindow(double nowMs)
    {
        if (_rollingIds.Count == 0)
        {
            DropSharedWindow();
            return;
        }
        SampleClock(nowMs);
        if (_windowPending is not null || nowMs < _nextWindowRequestMs) return;
        // A render no chain has taken yet stays up until it leaves its join range.
        if (_windowFrames is not null && _windowStartedId != _windowId
            && TryCurrentFrame(nowMs, out var playing) && playing < _windowFirstFrame + Frames / 2)
        {
            return;
        }
        if (!TryFitClock(_clock, out var a, out var b)) return;
        _healthRenders++;
        if (_windowFrames is not null && _windowStartedId != _windowId) _healthUntaken++;
        _windowPendingFirstFrame = (long)Math.Floor((a + b * nowMs) / WindowInterval) + WindowLeadFrames;
        _windowRequestedAtMs = nowMs;
        _nextWindowRequestMs = nowMs + _windowRequestPeriodMs;
        var ids = new string[_rollingIds.Count];
        _rollingIds.CopyTo(ids);
        _windowPending = _engine.RequestAhead(ids, WindowTickTimes(a, b, _windowPendingFirstFrame, WindowInterval, Frames));
    }

    private void DropSharedWindow()
    {
        _windowPending?.Abandon();
        _windowPending = null;
        _windowFrames = null;
        _nextWindowRequestMs = 0;
    }

    /// <summary>Takes a pending revert resend, enters recovery on a revert, and keeps a recovering chain going.</summary>
    internal void TickRecovery(string macHex, ChainRolling st, double nowMs)
    {
        if (st.Recovering)
        {
            CheckRecoveryExit(macHex, st, nowMs);
        }
        if (_hub.DeviceWatch.TakeResend(macHex, out var resendPriority))
        {
            if (st.Recovering)
            {
                // Recovery owns pacing; on a revert, drop window coverage so live frames replace the firmware default.
                if (resendPriority)
                {
                    st.WindowFirstFrame = long.MinValue;
                    st.FrameDue = true;
                }
            }
            else
            {
                var prior = st.UploadedWindowId;
                RequestResend(st, nowMs, resendPriority);
                if (resendPriority)
                {
                    st.RecoveryIntentGen = st.IntentGen;
                    st.Recovering = true;
                    st.RecoveryStartMs = nowMs;
                    st.RecoveryWindows = 0;
                    st.RecoverySentMs = 0;
                    st.RecoverySent = 0;
                    st.RecoveryLoggedSent = 0;
                    st.RecoveryLoggedMs = nowMs;
                    st.RecoveryWindowId = prior;
                    st.RecoveryEchoBase = _hub.DeviceWatch.WindowEchoCount(macHex);
                    st.RecoveryReturnBase = _hub.DeviceWatch.LiveReturnCount(macHex);
                    ServiceLog.Info($"[slv3-recovery] chain {macHex} entered recovery after revert {RecoveryState(macHex, st)}");
                }
            }
        }
        if (st.Recovering)
        {
            ContinueRecovery(macHex, st, nowMs);
        }
    }

    private bool CheckRecoveryExit(string macHex, ChainRolling st, double nowMs)
    {
        var watch = _hub.DeviceWatch;
        if (!watch.Knows(macHex))
        {
            LeaveRecovery(macHex, st, nowMs, "chain no longer listed");
            return true;
        }
        var echoes = watch.WindowEchoCount(macHex);
        // The watch's counter restarts when it forgets the chain.
        if (echoes < st.RecoveryEchoBase) st.RecoveryEchoBase = echoes;
        if (echoes > st.RecoveryEchoBase)
        {
            LeaveRecovery(macHex, st, nowMs, "echoed");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Keeps a reverted chain on Recovery-priority windows until one of its windows is echoed. One window is in
    /// flight at a time and a sent one gets the resend interval to echo before a fresh one replaces it. A window not
    /// admitted by the budget is replaced at once, and nothing starts while the RX is busy, since no echo can arrive.
    /// </summary>
    internal void ContinueRecovery(string macHex, ChainRolling st, double nowMs)
    {
        if (CheckRecoveryExit(macHex, st, nowMs))
        {
            return;
        }
        EndBackoffOnReturn(macHex, st);
        if (_hub.TxThrottled || st.Upload is not null || st.ForceResend)
        {
            return;
        }
        if (st.RecoverySentMs > 0 && nowMs - st.RecoverySentMs < RecoveryIntervalMs(st.RecoverySent))
        {
            return;
        }
        st.ForceResend = true;
        st.ForcePriority = true;
        st.UploadedWindowId = long.MinValue;
    }

    // Only an echo after a silence counts: a chain that echoes live frames all along but ignores windows keeps its backoff.
    private void EndBackoffOnReturn(string macHex, ChainRolling st)
    {
        var returns = _hub.DeviceWatch.LiveReturnCount(macHex);
        if (returns == st.RecoveryReturnBase)
        {
            return;
        }
        st.RecoveryReturnBase = returns;
        if (RecoveryIntervalMs(st.RecoverySent) <= Slv3DeviceWatch.ResendMinIntervalMs)
        {
            return;
        }
        if (_hub.DeviceWatch.BackoffLineAllowed(_hub.NowMs))
            ServiceLog.Info($"[slv3-recovery] chain {macHex} echoed a live frame again, backoff of {(long)RecoveryIntervalMs(st.RecoverySent)} ms ended after {st.RecoverySent} windows");
        st.RecoverySent = 0;
        st.RecoveryLoggedSent = 0;
    }

    // Three windows at the resend interval, then 4, 8, 16 s and 30 s until an echo, so a chain that ignores windows is not hammered.
    internal static double RecoveryIntervalMs(int sentUnechoed) => sentUnechoed switch
    {
        <= 3 => Slv3DeviceWatch.ResendMinIntervalMs,
        4 => 4_000,
        5 => 8_000,
        6 => 16_000,
        _ => 30_000,
    };

    // Every fifth sent window, else at most once per period, so a chain whose uploads fail or are not admitted cannot flood the log.
    internal bool MaybeLogRecovery(string macHex, ChainRolling st, double nowMs)
    {
        var fifth = st.RecoverySent > 0 && st.RecoverySent % 5 == 0 && st.RecoverySent != st.RecoveryLoggedSent;
        if (!fifth && nowMs - st.RecoveryLoggedMs < RecoveryLogPeriodMs)
        {
            return false;
        }
        st.RecoveryLoggedSent = st.RecoverySent;
        st.RecoveryLoggedMs = nowMs;
        ServiceLog.Info($"[slv3-recovery] chain {macHex} still recovering {RecoveryState(macHex, st)}");
        return true;
    }

    private const double RecoveryLogPeriodMs = 30_000;

    private string RecoveryState(string macHex, ChainRolling st) =>
        $"windows={st.RecoveryWindows} sent={st.RecoverySent} backoffMs={(long)RecoveryIntervalMs(st.RecoverySent)} {_hub.DescribeChain(macHex)}";

    private void LeaveRecovery(string macHex, ChainRolling st, double nowMs, string reason)
    {
        st.Recovering = false;
        if (st.ForceResend)
        {
            // A re-armed window that never started is not needed, and re-uploading would pause the window just echoed.
            st.ForceResend = false;
            st.ForcePriority = false;
            st.UploadedWindowId = st.RecoveryWindowId;
            // Only the intent the revert itself raised; a later effect or setting change stays pending.
            if (st.IntentGen == st.RecoveryIntentGen) st.IntentPending = false;
        }
        ServiceLog.Info($"[slv3-recovery] chain {macHex} left recovery ({reason}) after {(long)(nowMs - st.RecoveryStartMs)} ms, windows sent={st.RecoveryWindows}");
    }

    internal void CollectUpload(string macHex, ChainRolling st)
    {
        if (st.Upload is not { IsCompleted: true } upload) return;
        st.Upload = null;
        var ok = upload.IsCompletedSuccessfully && upload.Result;
        var result = !upload.IsCompletedSuccessfully ? Slv3Hub.WindowUploadResult.Failed : st.UploadResult;
        // Queue time for the air budget is not upload time: the busy-spell deadline and the margin assume a sent upload.
        var admitWaitMs = _hub.TakeAdmitWaitMs(macHex);
        if (result == Slv3Hub.WindowUploadResult.NotAdmitted)
        {
            // Nothing went out, so the chain plays what it did (its window, or live frames after a revert); a forced resend stays due.
            if (st.UploadPriority == Slv3UploadPriority.Recovery)
            {
                st.ForceResend = true;
                st.ForcePriority = true;
                st.UploadedWindowId = long.MinValue;
            }
            return;
        }
        if (st.Recovering && st.UploadPriority == Slv3UploadPriority.Recovery && result == Slv3Hub.WindowUploadResult.Sent)
        {
            st.RecoverySentMs = UtcNowMs();
            st.RecoverySent++;
        }
        if (result == Slv3Hub.WindowUploadResult.TooLarge)
        {
            // The firmware's size cap is a property of the content, not a link fault: live frames carry the chain.
            st.RetryAtMs = UtcNowMs() + OversizeRetryMs;
            st.Failing = false;
            st.SpareLoop = st.UploadLoop ?? st.SpareLoop;
            st.UploadLoop = null;
            if (_oversizeLogged.Add(macHex))
            {
                ServiceLog.Info($"[lianli-wireless-lighting-writer] {macHex} window does not fit the firmware cap even at {st.UploadFrames / MaxDivisorFor(st.UploadFrames)} frames, streaming live");
            }
            return;
        }
        // A divisor learned under another plan means a different loop length, so only the current plan's uploads teach it.
        var current = _windowDivisors.GetValueOrDefault(macHex, 1);
        if (ok && st.Probing)
        {
            st.Probing = false;
            st.ProbeFailures = st.UploadDivisor >= current ? Math.Min(st.ProbeFailures + 1, MaxProbeBackoffDoublings) : 0;
            // The wait after a failed probe counts from when it started, so the backoff applies to the next probe, not the one after.
            if (st.UploadDivisor >= current) st.ProbeAtMs = st.ProbeStartedMs + ProbePeriodMs(st);
        }
        if (ok)
        {
            st.LastCompressedBytes = _hub.WindowCompressedBytes(macHex);
            // Frames further apart compress worse, so only the current plan's windows measure it.
            if (st.UploadStretch == _windowStretch && st.UploadFrames == Frames)
            {
                st.BytesPerFrame = Math.Max(st.LastCompressedBytes * st.UploadDivisor / (double)st.UploadFrames, st.BytesPerFrame * BytesPerFrameDecay);
            }
        }
        if (ok && st.UploadStretch == _windowStretch && st.UploadFrames == Frames && st.UploadDivisor != current)
        {
            _windowDivisors[macHex] = st.UploadDivisor;
            st.ProbeAtMs = UtcNowMs() + ProbePeriodMs(st) + ProbePhaseMs(macHex);
            if (st.UploadDivisor == 1) _windowDivisors.Remove(macHex);
            ServiceLog.Info($"[lianli-wireless-lighting-writer] {macHex} window set to {st.UploadFrames / st.UploadDivisor} frames to fit the firmware cap");
        }
        if (ok)
        {
            _healthUploadsOk++;
            var doneMs = UtcNowMs();
            var upMs = doneMs - st.LastUploadStartMs - admitWaitMs;
            st.DiagUploads++;
            st.DiagUpMsSum += upMs;
            st.DiagUpMsMax = Math.Max(st.DiagUpMsMax, upMs);
            if (st.UploadStretch == _windowStretch && st.UploadFrames == Frames && TryCurrentFrame(doneMs, out var landedAt))
            {
                var land = st.UploadFirstFrame - landedAt;
                st.DiagLandMin = Math.Min(st.DiagLandMin, land);
                st.DiagLandMax = Math.Max(st.DiagLandMax, land);
                if (land < 0) st.DiagLate++;
            }
            // A reduced loop starts on a frame group boundary.
            var d = st.UploadDivisor;
            st.WindowFirstFrame = st.UploadStretch == _windowStretch && st.UploadFrames == Frames ? (st.UploadFirstFrame + d - 1) / d * d : long.MinValue;
            if (st.IntentGen == st.UploadIntentGen) st.IntentPending = false;
            st.WindowPayload = st.UploadPayload;
            st.WindowLedCount = st.UploadLedCount;
            st.WindowDivisor = d;
            // Upload success means the USB writes finished, not that the window is on air; the writer has no device confirm it can match to a window.
            if (st.UploadLoop is { } landed)
            {
                landed.Divisor = d;
                st.SpareLoop = st.Loop ?? st.SpareLoop;
                st.Loop = landed;
                st.UploadLoop = null;
            }
            st.WindowFramesPlayed = st.UploadFrames;
            st.WindowStretchPlayed = st.UploadStretch;
            // The chain now plays the window, so the next live frame must go out even if it matches the last one sent.
            _lastSent.Remove(macHex);
            _presetBaseSent.Remove(macHex);
        }
        else
        {
            _healthUploadsFailed++;
            st.DiagFailed++;
            // The upload paused the chain's playback, so it is not known to loop a window and live frames carry it.
            // Intent gets one attempt per event: a failure in a busy spell drops it until the spell ends, otherwise it retries.
            st.WindowFirstFrame = long.MinValue;
            st.SpareLoop = st.Loop ?? st.UploadLoop ?? st.SpareLoop;
            st.Loop = st.UploadLoop = null;
            if (!_hub.TxThrottled)
            {
                st.IntentPending = true;
            }
            else if (st.IntentGen == st.UploadIntentGen)
            {
                st.IntentPending = false;
            }
            if (!st.Failing) Console.Error.WriteLine($"[lianli-wireless-lighting-writer] {macHex} window upload failed");
        }
        st.Failing = !ok;
        var chainKey = Slv3LightingDeviceProvider.DeviceIdFor(macHex);
        if (ok) Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteSuccess(chainKey, "lianli-wireless");
        else Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteFailure(chainKey, "lianli-wireless");
    }

    /// <summary>
    /// Plays the engine's effect on a chain as rolling uploaded windows: the
    /// chain shows frame floor(rfClock / interval) mod N, so every window slot
    /// holds the effect rendered at the wall-clock time that slot will be on
    /// screen. False when the frame must stream live instead: the effect is not
    /// a pure function of time, something changed and has not settled, or the
    /// chain has no window that still covers the current frame.
    /// </summary>
    private bool TickRolling(
        string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones,
        List<string> disabled, List<string> uncontrolled, Dictionary<string, LightingDevicePreference> prefs,
        MasterLevel globalBrightness, long nowTicks, double nowMs)
    {
        if (!_rolling.TryGetValue(macHex, out var st))
        {
            st = new ChainRolling();
            _rolling[macHex] = st;
        }
        st.Visited = true;
        st.HeldFreeze = null;
        CollectUpload(macHex, st);
        TickRecovery(macHex, st, nowMs);
        var ids = ZoneIds(zones);
        var identifying = false;
        foreach (var id in ids)
        {
            identifying |= _identify.TryGetActive(id, nowTicks, out _);
        }
        var sig = ChainStateSig(ids, disabled, uncontrolled, prefs);
        if (sig != st.StateSig || identifying)
        {
            st.StateSig = sig;
            st.LiveUntilMs = nowMs + StateSettleMs;
            st.FrameDue = true;
        }
        if (!_hub.TxThrottled)
        {
            st.BusyHoldLogged = false;
        }
        var canAhead = _engine.CanRenderAhead(ids);
        // Counted while settling too, so one chain's slider does not change everyone's plan.
        if (canAhead) NotePlanned(macHex, structure);
        if (nowMs < st.LiveUntilMs || !canAhead)
        {
            // Size limits are relearned only when an input to the window size changed; the settle itself does not count.
            var leds = 0;
            foreach (var segment in structure.Segments) leds += segment.LedCount;
            ResetDivisorIfSizeChanged(macHex, st, new SizeInputs(sig, leds, Frames, _windowStretch, identifying), nowMs);
            if (!st.InInterlude && nowMs >= st.NextInterludeLogMs)
            {
                st.NextInterludeLogMs = nowMs + RollingLogPeriodMs;
                ServiceLog.Info($"[slv3-live-interlude] chain {macHex} reason={(!canAhead ? "ahead" : identifying ? "identify" : "settle")}");
            }
            st.InInterlude = true;
            st.IntentPending = true;
            st.WindowFirstFrame = long.MinValue;
            st.SpareLoop = st.Loop ?? st.UploadLoop ?? st.SpareLoop;
            st.Loop = st.UploadLoop = null;
            st.Joinable = false;
            st.BusyDeferred = false;
            return false;
        }
        st.InInterlude = false;
        NoteMasterLevel(st, globalBrightness.Level);
        st.Joinable = _windowFrames is not null && CoversChain(ids);
        st.BusyDeferred = ShouldDeferForBusy(st, nowMs);
        UpdateStoredResend(macHex, st, nowMs);
        foreach (var id in ids)
        {
            _rollingIds.Add(id);
        }

        // One chain per render, longest-waiting first, spreads a round's uploads
        // over the air. A chain joining late skips a window that is mostly played already.
        var loopStart = LatestLoopStart(_windowFirstFrame, Frames);
        if (st.Joinable && st.Resend is null && (!st.Recovering || st.ForceResend) && st.UploadedWindowId != _windowId && _windowStartedId != _windowId
            && TryCurrentFrame(nowMs, out var joinFrame)
            && joinFrame >= loopStart + WindowStartSafetyFrames
            && joinFrame < _windowFirstFrame + Frames / 2
            && nowMs >= st.RetryAtMs
            && !st.BusyDeferred
            && !HoldUploadForBusy(macHex, st)
            && IsNextToUpload(st, nowMs))
        {
            st.UploadedWindowId = _windowId;
            _windowStartedId = _windowId;
            st.UploadIntentGen = st.IntentGen;
            st.LastUploadStartMs = nowMs;
            st.UploadPriority = st.ForcePriority || st.Recovering ? Slv3UploadPriority.Recovery : Slv3UploadPriority.Regular;
            LastStartForced = st.ForceResend;
            if (st.Recovering && st.UploadPriority == Slv3UploadPriority.Recovery)
            {
                st.RecoveryWindows++;
                st.RecoveryWindowId = _windowId;
                MaybeLogRecovery(macHex, st, nowMs);
            }
            st.ForceResend = false;
            st.ForcePriority = false;
            if (ComposeWindow(st, macHex, structure, zones, _windowFrames!, disabled, uncontrolled, prefs, globalBrightness, nowTicks, out var payload, out var ledCount))
            {
                var divisor = StartDivisor(macHex, st, nowMs);
                var first = _windowFirstFrame;
                st.UploadFirstFrame = first;
                st.UploadPayload = payload;
                st.UploadLedCount = ledCount;
                st.DiagLeds = ledCount;
                st.UploadStretch = _windowStretch;
                var interval = WindowInterval;
                // Off the writer thread, so other chains keep streaming while the upload runs.
                var windowId = _windowId;
                var frames = Frames;
                st.UploadFrames = frames;
                // Queued past the join limit the window is mostly played, so the upload gives up rather than send stale frames.
                var maxQueueMs = (int)Math.Max(0, (first + frames / 2 - joinFrame) * BaseFrameMs * _windowStretch);
                st.Upload = Task.Run(() => UploadWindowAsync(macHex, st, payload, ledCount, first, divisor, interval, windowId, frames, maxQueueMs));
                _engine.Live.TouchZones(zones);
                Started(st.Upload);
                return true;
            }
        }
        if (!ChainCovered(st, nowMs)) return false;
        ReportRolling(st, zones, nowMs);
        return true;
    }

    // The chain plays its uploaded window, so the dashboard shows the frame on air.
    internal void ReportRolling(ChainRolling st, IReadOnlyList<ResolvedZone> zones, double nowMs)
    {
        if (st.Loop is { } loop && TryCurrentFrame(nowMs, out var current))
        {
            loop.Report(_engine.Live, current);
            return;
        }
        _engine.Live.TouchZones(zones);
    }

    /// <summary>
    /// Whether the chain's window covers the current frame, so no live frame is sent. While uploads are held for a busy RX
    /// a chain with a window counts as covered past the window end too: the device keeps looping its last complete
    /// window, which looks better than degraded live frames from every chain.
    /// </summary>
    internal bool ChainCovered(ChainRolling st, double nowMs)
    {
        var covered = st.WindowFirstFrame != long.MinValue
            && TryCurrentFrame(nowMs, out var current)
            && current >= st.WindowFirstFrame
            && current < st.WindowFirstFrame + Frames - WindowWrapMarginFrames;
        if (!covered && st.WindowFirstFrame != long.MinValue && !st.IntentPending && _hub.TxThrottled)
        {
            return true;
        }
        if (!covered) st.DiagGapTicks++;
        return covered;
    }

    /// <summary>Master brightness reaching or leaving zero is user intent (power-like); other steps stay a held brightness step.</summary>
    internal static void NoteMasterLevel(ChainRolling st, float level)
    {
        var zero = level <= 0f;
        if (zero == st.MasterWasZero)
        {
            return;
        }
        st.MasterWasZero = zero;
        st.IntentPending = true;
    }

    /// <summary>
    /// Lets a reverted chain take the next window ahead of the normal order, queued for the TX budget ahead of regular
    /// uploads. An oversize or refusal backoff still pending is kept, since the resend would hit the same refusal; the
    /// chain's window is dropped instead so live frames carry it at once rather than the firmware default.
    /// </summary>
    internal static void RequestResend(ChainRolling st, double nowMs, bool priority = true)
    {
        if (priority)
        {
            st.DiagReverts++;
            // A real revert: the chain no longer plays its window, so it must not be held or covered during a spell.
            st.WindowFirstFrame = long.MinValue;
            st.IntentPending = true;
            st.FrameDue = true;
        }
        if (nowMs < st.RetryAtMs)
        {
            st.WindowFirstFrame = long.MinValue;
            return;
        }
        st.ForceResend = true;
        st.ForcePriority |= priority;
        st.UploadedWindowId = long.MinValue;
    }

    /// <summary>
    /// While the RX is blind a window upload pauses the chain's playback and its thinned passes are unlikely to land
    /// whole, so no new upload starts (a chain keeps looping its last complete window). Continuation windows of the
    /// same plan and brightness steps stay held for the whole spell. A user-intent change, meaning the chain went
    /// through a live interlude (effect or look-ahead change, a per-device setting change, identify), is not held, so
    /// a changed effect does not wait out the spell. The held upload is not lost: the chain's window id or forced
    /// resend flag stays due and starts on the first turn after the spell. Logged once per spell per chain.
    /// </summary>
    internal bool HoldUploadForBusy(string macHex, ChainRolling st)
    {
        if (!IsHeldForBusy(st))
        {
            return false;
        }
        if (!st.BusyHoldLogged)
        {
            st.BusyHoldLogged = true;
            ServiceLog.Info($"[slv3-upload-held] chain {macHex} window upload held while the RX is busy");
        }
        return true;
    }

    private bool IsHeldForBusy(ChainRolling st) => _hub.TxThrottled && (!st.IntentPending || st.Recovering);

    /// <summary>Whether the previous upload start went to a forced resend; the next one then goes to the normal order.</summary>
    internal bool LastStartForced;

    // Normal order is longest-waiting first. A forced chain jumps it only when the previous start was not a forced one,
    // so at most every other start is forced and a normal turn waits at most twice the original round.
    internal bool IsNextToUpload(ChainRolling chain, double nowMs)
    {
        var forcedTurn = false;
        foreach (var other in _rolling.Values)
        {
            if (IsWaiting(other, nowMs) && other.ForceResend)
            {
                forcedTurn = !LastStartForced;
                break;
            }
        }
        foreach (var other in _rolling.Values)
        {
            if (ReferenceEquals(other, chain) || !IsWaiting(other, nowMs))
            {
                continue;
            }
            if (forcedTurn)
            {
                if (other.ForceResend && (!chain.ForceResend || other.LastUploadStartMs < chain.LastUploadStartMs))
                {
                    return false;
                }
            }
            else if (other.LastUploadStartMs < chain.LastUploadStartMs)
            {
                return false;
            }
        }
        return !forcedTurn || chain.ForceResend;
    }

    // A chain waiting out an oversize refusal, deferring while the RX is busy, or mid-upload cannot take the turn, so it must not hold it.
    // A chain held for a busy spell cannot start either, so it must not win the forced turn or the order over chains that can.
    private bool IsWaiting(ChainRolling other, double nowMs) =>
        other.Joinable && (!other.Recovering || other.ForceResend) && !other.BusyDeferred && !IsHeldForBusy(other) && nowMs >= other.RetryAtMs && !UploadInFlight(other);

    private void FreezeRollingChains()
    {
        if (_rolling.Count == 0) return;
        foreach (var mac in new List<string>(_rolling.Keys))
        {
            FreezeRollingChain(mac);
        }
    }

    // A chain that stops being streamed would loop its last window forever, so
    // it gets the frame it shows right now as a static frame instead.
    private void FreezeRollingChain(string macHex)
    {
        if (!_rolling.TryGetValue(macHex, out var st)) return;
        if (UploadInFlight(st))
        {
            _hub.TxBudget.Drop(macHex);
            st.Visited = true;
            return;
        }
        if (st.HeldFreeze is null)
        {
            CollectUpload(macHex, st);
            st.HeldFreeze = FreezeFrame(macHex, st);
        }
        // Outside its window's coverage the chain was already streaming live frames.
        if (st.HeldFreeze is not { } colors)
        {
            _rolling.Remove(macHex);
            return;
        }
        if (_hub.SendRgbFrame(macHex, colors, PassThroughBrightnessPercent, IntervalTicks, out var effectIndexHex))
        {
            _lastSent[macHex] = (ComputeHash(colors), effectIndexHex);
            _presetBaseSent.Remove(macHex);
            _lastPushTicks[macHex] = _nowTicks();
        }
        // Refused while the air is full: the chain stays listed and the next tick sends the same frame.
        else if (_hub.TxBudget.HasClaim(macHex))
        {
            st.Visited = true;
            return;
        }
        _rolling.Remove(macHex);
    }

    private RgbColor[]? FreezeFrame(string macHex, ChainRolling st)
    {
        // No live frame has reached the chain since its last window or its revert, so it needs the frame whatever the window covers.
        var showsStored = !_lastSent.ContainsKey(macHex) || (st.Recovering && st.FrameDue);
        if (st.WindowPayload is not { } payload || !TryCurrentFrame(UtcNowMs(), out var current)
            || (!showsStored && (st.WindowFirstFrame == long.MinValue
                || current < st.WindowFirstFrame || current >= st.WindowFirstFrame + Frames - WindowWrapMarginFrames)))
        {
            return null;
        }
        var colors = new RgbColor[st.WindowLedCount];
        var d = st.WindowDivisor;
        var o = (int)(current / d % (Frames / d)) * st.WindowLedCount * 3;
        for (var i = 0; i < colors.Length; i++, o += 3)
        {
            colors[i] = new RgbColor(payload[o], payload[o + 1], payload[o + 2]);
        }
        return colors;
    }

    private static bool AllZoneFramesRendered(IReadOnlyList<ResolvedZone> zones, IReadOnlyList<DeviceFrame> devices)
    {
        foreach (var zone in zones)
        {
            var found = false;
            for (var i = 0; i < devices.Count; i++)
            {
                if (devices[i].Id != zone.Id) continue;
                found = devices[i].HasPublished;
                break;
            }
            if (!found) return false;
        }
        return true;
    }

    private const long MembershipLogGapMs = 30_000;
    private readonly HashSet<string> _presentMacs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _everSeenMacs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _membershipLoggedMs = new(StringComparer.OrdinalIgnoreCase);

    // Names which provider filter dropped a chain, so a bundle explains a transient leave.
    private void LogChainMembership(HashSet<string> liveMacs, double nowMs)
    {
        foreach (var mac in _presentMacs)
        {
            if (liveMacs.Contains(mac)) continue;
            LogMembership(mac, "left", $"left list ({DropReason(mac)})", nowMs);
        }
        foreach (var mac in liveMacs)
        {
            if (!_presentMacs.Contains(mac) && _everSeenMacs.Contains(mac))
            {
                LogMembership(mac, "rejoined", "rejoined list", nowMs);
            }
        }
        _presentMacs.Clear();
        foreach (var mac in liveMacs)
        {
            _presentMacs.Add(mac);
            _everSeenMacs.Add(mac);
        }
    }

    private void LogMembership(string mac, string eventKey, string what, double nowMs)
    {
        var key = mac + "|" + eventKey;
        if (_membershipLoggedMs.TryGetValue(key, out var last) && nowMs - last < MembershipLogGapMs) return;
        _membershipLoggedMs[key] = (long)nowMs;
        ServiceLog.Info($"[lianli-wireless-lighting-writer] {mac} {what}");
    }

    private string DropReason(string mac)
    {
        var fan = FindFanInfo(mac);
        if (fan is null) return "absent from hub state";
        return Slv3LightingDeviceProvider.ExclusionReason(fan, _store.Load().Devices.LianLiWireless.Chains) ?? "no longer excluded";
    }

    private bool CoversChain(List<string> ids)
    {
        foreach (var id in ids)
        {
            if (Array.IndexOf(_windowIds, id) < 0) return false;
        }
        return true;
    }

    internal bool ComposeWindow(
        ChainRolling st, string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones, DeviceFrame[][] windowFrames,
        List<string> disabled, List<string> uncontrolled, Dictionary<string, LightingDevicePreference> prefs,
        MasterLevel globalBrightness, long nowTicks, out byte[] payload, out int ledCount)
    {
        payload = Array.Empty<byte>();
        ledCount = 0;
        var loop = st.SpareLoop ?? new Slv3RollingLoop();
        loop.Begin(zones, windowFrames[0], Frames);
        loop.First = _windowFirstFrame;
        for (var k = 0; k < Frames; k++)
        {
            SegmentFrameComposer.EnsureBuffers(structure, ref _segmentBuffers);
            SegmentFrameComposer.Compose(
                structure, zones, windowFrames[k], disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _segmentBuffers);
            var total = FillWireBuffer(macHex, structure);
            if (total <= 0) return false;
            if (payload.Length == 0)
            {
                ledCount = total;
                payload = new byte[Frames * total * 3];
            }
            loop.FillFrame(k, windowFrames[k], disabled, uncontrolled, prefs, globalBrightness);
            var slot = WindowSlot(_windowFirstFrame + k, Frames);
            for (var i = 0; i < total; i++)
            {
                var o = (slot * total + i) * 3;
                payload[o] = _wireBuffer[i].R;
                payload[o + 1] = _wireBuffer[i].G;
                payload[o + 2] = _wireBuffer[i].B;
            }
        }
        st.SpareLoop = null;
        st.UploadLoop = loop;
        return true;
    }

    // Fan-major wire layout of the composed segment buffers; 0 when the chain's
    // geometry is not known yet.
    private int FillWireBuffer(string macHex, DeviceStructure structure)
    {
        if (Slv3LightingDeviceProvider.IsSingleSegmentStructure(structure))
        {
            var cable = _segmentBuffers[0];
            EnsureWireBuffer(cable.Length);
            cable.CopyTo(_wireBuffer, 0);
            return cable.Length;
        }
        var fanInfo = FindFanInfo(macHex);
        if (fanInfo is null) return 0;
        if (Slv3LightingDeviceProvider.FlexFamilyOf(fanInfo) is { } flex)
        {
            return FillFlexWireBuffer(macHex, structure, flex);
        }
        // Ring lengths must match the provider's structure for this chain or
        // the fan-major interleave misaligns.
        var innerLen = Slv3LightingDeviceProvider.RingLedsFor(fanInfo);
        var outerLen = Slv3LightingDeviceProvider.OuterRingLedsFor(fanInfo);
        if (innerLen <= 0) return 0;
        var ledsPerFan = innerLen + outerLen;
        var fanCount = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / innerLen;
        if (fanCount <= 0) return 0;
        var totalLeds = fanCount * ledsPerFan;
        EnsureWireBuffer(totalLeds);
        var inner = _segmentBuffers[Slv3LightingDeviceProvider.InnerSegment];
        var outer = _segmentBuffers[Slv3LightingDeviceProvider.OuterSegment];
        for (var f = 0; f < fanCount; f++)
        {
            var baseIdx = f * ledsPerFan;
            for (var i = 0; i < innerLen; i++)
            {
                _wireBuffer[baseIdx + i] = inner[f * innerLen + i];
            }
            for (var i = 0; i < outerLen; i++)
            {
                _wireBuffer[baseIdx + innerLen + i] = outer[f * outerLen + i];
            }
        }
        return totalLeds;
    }

    // Zone-major segment buffers scattered into the fan-major wire buffer by the wired-Flex zone maps.
    private int FillFlexWireBuffer(string macHex, DeviceStructure structure, FlexFamily flex)
    {
        var zones = Slv3LightingDeviceProvider.FlexZonesOf(flex);
        var first = FlexProtocol.ZoneWireIndexes(flex, zones[0].Key).Count;
        if (first <= 0) return 0;
        var fanCount = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / first;
        var perFan = FlexProtocol.LedsPerFan(flex);
        if (fanCount <= 0) return 0;
        var totalLeds = fanCount * perFan;
        EnsureWireBuffer(totalLeds);
        var swap = flex == FlexFamily.TlFlex && _store.Load().Devices.FlexUnits.TryGetValue(macHex, out var look) && look.UpDownSwap;
        return ScatterFlexZones(flex, fanCount, _segmentBuffers, _wireBuffer, swap) ? totalLeds : 0;
    }

    // False when the buffers do not match the geometry: the structure and the fan list are read at different moments.
    internal static bool ScatterFlexZones(FlexFamily flex, int fanCount, RgbColor[][] zoneBuffers, RgbColor[] wire, bool swap = false)
    {
        var zones = Slv3LightingDeviceProvider.FlexZonesOf(flex);
        var perFan = FlexProtocol.LedsPerFan(flex);
        if (zoneBuffers.Length < zones.Length || wire.Length < fanCount * perFan)
        {
            return false;
        }
        for (var z = 0; z < zones.Length; z++)
        {
            var map = FlexProtocol.ZoneWireIndexes(flex, zones[z].Key);
            var buffer = zoneBuffers[z];
            if (buffer.Length < fanCount * map.Count)
            {
                return false;
            }
            for (var f = 0; f < fanCount; f++)
            {
                for (var k = 0; k < map.Count; k++)
                {
                    var idx = swap ? (map[k] + (perFan / 2)) % perFan : map[k];
                    wire[(f * perFan) + idx] = buffer[(f * map.Count) + k];
                }
            }
        }
        return true;
    }

    // Retry spacing and cap for the motherboard ARGB switch: the hub already
    // re-sends each request until the chain echoes it, so this only covers a
    // chain whose flag never follows (firmware without the switch).
    private const long ArgbRetryMs = 5_000;
    private const int MaxArgbRequests = 3;
    private readonly Dictionary<string, (bool Want, long AtMs, int Sent)> _argbRequests = new(StringComparer.Ordinal);

    // Brings each bound chain's motherboard ARGB flag to the user's saved
    // choice; a chain with no saved choice is left as it is.
    private void ReconcileMotherboardArgb(NexusSettings settings, long nowMs)
    {
        var chains = settings.Devices.LianLiWireless.Chains;
        var fans = _hub.State.Fans;
        if (_argbRequests.Count > 0)
        {
            // A chain that left the list gets a fresh budget when it returns.
            List<string>? gone = null;
            foreach (var mac in _argbRequests.Keys)
            {
                if (Array.FindIndex(fans, f => f.Mac == mac && f.BoundToUs && !f.Stale) < 0) (gone ??= new()).Add(mac);
            }
            if (gone is not null) foreach (var mac in gone) _argbRequests.Remove(mac);
        }
        foreach (var fan in fans)
        {
            if (!fan.BoundToUs || fan.Stale) continue;
            if (!chains.TryGetValue(fan.Mac, out var chain) || chain.MotherboardArgb is not { } want) continue;
            if (fan.PlayingMotherboardArgb == want)
            {
                _argbRequests.Remove(fan.Mac);
                continue;
            }
            // A reboot, identify or AIO switch waiting for its echo would be overwritten.
            if (_hub.HasOtherPendingCommand(fan.Mac, Slv3Protocol.RfArgbSyncSwitch)) continue;
            _argbRequests.TryGetValue(fan.Mac, out var last);
            var fresh = last.Sent == 0 || last.Want != want;
            if (!fresh && (last.Sent >= MaxArgbRequests || nowMs - last.AtMs < ArgbRetryMs)) continue;
            if (_hub.SetMotherboardArgb(fan.Mac, want))
            {
                _argbRequests[fan.Mac] = (want, nowMs, fresh ? 1 : last.Sent + 1);
                // Leaving the input, the chain shows nothing of ours until re-sent.
                if (!want) _lastSent.Remove(fan.Mac);
            }
        }
    }

    private Slv3FanInfo? FindFanInfo(string macHex)
    {
        foreach (var fan in _hub.State.Fans)
        {
            if (string.Equals(fan.Mac, macHex, StringComparison.OrdinalIgnoreCase))
            {
                return fan;
            }
        }
        return null;
    }

    /// <summary>
    /// Uploads a chain's pre-rendered animation when its settings, brightness
    /// or power changed, or when the echo shows the last upload was lost; the
    /// chain plays it on its own in between. False when the mode cannot be
    /// rendered, so the caller streams the engine frames instead.
    /// </summary>
    private bool TickPreset(
        string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones, List<string> disabled,
        LianLiWirelessChainLighting lighting, MasterLevel globalBrightness, long nowTicks)
    {
        var fan = FindFanInfo(macHex);
        if (fan is null)
        {
            return true;
        }
        // An identify flash is composed into the engine frames, so it streams.
        foreach (var zone in zones)
        {
            if (_identify.TryGetActive(zone.Id, nowTicks, out _))
            {
                return false;
            }
        }
        var isStrimer = Slv3LightingDeviceProvider.IsStrimerStructure(structure);
        var (lanes, ledsPerLane) = Slv3Protocol.StrimerGeometryFor((byte)fan.DevType);
        var family = Slv3Protocol.ClassifyFanFamily((byte)fan.FanType);
        var fanCount = isStrimer
            ? 0
            : Slv3LightingDeviceProvider.FanCountOf(structure, fan);
        // A beacon with every port empty classifies the chain Unknown for one
        // poll; the uploaded loop keeps playing rather than being overwritten.
        if (!isStrimer && family == Slv3FanFamily.Unknown)
        {
            return true;
        }
        // CL fans pair a center with an outer ring of a different length,
        // which the uniform two-ring chain layout does not describe.
        var ledCount = isStrimer ? lanes * ledsPerLane : fanCount * Slv3Protocol.LedsPerFanFor(family);
        if (ledCount <= 0 || (!isStrimer && (Slv3Protocol.IsClFamily(family) || fanCount > Slv3FanEffects.MaxFans)))
        {
            return false;
        }

        var poweredOff = zones.Count > 0;
        foreach (var zone in zones)
        {
            if (!disabled.Contains(zone.Id))
            {
                poweredOff = false;
                break;
            }
        }
        // Already a product with master in both modes; the multiplier setting does not change it.
        var brightnessPercent = poweredOff || _engine.Blackout
            ? 0
            : (int)Math.Round(Math.Clamp(lighting.Brightness, 0, 4) * 25 * globalBrightness.Level);

        // One animation plays on the whole chain, so the first non-RGB zone order stands for it.
        string? presetOrder = null;
        var presetPrefs = _store.Load().Devices.LightingDevicePrefs;
        foreach (var zone in zones)
        {
            var zoneOrder = DeviceColorAdjust.OrderOf(presetPrefs, zone.Id);
            if (DeviceColorAdjust.NormalizeOrder(zoneOrder) is not (null or "RGB"))
            {
                presetOrder = zoneOrder;
                break;
            }
        }
        var sig = PresetSignature(lighting, brightnessPercent, ledCount, presetOrder);
        var baseSig = PresetSignature(lighting, brightnessPercent == 0 ? 0 : 1, ledCount, presetOrder);
        _lastSent.TryGetValue(macHex, out var last);
        var sinceLastPushMs = _lastPushTicks.TryGetValue(macHex, out var lastPush)
            ? (nowTicks - lastPush) / TimeSpan.TicksPerMillisecond
            : long.MaxValue;
        // A stale chain's echo is frozen while the RX reports no list, not a lost upload.
        var confirmed = fan.Stale ? "" : fan.EffectIndex;
        var lost = !string.IsNullOrEmpty(last.EffectIndexHex)
            && confirmed.Length > 0
            && sinceLastPushMs >= DriftConfirmWindowMs
            && !string.Equals(confirmed, last.EffectIndexHex, StringComparison.OrdinalIgnoreCase);
        if ((last.Hash == sig && !lost) || sinceLastPushMs < PresetMinPushIntervalMs || nowTicks < _presetRetryTicks.GetValueOrDefault(macHex))
        {
            return true;
        }
        // A brightness step alone is not worth an upload while the RX is blind; it goes out after the spell.
        if (_hub.TxThrottled && _lastSent.ContainsKey(macHex) && _presetBaseSent.TryGetValue(macHex, out var sentBase) && sentBase == baseSig)
        {
            return true;
        }

        Slv3StrimerAnimation animation;
        if (brightnessPercent == 0)
        {
            animation = new Slv3StrimerAnimation { Frames = new byte[ledCount * 3], FrameCount = 1, IntervalTicks = IntervalTicks };
        }
        else
        {
            try
            {
                animation = isStrimer
                    ? RenderStrimerPreset(lighting, lanes, ledsPerLane)
                    : Slv3FanEffects.Render(family, lighting.Mode, fanCount, lighting.Speed, lighting.Direction, ParseColors(lighting.Colors), lighting.Merge);
            }
            catch (ArgumentException)
            {
                return false;
            }
            if (DeviceColorAdjust.NormalizeOrder(presetOrder) is not (null or "RGB"))
            {
                // The renderer's frames may be shared, so permute a copy.
                var permuted = (byte[])animation.Frames.Clone();
                for (var i = 0; i + 2 < permuted.Length; i += 3)
                {
                    DeviceColorAdjust.ReorderChannels(presetOrder, ref permuted[i], ref permuted[i + 1], ref permuted[i + 2]);
                }
                animation = new Slv3StrimerAnimation { Frames = permuted, FrameCount = animation.FrameCount, IntervalTicks = animation.IntervalTicks };
            }
        }

        if (_hub.SendRgbAnimation(
                macHex, animation.Frames, ledCount, animation.FrameCount, animation.IntervalTicks, brightnessPercent, out var sentEffectIndexHex))
        {
            _lastSent[macHex] = (sig, sentEffectIndexHex);
            _presetBaseSent[macHex] = baseSig;
        }
        else if (_hub.TxBudget.HasClaim(macHex))
        {
            // Waiting for room, not a failed send.
            _presetRetryTicks[macHex] = nowTicks + PresetRetryMs * TimeSpan.TicksPerMillisecond;
            return true;
        }
        _lastPushTicks[macHex] = nowTicks;
        return true;
    }

    // The preset signature without its brightness level (only whether it is off) of what each chain was last sent.
    private readonly Dictionary<string, int> _presetBaseSent = new();
    // Well inside Slv3TxBudget.ClaimMs, so a waiting chain keeps its claim without rendering every tick.
    private const int PresetRetryMs = 100;
    private readonly Dictionary<string, long> _presetRetryTicks = new();

    private static Slv3StrimerAnimation RenderStrimerPreset(LianLiWirelessChainLighting lighting, int lanes, int ledsPerLane)
    {
        if (lighting.Mode == LianLiWirelessChainLighting.ModePerLane)
        {
            var laneSettings = new List<(string Key, int Direction, RgbColor Color)>(lanes);
            for (var i = 0; i < lanes; i++)
            {
                var lane = i < lighting.Lanes.Count ? lighting.Lanes[i] : new LianLiWirelessLane();
                laneSettings.Add((lane.Mode, lane.Direction, ParseColor(lane.Color)));
            }
            return Slv3StrimerEffects.RenderPerLane(lanes, ledsPerLane, lighting.Speed, laneSettings);
        }
        return Slv3StrimerEffects.Render(lighting.Mode, lanes, ledsPerLane, lighting.Speed, lighting.Direction, ParseColors(lighting.Colors));
    }

    private static List<RgbColor> ParseColors(List<string> hexes)
    {
        var colors = new List<RgbColor>(hexes.Count);
        foreach (var hex in hexes)
        {
            colors.Add(ParseColor(hex));
        }
        return colors;
    }

    private static RgbColor ParseColor(string hex)
    {
        var s = hex.StartsWith('#') ? hex[1..] : hex;
        return s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? new RgbColor((byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : new RgbColor(0, 0, 0);
    }

    private static int PresetSignature(LianLiWirelessChainLighting lighting, int brightnessPercent, int ledCount, string? order)
    {
        var hc = new HashCode();
        hc.Add(lighting.Mode);
        hc.Add(lighting.Speed);
        hc.Add(lighting.Direction);
        hc.Add(lighting.Merge);
        hc.Add(brightnessPercent);
        hc.Add(ledCount);
        hc.Add(order);
        foreach (var c in lighting.Colors)
        {
            hc.Add(c);
        }
        foreach (var lane in lighting.Lanes)
        {
            hc.Add(lane.Mode);
            hc.Add(lane.Direction);
            hc.Add(lane.Color);
        }
        return hc.ToHashCode();
    }

    private void EnsureWireBuffer(int totalLeds)
    {
        if (_wireBuffer.Length < totalLeds)
        {
            _wireBuffer = new RgbColor[totalLeds];
        }
    }

    private string FindConfirmedEffectIndex(string macHex)
    {
        var fans = _hub.State.Fans;
        for (var i = 0; i < fans.Length; i++)
        {
            if (string.Equals(fans[i].Mac, macHex, StringComparison.OrdinalIgnoreCase))
            {
                return fans[i].Stale ? "" : fans[i].EffectIndex;
            }
        }
        return "";
    }

    private static int ComputeHash(ReadOnlySpan<RgbColor> leds)
    {
        var hc = new HashCode();
        for (var i = 0; i < leds.Length; i++)
        {
            hc.Add(leds[i].R);
            hc.Add(leds[i].G);
            hc.Add(leds[i].B);
        }
        return hc.ToHashCode();
    }
}
