using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
#if WINDOWS
using System.Runtime.InteropServices;
#endif
using System.Threading;
using Nexus.Service.Diagnostics;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Monitoring.Events;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;

namespace Nexus.Service.Cooling;

/// <summary>What <see cref="CurveEngine"/> applies at its final per-channel write this tick.</summary>
public sealed class GuardPlan
{
    public ThermalGuardOutput Output { get; init; }
    /// <summary>CPU-side channels the guard may write: Nexus-driven, controlled, unlocked, not GPU.</summary>
    public HashSet<string> Eligible { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Channels on hardware control (no curve, no manual duty) that Nexus can still drive: the guard raises them too.</summary>
    public HashSet<string> Hardware { get; init; } = new(StringComparer.Ordinal);
    /// <summary>GPU fans handed back to the driver: no writes.</summary>
    public HashSet<string> GpuBlocked { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> GpuForced { get; init; } = new(StringComparer.Ordinal);
    public List<string> GpuRelease { get; init; } = new();
    public List<string> GpuResume { get; init; } = new();
    /// <summary>Manual duties to persist before the engine releases the GPU fans.</summary>
    public Dictionary<string, int> GpuBackup { get; init; } = new(StringComparer.Ordinal);

    public static readonly GuardPlan None = new() { Output = new ThermalGuardOutput(ThermalGuardStates.Off, 0, false, false, false, false, null) };

    public bool Overrides => Output.FloorDuty > 0 || GpuBlocked.Count > 0 || GpuForced.Count > 0;

    /// <summary>Final duty for a channel, or null when the guard forbids writing it.</summary>
    public int? Apply(string channelId, int duty)
    {
        if (GpuBlocked.Contains(channelId))
        {
            return null;
        }
        if (GpuForced.Contains(channelId))
        {
            return 100;
        }
        if (!Eligible.Contains(channelId))
        {
            return duty;
        }
        if (Output.FloorDuty > duty)
        {
            _floorRaised = true;
        }
        return Math.Max(duty, Output.FloorDuty);
    }

    private volatile bool _floorRaised;

    /// <summary>True once the floor beat a guarded channel's own duty.</summary>
    public bool FloorRaised => _floorRaised;
}

/// <summary>
/// Runtime side of the CPU thermal guard: gathers inputs, runs the pure state
/// machines, and owns the side effects of a trip (persisted record, broadcast,
/// alert, timeline event, auto-heal). Writing fans stays with CurveEngine.
/// </summary>
public sealed class ThermalGuardController
{
    private const long CpuInfoRefreshMs = 5000;
    private const long WatchdogHotStallMs = 10_000;
    /// <summary>The longest the curve engine can go without completing a tick before the watchdog calls it stalled.</summary>
    public const long EngineStallLimitMs = WatchdogHotStallMs;
    // A cool stall is left alone until the last temperature reading is too old to trust.
    private const long WatchdogStaleStallMs = 2 * 60_000;
    // Stalls this many times within the window mean the engine cannot be trusted with the fans.
    private const int WatchdogLatchFires = 3;
    private const long WatchdogLatchWindowMs = 10 * 60_000;
    // A latched engine that ticks this long without a gap a hot stall would fire on takes the fans back,
    // once per run: a second latch holds until a restart or a guard toggle.
    internal const long WatchdogResumeMs = 5 * 60_000;
    private const long CpuLimitRefreshMs = 60_000;
    private const long TachZeroSustainMs = 60_000;
    private const int TachConsecutiveTicks = 3;
    private const int TachMaxRpm = 10_000;
    private const long WatchdogPollMs = 2000;
    private const long TripAlertCooldownMs = 30 * 60_000;

    private readonly IFanControlProvider _fans;
    private readonly IConfigStore _store;
    private readonly MultiplexHub? _hub;
    private readonly ISensorProvider? _sensors;
    private readonly IMonitoringEventStore? _events;
    private readonly DiagnosticsAlertService? _alerts;
    private readonly Func<long> _utcNowMs;

    private readonly object _gate = new();
    private readonly ThermalGuard _cpu;
    private readonly Dictionary<string, GpuThermalGuard> _gpus = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Name, double? Temp, double? Limit, string? Source)> _gpuInfo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RpmTrack> _rpm = new(StringComparer.Ordinal);
    // True while the guard drives fans and one of them has a tach that stays at zero (or writes are not landing).
    private bool _fansNotResponding;
    private static readonly HashSet<string> EmptyIds = new(StringComparer.Ordinal);
    // When the guard started raising fans in the current spell; zero RPM counts only from then, after a spin-up grace.
    private long? _activeSinceMs;
    private readonly Dictionary<string, long> _lastTripAlertMs = new(StringComparer.Ordinal);
    private readonly ThermalGuardThresholds _thresholds;

    private string _publicState = ThermalGuardStates.Inactive;
    // Reported-state only: gates read _publicState, which follows the ramp.
    private const int FloorReportDebounceTicks = 3;
    private GuardPlan? _tickPlan;
    private bool _floorApplied;
    private int _floorStreak;
    private long? _floorReportedSinceMs;
    private double? _guardTemp;
    // What was detected, and the effective limit (the user's override applied when allowed).
    private ThermalLimit _detected = new(ThermalLimits.GenericDefaultC, ThermalLimitSources.Default);
    private ThermalLimit _limit = new(ThermalLimits.GenericDefaultC, ThermalLimitSources.Default);
    private double? _loggedOverrideC;
    // The user's limit, read under _gate. Written by SetConfig and loaded at construction.
    private double? _overrideC;
    private bool _detectionResolved;
    // The fans and sensors the last tick saw, for the hazard list in GetState; null until a tick evaluates a non-idle config.
    private (IReadOnlyList<FanChannel> Channels, IReadOnlyList<TemperatureSource> Sources)? _lastSeen;
    private long? _sinceUtcMs;
    private long? _cpuInfoAtMs;
    private double? _cpuLoad;
    private long _lastTickMs;
    private readonly List<long> _watchdogFires = new();
    private bool _watchdogLatched;
    private long _steadySinceMs;
    private bool _watchdogResumed;
    private long? _lastLatchAlertMs;
    private Func<string>? _engineStep;
    private string _cpuModel = "";
    private long? _cpuLimitAtMs;
    private bool _cpuInfoFailureLogged;
    private bool _syncFailureLogged;
    private string _loggedLimitKey = "";
    private bool _watchdogArmed;
    private bool _watchdogFired;
    private bool _watchdogPending;
    private bool _restoreHandback;
    // Mirrors the Cooling feature switch for the watchdog thread, which must not wait on the settings lock.
    private volatile bool _coolingEnabled = true;
    private readonly object _coolingFlagLock = new();
    private Timer? _watchdog;
    // Cooling mode targets: the channels a trip drives to full speed (Nexus-driven plus hardware-control
    // ones), refreshed by every evaluation and swapped whole. The watchdog thread cannot ask the stalled
    // engine, so it drives this last known set.
    private string[] _coolingIds = Array.Empty<string>();
    private HashSet<string> _coolingHardware = new(StringComparer.Ordinal);
    // Channels already driven in the current cooling spell, so the poll while latched writes only newcomers.
    private readonly HashSet<string> _coolingAsserted = new(StringComparer.Ordinal);
    // Hardware-control channels the watchdog drove: handed back to hardware once the engine resumes.
    private readonly HashSet<string> _watchdogHardware = new(StringComparer.Ordinal);

    public ThermalGuardController(
        IFanControlProvider fans,
        IConfigStore store,
        MultiplexHub? hub = null,
        ISensorProvider? sensors = null,
        IMonitoringEventStore? events = null,
        DiagnosticsAlertService? alerts = null,
        Func<long>? utcNowMs = null,
        ThermalGuardThresholds? thresholds = null)
    {
        _fans = fans;
        _store = store;
        _hub = hub;
        _sensors = sensors;
        _events = events;
        _alerts = alerts;
        _utcNowMs = utcNowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _thresholds = thresholds ?? ThermalGuardThresholds.Default;
        _cpu = new ThermalGuard(_thresholds);
        _overrideC = store.Load().Cooling.ThermalGuardLimitOverrideC;
        _detectionResolved = sensors is null;
        _coolingEnabled = store.Load().Features.Cooling;
        store.OnChanged += () =>
        {
            lock (_coolingFlagLock) { _coolingEnabled = _store.Load().Features.Cooling; }
        };
        // A trip record still open at construction belongs to a previous run that never closed it.
        CloseOpenTrip();
    }

    private sealed class RpmTrack
    {
        public int Best;
        public int Streak;
        public int StreakMin;
        public long? ZeroSinceMs;
        /// <summary>The tach has read above zero at least once, so a zero later is a stop and not a missing tach.</summary>
        public bool SeenRpm;
    }

    /// <summary>Monotonic millisecond clock for the watchdog; tests substitute it.</summary>
    internal Func<long> MonotonicMs { get; set; } = AwakeMs;

    // Must stop while the machine sleeps, or a resume reads as a stall; TickCount64 does not on Windows.
    internal static long AwakeMs()
    {
#if WINDOWS
        ThermalGuardNativeMethods.QueryUnbiasedInterruptTime(out var hundredNs);
        return (long)(hundredNs / 10_000);
#else
        return (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
#endif
    }

    // ── Engine hooks ──

    /// <param name="engineStep">What the engine's tick is doing, named in the stall log.</param>
    public void StartWatchdog(Func<string>? engineStep = null)
    {
        lock (_gate)
        {
            _lastTickMs = MonotonicMs();
            _engineStep = engineStep;
        }
        _watchdog ??= new Timer(_ => WatchdogCheck(MonotonicMs()), null, WatchdogPollMs, WatchdogPollMs);
    }

    public void StopWatchdog()
    {
        _watchdog?.Dispose();
        _watchdog = null;
    }

    /// <summary>End of tick: debounces whether the floor beat a written duty.</summary>
    public void CommitFloorApplied()
    {
        var flipped = false;
        lock (_gate)
        {
            var raised = _tickPlan?.FloorRaised ?? false;
            _tickPlan = null;
            if (_publicState != ThermalGuardStates.Floor || raised == _floorApplied)
            {
                _floorStreak = 0;
            }
            else if (++_floorStreak >= FloorReportDebounceTicks)
            {
                _floorApplied = raised;
                _floorStreak = 0;
                _floorReportedSinceMs = _utcNowMs();
                flipped = true;
            }
        }
        if (flipped && _hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
    }

    /// <summary>False while the sensor walk is running past its normal duration or has wedged; readers then get cached values, so a tick completing says nothing about the data.</summary>
    internal Func<bool> ReadingsFresh { get; set; } = () => LhmWalkWatch.Shared.IsFresh;

    /// <summary>Walks begun so far; a resume records it to tell a walk that started afterwards from one already in flight.</summary>
    internal Func<long> WalkBeginSeq { get; set; } = () => LhmWalkWatch.Shared.BeginSeq;

    /// <summary>Sequence number of the newest completed walk.</summary>
    internal Func<long> WalkCompletedSeq { get; set; } = () => LhmWalkWatch.Shared.CompletedSeq;

    public void TickCompleted()
    {
        // Not counted as a tick: the watchdog measures how long the temperatures have gone unrefreshed.
        if (!ReadingsFresh())
        {
            return;
        }
        var resumed = false;
        lock (_gate)
        {
            var now = MonotonicMs();
            if (_watchdogLatched && !_watchdogResumed)
            {
                if (now - _lastTickMs >= WatchdogHotStallMs)
                {
                    _steadySinceMs = now;
                }
                else if (now - _steadySinceMs >= WatchdogResumeMs)
                {
                    _watchdogLatched = false;
                    _watchdogResumed = true;
                    _watchdogFires.Clear();
                    _coolingAsserted.Clear();
                    // The engine forgets what it wrote, so the next tick re-drives every fan.
                    _watchdogPending = true;
                    resumed = true;
                }
            }
            _lastTickMs = now;
            _watchdogFired = false;
        }
        if (resumed)
        {
            Console.Error.WriteLine("[thermal-guard] curve engine steady again: cooling mode ends and Nexus fan curves resume");
            if (_hub is not null)
            {
                PanelTopics.BroadcastCooling(_hub);
            }
        }
    }

    internal void WatchdogCheck(long nowMs)
    {
        var latchedNow = false;
        var resumes = false;
        var alert = false;
        var holdLatched = false;
        long stalled;
        Func<string>? engineStep;
        lock (_gate)
        {
            if (!_watchdogArmed)
            {
                return;
            }
            if (_watchdogLatched)
            {
                // Latched: cooling mode stays asserted for channels that appeared since.
                holdLatched = true;
            }
            else if (_watchdogFired)
            {
                return;
            }
        }
        if (holdLatched)
        {
            DriveCoolingMode(requireLatch: true);
            return;
        }
        lock (_gate)
        {
            if (!_watchdogArmed || _watchdogFired || _watchdogLatched)
            {
                return;
            }
            stalled = nowMs - _lastTickMs;
            var hot = _guardTemp is { } temp && temp >= _limit.LimitC - _thresholds.FloorStartBelowLimitC;
            if (stalled < (hot ? WatchdogHotStallMs : WatchdogStaleStallMs))
            {
                return;
            }
            _watchdogFired = true;
            _watchdogFires.Add(nowMs);
            _watchdogFires.RemoveAll(t => nowMs - t > WatchdogLatchWindowMs);
            if (_watchdogFires.Count >= WatchdogLatchFires)
            {
                // Repeated stalls: the engine cannot be trusted with the fans, so cooling mode holds them at full speed.
                _watchdogLatched = true;
                _steadySinceMs = nowMs;
                latchedNow = true;
                resumes = !_watchdogResumed;
                // A latch that resumes and recurs alerts at most once per cooldown; the banner shows every latch.
                alert = _lastLatchAlertMs is not { } last || nowMs - last >= TripAlertCooldownMs;
                if (alert)
                {
                    _lastLatchAlertMs = nowMs;
                }
            }
            engineStep = _engineStep;
            _coolingAsserted.Clear();
        }
        string step;
        try { step = engineStep?.Invoke() ?? "unknown"; }
        catch { step = "unknown"; }
        Console.Error.WriteLine($"[thermal-guard] curve engine stalled for {stalled / 1000} s at: {step}; entering cooling mode: fans driven to full speed");
        DriveCoolingMode(requireLatch: false);
        HandledEvents.Record(HandledEventKinds.FansWatchdog, "Fans forced to full speed after an engine stall");
        // Only now may the engine re-drive: it can never run ahead of a cooling-mode write still in flight.
        lock (_gate) { _watchdogPending = true; }
        if (latchedNow)
        {
            Console.Error.WriteLine(resumes
                ? $"[thermal-guard] repeated engine stalls: cooling mode held at full speed until the engine runs steadily for {WatchdogResumeMs / 60_000} min, a restart or a guard toggle"
                : "[thermal-guard] repeated engine stalls again: cooling mode held at full speed until restart or a guard toggle");
            if (alert)
            {
                Raise(ThermalGuardNotices.LatchedTitle, ThermalGuardNotices.LatchedText);
            }
            if (_hub is not null)
            {
                PanelTopics.BroadcastCooling(_hub);
            }
        }
    }

    /// <summary>True while the watchdog has declared the curve engine stalled or latched.</summary>
    public bool EngineStalled
    {
        get
        {
            lock (_gate)
            {
                return _watchdogFired || _watchdogLatched;
            }
        }
    }

    /// <summary>
    /// True while the watchdog's cooling mode (a stalled engine, or a latch) is driving this channel to full
    /// speed. GPU fans are never in it: watchdog cooling mode does not drive them.
    /// </summary>
    public bool CoolingModeHolds(string channelId)
    {
        lock (_gate)
        {
            return _watchdogArmed && (_watchdogLatched || _watchdogFired) && _coolingIds.Contains(channelId);
        }
    }

    /// <summary>Drives every cooling-mode channel not yet driven this spell to full speed, the way a trip does. Never hands a fan to hardware control.</summary>
    internal void DriveCoolingMode(bool requireLatch)
    {
        if (!_coolingEnabled)
        {
            return;
        }
        string[] ids;
        lock (_gate)
        {
            // The poll chose to hold in an earlier lock; a toggle or a resume since then ended cooling mode.
            if (requireLatch && !(_watchdogArmed && _watchdogLatched))
            {
                return;
            }
            ids = _coolingIds.Where(id => _coolingAsserted.Add(id)).ToArray();
        }
        if (ids.Length == 0)
        {
            return;
        }
        try { _fans.DriveFansToFull(ids); }
        catch (Exception ex) { Console.Error.WriteLine($"[thermal-guard] cooling-mode write failed: {ex.Message}"); }
        lock (_gate)
        {
            // Recorded only after the write. The engine hands the channels back on its own thread, and a
            // write that landed after a restore or resume still gets the engine's full rewrite.
            foreach (var id in ids)
            {
                if (_coolingHardware.Contains(id))
                {
                    _watchdogHardware.Add(id);
                }
            }
            _watchdogPending = true;
        }
    }

    /// <summary>
    /// One atomic read of what the watchdog and a user restore left for the engine: whether to rewrite every duty,
    /// whether a trip was ended by the user (the engine hands back the channels the guard drove), and the
    /// hardware channels the watchdog drove (empty while latched).
    /// </summary>
    public (bool Rewrite, bool RestoredTrip, IReadOnlyList<string> WatchdogHardware) ConsumeWatchdogOutcome()
    {
        lock (_gate)
        {
            var rewrite = _watchdogPending;
            _watchdogPending = false;
            var restored = _restoreHandback;
            _restoreHandback = false;
            IReadOnlyList<string> hardware = Array.Empty<string>();
            if (rewrite && !_watchdogLatched && _watchdogHardware.Count > 0)
            {
                hardware = _watchdogHardware.ToArray();
                _watchdogHardware.Clear();
            }
            return (rewrite, restored, hardware);
        }
    }

    /// <summary>Hardware-control channels the watchdog drove, once the engine owns the fans again; empty while latched.</summary>
    public IReadOnlyList<string> TakeWatchdogHardware()
    {
        lock (_gate)
        {
            if (_watchdogLatched || _watchdogHardware.Count == 0)
            {
                return Array.Empty<string>();
            }
            var ids = _watchdogHardware.ToArray();
            _watchdogHardware.Clear();
            return ids;
        }
    }

    /// <summary>True once after the watchdog drove cooling mode: the next tick forgets what it wrote so every duty is written again, unchanged ones included.</summary>
    public bool ConsumeWatchdogRelease()
    {
        lock (_gate)
        {
            var pending = _watchdogPending;
            _watchdogPending = false;
            return pending;
        }
    }

    /// <summary>True while a latch will clear itself after steady ticks; false once this run has used its one resume.</summary>
    public bool WatchdogResumes
    {
        get
        {
            lock (_gate) { return !_watchdogResumed; }
        }
    }

    /// <summary>True after repeated engine stalls: cooling mode holds the fans at full speed and no curve is written until the latch clears. The guard still evaluates and reports.</summary>
    public bool WatchdogLatched
    {
        get
        {
            lock (_gate) { return _watchdogLatched; }
        }
    }

    /// <summary>Called by the engine on a tick where the Cooling feature is off.</summary>
    public void NotifyCoolingOff()
    {
        lock (_gate) { _lastSeen = null; }
        Stand(ThermalGuardStates.Inactive);
    }

    /// <summary>Called by the engine on a tick with nothing configured to drive.</summary>
    public void NotifyIdle()
    {
        lock (_gate) { _lastSeen = null; }
        Stand(ThermalGuardStates.Inactive);
    }

    /// <summary>
    /// Idle-config wake check: true while the guard is acting or the CPU is within the band where
    /// it can start (the floor ramp and the cooling-loss gate both begin below the limit).
    /// </summary>
    public bool IdleNeedsGuard(IReadOnlyList<TemperatureSource> sources)
    {
        lock (_gate)
        {
            if (_publicState is ThermalGuardStates.Floor or ThermalGuardStates.Tripped or ThermalGuardStates.Escalated)
            {
                return true;
            }
            var temp = ThermalLimits.MaxPlausible(
                sources.Where(s => s.Category == "CPU" && s.DeviceId is null && !ThermalLimits.IsDistanceToTjMax(s.Name))
                    .Select(s => (double)s.Value));
            var band = Math.Max(_thresholds.FloorStartBelowLimitC, _thresholds.CoolingLossGateBelowLimitC);
            return temp is { } t && t >= _limit.LimitC - band;
        }
    }

    // The guard stops acting: reset the machine, publish the state, and close any open trip record.
    private void Stand(string state)
    {
        lock (_gate)
        {
            _watchdogArmed = false;
            // Leaving a latch means the fans were released: the next tick must write everything again.
            _watchdogPending |= _watchdogLatched;
            _watchdogLatched = false;
            _watchdogResumed = false;
            _watchdogFires.Clear();
            _coolingAsserted.Clear();
            _cpu.Reset();
            _guardTemp = null;
            _fansNotResponding = false;
            _activeSinceMs = null;
            SetPublicState(state, null);
        }
        CloseOpenTrip();
    }

    private void CloseOpenTrip()
    {
        if (_store.Load().Cooling.LastThermalTrip is not { EndedAtUtcMs: null })
        {
            return;
        }
        var now = _utcNowMs();
        _store.Update(s =>
        {
            if (s.Cooling.LastThermalTrip is { EndedAtUtcMs: null } trip)
            {
                trip.EndedAtUtcMs = now;
            }
        });
    }

    public GuardPlan Evaluate(
        long nowMs,
        NexusSettings settings,
        IReadOnlyList<CurveDocument> curves,
        IReadOnlyDictionary<string, int> manual,
        IReadOnlyList<FanChannel> channels,
        IReadOnlyList<TemperatureSource> sources)
    {
        var cooling = settings.Cooling;
        lock (_gate) { _lastSeen = (channels, sources); }
        try
        {
            SyncGuardCurve(sources, broadcast: true);
        }
        catch (Exception ex)
        {
            // The curve sync must never cost the tick its guard.
            if (!_syncFailureLogged)
            {
                _syncFailureLogged = true;
                Console.Error.WriteLine($"[thermal-guard] guard curve sync failed: {ex.Message}");
            }
        }
        if (!cooling.ThermalGuardEnabled)
        {
            lock (_gate)
            {
                _gpus.Clear();
                _gpuInfo.Clear();
            }
            Stand(ThermalGuardStates.Off);
            var backup = CoolingSnapshots.GpuManualBackup(cooling);
            return backup.Count > 0
                ? new GuardPlan { Output = GuardPlan.None.Output, GpuResume = backup.Keys.ToList() }
                : GuardPlan.None;
        }


        var guardTemp = ThermalLimits.MaxPlausible(
            sources.Where(s => s.Category == "CPU" && s.DeviceId is null && !ThermalLimits.IsDistanceToTjMax(s.Name))
                .Select(s => (double)s.Value));
        var nexusDriven = NexusDrivenIds(curves, manual);
        var roles = CoolingSnapshots.FanRoles(cooling);
        var uncontrolled = CoolingSnapshots.Uncontrolled(cooling);

        // Pumps run at a steady speed by design; only fans say whether air is moving.
        double? maxCpuDuty = null;
        foreach (var ch in channels)
        {
            if (ch.Kind != FanKinds.Pump && CoolingConfigLint.IsCpuCooling(ch, roles))
            {
                maxCpuDuty = Math.Max(maxCpuDuty ?? 0, ch.DutyPercent);
            }
        }

        var eligible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in channels)
        {
            if (nexusDriven.Contains(ch.Id) && IsGuardWritable(ch, uncontrolled))
            {
                eligible.Add(ch.Id);
            }
        }
        var hardware = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in channels)
        {
            if (!nexusDriven.Contains(ch.Id) && IsGuardWritable(ch, uncontrolled)
                && !ch.ReadOnly && ch.Kind != FanKinds.Pump && ch.ControlBlocked is null
                && ch.Classification != "Unresponsive" && _fans.ReleaseRestoresHardwareControl(ch.Id))
            {
                hardware.Add(ch.Id);
            }
        }
        var writesNotLanding = WritesNotLanding(nowMs, channels, eligible);

        ThermalGuardOutput output;
        var plan = new GuardPlan();
        lock (_gate)
        {
            _watchdogArmed = true;
            _guardTemp = guardTemp;
            _coolingIds = eligible.Concat(hardware).ToArray();
            _coolingAsserted.IntersectWith(_coolingIds);
            _coolingHardware = hardware;
            output = _cpu.Step(nowMs, guardTemp, _limit.LimitC, _cpuLoad, maxCpuDuty, writesNotLanding);
            SetPublicState(output.State, output.TripStarted ? _utcNowMs() : null);
            plan = BuildGpuPlan(nowMs, cooling, uncontrolled, manual, channels, sources, nexusDriven, output, eligible, hardware);
            _tickPlan = plan;
            var driving = output.FloorDuty > 0;
            _activeSinceMs = driving ? _activeSinceMs ?? nowMs : null;
            _fansNotResponding = driving
                && (writesNotLanding || AnyDrivenFanSilent(nowMs, channels, eligible,
                    output.State is ThermalGuardStates.Tripped or ThermalGuardStates.Escalated ? hardware : EmptyIds));
        }

        if (plan.GpuBackup.Count > 0)
        {
            var persist = plan.GpuBackup.ToList();
            _store.Update(st =>
            {
                foreach (var kv in persist)
                {
                    st.Cooling.GpuManualBackup[kv.Key] = kv.Value;
                }
            });
        }
        HandleTransitions(output, settings);
        return plan;
    }

    /// <summary>
    /// True when at least one guarded fan (pumps excluded: they run steady by design) has a
    /// known best RPM and every such fan reads far below it. A zero reading counts only once
    /// it has lasted a sustained spell, so a tach that flaps to zero is not evidence; a fan
    /// with no known best says nothing about whether writes land. The best is trusted only
    /// after consecutive ticks, so a single spike never sets it.
    /// </summary>
    private bool WritesNotLanding(long nowMs, IReadOnlyList<FanChannel> channels, HashSet<string> eligible)
    {
        var qualifying = 0;
        var allLow = true;
        lock (_gate)
        {
            foreach (var ch in channels)
            {
                if (!_rpm.TryGetValue(ch.Id, out var track))
                {
                    _rpm[ch.Id] = track = new RpmTrack();
                }
                ObserveRpm(track, ch.Rpm, nowMs);
                if (!eligible.Contains(ch.Id) || ch.Kind == FanKinds.Pump)
                {
                    continue;
                }
                var best = ch.MaxRpm is > 0 ? Math.Min(ch.MaxRpm.Value, TachMaxRpm) : track.Best;
                if (best <= 0)
                {
                    continue;
                }
                qualifying++;
                var low = ch.Rpm <= 0
                    ? track.ZeroSinceMs is { } since && nowMs - since >= TachZeroSustainMs
                    : ch.Rpm < best * _thresholds.EscalateRpmFraction;
                if (!low)
                {
                    allLow = false;
                }
            }
        }
        return qualifying > 0 && allLow;
    }

    // A driven fan with a tach that has read zero for a sustained spell is not running, whatever was commanded.
    private bool AnyDrivenFanSilent(long nowMs, IReadOnlyList<FanChannel> channels, HashSet<string> eligible, HashSet<string> hardware)
    {
        foreach (var ch in channels)
        {
            if (ch.RpmUnavailable || ch.Kind == FanKinds.Pump || (!eligible.Contains(ch.Id) && !hardware.Contains(ch.Id)))
            {
                continue;
            }
            if (_rpm.TryGetValue(ch.Id, out var track) && track.SeenRpm && ch.Rpm <= 0
                && track.ZeroSinceMs is { } since
                && nowMs - Math.Max(since, _activeSinceMs ?? nowMs) >= TachZeroSustainMs)
            {
                return true;
            }
        }
        return false;
    }

    private static void ObserveRpm(RpmTrack track, int rpm, long nowMs)
    {
        if (rpm <= 0)
        {
            track.ZeroSinceMs ??= nowMs;
            track.Streak = 0;
            return;
        }
        track.SeenRpm = true;
        track.ZeroSinceMs = null;
        if (rpm > TachMaxRpm || rpm <= track.Best)
        {
            track.Streak = 0;
            return;
        }
        track.StreakMin = track.Streak == 0 ? rpm : Math.Min(track.StreakMin, rpm);
        track.Streak++;
        if (track.Streak >= TachConsecutiveTicks)
        {
            track.Best = track.StreakMin;
            track.Streak = 0;
        }
    }

    // CPU-side writable: Nexus drives it and it is controlled. A preset lock does not matter
    // here (it only exempts a channel from preset applies); a GPU fan has its own guard.
    private static bool IsGuardWritable(FanChannel ch, HashSet<string> uncontrolled) =>
        !ch.IsGpu && !uncontrolled.Contains(ch.Id);

    private static HashSet<string> NexusDrivenIds(IReadOnlyList<CurveDocument> curves, IReadOnlyDictionary<string, int> manual)
    {
        var ids = new HashSet<string>(manual.Keys, StringComparer.Ordinal);
        foreach (var curve in curves)
        {
            ids.UnionWith(CoolingSnapshots.OutputIds(curve));
        }
        return ids;
    }

    private GuardPlan BuildGpuPlan(
        long nowMs,
        CoolingSettings cooling,
        HashSet<string> uncontrolled,
        IReadOnlyDictionary<string, int> manual,
        IReadOnlyList<FanChannel> channels,
        IReadOnlyList<TemperatureSource> sources,
        HashSet<string> nexusDriven,
        ThermalGuardOutput output,
        HashSet<string> eligible,
        HashSet<string> hardware)
    {
        var plan = new GuardPlan { Output = output, Eligible = eligible, Hardware = hardware };
        var backup = CoolingSnapshots.GpuManualBackup(cooling);
        _gpuInfo.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in channels.Where(c => c.IsGpu && c.DeviceId is not null).GroupBy(c => c.DeviceId!))
        {
            var deviceId = group.Key;
            var name = group.First().DeviceName ?? deviceId;
            var limit = GpuLimit(deviceId);
            var coreTemp = GpuCoreTemp(sources, deviceId);
            _gpuInfo[deviceId] = (name, coreTemp, limit, limit is null ? null : ThermalLimitSources.Hardware);
            seen.Add(deviceId);
            var guarded = group
                .Where(c => (nexusDriven.Contains(c.Id) || backup.ContainsKey(c.Id)) && !uncontrolled.Contains(c.Id))
                .Select(c => c.Id)
                .ToList();
            if (guarded.Count == 0)
            {
                continue;
            }
            if (limit is null)
            {
                // No threshold to defend: never strand a manual duty the guard backed up.
                _gpus.Remove(deviceId);
                plan.GpuResume.AddRange(guarded.Where(backup.ContainsKey));
                continue;
            }
            if (coreTemp is null)
            {
                // A missing reading never returns a handed-back fan to its curve.
                if (_gpus.TryGetValue(deviceId, out var held))
                {
                    if (held.State == GpuGuardStates.HandedBack)
                    {
                        plan.GpuBlocked.UnionWith(guarded);
                    }
                    else if (held.State == GpuGuardStates.Forced)
                    {
                        plan.GpuForced.UnionWith(guarded);
                    }
                }
                continue;
            }
            if (!_gpus.TryGetValue(deviceId, out var g))
            {
                _gpus[deviceId] = g = new GpuThermalGuard();
            }
            var (state, handBack, resumed) = g.Step(nowMs, coreTemp.Value, limit.Value);
            if (handBack)
            {
                plan.GpuRelease.AddRange(guarded);
                foreach (var id in guarded)
                {
                    if (manual.TryGetValue(id, out var duty))
                    {
                        plan.GpuBackup[id] = duty;
                    }
                }
                Console.Error.WriteLine($"[thermal-guard] GPU {name} at {coreTemp:0.#} C near its {limit} C slowdown threshold: fan handed back to the driver");
                HandledEvents.Record(HandledEventKinds.GpuFanHandoff, "GPU fan handed to the driver", name);
            }
            // A backup with a guard that is Normal is a handback a previous run never finished.
            if (resumed || (state == GpuGuardStates.Normal && !handBack && guarded.Any(backup.ContainsKey)))
            {
                plan.GpuResume.AddRange(guarded);
                Console.Error.WriteLine($"[thermal-guard] GPU {name} cooled down: Nexus fan control resumed");
            }
            if (state == GpuGuardStates.HandedBack)
            {
                plan.GpuBlocked.UnionWith(guarded);
            }
            else if (state == GpuGuardStates.Forced)
            {
                plan.GpuForced.UnionWith(guarded);
            }
        }
        foreach (var stale in _gpus.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _gpus.Remove(stale);
        }
        return plan;
    }

