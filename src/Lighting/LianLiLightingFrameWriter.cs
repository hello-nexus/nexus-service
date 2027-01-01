using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLi;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Lighting;

/// <summary>
/// Writes each engine frame to the Lian Li Uni Hub as it is published (custom
/// mode) or commits firmware animations once on settings change (all other modes).
/// </summary>
public sealed class LianLiLightingFrameWriter : IHostedService, IDisposable
{
    // Tick cadence while the engine is stopped and publishes nothing.
    private const int IdleTickMs = 100;
    // Polls an empty hub slot for an attach; the slot's lighting starts within one tick of it.
    private const int DetachedTickMs = 1000;

    // Settle between writes; SL-Infinity custom streaming is paced per frame
    // instead (SlInfinityFrameIntervalMs).
    private const int InterWriteSettleMs = 1;

    // SL-Infinity fw 1.4 shows a streamed frame only through each channel's
    // commit; past its rate it falls back to ~2 visible updates/s. Frame
    // interval by streamed port count, from the Y70 camera fan chase
    // (2026-10-04): one port shows every frame to 12 fps and collapses at 20;
    // two ports show ~7 of 10 without collapsing; four ports show 5 and
    // collapse at 10.
    private static int SlInfinityFrameIntervalMs(int ports) => ports switch
    {
        <= 1 => 83,
        2 => 100,
        _ => 200,
    };

    // Engine frames land a few ms either side of their period; without slack a
    // frame due on a frame boundary slips a whole frame and the cadence wobbles.
    private const int PacingSlackMs = 5;

    // SL-Infinity fw 1.4 ignores a commit sent under ~5 ms after merge-off (Y70 camera sweep: 0 ms stuck, 5 ms+ exits).
    private const int MergeOffSettleMs = 20;

    // hidraw write() and SET_REPORT ioctls return after the USB transfer completes, so Linux needs no settle.
    private static void Settle()
    {
        if (!OperatingSystem.IsLinux())
        {
            Thread.Sleep(InterWriteSettleMs);
        }
    }

    // The SL V2 ignores a command that follows the previous one too closely, so its hub spaces every write itself
    // (fan control and the poll share the wire). 5 ms is the spacing a customer hub stopped dropping commits at.
    // Custom streaming is left unspaced to keep its frame rate.
    internal int FirmwareWriteGapMs { get; set; } = 5;

    private void ApplyWriteGap(in LianLiFanProfile profile, bool custom)
    {
        var gap = profile.Family == LianLiFanFamily.SlV2 && !custom ? FirmwareWriteGapMs : 0;
        if (_hub.MinWriteGapMs == gap) return;
        _hub.MinWriteGapMs = gap;
        ServiceLog.Info($"[lianli-lighting-writer] hub write gap set to {gap} ms");
    }

    // Hub writes are synchronous HidD_SetFeature, each taking LianLiHub._lock that
    // fan control also takes, so a rejected commit backs off rather than
    // re-acquiring it once per channel write every tick against a silent hub.
    private const int RetryBaseMs = 1000;
    private const int RetryMaxMs = 30_000;
    private const int BackoffReportMs = 1000;

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    private readonly LightingEngine _engine;
    private readonly LianLiHub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly AutoResetEvent _framePublished = new(false);

    private RgbColor[][] _segmentBuffers = Array.Empty<RgbColor[]>();

    // Last firmware-mode signature the hardware accepted.
    private int? _lastFirmwareSig;

    // Signature currently being attempted, so a retry is told apart from a settings change.
    private int? _pendingFirmwareSig;

    /// <summary>Where this writer reports hub rejections.</summary>
    internal LightingWriteHealth Health { get; set; } = LightingWriteHealth.Shared;

    private long _lastBackoffReportMs = long.MinValue / 2;

    // Set by a tick that reaches a command still waiting on a retry it will make.
    private bool _retryPending;

    // Independent windows: a hub that rejects its attach commands must not gate
    // custom-mode streaming, which does not depend on them landing.
    private readonly RetryWindow _initRetry = new();
    private readonly RetryWindow _commitRetry = new();
    private readonly RetryWindow _argbSyncRetry = new();

    // False until the attach-time commands (merge off, per-port quantity) have
    // gone out for the current connection; families with a per-frame start
    // carry the quantity in every frame instead.
    private bool _hubInitialised;
    // ARGB-sync state last accepted by the hub; false after attach, so a hub
    // never put on ARGB sync sees no extra write.
    private bool _argbSyncSent;
    // The hub drops commits for a moment after the sync-off release, so output
    // holds, then the mode is re-committed at each mark.
    private static readonly long[] ArgbReleaseRecommitMs = { 600, 1500, 3000 };
    private long _argbReleasedAtMs;
    private int _argbRecommitsDone = ArgbReleaseRecommitMs.Length;

    // SL V2 only: a port misses an apply that lands right after a latch, so changes are held until still, applies keep apart, each is repeated once.
    internal int SlV2SettleMs { get; set; } = 150;
    internal int SlV2RepeatMs { get; set; } = 500;
    private int _debounceSig;
    private long _debounceSinceMs = long.MinValue;
    private long _quietUntilMs;
    private long _repeatAtMs;
    private bool _repeating;

    // SL V2 only. A hub just powered on takes seconds to answer, and a commit sent before that is lost without any error,
    // so an apply made before the hub's first answer is repeated once it has answered, or when it never does.
    private const long ReadyGiveUpMs = 30_000;
    private long _readyWaitSinceMs;
    private bool _appliedBeforeReady;
    private bool _reappliedForReady;

    private bool _customMergeCleared;
    // The hub may be playing a merged effect; one without a merge-off command exits it by per-port commits. Unknown state counts as merged.
    private bool _mergeMaybeActive;
    private readonly RetryWindow _mergeExitRetry = new();
    private int _resumeEpochSeen;
    private long _lastCustomFrameMs = long.MinValue / 2;

    // Per-device resolved zones for the firmware-mode sig/commit pair, reused
    // each tick so they resolve once instead of once per call site.
    private readonly List<IReadOnlyList<ResolvedZone>> _firmwareZonesByDevice = new();
    private readonly List<IReadOnlyList<ResolvedZone>> _customZones = new();

    // Raw RGB scratch for one channel, sized for the largest per-fan ring across families.
    private readonly byte[] _channelBuf =
        new byte[LianLiProtocol.MaxFansPerPort * LianLiProtocol.MaxLedsPerFanPerChannel * 3];

