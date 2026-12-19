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
        _hub.ShouldSuspendBlackout = IsSuspendBlackoutActive;
        _hub.SuspendBlackout = UploadBlackForSuspend;
        _hub.OnSuspendBlackSaved = RecordSavedBlack;
        _hub.BeforeUnbind = RestoreChainBeforeUnbind;
        _store.OnChanged += OnStoreChangedRestoreBlack;
        _provider.DevicesChanged += OnDevicesChangedRestoreBlack;
    }

    private readonly record struct RollingSnapshot(long FirstFrame, int Divisor, int LedCount, int Frames, byte[] Payload);

    private readonly Func<long> _nowTicks;
    private readonly FeatureGates _gates;
    private readonly SemaphoreSlim _restoreGate = new(1, 1);
    private readonly object _lastNonBlackLock = new();
    private readonly Dictionary<string, byte[]> _lastNonBlackFrame = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RollingSnapshot> _rollingSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingRestoreLogged = new(StringComparer.OrdinalIgnoreCase);
    private string? _restoreSeen;
    private int _restorePending;
    private int _restoreRetryNeeded;
    private int _restoreRetryFailures;
    private int _shutdownHoldActive;
    private int _shutdownCancelled;
    private int _lastSentInvalidated;
    private long _nextRestoreRetryMs;

    /// <summary>The latest queued background restore, for tests to await.</summary>
    internal Task PendingRestore { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
        MaybeQueueStartupRestore();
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

    public void Dispose()
    {
        _store.OnChanged -= OnStoreChangedRestoreBlack;
        _provider.DevicesChanged -= OnDevicesChangedRestoreBlack;
        if (_hub.ShouldSuspendBlackout == IsSuspendBlackoutActive) _hub.ShouldSuspendBlackout = null;
        if (_hub.SuspendBlackout == UploadBlackForSuspend) _hub.SuspendBlackout = null;
        if (_hub.OnSuspendBlackSaved == RecordSavedBlack) _hub.OnSuspendBlackSaved = null;
        if (_hub.BeforeUnbind == RestoreChainBeforeUnbind) _hub.BeforeUnbind = null;
        if (Interlocked.Exchange(ref _shutdownHoldActive, 0) != 0) _hub.EndRgbSaveHold();
        StopAsync(default).GetAwaiter().GetResult();
    }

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
        if (_hub.IsRgbSaveHeld)
        {
            return;
        }
        if (Interlocked.Exchange(ref _lastSentInvalidated, 0) != 0)
        {
            _lastSent.Clear();
            _presetBaseSent.Clear();
        }
        var streamState = CurrentStreamState();
        if (streamState == StreamState.GateOff)
        {
            FreezeRollingChains();
            RetryPendingRestoreIfDue();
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
        RetryPendingRestoreIfDue();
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
            if (_rolling.TryGetValue(macHex, out var uploading) && uploading.Upload is { IsCompleted: false })
            {
                uploading.Visited = true;
                foreach (var z in zones) _rollingIds.Add(z.Id);
                NotePlanned(structure);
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
            var pushed = _hub.SendRgbFrame(pushMac, _pushBuffer.AsSpan(0, pushLeds), PassThroughBrightnessPercent, IntervalTicks, out var sentEffectIndexHex);
            livePushed = pushed;
            // Stamped on failure too, or a failing chain stays oldest and takes every slot.
            _lastPushTicks[pushMac] = nowTicks;
            if (pushed)
            {
                _lastSent[pushMac] = (pushHash, sentEffectIndexHex);
                _presetBaseSent.Remove(pushMac);
                RecordLastNonBlackColors(pushMac, _pushBuffer.AsSpan(0, pushLeds));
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
            if (st.Upload is null) (idle ??= new()).Add(mac);
        }
        if (idle is not null)
        {
            foreach (var mac in idle)
            {
                _rolling.Remove(mac);
                lock (_lastNonBlackLock) _rollingSnapshots.Remove(mac);
            }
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
    // RF payloads per second a round of uploads may average; see LatePassAirBudgetPerSecond for the measured loss point.
    private const double WindowAirPerSecond = 200;
    // Share of the air budget a round of uploads may fill; the rest is left for chains to report in, or the receiver stops hearing them.
    private const double WindowAirUtilization = 0.5;
    // Air cost of one upload: header repeats plus two data passes, parts per LED measured on neonrain.
    private const double WindowHeaderCost = 8;
    private const double WindowPartsPerLed = 0.47;
    private const double MinRenderPeriodMs = 150;
    // A round of uploads must finish within this much of one window's playback.
    private const double WindowCycleMs = 750;
    private const int MaxWindowStretch = 6;
    // Upload time a plan assumes, and the least a long window may keep playing after its replacement lands.
    private const double PlanUploadMs = 200;
    private const double MinPlanMarginMs = 1000;
    private const int HealthLogPeriodMs = 60_000;
    private const int HealthAirSampleMs = 250;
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
        // Set with ForceResend by a revert only; a stall-end replay reorders the turn but keeps the air budget.
        public bool ForcePriority;
        // Carried by the upload started for a forced resend, so its late passes skip the air budget.
        public bool UploadPriority;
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
        public int WindowDivisor = 1;
    }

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
    internal async Task<bool> UploadWindowAsync(string macHex, ChainRolling st, byte[] full, int ledCount, long firstFrame, int startDivisor, int interval, long windowId = -1, int frames = WindowFrames)
    {
        var result = Slv3Hub.WindowUploadResult.TooLarge;
        var used = startDivisor;
        for (var d = startDivisor; d <= MaxDivisorFor(frames); d++)
        {
            used = d;
            var payload = d == 1 ? full : ReduceWindow(full, ledCount, firstFrame, d, frames);
            st.UploadPayload = payload;
            result = await _hub.SendRgbWindowResultAsync(macHex, payload, ledCount, frames / d, interval * d, PassThroughBrightnessPercent, windowId, st.UploadPriority).ConfigureAwait(false);
            if (result != Slv3Hub.WindowUploadResult.TooLarge) break;
        }
        st.UploadResult = result;
        st.UploadDivisor = used;
        if (result == Slv3Hub.WindowUploadResult.Sent && st.UploadPayload is { Length: > 0 } uploaded)
        {
            var frameBytes = ledCount * 3;
            if (uploaded.Length >= frameBytes)
            {
                RecordLastNonBlackBytes(macHex, uploaded.AsSpan(0, frameBytes));
            }
        }
        return result == Slv3Hub.WindowUploadResult.Sent;
    }

    // One look-ahead render per window serves every chain: all chains play on
    // the same RX clock and frame grid.
    private AheadRequest? _windowPending;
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
    private RgbColor[] _pushBuffer = Array.Empty<RgbColor>();
    private double _healthNextLogMs;
    private int _healthUploadsOk;
    private int _healthUploadsFailed;
    private int _healthRenders;
    private int _healthUntaken;
    private double _healthNextAirMs;
    private double _stretchDownSinceMs;
    private int _healthAirMax;
    private long _healthTickMaxMs;
    private readonly HashSet<string> _rollingIds = new();

    internal readonly Dictionary<string, ChainRolling> _rolling = new();
    internal readonly List<(double Utc, double Rf)> _clock = new();
    private double _nextClockSampleMs;
    private int _clockOutliers;

    private static double UtcNowMs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerMillisecond;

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

    /// <summary>Frame stretch and ms per round of uploads, so the round stays under the air budget and inside one window.</summary>
    internal static (int Stretch, double CycleMs, int Frames) WindowPlan(int chains, int leds)
    {
        var plan = WindowPlanFor(chains, leds, WindowFrames);
        // A plan that stretches (any chain count; a lone chain does from the LED count where one round outlasts a short window) rolls longer windows so uploads stay rare.
        return plan.Stretch <= 1 ? plan : WindowPlanFor(chains, leds, LongWindowFrames);
    }

    // Parts per LED scale with the window length; a window must outlast a round by the same ratio at any length.
    private static (int Stretch, double CycleMs, int Frames) WindowPlanFor(int chains, int leds, int frames)
    {
        var scale = frames / (double)WindowFrames;
        var airMs = (WindowHeaderCost * chains + WindowPartsPerLed * scale * leds) * 1000 / WindowAirPerSecond / WindowAirUtilization;
        var cycleMs = Math.Max(Math.Max(WindowPeriodMs, airMs), MinRenderPeriodMs * chains);
        var stretch = Math.Clamp((int)Math.Ceiling(cycleMs / (WindowCycleMs * scale)), 1, MaxWindowStretch);
        // A long window must keep playing a while after its replacement lands, or one slow upload lets it run out.
        while (frames > WindowFrames && stretch < MaxWindowStretch && WindowMarginMs(stretch, frames, cycleMs, PlanUploadMs) < MinPlanMarginMs)
        {
            stretch++;
        }
        return (stretch, cycleMs, frames);
    }

    /// <summary>
    /// Time a chain's window keeps playing after its replacement has landed: the window's frames less the wrap
    /// margin, less the frames the next upload waits to start, less one round and the upload itself.
    /// </summary>
    internal static double WindowMarginMs(int stretch, int frames, double cycleMs, double uploadMs) =>
        (frames - WindowWrapMarginFrames - SafetyFramesFor(stretch)) * BaseFrameMs * stretch - cycleMs - uploadMs;

    private void NotePlanned(DeviceStructure structure)
    {
        _planChains++;
        foreach (var segment in structure.Segments) _planLeds += segment.LedCount;
    }

    private void ApplyWindowPlan(double nowMs)
    {
        if (_planChains == 0) return;
        var (stretch, cycleMs, frames) = WindowPlan(_planChains, _planLeds);
        _windowRequestPeriodMs = cycleMs / _planChains;
        // Ordered by stretch, then length: a lower plan must hold before it applies.
        var level = stretch * 1000 + frames;
        var current = _windowStretch * 1000 + _planFrames;
        if (level >= current) _stretchDownSinceMs = 0;
        if (level == current) return;
        if (level < current)
        {
            if (_stretchDownSinceMs == 0) _stretchDownSinceMs = nowMs;
            if (nowMs - _stretchDownSinceMs < StretchDownHoldMs) return;
            _stretchDownSinceMs = 0;
        }
        ServiceLog.Info($"[lianli-wireless] plan stretch={stretch} frames={frames} cycleMs={cycleMs:F0} windowMs={frames * BaseFrameMs * stretch:F0} chains={_planChains} leds={_planLeds}");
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
        if (nowMs >= _healthNextAirMs)
        {
            _healthNextAirMs = nowMs + HealthAirSampleMs;
            _healthAirMax = Math.Max(_healthAirMax, _hub.RecentAirSends());
        }
        if (nowMs < _healthNextLogMs) return;
        var rx = _hub.TakeReception();
        // A first call or a return from idle has no full period to report.
        if (_healthNextLogMs > 0 && nowMs - _healthNextLogMs < HealthLogPeriodMs)
        {
            ServiceLog.Info($"[lianli-wireless] health chains={_planChains} rolling={rollingChains} live={_planChains - rollingChains} uploads ok={_healthUploadsOk} fail={_healthUploadsFailed} renders={_healthRenders} untaken={_healthUntaken} airMax={_healthAirMax} tickMax={_healthTickMaxMs} rx heard={rx.Heard} nodata={rx.NoData} other={rx.Other} chainsHeard={rx.ChainsHeard} stalledMs={rx.StalledMs}");
        }
        _healthNextLogMs = nowMs + HealthLogPeriodMs;
        _healthUploadsOk = _healthUploadsFailed = _healthRenders = _healthUntaken = _healthAirMax = 0;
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

    internal void CollectUpload(string macHex, ChainRolling st)
    {
        if (st.Upload is not { IsCompleted: true } upload) return;
        st.Upload = null;
        var ok = upload.IsCompletedSuccessfully && upload.Result;
        var result = !upload.IsCompletedSuccessfully ? Slv3Hub.WindowUploadResult.Failed : st.UploadResult;
        if (result == Slv3Hub.WindowUploadResult.TooLarge)
        {
            // The firmware's size cap is a property of the content, not a link fault: live frames carry the chain.
            st.RetryAtMs = UtcNowMs() + OversizeRetryMs;
            st.Failing = false;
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
        if (ok) st.LastCompressedBytes = _hub.WindowCompressedBytes(macHex);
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
            var upMs = doneMs - st.LastUploadStartMs;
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
            if (st.WindowFirstFrame != long.MinValue && st.WindowPayload is { } snapPayload)
            {
                lock (_lastNonBlackLock)
                {
                    _rollingSnapshots[macHex] = new RollingSnapshot(st.WindowFirstFrame, d, st.WindowLedCount, Frames, snapPayload);
                }
            }
            else
            {
                lock (_lastNonBlackLock) _rollingSnapshots.Remove(macHex);
            }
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
            lock (_lastNonBlackLock) _rollingSnapshots.Remove(macHex);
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
        CollectUpload(macHex, st);
        if (_hub.DeviceWatch.TakeResend(macHex, out var resendPriority))
        {
            RequestResend(st, nowMs, resendPriority);
        }
        var ids = new List<string>(zones.Count);
        foreach (var z in zones)
        {
            if (!ids.Contains(z.Id)) ids.Add(z.Id);
        }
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
        }
        if (!_hub.TxThrottled)
        {
            st.BusyHoldLogged = false;
        }
        var canAhead = _engine.CanRenderAhead(ids);
        // Counted while settling too, so one chain's slider does not change everyone's plan.
        if (canAhead) NotePlanned(structure);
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
            lock (_lastNonBlackLock) _rollingSnapshots.Remove(macHex);
            st.Joinable = false;
            st.BusyDeferred = false;
            return false;
        }
        st.InInterlude = false;
        NoteMasterLevel(st, globalBrightness.Level);
        st.Joinable = _windowFrames is not null && CoversChain(ids);
        st.BusyDeferred = ShouldDeferForBusy(st, nowMs);
        foreach (var id in ids)
        {
            _rollingIds.Add(id);
        }

        // One chain per render, longest-waiting first, spreads a round's uploads
        // over the air. A chain joining late skips a window that is mostly played already.
        var loopStart = LatestLoopStart(_windowFirstFrame, Frames);
        if (st.Joinable && st.UploadedWindowId != _windowId && _windowStartedId != _windowId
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
            st.UploadPriority = st.ForcePriority;
            LastStartForced = st.ForceResend;
            st.ForceResend = false;
            st.ForcePriority = false;
            if (ComposeWindow(macHex, structure, zones, disabled, uncontrolled, prefs, globalBrightness, nowTicks, out var payload, out var ledCount))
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
                st.Upload = Task.Run(() => UploadWindowAsync(macHex, st, payload, ledCount, first, divisor, interval, windowId, frames));
                return true;
            }
        }
        return ChainCovered(st, nowMs);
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
    /// Lets a reverted chain take the next window ahead of the normal order, with its late passes exempt from the air
    /// budget. An oversize or refusal backoff still pending is kept, since the resend would hit the same refusal; the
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

    private bool IsHeldForBusy(ChainRolling st) => _hub.TxThrottled && !st.IntentPending;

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
        other.Joinable && !other.BusyDeferred && !IsHeldForBusy(other) && nowMs >= other.RetryAtMs && other.Upload is not { IsCompleted: false };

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
        if (st.Upload is { IsCompleted: false })
        {
            st.Visited = true;
            return;
        }
        CollectUpload(macHex, st);
        _rolling.Remove(macHex);
        lock (_lastNonBlackLock) _rollingSnapshots.Remove(macHex);
        // Outside its window's coverage the chain was already streaming live frames.
        if (st.WindowFirstFrame == long.MinValue || st.WindowPayload is not { } payload
            || !TryCurrentFrame(UtcNowMs(), out var current)
            || current < st.WindowFirstFrame || current >= st.WindowFirstFrame + Frames - WindowWrapMarginFrames)
        {
            return;
        }
        var colors = new RgbColor[st.WindowLedCount];
        var d = st.WindowDivisor;
        var o = (int)(current / d % (Frames / d)) * st.WindowLedCount * 3;
        for (var i = 0; i < colors.Length; i++, o += 3)
        {
            colors[i] = new RgbColor(payload[o], payload[o + 1], payload[o + 2]);
        }
        if (_hub.SendRgbFrame(macHex, colors, PassThroughBrightnessPercent, IntervalTicks, out var effectIndexHex))
        {
            _lastSent[macHex] = (ComputeHash(colors), effectIndexHex);
            _presetBaseSent.Remove(macHex);
            _lastPushTicks[macHex] = _nowTicks();
            RecordLastNonBlackColors(macHex, colors);
        }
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

    private bool ComposeWindow(
        string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones,
        List<string> disabled, List<string> uncontrolled, Dictionary<string, LightingDevicePreference> prefs,
        MasterLevel globalBrightness, long nowTicks, out byte[] payload, out int ledCount)
    {
        payload = Array.Empty<byte>();
        ledCount = 0;
        for (var k = 0; k < Frames; k++)
        {
            SegmentFrameComposer.EnsureBuffers(structure, ref _segmentBuffers);
            SegmentFrameComposer.Compose(
                structure, zones, _windowFrames![k], disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _segmentBuffers);
            var total = FillWireBuffer(macHex, structure);
            if (total <= 0) return false;
            if (payload.Length == 0)
            {
                ledCount = total;
                payload = new byte[Frames * total * 3];
            }
            var slot = WindowSlot(_windowFirstFrame + k, Frames);
            for (var i = 0; i < total; i++)
            {
                var o = (slot * total + i) * 3;
                payload[o] = _wireBuffer[i].R;
                payload[o + 1] = _wireBuffer[i].G;
                payload[o + 2] = _wireBuffer[i].B;
            }
        }
        return true;
    }

    // Fan-major wire layout of the composed segment buffers; 0 when the chain's
    // geometry is not known yet.
    private int FillWireBuffer(string macHex, DeviceStructure structure) =>
        FillWireBufferInto(macHex, structure, _segmentBuffers, ref _wireBuffer);

    private int FillWireBufferInto(string macHex, DeviceStructure structure, RgbColor[][] segmentBuffers, ref RgbColor[] wireBuffer)
    {
        var totalLeds = WireLedCount(macHex, structure);
        if (totalLeds <= 0) return 0;
        if (wireBuffer.Length < totalLeds) wireBuffer = new RgbColor[totalLeds];
        if (Slv3LightingDeviceProvider.IsSingleSegmentStructure(structure))
        {
            segmentBuffers[0].CopyTo(wireBuffer, 0);
            return totalLeds;
        }
        var fanInfo = FindFanInfo(macHex);
        if (fanInfo is null) return 0;
        if (Slv3LightingDeviceProvider.FlexFamilyOf(fanInfo) is { } flex)
        {
            var zones = Slv3LightingDeviceProvider.FlexZonesOf(flex);
            var first = FlexProtocol.ZoneWireIndexes(flex, zones[0].Key).Count;
            var flexFans = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / first;
            var swap = flex == FlexFamily.TlFlex && _store.Load().Devices.FlexUnits.TryGetValue(macHex, out var look) && look.UpDownSwap;
            return ScatterFlexZones(flex, flexFans, segmentBuffers, wireBuffer, swap) ? totalLeds : 0;
        }
        var innerLen = Slv3LightingDeviceProvider.RingLedsFor(fanInfo);
        var outerLen = Slv3LightingDeviceProvider.OuterRingLedsFor(fanInfo);
        var ledsPerFan = innerLen + outerLen;
        var fanCount = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / innerLen;
        var inner = segmentBuffers[Slv3LightingDeviceProvider.InnerSegment];
        var outer = segmentBuffers[Slv3LightingDeviceProvider.OuterSegment];
        for (var f = 0; f < fanCount; f++)
        {
            var baseIdx = f * ledsPerFan;
            for (var i = 0; i < innerLen; i++)
            {
                wireBuffer[baseIdx + i] = inner[f * innerLen + i];
            }
            for (var i = 0; i < outerLen; i++)
            {
                wireBuffer[baseIdx + innerLen + i] = outer[f * outerLen + i];
            }
        }
        return totalLeds;
    }

    private int WireLedCount(string macHex, DeviceStructure structure)
    {
        if (Slv3LightingDeviceProvider.IsSingleSegmentStructure(structure))
        {
            return structure.Segments.Count > 0 ? structure.Segments[0].LedCount : 0;
        }
        var fanInfo = FindFanInfo(macHex);
        if (fanInfo is null) return 0;
        if (Slv3LightingDeviceProvider.FlexFamilyOf(fanInfo) is { } flex)
        {
            var zones = Slv3LightingDeviceProvider.FlexZonesOf(flex);
            var first = FlexProtocol.ZoneWireIndexes(flex, zones[0].Key).Count;
            if (first <= 0) return 0;
            var flexFans = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / first;
            return flexFans > 0 ? flexFans * FlexProtocol.LedsPerFan(flex) : 0;
        }
        var innerLen = Slv3LightingDeviceProvider.RingLedsFor(fanInfo);
        var outerLen = Slv3LightingDeviceProvider.OuterRingLedsFor(fanInfo);
        if (innerLen <= 0) return 0;
        var fanCount = structure.Segments[Slv3LightingDeviceProvider.InnerSegment].LedCount / innerLen;
        return fanCount > 0 ? fanCount * (innerLen + outerLen) : 0;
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
        if ((last.Hash == sig && !lost) || sinceLastPushMs < PresetMinPushIntervalMs)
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

        _lastPushTicks[macHex] = nowTicks;
        if (_hub.SendRgbAnimation(
                macHex, animation.Frames, ledCount, animation.FrameCount, animation.IntervalTicks, brightnessPercent, out var sentEffectIndexHex))
        {
            _lastSent[macHex] = (sig, sentEffectIndexHex);
            _presetBaseSent[macHex] = baseSig;
            if (brightnessPercent > 0 && animation.Frames.Length >= ledCount * 3)
            {
                RecordLastNonBlackBytes(macHex, Slv3RgbFrame.BuildFrameBuffer(animation.Frames.AsSpan(0, ledCount * 3), brightnessPercent));
            }
        }
        return true;
    }

    // The preset signature without its brightness level (only whether it is off) of what each chain was last sent.
    private readonly Dictionary<string, int> _presetBaseSent = new();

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

    private static readonly TimeSpan RestoreBlackBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LightingOffRestoreBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UnbindRestoreBudget = TimeSpan.FromSeconds(2);
    private const long RestoreRetryIntervalMs = 2_000;
    private const long RestoreRetryMaxMs = 240_000;

    internal void BeginHostShutdown() => Volatile.Write(ref _shutdownCancelled, 0);

    /// <summary>
    /// OS shutdown only: uploads a one-frame black animation to every controlled fan/Strimer chain and sends
    /// RfSaveCfg so the chains stay dark at next power-on. Skips SaveCfg when the last save already stored
    /// black for every controlled chain. Keeps the RGB save hold active until process exit or cancellation.
    /// </summary>
    internal void BlackoutAndSaveOnShutdown(DateTime deadline)
    {
        try
        {
            if (!_gates.Lighting || !_hub.IsConnected || Volatile.Read(ref _shutdownCancelled) != 0)
            {
                return;
            }
            var settings = _store.Load();
            if (!settings.Lighting.SleepBlackout)
            {
                return;
            }
            var gateWait = deadline - DateTime.UtcNow;
            if (gateWait <= TimeSpan.Zero || !_restoreGate.Wait(gateWait))
            {
                return;
            }
            try
            {
                if (Volatile.Read(ref _shutdownCancelled) != 0)
                {
                    return;
                }
                if (Volatile.Read(ref _shutdownHoldActive) == 0)
                {
                    if (!_hub.TryBeginRgbSaveHold(deadline))
                    {
                        return;
                    }
                    if (Interlocked.Exchange(ref _shutdownHoldActive, 1) != 0)
                    {
                        _hub.EndRgbSaveHold();
                    }
                    // Re-check after acquiring the hold so a concurrent Linux cancel cannot strand the hold.
                    if (Volatile.Read(ref _shutdownCancelled) != 0)
                    {
                        if (Interlocked.Exchange(ref _shutdownHoldActive, 0) != 0)
                        {
                            _hub.EndRgbSaveHold();
                            Interlocked.Exchange(ref _lastSentInvalidated, 1);
                        }
                        return;
                    }
                }
                var targets = CollectControlledChains(settings);
                if (targets.Count == 0)
                {
                    return;
                }
                var controlledMacs = new List<string>(targets.Count);
                foreach (var (mac, _) in targets)
                {
                    controlledMacs.Add(mac);
                }
                if (!_hub.TryAreAllSavedBlack(controlledMacs, deadline, out var allSavedBlack))
                {
                    return;
                }
                var needSave = !allSavedBlack;
                var uploaded = new List<string>(targets.Count);
                foreach (var (mac, ledCount) in targets)
                {
                    if (DateTime.UtcNow >= deadline || Volatile.Read(ref _shutdownCancelled) != 0)
                    {
                        break;
                    }
                    if (!needSave && _hub.IsLastUploadedBlack(mac))
                    {
                        continue;
                    }
                    if (_hub.SendBlackoutFrame(mac, ledCount, IntervalTicks, deadline, out _))
                    {
                        uploaded.Add(mac);
                    }
                    else
                    {
                        // TX did not accept writes or ran out of budget; stop hammering a down link.
                        break;
                    }
                }
                Interlocked.Exchange(ref _lastSentInvalidated, 1);
                if (Volatile.Read(ref _shutdownCancelled) != 0)
                {
                    return;
                }
                if (needSave && uploaded.Count > 0 && DateTime.UtcNow < deadline)
                {
                    // Persist flag and restore frame before SaveCfg so an abrupt power cut cannot leave flash black unflagged.
                    RecordSavedBlack(uploaded);
                    var saved = _hub.SendShutdownSaveCfg(deadline);
                    ServiceLog.Info($"[lianli-wireless] shutdown blackout uploaded={uploaded.Count}/{targets.Count} save={(saved ? "sent" : "failed")}");
                }
                else if (!needSave)
                {
                    RecordSavedBlack(controlledMacs);
                    ServiceLog.Info($"[lianli-wireless] shutdown blackout skipped SaveCfg (already black, chains={controlledMacs.Count})");
                }
            }
            finally
            {
                _restoreGate.Release();
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] shutdown blackout save failed: {ex.Message}");
        }
    }

    /// <summary>Lifts the shutdown RGB save hold when a Linux shutdown is cancelled.</summary>
    internal void OnHostShutdownCancelled()
    {
        Volatile.Write(ref _shutdownCancelled, 1);
        if (Interlocked.Exchange(ref _shutdownHoldActive, 0) != 0)
        {
            _hub.EndRgbSaveHold();
            Interlocked.Exchange(ref _lastSentInvalidated, 1);
        }
    }

    internal const int SuspendBlackoutPerChainMs = 250;
    internal const int SuspendBlackoutOverheadMs = 100;
    internal const int SuspendBlackoutMinMs = 350;
    internal const int SuspendBlackoutCapMs = 600;

    internal static int ComputeSuspendBlackoutBudgetMs(int pendingChains) =>
        pendingChains <= 0
            ? 0
            : Math.Clamp(pendingChains * SuspendBlackoutPerChainMs + SuspendBlackoutOverheadMs, SuspendBlackoutMinMs, SuspendBlackoutCapMs);

    private bool IsSuspendBlackoutActive() =>
        _gates.Lighting && _hub.IsConnected && _store.Load().Lighting.SleepBlackout;

    private List<string>? UploadBlackForSuspend(DateTime maxDeadline)
    {
        try
        {
            if (!_gates.Lighting || !_hub.IsConnected)
            {
                return null;
            }
            var settings = _store.Load();
            if (!settings.Lighting.SleepBlackout)
            {
                return null;
            }
            var gateWait = maxDeadline - DateTime.UtcNow;
            if (gateWait <= TimeSpan.Zero || !_restoreGate.Wait(gateWait))
            {
                return null;
            }
            try
            {
                var targets = CollectControlledChains(settings);
                if (targets.Count == 0)
                {
                    return null;
                }
                var alreadyBlack = new List<string>(targets.Count);
                var pending = new List<(string Mac, int LedCount)>(targets.Count);
                foreach (var target in targets)
                {
                    if (_hub.IsLastUploadedBlack(target.Mac))
                    {
                        alreadyBlack.Add(target.Mac);
                    }
                    else
                    {
                        pending.Add(target);
                    }
                }
                var uploaded = new List<string>(pending.Count);
                if (pending.Count > 0)
                {
                    var sizedDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(ComputeSuspendBlackoutBudgetMs(pending.Count));
                    var deadline = sizedDeadline < maxDeadline ? sizedDeadline : maxDeadline;
                    foreach (var (mac, ledCount) in pending)
                    {
                        if (DateTime.UtcNow >= deadline)
                        {
                            break;
                        }
                        if (_hub.SendBlackoutFrame(mac, ledCount, IntervalTicks, deadline, out _))
                        {
                            uploaded.Add(mac);
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                if (uploaded.Count > 0)
                {
                    Interlocked.Exchange(ref _lastSentInvalidated, 1);
                    // Persist newly uploaded black ahead of SaveCfg so an abrupt power cut cannot leave flash black unflagged.
                    RecordSavedBlack(uploaded);
                }
                // Return skipped already-black chains so the hub records them only once a SaveCfg succeeds.
                return alreadyBlack.Count > 0 ? alreadyBlack : null;
            }
            finally
            {
                _restoreGate.Release();
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] suspend blackout upload failed: {ex.Message}");
            return null;
        }
    }

    private void RecordSavedBlack(IReadOnlyList<string> macs)
    {
        if (macs.Count == 0)
        {
            return;
        }
        Dictionary<string, string>? snapshots = null;
        lock (_lastNonBlackLock)
        {
            foreach (var mac in macs)
            {
                if (_lastNonBlackFrame.TryGetValue(mac, out var bytes))
                {
                    snapshots ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    snapshots[mac.ToUpperInvariant()] = Convert.ToBase64String(bytes);
                }
            }
        }
        var changed = false;
        _store.Update(st =>
        {
            List<string>? next = null;
            foreach (var mac in macs)
            {
                var id = Slv3LightingDeviceProvider.DeviceIdFor(mac);
                if (!st.Devices.OffSavedLightingDevices.Contains(id))
                {
                    next ??= new List<string>(st.Devices.OffSavedLightingDevices);
                    next.Add(id);
                }
            }
            if (next is not null)
            {
                st.Devices.OffSavedLightingDevices = next;
                changed = true;
            }
            if (snapshots is not null)
            {
                var nextFrames = new Dictionary<string, string>(st.Devices.LianLiWireless.BlackoutRestoreFrames, StringComparer.OrdinalIgnoreCase);
                var framesChanged = false;
                foreach (var (mac, b64) in snapshots)
                {
                    if (!nextFrames.TryGetValue(mac, out var cur) || cur != b64)
                    {
                        nextFrames[mac] = b64;
                        framesChanged = true;
                    }
                }
                if (framesChanged)
                {
                    st.Devices.LianLiWireless.BlackoutRestoreFrames = nextFrames;
                    changed = true;
                }
            }
        });
        if (changed)
        {
            _store.FlushNow();
        }
    }

    private void MaybeQueueStartupRestore()
    {
        if (!_hub.IsConnected)
        {
            return;
        }
        var settings = _store.Load();
        if (!HasQualifyingSavedChain(settings))
        {
            return;
        }
        QueueRestore();
    }

    private void RetryPendingRestoreIfDue()
    {
        if (Volatile.Read(ref _restoreRetryNeeded) == 0 || !_hub.IsConnected)
        {
            return;
        }
        var nowMs = _nowTicks() / TimeSpan.TicksPerMillisecond;
        if (nowMs < Volatile.Read(ref _nextRestoreRetryMs))
        {
            return;
        }
        var failures = Volatile.Read(ref _restoreRetryFailures);
        var delayMs = Math.Min(RestoreRetryMaxMs, RestoreRetryIntervalMs << Math.Min(failures, 7));
        Volatile.Write(ref _nextRestoreRetryMs, nowMs + delayMs);
        var settings = _store.Load();
        if (!HasQualifyingSavedChain(settings))
        {
            Volatile.Write(ref _restoreRetryNeeded, 0);
            Volatile.Write(ref _restoreRetryFailures, 0);
            return;
        }
        QueueRestore();
    }

    private bool HasQualifyingSavedChain(NexusSettings settings)
    {
        var saved = settings.Devices.OffSavedLightingDevices;
        if (!HasAnySavedSlv3(saved))
        {
            return false;
        }
        var globalRestore = !_gates.Lighting || !settings.Lighting.SleepBlackout;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        foreach (var structure in _provider.BuildStructures())
        {
            var macHex = Slv3LightingDeviceProvider.MacFromDeviceId(structure.DeviceId);
            if (macHex.Length == 0) continue;
            if (!saved.Contains(Slv3LightingDeviceProvider.DeviceIdFor(macHex))) continue;
            var fan = FindFanInfo(macHex);
            if (fan is null || fan.Stale || !IsEligibleBootDarkChain(structure, fan)) continue;
            if (globalRestore) return true;
            var zones = ZoneResolution.Resolve(structure, settings);
            if (!ChainStreams(zones, uncontrolled)) return true;
        }
        return false;
    }

    private void OnStoreChangedRestoreBlack()
    {
        if (!_hub.IsConnected)
        {
            return;
        }
        var settings = _store.Load();
        if (!HasAnySavedSlv3(settings.Devices.OffSavedLightingDevices))
        {
            return;
        }
        var key = $"{_gates.Lighting}|{settings.Lighting.SleepBlackout}|{string.Join('\n', settings.Devices.UncontrolledLightingDevices)}";
        if (Interlocked.Exchange(ref _restoreSeen, key) == key)
        {
            return;
        }
        if (!HasQualifyingSavedChain(settings))
        {
            return;
        }
        ResetRestoreBackoff();
        QueueRestore();
    }

    private void OnDevicesChangedRestoreBlack()
    {
        if (!_hub.IsConnected)
        {
            return;
        }
        var settings = _store.Load();
        if (!HasQualifyingSavedChain(settings))
        {
            return;
        }
        ResetRestoreBackoff();
        QueueRestore();
    }

    private void ResetRestoreBackoff()
    {
        Volatile.Write(ref _restoreRetryFailures, 0);
        Volatile.Write(ref _nextRestoreRetryMs, 0);
        lock (_lastNonBlackLock) _missingRestoreLogged.Clear();
    }

    private void QueueRestore()
    {
        if (Interlocked.Exchange(ref _restorePending, 1) == 1)
        {
            return;
        }
        PendingRestore = Task.Run(async () =>
        {
            try
            {
                Volatile.Write(ref _restorePending, 0);
                using var cts = new CancellationTokenSource(RestoreBlackBudget);
                await RestoreSavedBlackAsync(lightingOff: false, cts.Token, RestoreBlackBudget).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _restoreRetryNeeded, 1);
                Interlocked.Increment(ref _restoreRetryFailures);
                ServiceLog.Warn($"[lianli-wireless] restoring saved black failed: {ex.Message}");
            }
        });
    }

    internal void RestoreSavedBlackForLightingOff()
    {
        if (!HasAnySavedSlv3(_store.Load().Devices.OffSavedLightingDevices) || !_hub.IsConnected)
        {
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(LightingOffRestoreBudget);
            var restored = RestoreSavedBlackAsync(lightingOff: true, cts.Token, LightingOffRestoreBudget).GetAwaiter().GetResult();
            if (restored == 0 && HasAnySavedSlv3(_store.Load().Devices.OffSavedLightingDevices))
            {
                Volatile.Write(ref _restoreRetryNeeded, 1);
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _restoreRetryNeeded, 1);
            ServiceLog.Warn($"[lianli-wireless] restoring saved black on lighting-off failed: {ex.Message}");
        }
    }

    // False while the chain is still saved black after the attempt.
    private bool RestoreChainBeforeUnbind(string macHex)
    {
        var id = Slv3LightingDeviceProvider.DeviceIdFor(macHex);
        if (!_store.Load().Devices.OffSavedLightingDevices.Contains(id) || !_hub.IsConnected)
        {
            return true;
        }
        try
        {
            using var cts = new CancellationTokenSource(UnbindRestoreBudget);
            RestoreSavedBlackAsync(lightingOff: false, cts.Token, UnbindRestoreBudget, forceMacHex: macHex).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] restoring saved black before unbind of {macHex} failed: {ex.Message}");
        }
        return !_store.Load().Devices.OffSavedLightingDevices.Contains(id);
    }

    internal async Task<int> RestoreSavedBlackAsync(bool lightingOff, CancellationToken ct, TimeSpan? budget = null, string? forceMacHex = null)
    {
        var effectiveBudget = budget ?? RestoreBlackBudget;
        var deadline = DateTime.UtcNow + effectiveBudget;
        // Pre-check before taking _restoreGate so a no-op scan never blocks shutdown or suspend.
        if (!HasAnySavedSlv3(_store.Load().Devices.OffSavedLightingDevices) || !_hub.IsConnected)
        {
            return 0;
        }
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _store.Load();
            var saved = settings.Devices.OffSavedLightingDevices;
            if (!HasAnySavedSlv3(saved) || !_hub.IsConnected)
            {
                return 0;
            }
            var effectiveLightingOff = lightingOff || !_gates.Lighting;
            var blackoutOff = !settings.Lighting.SleepBlackout;
            var uncontrolled = settings.Devices.UncontrolledLightingDevices;
            var qualifying = new List<(string Mac, string DeviceId, byte[]? Frame, int LedCount)>();
            foreach (var structure in _provider.BuildStructures())
            {
                var macHex = Slv3LightingDeviceProvider.MacFromDeviceId(structure.DeviceId);
                if (macHex.Length == 0)
                {
                    continue;
                }
                if (forceMacHex is not null && !string.Equals(macHex, forceMacHex, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var id = Slv3LightingDeviceProvider.DeviceIdFor(macHex);
                if (!saved.Contains(id))
                {
                    continue;
                }
                var fan = FindFanInfo(macHex);
                if (fan is null || fan.Stale || !IsEligibleBootDarkChain(structure, fan))
                {
                    continue;
                }
                var zones = ZoneResolution.Resolve(structure, settings);
                if (forceMacHex is null && !(effectiveLightingOff || blackoutOff || !ChainStreams(zones, uncontrolled)))
                {
                    continue;
                }
                var ledCount = WireLedCount(macHex, structure);
                if (ledCount <= 0)
                {
                    continue;
                }
                TryResolveRestoreFrame(macHex, structure, zones, settings, effectiveLightingOff, ledCount, out var frame);
                qualifying.Add((macHex, id, frame, ledCount));
            }
            if (qualifying.Count == 0)
            {
                return 0;
            }
            var withFrames = new List<(string Mac, string DeviceId, byte[] Frame, int LedCount)>(qualifying.Count);
            var anyMissingOrFailed = false;
            foreach (var (macHex, id, frame, ledCount) in qualifying)
            {
                if (frame is null)
                {
                    anyMissingOrFailed = true;
                    bool shouldLog;
                    lock (_lastNonBlackLock) shouldLog = _missingRestoreLogged.Add(id);
                    if (shouldLog)
                    {
                        ServiceLog.Warn($"[lianli-wireless] saved black on {id} not restored: no live or pre-blackout frame available yet");
                    }
                    continue;
                }
                withFrames.Add((macHex, id, frame, ledCount));
            }
            if (withFrames.Count == 0)
            {
                if (anyMissingOrFailed)
                {
                    Volatile.Write(ref _restoreRetryNeeded, 1);
                    Interlocked.Increment(ref _restoreRetryFailures);
                }
                return 0;
            }
            var uploadedIds = new List<string>(withFrames.Count);
            if (!_hub.TryBeginRgbSaveHold(deadline))
            {
                Volatile.Write(ref _restoreRetryNeeded, 1);
                Interlocked.Increment(ref _restoreRetryFailures);
                return 0;
            }
            try
            {
                foreach (var (macHex, id, frame, ledCount) in withFrames)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_hub.SendRestoreAnimation(macHex, frame, ledCount, frameCount: 1, IntervalTicks, out _, deadline))
                    {
                        uploadedIds.Add(id);
                    }
                    else
                    {
                        anyMissingOrFailed = true;
                    }
                }
                if (uploadedIds.Count == 0 || !_hub.SendRestoreSaveCfg(deadline))
                {
                    Volatile.Write(ref _restoreRetryNeeded, 1);
                    Interlocked.Increment(ref _restoreRetryFailures);
                    return 0;
                }
            }
            finally
            {
                _hub.EndRgbSaveHold();
            }
            var toClear = new HashSet<string>(uploadedIds, StringComparer.OrdinalIgnoreCase);
            _store.Update(st =>
            {
                st.Devices.OffSavedLightingDevices = st.Devices.OffSavedLightingDevices.FindAll(x => !toClear.Contains(x));
                if (st.Devices.LianLiWireless.BlackoutRestoreFrames.Count > 0)
                {
                    var nextFrames = new Dictionary<string, string>(st.Devices.LianLiWireless.BlackoutRestoreFrames, StringComparer.OrdinalIgnoreCase);
                    var removed = false;
                    foreach (var id in toClear)
                    {
                        var mac = Slv3LightingDeviceProvider.MacFromDeviceId(id);
                        if (mac.Length > 0 && nextFrames.Remove(mac)) removed = true;
                    }
                    if (removed) st.Devices.LianLiWireless.BlackoutRestoreFrames = nextFrames;
                }
            });
            _store.FlushNow();
            lock (_lastNonBlackLock)
            {
                foreach (var id in toClear) _missingRestoreLogged.Remove(id);
            }
            if (anyMissingOrFailed)
            {
                Volatile.Write(ref _restoreRetryNeeded, 1);
                Interlocked.Increment(ref _restoreRetryFailures);
            }
            else
            {
                Volatile.Write(ref _restoreRetryNeeded, 0);
                Volatile.Write(ref _restoreRetryFailures, 0);
            }
            Interlocked.Exchange(ref _lastSentInvalidated, 1);
            return uploadedIds.Count;
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    private bool TryResolveRestoreFrame(
        string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones, NexusSettings settings,
        bool lightingOff, int ledCount, out byte[]? frame)
    {
        frame = null;
        var expectedBytes = ledCount * 3;
        if (!lightingOff && !_engine.Blackout)
        {
            if (TryExtractCurrentRollingFrame(macHex, expectedBytes, out var rollingBytes) && HasAnyNonBlack(rollingBytes))
            {
                frame = rollingBytes;
                return true;
            }
            if (TryComposeCurrentLiveFrame(macHex, structure, zones, settings, expectedBytes, out var liveBytes) && HasAnyNonBlack(liveBytes))
            {
                frame = liveBytes;
                return true;
            }
        }
        lock (_lastNonBlackLock)
        {
            if (_lastNonBlackFrame.TryGetValue(macHex, out var cached) && cached.Length == expectedBytes)
            {
                frame = cached;
                return true;
            }
        }
        if (settings.Devices.LianLiWireless.BlackoutRestoreFrames.TryGetValue(macHex.ToUpperInvariant(), out var b64))
        {
            try
            {
                var decoded = Convert.FromBase64String(b64);
                if (decoded.Length == expectedBytes && HasAnyNonBlack(decoded))
                {
                    frame = decoded;
                    return true;
                }
            }
            catch (FormatException) { }
        }
        return false;
    }

    private bool TryExtractCurrentRollingFrame(string macHex, int expectedBytes, out byte[] frame)
    {
        frame = Array.Empty<byte>();
        RollingSnapshot snap;
        lock (_lastNonBlackLock)
        {
            if (!_rollingSnapshots.TryGetValue(macHex, out snap))
            {
                return false;
            }
        }
        if (snap.LedCount * 3 != expectedBytes
            || !TryCurrentFrame(UtcNowMs(), out var current)
            || current < snap.FirstFrame
            || current >= snap.FirstFrame + snap.Frames - WindowWrapMarginFrames)
        {
            return false;
        }
        var d = snap.Divisor;
        var o = (int)(current / d % (snap.Frames / d)) * expectedBytes;
        if (o < 0 || o + expectedBytes > snap.Payload.Length)
        {
            return false;
        }
        frame = new byte[expectedBytes];
        Buffer.BlockCopy(snap.Payload, o, frame, 0, expectedBytes);
        return true;
    }

    private bool TryComposeCurrentLiveFrame(
        string macHex, DeviceStructure structure, IReadOnlyList<ResolvedZone> zones, NexusSettings settings,
        int expectedBytes, out byte[] frame)
    {
        frame = Array.Empty<byte>();
        var devices = _engine.Devices;
        if (devices.Length == 0)
        {
            return false;
        }
        var localSegments = Array.Empty<RgbColor[]>();
        var localWire = Array.Empty<RgbColor>();
        SegmentFrameComposer.EnsureBuffers(structure, ref localSegments);
        SegmentFrameComposer.Compose(
            structure, zones, devices, settings.Devices.DisabledLightingDevices, Array.Empty<string>(),
            settings.Devices.LightingDevicePrefs, MasterBrightness.Resolve(settings), 1.0, _nowTicks(), _identify, localSegments);
        var total = FillWireBufferInto(macHex, structure, localSegments, ref localWire);
        if (total * 3 != expectedBytes)
        {
            return false;
        }
        frame = new byte[expectedBytes];
        for (var i = 0; i < total; i++)
        {
            frame[i * 3] = localWire[i].R;
            frame[i * 3 + 1] = localWire[i].G;
            frame[i * 3 + 2] = localWire[i].B;
        }
        return true;
    }

    private void RecordLastNonBlackColors(string macHex, ReadOnlySpan<RgbColor> leds)
    {
        if (_engine.Blackout)
        {
            return;
        }
        var anyNonBlack = false;
        for (var i = 0; i < leds.Length; i++)
        {
            if (leds[i].R != 0 || leds[i].G != 0 || leds[i].B != 0)
            {
                anyNonBlack = true;
                break;
            }
        }
        if (!anyNonBlack)
        {
            return;
        }
        var bytes = new byte[leds.Length * 3];
        for (var i = 0; i < leds.Length; i++)
        {
            bytes[i * 3] = leds[i].R;
            bytes[i * 3 + 1] = leds[i].G;
            bytes[i * 3 + 2] = leds[i].B;
        }
        lock (_lastNonBlackLock)
        {
            _lastNonBlackFrame[macHex] = bytes;
            if (_missingRestoreLogged.Count > 0 && _missingRestoreLogged.Remove(Slv3LightingDeviceProvider.DeviceIdFor(macHex)))
            {
                Volatile.Write(ref _restoreRetryFailures, 0);
                Volatile.Write(ref _nextRestoreRetryMs, 0);
            }
        }
    }

    private void RecordLastNonBlackBytes(string macHex, ReadOnlySpan<byte> rgb)
    {
        if (_engine.Blackout || !HasAnyNonBlack(rgb))
        {
            return;
        }
        var copy = rgb.ToArray();
        lock (_lastNonBlackLock)
        {
            _lastNonBlackFrame[macHex] = copy;
            if (_missingRestoreLogged.Count > 0 && _missingRestoreLogged.Remove(Slv3LightingDeviceProvider.DeviceIdFor(macHex)))
            {
                Volatile.Write(ref _restoreRetryFailures, 0);
                Volatile.Write(ref _nextRestoreRetryMs, 0);
            }
        }
    }

    private static bool HasAnyNonBlack(ReadOnlySpan<byte> rgb)
    {
        foreach (var b in rgb)
        {
            if (b != 0) return true;
        }
        return false;
    }

    private static bool IsEligibleBootDarkChain(DeviceStructure structure, Slv3FanInfo fan) =>
        !Slv3LightingDeviceProvider.IsLancool217Structure(structure)
        && Slv3LightingDeviceProvider.FlexFamilyOf(fan) is null;

    private static bool HasAnySavedSlv3(List<string> saved)
    {
        for (var i = 0; i < saved.Count; i++)
        {
            if (Slv3LightingDeviceProvider.MacFromDeviceId(saved[i]).Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    private List<(string Mac, int LedCount)> CollectControlledChains(NexusSettings settings)
    {
        var result = new List<(string Mac, int LedCount)>();
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        foreach (var structure in _provider.BuildStructures())
        {
            var macHex = Slv3LightingDeviceProvider.MacFromDeviceId(structure.DeviceId);
            if (macHex.Length == 0)
            {
                continue;
            }
            var fan = FindFanInfo(macHex);
            if (fan is null || fan.Stale || !IsEligibleBootDarkChain(structure, fan))
            {
                continue;
            }
            var zones = ZoneResolution.Resolve(structure, settings);
            if (zones.Count == 0 || !ChainStreams(zones, uncontrolled))
            {
                continue;
            }
            var ledCount = WireLedCount(macHex, structure);
            if (ledCount > 0)
            {
                result.Add((macHex, ledCount));
            }
        }
        return result;
    }
}