    // NVIDIA only: other vendors self-protect.
    private double? GpuLimit(string deviceId) =>
        GpuSlowdownIndex(deviceId, id => _sensors?.GetNvidiaAdapterIndex(id)) is { } index ? GpuSlowdownThreshold.Get(deviceId, index) : null;

    // LHM ids ask the sensor provider for the GPU's live NVAPI index, which a rescan can move off the
    // id's own number; the threshold read assumes NVML enumerates in the same order. Linux "nvidia:N"
    // ids carry the NVML index itself.
    internal static int? GpuSlowdownIndex(string deviceId, Func<string, int?> nvidiaAdapterIndex)
    {
        if (deviceId.StartsWith("/gpu-nvidia/", StringComparison.Ordinal))
        {
            return nvidiaAdapterIndex(deviceId);
        }
        if (!deviceId.StartsWith("nvidia:", StringComparison.Ordinal))
        {
            return null;
        }
        var digits = new string(deviceId.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return digits.Length > 0 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;
    }

    /// <summary>
    /// That GPU's own core temperature, never the hot spot, memory junction or another GPU's
    /// sensor: the slowdown threshold is a core-temperature threshold.
    /// </summary>
    internal static double? GpuCoreTemp(IReadOnlyList<TemperatureSource> sources, string deviceId)
    {
        if (deviceId.StartsWith("nvidia:", StringComparison.Ordinal))
        {
            var id = "nvidia:temp:" + deviceId["nvidia:".Length..];
            return ThermalLimits.MaxPlausible(sources.Where(s => s.Id == id).Select(s => (double)s.Value));
        }
        var prefix = deviceId + "/temperature/";
        return ThermalLimits.MaxPlausible(sources
            .Where(s => s.Category == "GPU"
                && s.Id.StartsWith(prefix, StringComparison.Ordinal)
                && s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
            .Select(s => (double)s.Value));
    }

    /// <summary>The engine reports the GPU manual duties it must put back after a resume.</summary>
    public void RestoreGpuManual(IEnumerable<string> ids)
    {
        var backup = CoolingSnapshots.GpuManualBackup(_store.Load().Cooling);
        var restore = ids.Where(backup.ContainsKey).Select(id => new KeyValuePair<string, int>(id, backup[id])).ToList();
        if (restore.Count == 0)
        {
            return;
        }
        _store.Update(s =>
        {
            foreach (var kv in restore)
            {
                s.Cooling.ManualSpeeds[kv.Key] = kv.Value;
                s.Cooling.GpuManualBackup.Remove(kv.Key);
            }
        });
    }

    /// <summary>
    /// Detects the CPU limit and applies the user's override to it. Called by the engine every
    /// tick, at the cadences below, whether or not the guard is enabled.
    /// </summary>
    public void RefreshDetection(long nowMs)
    {
        RefreshCpuInfo(nowMs);
        ApplyLimitOverride();
    }

    /// <summary>The guard curve is managed: it reverts to the computed points.</summary>
    private void SyncGuardCurve(IReadOnlyList<TemperatureSource> sources, bool broadcast)
    {
        double limit;
        lock (_gate)
        {
            if (!_detectionResolved)
            {
                return;
            }
            limit = _limit.LimitC;
        }
        var stored = CoolingSnapshots.Curves(_store.Load().Cooling).FirstOrDefault(c => c.Id == CoolingConfigLint.GuardCurveId);
        var cpuInput = CoolingConfigLint.PickGuardInput(stored, sources);
        if (cpuInput is null || stored is null || CoolingConfigLint.GuardCurveMatches(stored, cpuInput, limit))
        {
            return;
        }
        _store.Update(s =>
        {
            var curve = s.Cooling.Curves.FirstOrDefault(c => c.Id == CoolingConfigLint.GuardCurveId);
            if (curve is null)
            {
                return;
            }
            // The limit is read again here so a concurrent SetConfig is never overwritten with an older one.
            double current;
            lock (_gate) { current = _limit.LimitC; }
            CoolingConfigLint.ApplyGuardCurve(curve, cpuInput, current);
        });
        if (broadcast && _hub is not null)
        {
            // After the points are written, so no client refetches the old ones.
            PanelTopics.BroadcastCooling(_hub);
        }
    }

    // Reads only what is already cached: the engine refreshes the hardware itself every tick
    // (through the temperature sources), so another refresh here would only repeat that work.
    private void RefreshCpuInfo(long nowMs)
    {
        if (_sensors is null)
        {
            return;
        }
        if (_cpuInfoAtMs is not { } infoAt || nowMs - infoAt >= CpuInfoRefreshMs)
        {
            _cpuInfoAtMs = nowMs;
            var load = TryRead(() => _sensors.GetCpuTotalLoadCached());
            lock (_gate) { _cpuLoad = load; }
        }

        // Retry quickly until the model is known, then re-resolve slowly (Intel's reported
        // limit can appear after the first sensor samples).
        var interval = _cpuModel.Length > 0 ? CpuLimitRefreshMs : CpuInfoRefreshMs;
        if (_cpuLimitAtMs is { } limitAt && nowMs - limitAt < interval)
        {
            return;
        }
        _cpuLimitAtMs = nowMs;
        var read = TryRead(() => _sensors.GetCpuModelCached());
        var model = string.IsNullOrWhiteSpace(read) ? _cpuModel : read;
        var tjMax = TryRead(() => _sensors.GetCpuTjMaxC());
        var limit = ThermalLimits.ResolveCpu(model, tjMax);
        lock (_gate)
        {
            _cpuModel = model;
            _detectionResolved = _detectionResolved || model.Length > 0;
            _detected = limit;
            if (_limit.Source != ThermalLimitSources.User)
            {
                _limit = limit;
            }
        }
        var key = $"{limit.LimitC}|{limit.Source}|{model}";
        if (key != _loggedLimitKey)
        {
            _loggedLimitKey = key;
            Console.Error.WriteLine($"[thermal-guard] CPU limit {limit.LimitC:0.#} C ({limit.Source}) for model \"{model}\"");
        }
    }

    /// <summary>The effective limit: the user's value (clamped) when one is set, whatever was detected, otherwise the detected one.</summary>
    private ThermalLimit EffectiveFor(double? overrideC) =>
        overrideC is { } o && double.IsFinite(o)
            ? new ThermalLimit(
                // Until detection resolves the detected limit is only a placeholder: keep the stored value, bounded loosely.
                _detectionResolved ? ThermalLimits.ClampUser(o, _detected.LimitC) : Math.Clamp(o, ThermalLimits.UnresolvedMinC, ThermalLimits.UserMaxC),
                ThermalLimitSources.User)
            : _detected;

    private void ApplyLimitOverride()
    {
        lock (_gate)
        {
            var effective = EffectiveFor(_overrideC);
            _limit = effective;
            var applied = effective.Source == ThermalLimitSources.User ? (double?)effective.LimitC : null;
            if (applied != _loggedOverrideC)
            {
                _loggedOverrideC = applied;
                Console.Error.WriteLine(applied is { } v
                    ? $"[thermal-guard] CPU limit override set: {v:0.#} C"
                    : $"[thermal-guard] CPU limit override cleared, using {effective.LimitC:0.#} C ({effective.Source})");
            }
        }
    }

    private T? TryRead<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex)
        {
            if (!_cpuInfoFailureLogged)
            {
                _cpuInfoFailureLogged = true;
                Console.Error.WriteLine($"[thermal-guard] CPU sensor read failed, will retry: {ex.Message}");
            }
            return default;
        }
    }