    // Per-device last successfully committed custom RGB payload for SL-Infinity so static or
    // unchanged frames skip redundant USB control transfers (SetFeature + SetOutputReport).
    private readonly Dictionary<string, byte[]> _lastCustomPortFrames = new(StringComparer.Ordinal);
    private readonly List<string> _staleCustomPortKeys = new(LianLiProtocol.PortCount);
    private byte[] _portSigScratch = Array.Empty<byte>();

    // True while timeBeginPeriod(1) is active; matches the custom-streaming lifetime.
    private bool _highResTimer;

    private readonly FeatureGates _gates;

    public LianLiLightingFrameWriter(LightingEngine engine, LianLiHub hub, IConfigStore store, Np50IdentifyTracker identify, FeatureGates? gates = null)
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
        var ct = _cts.Token;
        _engine.FramePublished += OnFramePublished;
        _loop = Task.Factory.StartNew(() => Run(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.FramePublished -= OnFramePublished;
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); }
            catch { /* shutdown best-effort */ }
        }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
        if (_highResTimer && OperatingSystem.IsWindows())
        {
            timeEndPeriod(1);
            _highResTimer = false;
        }
    }

    public void Dispose()
    {
        StopAsync(default).GetAwaiter().GetResult();
        _framePublished.Dispose();
    }

    private void OnFramePublished()
    {
        // A writer for an empty slot waits out its slow tick instead of waking at frame rate.
        if (!_hub.IsConnected) return;
        // The engine may still invoke a handler list it read before StopAsync unsubscribed.
        try { _framePublished.Set(); }
        catch (ObjectDisposedException) { }
    }

    // Paced by the engine rather than a timer of its own: two free-running
    // clocks of the same period drift into phase, and there each tick re-sends
    // the previous frame and then skips one.
    private void Run(CancellationToken ct)
    {
        var wake = new[] { _framePublished, ct.WaitHandle };
        while (!ct.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[lianli-lighting-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { WaitHandle.WaitAny(wake, _hub.IsConnected ? IdleTickMs : DetachedTickMs); }
            catch (ObjectDisposedException) { break; }
        }
    }

    internal void Tick()
    {
        _retryPending = false;
        TickCore();
        ReportStillRejecting();
    }

    private void TickCore()
    {
        if (!_gates.Lighting) return;
        if (!_hub.IsConnected)
        {
            if (_highResTimer && OperatingSystem.IsWindows())
            {
                timeEndPeriod(1);
                _highResTimer = false;
            }
            ForgetHubState();
            return;
        }
        var resumeEpoch = _hub.ResumeEpoch;
        if (resumeEpoch != _resumeEpochSeen)
        {
            _resumeEpochSeen = resumeEpoch;
            ForgetHubState();
        }
        var settings = _store.Load();
        var ls = LianLiHubSet.LightingOf(settings.Devices, _hub.DeviceId);
        var fans = LianLiHubSet.FansOf(settings.Devices, _hub.DeviceId);
        var profile = _hub.Profile;
        ApplyWriteGap(profile, ls.Mode == "custom");
        var argbSync = profile.PlaysArgbInput(ls.ArgbSync);
        if (_argbSyncSent != argbSync && !_argbSyncRetry.BackingOff(NowMs()))
        {
            if (_hub.SendArgbSync(argbSync))
            {
                NoteSuccess(_argbSyncRetry, "ARGB sync");
                _argbSyncSent = argbSync;
                // Leaving ARGB sync, the release left every channel black: re-commit.
                _lastFirmwareSig = null;
                _customMergeCleared = false;
                _lastCustomPortFrames.Clear();
                _mergeExitRetry.Reset();
                if (!argbSync)
                {
                    _argbReleasedAtMs = NowMs();
                    _argbRecommitsDone = 0;
                }
            }
            else
            {
                NoteFailure(_argbSyncRetry, "ARGB sync");
            }
        }
        if (_argbSyncSent != argbSync && _argbSyncRetry.Streak > 0)
        {
            _retryPending = true;
        }
        if (!argbSync && _argbRecommitsDone < ArgbReleaseRecommitMs.Length)
        {
            var sinceRelease = NowMs() - _argbReleasedAtMs;
            if (sinceRelease < ArgbReleaseRecommitMs[0]) return;
            if (sinceRelease >= ArgbReleaseRecommitMs[_argbRecommitsDone])
            {
                _argbRecommitsDone++;
                _lastFirmwareSig = null;
                _customMergeCleared = false;
                _lastCustomPortFrames.Clear();
                _mergeExitRetry.Reset();
            }
        }
        if (argbSync)
        {
            if (_highResTimer && OperatingSystem.IsWindows())
            {
                timeEndPeriod(1);
                _highResTimer = false;
            }
            return;
        }

        var devices = _engine.Devices;
        if (devices.Length == 0)
        {
            _lastCustomPortFrames.Clear();
            return;
        }

        var globalBrightness = MasterBrightness.Resolve(settings);

        // A rejected init is retried on its own window but never aborts the tick:
        // pre-retry this was fire-and-forget, and custom mode streams without it.
        if (!_hubInitialised && !_initRetry.BackingOff(NowMs()))
        {
            if (InitialiseHub(profile, fans))
            {
                NoteSuccess(_initRetry, "hub init");
                _hubInitialised = true;
                if (profile.Family == LianLiFanFamily.SlV2)
                {
                    ServiceLog.Info($"[lianli-lighting-writer] attach state: mode={ls.Mode} merge={ls.Merge} argbSyncSetting={ls.ArgbSync} argbSyncSentToHub={_argbSyncSent} (the hub's own sync state is never read) fans={fans.Port0Fans},{fans.Port1Fans},{fans.Port2Fans},{fans.Port3Fans}");
                }
            }
            else
            {
                NoteFailure(_initRetry, "hub init");
            }
        }
        if (!_hubInitialised && _initRetry.Streak > 0)
        {
            _retryPending = true;
        }
        ReapplyWhenHubAnswers(profile);
        var comp = LianLiZoneSupport.ReadComposition(settings, _hub.DeviceId);
        var composed = LianLiZoneSupport.Compose(_hub.DeviceId, profile, comp, fans);

        if (ls.Mode == "custom")
        {
            // Raise OS timer resolution so the inter-write settles of the families
            // that keep them are ~1 ms, not the default ~15 ms. Held only while
            // streaming; lowered on mode switch or hub detach.
            if (!_highResTimer && OperatingSystem.IsWindows())
            {
                timeBeginPeriod(1);
                _highResTimer = true;
            }
            // Reset firmware sig so the next firmware-mode switch re-commits,
            // and its backoff with it so a stale deadline cannot gate that switch.
            _lastFirmwareSig = null;
            _pendingFirmwareSig = null;
            _repeatAtMs = 0;
            _debounceSinceMs = long.MinValue;
            _commitRetry.Reset();
            // A merged firmware effect outlives per-channel custom commits too.
            if (!_customMergeCleared && profile.ExplicitMergeControl && _hub.SendStopMerge())
            {
                Thread.Sleep(MergeOffSettleMs);
                _customMergeCleared = true;
                _lastCustomPortFrames.Clear();
            }
            else if (_mergeMaybeActive && !profile.ExplicitMergeControl)
            {
                if (_mergeExitRetry.BackingOff(NowMs()))
                {
                    _retryPending = true;
                }
                else
                {
                    var zones = new List<IReadOnlyList<ResolvedZone>>(composed.Count);
                    foreach (var device in composed)
                    {
                        zones.Add(ZoneResolution.Resolve(device.Structure, settings));
                    }
                    if (ExitMergeByPortCommits(profile, ParkMask(composed, zones, settings.Devices.UncontrolledLightingDevices, profile, groupless: false), latch: true))
                    {
                        NoteSuccess(_mergeExitRetry, "merge exit");
                        _mergeMaybeActive = false;
                    }
                    else
                    {
                        NoteFailure(_mergeExitRetry, "merge exit");
                        _retryPending = true;
                    }
                }
            }
            TickCustom(settings, devices, globalBrightness, composed, profile);
            return;
        }
        _customMergeCleared = false;
        _lastCustomPortFrames.Clear();

        if (_highResTimer && OperatingSystem.IsWindows())
        {
            timeEndPeriod(1);
            _highResTimer = false;
        }

        // A key persisted for another family (the route rejects new ones) falls
        // back to static, the one commit every Uni hub accepts.
        var mode = LianLiLightingModes.Find(profile.Family, ls.Mode) ?? LianLiLightingModes.Find(profile.Family, "static");
        if (mode == null)
        {
            return;
        }

        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        _firmwareZonesByDevice.Clear();
        foreach (var device in composed)
        {
            _firmwareZonesByDevice.Add(ZoneResolution.Resolve(device.Structure, settings));
        }

        // One merged animation cannot honour per-port control, so any excluded port keeps the per-port commit.
        var merged = ls.Merge && mode.MergesOn(profile) && !(ls.InnerRing is not null && ls.OuterRing is not null)
            && !AnyDeviceExcluded(composed, settings);
        var sig = ComputeFirmwareSig(ls, merged, globalBrightness, composed, profile, settings.Devices.DisabledLightingDevices, uncontrolled, _firmwareZonesByDevice, settings.Devices.LightingDevicePrefs);
        var settling = profile.Family == LianLiFanFamily.SlV2 && SlV2SettleMs > 0;
        if (settling && _repeatAtMs != 0 && _lastFirmwareSig.HasValue && sig == _lastFirmwareSig.Value
            && NowMs() >= _repeatAtMs && NowMs() >= _quietUntilMs)
        {
            _repeatAtMs = 0;
            _repeating = true;
            _lastFirmwareSig = null;
        }
        if (_lastFirmwareSig.HasValue && sig == _lastFirmwareSig.Value)
        {
            _debounceSinceMs = long.MinValue;
            return;
        }
        if (settling && !_repeating)
        {
            if (_debounceSig != sig || _debounceSinceMs == long.MinValue)
            {
                _debounceSig = sig;
                _debounceSinceMs = NowMs();
            }
            if (NowMs() - _debounceSinceMs < SlV2SettleMs || NowMs() < _quietUntilMs)
            {
                return;
            }
        }

        if (_pendingFirmwareSig != sig)
        {
            // New settings, not a retry: apply without serving out the old backoff.
            _pendingFirmwareSig = sig;
            _commitRetry.Reset();
        }
        else if (_commitRetry.BackingOff(NowMs()))
        {
            _retryPending = true;
            return;
        }

        if (merged)
        {
            _mergeMaybeActive = true;
        }
        if (profile.Family == LianLiFanFamily.SlV2)
        {
            _hub.Trace.BeginApply($"mode={mode.Key} merged={merged} repeat={_repeating} mergeMaybeActive={_mergeMaybeActive}");
        }
        var committed = merged
            ? CommitMergedMode(ls, mode, globalBrightness, composed, profile, settings.Devices.DisabledLightingDevices, fans, settings.Devices.LightingDevicePrefs)
            : CommitFirmwareMode(ls, mode, globalBrightness, composed, profile, settings.Devices.DisabledLightingDevices, uncontrolled, _firmwareZonesByDevice, settings.Devices.LightingDevicePrefs);
        if (committed)
        {
            NoteSuccess(_commitRetry, "firmware commit");
            _lastFirmwareSig = sig;
            if (profile.Family == LianLiFanFamily.SlV2 && !_reappliedForReady && !_hub.State.FirmwareAnswered)
            {
                if (!_appliedBeforeReady)
                {
                    _readyWaitSinceMs = NowMs();
                }
                _appliedBeforeReady = true;
            }
            if (settling)
            {
                _quietUntilMs = NowMs() + SlV2SettleMs;
                _repeatAtMs = _repeating || merged ? 0 : NowMs() + SlV2RepeatMs;
                _debounceSinceMs = long.MinValue;
            }
        }
        else
        {
            NoteFailure(_commitRetry, "firmware commit");
        }
        _repeating = false;
    }

    private void ReapplyWhenHubAnswers(in LianLiFanProfile profile)
    {
        if (!_appliedBeforeReady || profile.Family != LianLiFanFamily.SlV2)
        {
            return;
        }
        var answered = _hub.State.FirmwareAnswered;
        if (!answered && NowMs() - _readyWaitSinceMs < ReadyGiveUpMs)
        {
            return;
        }
        _appliedBeforeReady = false;
        _reappliedForReady = true;
        _lastFirmwareSig = null;
        _customMergeCleared = false;
        _lastCustomPortFrames.Clear();
        _mergeMaybeActive = profile.SupportsMerge && !profile.ExplicitMergeControl;
        _mergeExitRetry.Reset();
        ServiceLog.Info($"[lianli-lighting-writer] re-applying: the last apply was made before the hub answered (answered now: {answered})");
    }

    // The hub loses commanded LED state on USB re-enumeration and across sleep,
    // so forget what it was sent: the next tick re-initialises it and re-commits
    // the firmware mode even when settings are unchanged. The cooling path
    // re-asserts for the same reason.
    private void ForgetHubState()
    {
        _appliedBeforeReady = false;
        _reappliedForReady = false;
        _repeatAtMs = 0;
        _repeating = false;
        _quietUntilMs = 0;
        _debounceSinceMs = long.MinValue;
        _lastFirmwareSig = null;
        _pendingFirmwareSig = null;
        _hubInitialised = false;
        _argbSyncSent = false;
        _argbRecommitsDone = ArgbReleaseRecommitMs.Length;
        _argbSyncRetry.Reset();
        _customMergeCleared = false;
        _lastCustomPortFrames.Clear();
        _mergeMaybeActive = false;
        _mergeExitRetry.Reset();
        _initRetry.Reset();
        _commitRetry.Reset();
    }

    /// <summary>Test seam: tests advance the backoff clock instead of sleeping out the cap.</summary>
    internal Func<long> NowMs { get; set; } = static () => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    /// <summary>Widening retry window in milliseconds: RetryBaseMs doubling per failure, capped at RetryMaxMs.</summary>
    private sealed class RetryWindow
    {
        private int _streak;
        private long _retryAtMs;

        public int Streak => _streak;

        public bool BackingOff(long nowMs) => _streak > 0 && nowMs < _retryAtMs;

        public void Fail(long nowMs)
        {
            _streak++;
            // Shift clamp is an overflow bound only; RetryMaxMs is the one cap.
            _retryAtMs = nowMs + Math.Min((long)RetryBaseMs << Math.Min(_streak - 1, 30), RetryMaxMs);
        }

        public void Reset()
        {
            _streak = 0;
            _retryAtMs = 0;
        }
    }

    /// <summary>Logs once per streak so a hub that never answers cannot fill the log at tick rate.</summary>
    private void NoteFailure(RetryWindow window, string what)
    {
        window.Fail(NowMs());
        Health.NoteFailure(_hub.DeviceId, _hub.DeviceId);
        if (window.Streak == 1)
        {
            Console.Error.WriteLine(
                $"[lianli-lighting-writer] {what} rejected by the hub; retrying with backoff (max {RetryMaxMs / 1000}s)");
        }
    }

    /// <summary>The retry backoff outlasts the tracker's quiet limit, so a command still waiting on a retry is re-reported at a fixed interval until a write lands or the command is no longer wanted.</summary>
    private void ReportStillRejecting()
    {
        if (!_retryPending)
        {
            return;
        }
        var now = NowMs();
        if (now - _lastBackoffReportMs < BackoffReportMs)
        {
            return;
        }
        _lastBackoffReportMs = now;
        Health.NoteFailure(_hub.DeviceId, _hub.DeviceId);
    }

    private void NoteSuccess(RetryWindow window, string what)
    {
        Health.NoteSuccess(_hub.DeviceId, _hub.DeviceId);
        if (window.Streak > 0)
        {
            Console.WriteLine(
                $"[lianli-lighting-writer] {what} applied after {window.Streak} rejected attempt(s)");
            window.Reset();
        }
    }

    /// <summary>Attach-time commands; returns false on the first rejected write so the caller retries the whole sequence.</summary>
    private bool InitialiseHub(in LianLiFanProfile profile, LianLiSettings fans)
    {
        _mergeMaybeActive = profile.SupportsMerge && !profile.ExplicitMergeControl;
        if (profile.ClearMergeOnAttach)
        {
            if (!_hub.SendStopMerge()) return false;
            Settle();
        }
        if (profile.StartActionPerFrame) return true;
        for (var p = 0; p < LianLiProtocol.PortCount; p++)
        {
            if (!_hub.SetQuantity(p, LianLiZoneSupport.ClampFans(fans.GetFans(p), profile))) return false;
            Settle();
        }
        return true;
    }

    private void TickCustom(
        NexusSettings settings,
        DeviceFrame[] devices,
        MasterLevel globalBrightness,
        List<ComposedDevice> composed,
        in LianLiFanProfile profile)
    {
        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var prefs = settings.Devices.LightingDevicePrefs;
        var nowTicks = DateTime.UtcNow.Ticks;

        _customZones.Clear();
        var ports = 0;
        foreach (var device in composed)
        {
            var zones = ZoneResolution.Resolve(device.Structure, settings);
            _customZones.Add(zones);
            if (!ZoneResolution.IsFullyUncontrolled(zones, uncontrolled)) ports++;
        }
        var paced = profile.Family == LianLiFanFamily.SlInfinity;
        if (paced && _lastCustomPortFrames.Count > 0)
        {
            PruneStaleCustomPortFrames(composed);
        }

        long nowMs = 0;
        if (paced)
        {
            nowMs = NowMs();
            if (nowMs - _lastCustomFrameMs < SlInfinityFrameIntervalMs(ports) - PacingSlackMs)
            {
                // No frame goes out on a paced tick, so the last one stays on show.
                HoldLive(_engine.Live, _customZones, uncontrolled);
                return;
            }
        }

        var wroteAny = false;
        for (var d = 0; d < composed.Count; d++)
        {
            var device = composed[d];
            var structure = device.Structure;
            var zones = _customZones[d];
            if (ZoneResolution.IsFullyUncontrolled(zones, uncontrolled))
            {
                // Every zone of this fan group is uncontrolled: leave its two
                // channels alone entirely rather than streaming a black frame.
                _lastCustomPortFrames.Remove(structure.DeviceId);
                continue;
            }
            SegmentFrameComposer.EnsureBuffers(structure, ref _segmentBuffers);
            SegmentFrameComposer.Compose(
                structure, zones, devices, disabled, uncontrolled, prefs, globalBrightness, 1.0, nowTicks, _identify, _segmentBuffers, _engine.Live);

            int sigLen = 0;
            byte[]? cachedPort = null;
            if (paced)
            {
                sigLen = PackPortSignature(device, profile.MaxFans);
                if (_lastCustomPortFrames.TryGetValue(structure.DeviceId, out cachedPort)
                    && cachedPort.Length == sigLen
                    && cachedPort.AsSpan().SequenceEqual(_portSigScratch.AsSpan(0, sigLen)))
                {
                    // Static or unchanged LEDs on SL-Infinity: skip the entire control-transfer
                    // sequence (StartAction + SetOutputReport + EffectCommit + FrameSync).
                    continue;
                }
            }

            wroteAny = true;
            bool allOk = true;
            for (var seg = 0; seg < structure.Segments.Count; seg++)
            {
                var buf = _segmentBuffers[seg];
                var byteCount = buf.Length * 3;
                for (var i = 0; i < buf.Length; i++)
                {
                    var c = buf[i];
                    var off = i * 3;
                    _channelBuf[off]     = c.R;
                    _channelBuf[off + 1] = c.G;
                    _channelBuf[off + 2] = c.B;
                }
                foreach (var ch in device.SegmentChannels[seg])
                {
                    if (profile.StartActionPerFrame)
                    {
                        allOk &= _hub.SendStartAction(ch / profile.ChannelsPerPort, profile.MaxFans);
                        if (!paced) Settle();
                    }
                    allOk &= _hub.SendColorData(ch, _channelBuf.AsSpan(0, byteCount));
                    if (!paced) Settle();
                    allOk &= _hub.SendEffectCommit(ch);
                    if (!paced) Settle();
                }
            }

            // Latch PER DEVICE, not once per tick. The sync applies the frame for
            // the port it follows; with a single port a trailing sync looked
            // equivalent, but as soon as a second port is populated only the
            // last-addressed one latched and the other fell back to the
            // firmware's ~0.6 Hz internal repaint - the whole rig then reads as
            // roughly 1 Hz once a fan is moved to a second port.
            allOk &= _hub.SendFrameSync();
            if (!paced) Settle();

            if (paced)
            {
                if (allOk)
                {
                    if (cachedPort is null || cachedPort.Length != sigLen)
                    {
                        cachedPort = new byte[sigLen];
                        _lastCustomPortFrames[structure.DeviceId] = cachedPort;
                    }
                    _portSigScratch.AsSpan(0, sigLen).CopyTo(cachedPort);
                }
                else
                {
                    _lastCustomPortFrames.Remove(structure.DeviceId);
                }
            }
        }

        if (paced && wroteAny)
        {
            _lastCustomFrameMs = nowMs;
        }
    }

    private void PruneStaleCustomPortFrames(List<ComposedDevice> composed)
    {
        _staleCustomPortKeys.Clear();
        foreach (var key in _lastCustomPortFrames.Keys)
        {
            bool active = false;
            for (var i = 0; i < composed.Count; i++)
            {
                if (string.Equals(composed[i].Structure.DeviceId, key, StringComparison.Ordinal))
                {
                    active = true;
                    break;
                }
            }
            if (!active)
            {
                _staleCustomPortKeys.Add(key);
            }
        }
        for (var i = 0; i < _staleCustomPortKeys.Count; i++)
        {
            _lastCustomPortFrames.Remove(_staleCustomPortKeys[i]);
        }
    }

    private int PackPortSignature(ComposedDevice device, int maxFans)
    {
        var structure = device.Structure;
        int needed = 2;
        for (var seg = 0; seg < structure.Segments.Count; seg++)
        {
            needed += 2 + device.SegmentChannels[seg].Count + (_segmentBuffers[seg].Length * 3);
        }
        if (_portSigScratch.Length < needed)
        {
            _portSigScratch = new byte[needed];
        }
        int pos = 0;
        _portSigScratch[pos++] = (byte)maxFans;
        _portSigScratch[pos++] = (byte)structure.Segments.Count;
        for (var seg = 0; seg < structure.Segments.Count; seg++)
        {
            var channels = device.SegmentChannels[seg];
            _portSigScratch[pos++] = (byte)seg;
            _portSigScratch[pos++] = (byte)channels.Count;
            for (var c = 0; c < channels.Count; c++)
            {
                _portSigScratch[pos++] = (byte)channels[c];
            }
            var buf = _segmentBuffers[seg];
            for (var i = 0; i < buf.Length; i++)
            {
                var px = buf[i];
                _portSigScratch[pos++] = px.R;
                _portSigScratch[pos++] = px.G;
                _portSigScratch[pos++] = px.B;
            }
        }
        return pos;
    }

    // A group handed back to firmware shows nothing; the rest keep their last frame on show.
    internal static void HoldLive(LiveLedSink live, IReadOnlyList<IReadOnlyList<ResolvedZone>> groups, IReadOnlyList<string> uncontrolled)
    {
        foreach (var held in groups)
        {
            if (ZoneResolution.IsFullyUncontrolled(held, uncontrolled))
            {
                live.ReportNoneZones(held);
            }
            else
            {
                live.TouchZones(held);
            }
        }
    }

    /// <summary>Commits the firmware animation on every controlled channel; returns false on the first rejected write, leaving the signature unlatched so the next attempt re-sends every channel.</summary>
    private bool CommitFirmwareMode(
        LianLiLightingSettings ls,
        LianLiModeInfo mode,
        MasterLevel globalBrightness,
        List<ComposedDevice> composed,
        in LianLiFanProfile profile,
        IReadOnlyList<string> disabled,
        IReadOnlyList<string> uncontrolled,
        List<IReadOnlyList<ResolvedZone>> zonesByDevice,
        Dictionary<string, LightingDevicePreference> prefs)
    {
        // Per-channel commits do not exit a merged effect; only merge-off does (the identity merge order does not).
        if (profile.ExplicitMergeControl)
        {
            if (!_hub.SendStopMerge()) return false;
            Thread.Sleep(MergeOffSettleMs);
        }
        else if (_mergeMaybeActive)
        {
            // The commits below end the merge on every port they reach; park ports with no fan group. An uncontrolled port is never written.
            var park = ParkMask(composed, zonesByDevice, uncontrolled, profile, groupless: true);
            if (!ExitMergeByPortCommits(profile, park, latch: false)) return false;
        }

        for (var i = 0; i < composed.Count; i++)
        {
            var device = composed[i];
            if (ZoneResolution.IsFullyUncontrolled(zonesByDevice[i], uncontrolled))
            {
                // Every zone of this fan group is uncontrolled: skip its channel
                // commits entirely rather than committing at brightness zero.
                continue;
            }

            var numFans = NumFansForDevice(device, profile);

            for (var seg = 0; seg < device.SegmentChannels.Count; seg++)
            {
                foreach (var ch in device.SegmentChannels[seg])
                {
                    if (EffectFor(ls, mode, profile, ch) is not { } effect) continue;
                    // Inner and outer rings hold different per-fan counts, so the
                    // palette is refilled per channel rather than once per device.
                    var ledsPerFan = profile.LedsPerFanForChannel(ch);
                    var effectByte = effect.Mode.EffectByte;
                    var perFan = effectByte is LianLiProtocol.EffectStatic or LianLiProtocol.EffectBreathing;
                    var byteCount = FillPaletteBuffer(_channelBuf, effect.Mode, effect.Colors, numFans, ledsPerFan, perFan, profile.PaletteSlotsPerFan, OrderForSegment(prefs, zonesByDevice[i], seg));
                    var speedByte = LianLiLightingModes.SpeedCodes[Math.Clamp(effect.Speed, 0, 4)];
                    var dirByte = LianLiLightingModes.DirectionByte(effect.Direction);
                    var brightnessByte = DeviceBrightnessByte(device, effect.Brightness, globalBrightness, disabled);
                    if (profile.ScalesStaticColors && effectByte == LianLiProtocol.EffectStatic)
                    {
                        ScaleByBrightness(_channelBuf.AsSpan(0, byteCount), brightnessByte);
                    }
                    if (profile.StartActionPerFrame)
                    {
                        if (!_hub.SendStartAction(ch / profile.ChannelsPerPort, numFans)) return false;
                        Settle();
                    }
                    if (!_hub.SendColorData(ch, _channelBuf.AsSpan(0, byteCount))) return false;
                    Settle();
                    if (!_hub.SendModeCommit(ch, effectByte, speedByte, dirByte, brightnessByte)) return false;
                    Settle();
                }
            }
        }

        // The per-channel commits alone leave the firmware rendering the
        // previous speed/brightness; this latches them. Once for the whole
        // apply, after every port, exactly as L-Connect does.
        if (!_hub.SendFrameSync()) return false;
        Settle();
        _mergeMaybeActive = false;
        _mergeExitRetry.Reset();
        return true;
    }

    /// <summary>Darkens ports with a zeroed color buffer and a Static commit, the only way off a merged effect on a hub without a merge-off command; Static ignores the brightness byte.</summary>
    private bool ExitMergeByPortCommits(in LianLiFanProfile profile, bool[]? parkPort, bool latch)
    {
        for (var p = 0; p < LianLiProtocol.PortCount; p++)
        {
            if (parkPort is not null && !parkPort[p]) continue;
            var ch = p * profile.ChannelsPerPort;
            Array.Clear(_channelBuf);
            if (!_hub.SendColorData(ch, _channelBuf.AsSpan(0, profile.MaxFans * profile.LedsPerFanForChannel(ch) * 3))) return false;
            Settle();
            if (!_hub.SendModeCommit(ch, LianLiProtocol.EffectStatic, LianLiProtocol.SpeedDefault, LianLiProtocol.DirectionDefault, LianLiLightingModes.BrightnessCodes[0])) return false;
            Settle();
        }
        if (!latch) return true;
        if (!_hub.SendFrameSync()) return false;
        Settle();
        return true;
    }

    /// <summary>Ports to darken on a merge exit: those with no fan group, or those with a controlled one. A fully uncontrolled port is never in the mask.</summary>
    private static bool[] ParkMask(List<ComposedDevice> composed, List<IReadOnlyList<ResolvedZone>> zonesByDevice, IReadOnlyList<string> uncontrolled, in LianLiFanProfile profile, bool groupless)
    {
        var carried = new bool[LianLiProtocol.PortCount];
        var controlled = new bool[LianLiProtocol.PortCount];
        for (var i = 0; i < composed.Count; i++)
        {
            var free = !ZoneResolution.IsFullyUncontrolled(zonesByDevice[i], uncontrolled);
            foreach (var channels in composed[i].SegmentChannels)
            {
                foreach (var ch in channels)
                {
                    carried[ch / profile.ChannelsPerPort] = true;
                    controlled[ch / profile.ChannelsPerPort] |= free;
                }
            }
        }
        var mask = new bool[LianLiProtocol.PortCount];
        for (var p = 0; p < mask.Length; p++)
        {
            mask[p] = groupless ? !carried[p] : controlled[p];
        }
        return mask;
    }

    /// <summary>
    /// One animation across every port. Firmware sequence: port order, each
    /// port's fan count, other channels parked dark where the firmware needs it,
    /// then the palette and merged effect on channel 0, with no frame sync after. Returns false on
    /// the first rejected write.
    /// </summary>
    private bool CommitMergedMode(
        LianLiLightingSettings ls,
        LianLiModeInfo mode,
        MasterLevel globalBrightness,
        List<ComposedDevice> composed,
        in LianLiFanProfile profile,
        IReadOnlyList<string> disabled,
        LianLiSettings fans,
        Dictionary<string, LightingDevicePreference> prefs)
    {
        if (composed.Count == 0) return true;
        var anchor = composed[0];
        foreach (var device in composed)
        {
            if (CarriesChannel(device, 0))
            {
                anchor = device;
                break;
            }
        }

        var speedByte = LianLiLightingModes.SpeedCodes[Math.Clamp(ls.Speed, 0, 4)];
        var dirByte = LianLiLightingModes.DirectionByte(ls.Direction);
        var brightnessByte = DeviceBrightnessByte(anchor, ls.Brightness, globalBrightness, disabled);

        if (!_hub.SendMergeOrder(LianLiProtocol.ValidMergeOrder(ls.MergeOrder))) return false;
        Settle();
        for (var p = 0; p < LianLiProtocol.PortCount; p++)
        {
            if (!_hub.SetQuantity(p, LianLiZoneSupport.ClampFans(fans.GetFans(p), profile))) return false;
            Settle();
        }
        for (var ch = LianLiProtocol.PortCount * profile.ChannelsPerPort - 1; profile.ExplicitMergeControl && ch >= 1; ch--)
        {
            var off = LianLiLightingModes.BrightnessCodes[0];
            if (!_hub.SendModeCommit(ch, LianLiProtocol.EffectMergeIdle, LianLiProtocol.SpeedDefault, LianLiProtocol.DirectionDefault, off)) return false;
            Settle();
        }
        var paletteBytes = FillPaletteBuffer(_channelBuf, mode, ls.Colors, profile.MaxFans, profile.LedsPerFanForChannel(0), perFan: false, profile.PaletteSlotsPerFan, FirstOrderOfAll(prefs, _firmwareZonesByDevice));
        if (!_hub.SendColorData(0, _channelBuf.AsSpan(0, paletteBytes))) return false;
        Settle();
        if (!_hub.SendModeCommit(0, mode.MergedEffectByte, speedByte, dirByte, brightnessByte)) return false;
        Settle();
        return true;
    }

    /// <summary>True when a fan group is disabled or fully uncontrolled; the lighting route hides Merge on the same test.</summary>
    internal static bool AnyDeviceExcluded(List<ComposedDevice> composed, NexusSettings settings)
    {
        var disabled = settings.Devices.DisabledLightingDevices;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        foreach (var device in composed)
        {
            if (IsDeviceDisabled(device, disabled)
                || ZoneResolution.IsFullyUncontrolled(ZoneResolution.Resolve(device.Structure, settings), uncontrolled))
            {
                return true;
            }
        }
        return false;
    }

    private static bool CarriesChannel(ComposedDevice device, int channel)
    {
        foreach (var channels in device.SegmentChannels)
        {
            foreach (var ch in channels)
            {
                if (ch == channel) return true;
            }
        }
        return false;
    }

    private static int NumFansForDevice(ComposedDevice device, in LianLiFanProfile profile)
    {
        if (device.Structure.Segments.Count == 0 || profile.InnerLedsPerFan <= 0)
        {
            return profile.MaxFans;
        }
        // Segment 0 is the inner (or only) ring, so its count divides by that per-fan value.
        var fans = device.Structure.Segments[0].LedCount / profile.InnerLedsPerFan;
        return Math.Clamp(fans, 1, profile.MaxFans);
    }

    internal static void ScaleByBrightness(Span<byte> colors, byte brightnessByte)
    {
        var step = Array.IndexOf(LianLiLightingModes.BrightnessCodes, brightnessByte);
        var factor = step < 0 ? 1.0 : step / (double)(LianLiLightingModes.BrightnessCodes.Length - 1);
        for (var i = 0; i < colors.Length; i++)
        {
            colors[i] = (byte)Math.Floor(colors[i] * factor);
        }
    }

    private static byte DeviceBrightnessByte(
        ComposedDevice device,
        int brightness,
        MasterLevel globalBrightness,
        IReadOnlyList<string> disabled)
    {
        if (globalBrightness.Level <= 0f)
        {
            return LianLiLightingModes.BrightnessCodes[0];
        }
        if (IsDeviceDisabled(device, disabled))
        {
            return LianLiLightingModes.BrightnessCodes[0];
        }
        var idx = (int)Math.Round(globalBrightness.CombineSteps(brightness, 4.0));
        return LianLiLightingModes.BrightnessCodes[Math.Clamp(idx, 0, 4)];
    }

    private static bool IsDeviceDisabled(ComposedDevice device, IReadOnlyList<string> disabled)
    {
        var prefix = device.Structure.DeviceId + ":";
        var id = device.Structure.DeviceId;
        for (var i = 0; i < disabled.Count; i++)
        {
            var d = disabled[i];
            if (d == id || d.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    // Cards and prefs are keyed by zone id, so the order of a segment is the
    // first non-RGB order of the zones whose slices cover it (custom partitions and split rings
    // both have zone ids that differ from the device id).
    internal static string? OrderForSegment(Dictionary<string, LightingDevicePreference> prefs, IReadOnlyList<ResolvedZone> zones, int segment)
    {
        foreach (var zone in zones)
        {
            foreach (var slice in zone.Slices)
            {
                if (slice.Segment == segment)
                {
                    var order = DeviceColorAdjust.OrderOf(prefs, zone.Id);
                    if (DeviceColorAdjust.NormalizeOrder(order) is not (null or "RGB"))
                    {
                        return order;
                    }
                }
            }
        }
        return null;
    }

    /// <summary>The first non-RGB order across every member device, for the one merged animation.</summary>
    internal static string? FirstOrderOfAll(Dictionary<string, LightingDevicePreference> prefs, List<IReadOnlyList<ResolvedZone>> zonesByDevice)
    {
        foreach (var zones in zonesByDevice)
        {
            if (FirstOrder(prefs, zones) is { } order)
            {
                return order;
            }
        }
        return null;
    }

    /// <summary>The first non-RGB order among a device's zones, for a look that cannot split per zone.</summary>
    internal static string? FirstOrder(Dictionary<string, LightingDevicePreference> prefs, IReadOnlyList<ResolvedZone> zones)
    {
        foreach (var zone in zones)
        {
            var order = DeviceColorAdjust.OrderOf(prefs, zone.Id);
            if (DeviceColorAdjust.NormalizeOrder(order) is not (null or "RGB"))
            {
                return order;
            }
        }
        return null;
    }

    // perFan: colour i fills fan i's whole ring (cycling when fewer colours than
    // fans). Otherwise each fan carries the palette in its own run of slots,
    // missing colours black. No user colours means the mode's defaults. Input
    // colours are RGB; SendColorData applies the R,B,G wire swap. Returns the
    // bytes filled.
    private static int FillPaletteBuffer(byte[] buf, LianLiModeInfo mode, IReadOnlyList<string> colors, int numFans, int ledsPerFan, bool perFan, int slotsPerFan, string? order)
    {
        Array.Clear(buf);
        var corners = mode.CornerPalette;
        var byteCount = perFan || corners ? numFans * ledsPerFan * 3 : numFans * slotsPerFan * 3;
        if (mode.ColorsMax == 0)
        {
            return byteCount;
        }
        var source = colors.Count > 0 ? colors : mode.DefaultColors;
        var count = Math.Min(source.Count, mode.ColorsMax);
        if (count == 0)
        {
            return byteCount;
        }

        for (var fanIdx = 0; fanIdx < numFans; fanIdx++)
        {
            if (corners)
            {
                for (var led = 0; led < ledsPerFan; led++)
                {
                    var (r, g, b) = ParseHexColor(source[led * CornersPerFan / ledsPerFan % count]);
                    DeviceColorAdjust.ReorderChannels(order, ref r, ref g, ref b);
                    Put(buf, fanIdx * ledsPerFan + led, r, g, b);
                }
                continue;
            }
            if (perFan)
            {
                var (r, g, b) = ParseHexColor(source[fanIdx % count]);
                DeviceColorAdjust.ReorderChannels(order, ref r, ref g, ref b);
                for (var led = 0; led < ledsPerFan; led++)
                {
                    Put(buf, fanIdx * ledsPerFan + led, r, g, b);
                }
                continue;
            }
            for (var j = 0; j < slotsPerFan && j < count; j++)
            {
                var (r, g, b) = ParseHexColor(source[j]);
                DeviceColorAdjust.ReorderChannels(order, ref r, ref g, ref b);
                Put(buf, fanIdx * slotsPerFan + j, r, g, b);
            }
        }
        return byteCount;
    }

    // A corner palette's colours, one per side of the fan's ring.
    private const int CornersPerFan = 4;

    /// <summary>What one channel plays: the catalog entry and its parameters.</summary>
    internal readonly record struct ChannelEffect(LianLiModeInfo Mode, int Speed, int Direction, int Brightness, IReadOnlyList<string> Colors);

    /// <summary>
    /// The animation channel <paramref name="ch"/> plays: its port's own look or
    /// the hub's, one ring at a time when both rings are set on a hub with
    /// per-ring effects. Null when the channel takes no commit: a whole-fan
    /// mode animates both rings from the inner channel.
    /// </summary>
    internal static ChannelEffect? EffectFor(LianLiLightingSettings ls, LianLiModeInfo hubMode, in LianLiFanProfile profile, int ch)
    {
        var port = ch / profile.ChannelsPerPort;
        var ports = ls.Ports;
        var own = ports is not null && port < ports.Count ? ports[port] : null;
        var inner = own is null ? ls.InnerRing : own.InnerRing;
        var outer = own is null ? ls.OuterRing : own.OuterRing;
        if (profile.ChannelsPerPort == 2 && inner is not null && outer is not null
            && LianLiLightingModes.RingCatalogFor(profile.Family, outer: false).Count > 0)
        {
            var isOuter = (ch & 1) == 1;
            var ring = isOuter ? outer : inner;
            var ringMode = LianLiLightingModes.FindRing(profile.Family, isOuter, ring.Mode)
                ?? LianLiLightingModes.FindRing(profile.Family, isOuter, "static");
            return ringMode is null ? null : new ChannelEffect(ringMode, ring.Speed, ring.Direction, ring.Brightness, ring.Colors);
        }
        ChannelEffect effect;
        if (own is null)
        {
            effect = new ChannelEffect(hubMode, ls.Speed, ls.Direction, ls.Brightness, ls.Colors);
        }
        else
        {
            var mode = LianLiLightingModes.Find(profile.Family, own.Whole.Mode);
            if (mode is null || mode == LianLiLightingModes.Custom) mode = LianLiLightingModes.Find(profile.Family, "static");
            if (mode is null) return null;
            effect = new ChannelEffect(mode, own.Whole.Speed, own.Whole.Direction, own.Whole.Brightness, own.Whole.Colors);
        }
        if (effect.Mode.WholeFan && profile.ChannelsPerPort == 2 && (ch & 1) == 1) return null;
        return effect;
    }

    private static void Put(byte[] buf, int index, byte r, byte g, byte b)
    {
        var off = index * 3;
        if (off + 2 >= buf.Length) return;
        buf[off] = r;
        buf[off + 1] = g;
        buf[off + 2] = b;
    }

    private static (byte r, byte g, byte b) ParseHexColor(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length < 6)
        {
            return (0, 0, 0);
        }
        if (!byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, null, out var r)) { r = 0; }
        if (!byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, null, out var g)) { g = 0; }
        if (!byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, null, out var b)) { b = 0; }
        return (r, g, b);
    }

    private static int ComputeFirmwareSig(
        LianLiLightingSettings ls,
        bool merged,
        MasterLevel globalBrightness,
        List<ComposedDevice> composed,
        in LianLiFanProfile profile,
        IReadOnlyList<string> disabled,
        IReadOnlyList<string> uncontrolled,
        List<IReadOnlyList<ResolvedZone>> zonesByDevice,
        Dictionary<string, LightingDevicePreference> prefs)
    {
        var hc = new HashCode();
        hc.Add(ls.Mode);
        hc.Add(ls.Speed);
        hc.Add(ls.Direction);
        hc.Add(ls.Brightness);
        hc.Add(merged);
        foreach (var c in ls.Colors)
        {
            hc.Add(c);
        }
        foreach (var p in LianLiProtocol.ValidMergeOrder(ls.MergeOrder))
        {
            hc.Add(p);
        }
        var mode = LianLiLightingModes.Find(profile.Family, ls.Mode) ?? LianLiLightingModes.Find(profile.Family, "static");
        for (var i = 0; i < composed.Count; i++)
        {
            var device = composed[i];
            var skipped = ZoneResolution.IsFullyUncontrolled(zonesByDevice[i], uncontrolled);
            hc.Add(skipped);
            if (skipped)
            {
                continue;
            }
            hc.Add(NumFansForDevice(device, profile));
            hc.Add(DeviceBrightnessByte(device, ls.Brightness, globalBrightness, disabled));
            for (var seg = 0; seg < device.SegmentChannels.Count; seg++)
            {
                hc.Add(OrderForSegment(prefs, zonesByDevice[i], seg));
                foreach (var ch in device.SegmentChannels[seg])
                {
                    hc.Add(ch);
                    // A merged commit plays the hub's look only, so port and ring looks do not restart it.
                    if (merged || mode is null || EffectFor(ls, mode, profile, ch) is not { } effect)
                    {
                        hc.Add(-1);
                        continue;
                    }
                    hc.Add(effect.Mode.EffectByte);
                    hc.Add(effect.Mode.Key);
                    hc.Add(effect.Speed);
                    hc.Add(effect.Direction);
                    hc.Add(DeviceBrightnessByte(device, effect.Brightness, globalBrightness, disabled));
                    foreach (var c in effect.Colors)
                    {
                        hc.Add(c);
                    }
                }
            }
        }
        return hc.ToHashCode();
    }
}