    private void SetPublicState(string state, long? startedUtcMs)
    {
        if (_publicState == state)
        {
            return;
        }
        var previous = _publicState;
        _publicState = state;
        _floorApplied = false;
        _floorStreak = 0;
        _floorReportedSinceMs = null;
        _sinceUtcMs = startedUtcMs ?? _utcNowMs();
        Console.Error.WriteLine($"[thermal-guard] {previous} -> {state} (temp {_guardTemp?.ToString("0.#", CultureInfo.InvariantCulture) ?? "n/a"} C, limit {_limit.LimitC:0.#} C {_limit.Source})");
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
    }

    // ── Trip side effects ──

    private void HandleTransitions(ThermalGuardOutput output, NexusSettings settings)
    {
        if (output.TripStarted)
        {
            var peak = _cpu.PeakC;
            var reason = output.TripReason ?? ThermalTripReasons.Limit;
            var now = _utcNowMs();
            _store.Update(s => s.Cooling.LastThermalTrip = new ThermalGuardTripRecord
            {
                AtUtcMs = now,
                PeakC = peak,
                Reason = reason,
            });
            var text = ThermalGuardNotices.TripText(peak, reason);
            if (!_lastTripAlertMs.TryGetValue(reason, out var lastAlert) || now - lastAlert >= TripAlertCooldownMs)
            {
                _lastTripAlertMs[reason] = now;
                Raise(ThermalGuardNotices.TripTitle, text);
            }
            AppendTimeline(now, "CPU thermal guard", text);
        }
        if (output.ReleaseAllNow)
        {
            _store.Update(s =>
            {
                if (s.Cooling.LastThermalTrip is { } t)
                {
                    t.Escalated = true;
                    t.PeakC = Math.Max(t.PeakC, _cpu.PeakC);
                }
            });
        }
        if (output.TripEnded)
        {
            var now = _utcNowMs();
            var peak = _cpu.PeakC;
            string? endedReason = null;
            _store.Update(s =>
            {
                if (s.Cooling.LastThermalTrip is { } t)
                {
                    t.EndedAtUtcMs = now;
                    t.PeakC = Math.Max(t.PeakC, peak);
                    endedReason = t.Reason;
                }
            });
            // Only a cooling-loss trip proves the user's curves are wrong; heal while the fans
            // are pinned so they resume already corrected. A limit trip leaves curves untouched.
            if (endedReason == ThermalTripReasons.CoolingLoss)
            {
                HealNow(automatic: true);
            }
        }
    }

    /// <summary>Where trip and heal notices go. Defaults to the diagnostics alert service; tests substitute it.</summary>
    internal Action<DiagnosticsAlertNotice>? AlertSink { get; set; }

    private void Raise(string title, string text)
    {
        try
        {
            var notice = new DiagnosticsAlertNotice(title, text, "thermalGuard");
            if (AlertSink is { } sink)
            {
                sink(notice);
            }
            else
            {
                _alerts?.Raise(notice);
            }
        }
        catch { /* a subscriber failure must not affect fan control */ }
    }

    private void AppendTimeline(long nowMs, string label, string detail)
    {
        try { _events?.Append(nowMs, "thermalGuard", label, detail, custom: false); }
        catch { /* timeline is best effort */ }
    }

    // ── Heal ──

    internal LintInput BuildLintInput(
        CoolingSettings cooling,
        IReadOnlyList<FanChannel> channels,
        IReadOnlyList<TemperatureSource> sources,
        IReadOnlyList<CurveDocument> curves,
        LintScope scope)
    {
        var names = CoolingSnapshots.FanNames(cooling);
        var named = channels
            .Select(c => new FanChannel
            {
                Id = c.Id,
                Name = names.TryGetValue(c.Id, out var custom) ? custom : c.Name,
                Kind = c.Kind,
                IsAio = c.IsAio,
                IsGpu = c.IsGpu,
                DeviceId = c.DeviceId,
            })
            .ToList();
        double limit;
        lock (_gate) { limit = _limit.LimitC; }
        return new LintInput
        {
            Curves = curves,
            Channels = named,
            Sources = sources,
            FanRoles = CoolingSnapshots.FanRoles(cooling),
            ManualSpeeds = CoolingSnapshots.ManualSpeeds(cooling),
            Uncontrolled = CoolingSnapshots.Uncontrolled(cooling),
            LimitC = limit,
            Scope = scope,
        };
    }

    public LintCurvesResponse Lint(SetCurvesBody body)
    {
        var settings = _store.Load();
        var curves = body.Curves.ConvertAll(CurveWireMapper.ToDocument);
        var input = BuildLintInput(settings.Cooling, _fans.GetFanChannels(), _fans.GetTemperatureSources(), curves, LintScope.Severe);
        var hazards = CoolingConfigLint.Analyze(input);
        return new LintCurvesResponse
        {
            Hazards = hazards.ConvertAll(ToDto),
            FixAvailable = hazards.Count > 0 && CoolingConfigLint.Heal(input, hazards) is not null,
        };
    }

    private static LintHazardDto ToDto(LintHazard h) => new()
    {
        ChannelId = h.ChannelId,
        ChannelName = h.ChannelName,
        Kind = h.Kind,
        RootId = h.RootId,
        RootName = h.RootName,
    };

    // Severe hazards in the saved config, judged on what the last tick saw: no hardware read here.
    private List<LintHazardDto> SavedConfigHazards(CoolingSettings cooling)
    {
        (IReadOnlyList<FanChannel> Channels, IReadOnlyList<TemperatureSource> Sources)? seen;
        lock (_gate) { seen = _lastSeen; }
        if (!cooling.CurveLintWarnings || seen is not { } last)
        {
            return new List<LintHazardDto>();
        }
        // The curves' outputs are still the live lists a route thread can edit, so a racing read is retried.
        return CoolingSnapshots.Retry(() => CoolingConfigLint.Analyze(
            BuildLintInput(cooling, last.Channels, last.Sources, CoolingSnapshots.Curves(cooling), LintScope.Severe))).ConvertAll(ToDto);
    }

    /// <summary>Heals the saved config. Returns the new heal state; a no-op when there is nothing to fix.</summary>
    public HealStateDto HealNow(bool automatic)
    {
        if (!_store.Load().Cooling.ThermalGuardEnabled && automatic)
        {
            return BuildHealState(_store.Load().Cooling);
        }
        // Hardware reads stay outside the store lock; the transform runs on the settings
        // the update hands over, so a concurrent curves/set cannot be overwritten.
        var channels = _fans.GetFanChannels();
        var sources = _fans.GetTemperatureSources();
        HealResult? result = null;
        _store.Update(s =>
        {
            var input = BuildLintInput(s.Cooling, channels, sources, s.Cooling.Curves, automatic ? LintScope.AfterTrip : LintScope.Severe);
            result = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input));
            if (result is null)
            {
                return;
            }
            // Only a heal that fixed a hazard is undoable and announced; migrating leftovers of
            // an earlier design is housekeeping.
            var repairing = result.Healed.Count > 0;
            if (repairing)
            {
                s.Cooling.HealSnapshot = s.Cooling.Curves.Where(c => c is not null).Select(CoolingConfigLint.CloneCurve).ToList();
            }
            s.Cooling.Curves = result.Curves;
            // The shared curve drives these channels now; a manual speed would only fight it.
            if (repairing)
            {
                s.Cooling.HealDroppedManualSpeeds = result.ManualDrops
                    .Where(s.Cooling.ManualSpeeds.ContainsKey)
                    .ToDictionary(id => id, id => s.Cooling.ManualSpeeds[id]);
            }
            foreach (var id in result.ManualDrops)
            {
                s.Cooling.ManualSpeeds.Remove(id);
            }
            if (repairing)
            {
                s.Cooling.HealedAtUtcMs = _utcNowMs();
                s.Cooling.HealedChannels = result.Healed
                    .Select(h => new HealedChannelRecord { Id = h.ChannelId, Name = h.ChannelName, Hazard = h.Kind })
                    .ToList();
            }
        });
        if (result is null)
        {
            return BuildHealState(_store.Load().Cooling);
        }
        var derived = FanProfiles.DerivePresetFromCurves(_store, _fans);
        _store.Update(s => s.Cooling.ActivePreset = derived);
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        if (result.Healed.Count == 0)
        {
            Console.Error.WriteLine("[thermal-guard] migrated leftover heal curves to the shared curve");
            return BuildHealState(_store.Load().Cooling);
        }
        Console.Error.WriteLine($"[thermal-guard] healed {result.Healed.Count} channel(s): {string.Join(", ", result.Healed.Select(h => h.ChannelId))}");
        Raise(ThermalGuardNotices.HealedTitle, ThermalGuardNotices.HealedText(result.Healed.Count));
        if (automatic)
        {
            HandledEvents.Record(HandledEventKinds.FanCurveHealed, "Fan curves auto-healed", result.Healed.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return BuildHealState(_store.Load().Cooling);
    }

    /// <summary>Accepts the last heal: drops the undo snapshot and the healed-channel list. A no-op when there is nothing to keep.</summary>
    public HealStateDto Keep()
    {
        var cooling = _store.Load().Cooling;
        if (cooling.HealSnapshot is null)
        {
            return BuildHealState(cooling);
        }
        _store.Update(s => s.Cooling.ClearHeal("kept"));
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return BuildHealState(_store.Load().Cooling);
    }

    public HealStateDto Undo()
    {
        var settings = _store.Load();
        var snapshot = settings.Cooling.HealSnapshot;
        if (snapshot is null)
        {
            return BuildHealState(settings.Cooling);
        }
        var restored = snapshot.Select(CoolingConfigLint.CloneCurve).ToList();
        var droppedManual = new Dictionary<string, int>(settings.Cooling.HealDroppedManualSpeeds);
        _store.Update(s =>
        {
            s.Cooling.Curves = restored;
            foreach (var kv in droppedManual)
            {
                s.Cooling.ManualSpeeds[kv.Key] = kv.Value;
            }
            s.Cooling.HealDroppedManualSpeeds = new Dictionary<string, int>();
            s.Cooling.HealSnapshot = null;
            s.Cooling.HealedAtUtcMs = null;
            s.Cooling.HealedChannels = new List<HealedChannelRecord>();
        });
        var derived = FanProfiles.DerivePresetFromCurves(_store, _fans);
        _store.Update(s => s.Cooling.ActivePreset = derived);
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return BuildHealState(_store.Load().Cooling);
    }

    /// <summary>
    /// Partial config update. A limit override is refused while the detected limit is still being
    /// resolved, or together with a reset, and nothing changes in either case.
    /// </summary>
    public (ThermalGuardResponse? Result, string? Error) SetConfig(SetThermalGuardConfigBody body)
    {
        if (body.LimitOverrideC is not null && body.ClearLimitOverride == true)
        {
            return (null, "Send either a limit or a reset, not both.");
        }
        if (body.LimitOverrideC is { } requested)
        {
            if (!double.IsFinite(requested))
            {
                return (null, "The limit must be a number.");
            }
            lock (_gate)
            {
                if (!_detectionResolved)
                {
                    return (null, "Still detecting the CPU limit, try again in a moment.");
                }
            }
        }

        if (body.LimitOverrideC is { } value)
        {
            double detected;
            lock (_gate) { detected = _detected.LimitC; }
            var clamped = ThermalLimits.ClampUser(value, detected);
            lock (_gate) { _overrideC = clamped; }
            _store.Update(s => s.Cooling.ThermalGuardLimitOverrideC = clamped);
        }
        else if (body.ClearLimitOverride == true)
        {
            lock (_gate) { _overrideC = null; }
            _store.Update(s => s.Cooling.ThermalGuardLimitOverrideC = null);
        }
        if (body.LimitOverrideC is not null || body.ClearLimitOverride == true)
        {
            // Effective from the next tick on; reflect it now so the response agrees, with the
            // heal curve rewritten before the broadcast below.
            ApplyLimitOverride();
            try
            {
                SyncGuardCurve(_fans.GetTemperatureSources(), broadcast: false);
            }
            catch (Exception ex)
            {
                // The override is already persisted; a failed curve sync must not skip the rest of the request.
                if (!_syncFailureLogged)
                {
                    _syncFailureLogged = true;
                    Console.Error.WriteLine($"[thermal-guard] guard curve sync failed: {ex.Message}");
                }
            }
        }

        if (body.LintWarnings is { } lintWarnings)
        {
            _store.Update(s => s.Cooling.CurveLintWarnings = lintWarnings);
        }

        if (body.Enabled is { } enabled)
        {
            return (SetEnabled(enabled), null);
        }
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return (GetState(), null);
    }

    /// <summary>The effective limit now and the one a limit change would apply, through the same clamp
    /// <see cref="SetConfig"/> uses. <paramref name="autoLimit"/> targets the detected limit. Error while detection is unresolved.</summary>
    public (double FromC, double ToC, string? Error) PreviewLimitChange(double? requestedC, bool autoLimit)
    {
        lock (_gate)
        {
            if (!_detectionResolved)
            {
                return (0, 0, "Still detecting the CPU limit, try again in a moment.");
            }
            if (requestedC is { } r && !double.IsFinite(r))
            {
                return (0, 0, "The limit must be a number.");
            }
            var from = EffectiveFor(_overrideC).LimitC;
            var to = autoLimit ? _detected.LimitC : ThermalLimits.ClampUser(requestedC ?? from, _detected.LimitC);
            return (from, to, null);
        }
    }

    /// <summary>Marks an ended trip as dealt with. Refused while the trip is still active; a no-op when there is no trip.</summary>
    public (ThermalGuardResponse? Result, string? Error) AcknowledgeTrip()
    {
        var trip = _store.Load().Cooling.LastThermalTrip;
        if (trip is null)
        {
            return (GetState(), null);
        }
        if (trip.EndedAtUtcMs is null)
        {
            return (null, "The thermal guard is still active.");
        }
        var now = _utcNowMs();
        _store.Update(s =>
        {
            if (s.Cooling.LastThermalTrip is { EndedAtUtcMs: not null } t && t.AcknowledgedAtUtcMs is null)
            {
                t.AcknowledgedAtUtcMs = now;
            }
        });
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return (GetState(), null);
    }

    /// <summary>
    /// The user ends full-speed cooling mode: a watchdog latch clears as a guard toggle clears it, and an
    /// active trip or escalation stops, with no new trip until the CPU is below the floor-start band.
    /// The engine rewrites every duty and hands driven hardware channels back on its next tick. No saved setting changes.
    /// </summary>
    public (ThermalGuardResponse? Result, string? Error) RestoreCurves()
    {
        var what = new List<string>();
        double? temp;
        lock (_gate)
        {
            temp = _guardTemp;
            if (_watchdogLatched)
            {
                _watchdogLatched = false;
                _watchdogResumed = false;
                _watchdogFires.Clear();
                _coolingAsserted.Clear();
                _watchdogPending = true;
                what.Add("watchdog latch");
            }
            if (_cpu.Restore())
            {
                _watchdogPending = true;
                _restoreHandback = true;
                SetPublicState(ThermalGuardStates.Normal, null);
                what.Add("thermal guard override");
            }
        }
        if (what.Count == 0)
        {
            return (null, "Nothing to restore.");
        }
        Console.Error.WriteLine($"[thermal-guard] user restored fan curves ({string.Join(" and ", what)} ended) at {(temp is { } t ? $"{t:0.#} C" : "unknown temperature")}");
        CloseOpenTrip();
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return (GetState(), null);
    }

    public ThermalGuardResponse SetEnabled(bool enabled)
    {
        _store.Update(s => s.Cooling.ThermalGuardEnabled = enabled);
        if (!enabled)
        {
            Stand(ThermalGuardStates.Off);
        }
        if (_hub is not null)
        {
            PanelTopics.BroadcastCooling(_hub);
        }
        return GetState();
    }

    private static HealStateDto BuildHealState(CoolingSettings cooling) => new()
    {
        UndoAvailable = cooling.HealSnapshot is not null,
        HealedAtUtcMs = cooling.HealedAtUtcMs,
        Channels = cooling.HealedChannels
            .Select(c => new HealChannelDto { Id = c.Id, Name = c.Name, Hazard = c.Hazard })
            .ToList(),
    };

    public ThermalGuardResponse GetState()
    {
        var cooling = _store.Load().Cooling;
        var response = new ThermalGuardResponse
        {
            Enabled = cooling.ThermalGuardEnabled,
            LintWarnings = cooling.CurveLintWarnings,
            Hazards = SavedConfigHazards(cooling),
            Heal = BuildHealState(cooling),
            WatchdogLatched = WatchdogLatched,
            WatchdogResumes = WatchdogResumes,
        };
        lock (_gate)
        {
            response.RestoreAvailable = _watchdogLatched || _cpu.State is ThermalGuardStates.Tripped or ThermalGuardStates.Escalated;
            response.DetectedLimitC = _detected.LimitC;
            response.DetectedLimitSource = _detected.Source;
            var effective = EffectiveFor(_overrideC);
            response.LimitOverrideC = effective.Source == ThermalLimitSources.User ? effective.LimitC : null;
            if (!cooling.ThermalGuardEnabled)
            {
                response.State = ThermalGuardStates.Off;
            }
            else
            {
                // A floor that beats no duty is reported as normal.
                response.State = _publicState == ThermalGuardStates.Floor && !_floorApplied ? ThermalGuardStates.Normal : _publicState;
                response.GuardTempC = _guardTemp;
                response.LimitC = effective.LimitC;
                response.LimitSource = effective.Source;
                response.SinceUtcMs = _publicState == ThermalGuardStates.Floor
                    ? _floorReportedSinceMs ?? _sinceUtcMs
                    : _sinceUtcMs;
                response.FansNotResponding = _fansNotResponding;
            }
            foreach (var kv in _gpuInfo)
            {
                response.Gpus.Add(new GpuGuardDto
                {
                    Id = kv.Key,
                    Name = kv.Value.Name,
                    TempC = kv.Value.Temp,
                    LimitC = kv.Value.Limit,
                    LimitSource = kv.Value.Source,
                    State = _gpus.TryGetValue(kv.Key, out var g) ? g.State : GpuGuardStates.Inactive,
                });
            }
            if (cooling.LastThermalTrip is { } t)
            {
                var live = _cpu.State is ThermalGuardStates.Tripped or ThermalGuardStates.Escalated;
                response.LastTrip = new ThermalGuardTripDto
                {
                    AtUtcMs = t.AtUtcMs,
                    PeakC = live ? Math.Max(t.PeakC, _cpu.PeakC) : t.PeakC,
                    Reason = t.Reason,
                    Escalated = t.Escalated || _cpu.Escalated,
                    EndedAtUtcMs = t.EndedAtUtcMs,
                    Acknowledged = t.AcknowledgedAtUtcMs is not null,
                };
            }
        }
        return response;
    }
}

#if WINDOWS
internal static partial class ThermalGuardNativeMethods
{
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
#endif
