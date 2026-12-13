using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;

namespace Nexus.Service.Cooling;

/// <summary>
/// Windows fan control provider backed by LibreHardwareMonitor. Discovers
/// controllable fan channels from motherboard SuperIO chips and GPU hardware,
/// reads RPM and duty %, and writes fan duty cycles.
///
/// Fan channels are discovered by pairing SensorType.Fan (RPM reader) with
/// SensorType.Control (duty % reader/writer) sensors from the same SubHardware.
///
/// Also implements ICoolingProvider so GetAll() returns real hardware data.
/// </summary>
public sealed class WindowsFanControlProvider : IFanControlProvider, ICoolingProvider
{
    private readonly LhmComputer _lhm;
    private readonly Nexus.Service.Peripherals.Nzxt.KrakenHub? _kraken;
    private readonly IConfigStore _config;
    private List<ChannelMapping>? _channels;
    private readonly object _discoveryLock = new();
    private bool _lhmWarmedUp;
    // Total warmup time budget across the whole process lifetime. Per-call
    // warmup stops at 1.5s; if motherboard SubHardware still hasn't shown up,
    // the next discovery call picks up where this one left off -- up to this
    // cap, after which we stop probing and accept whatever LHM surfaces.
    private int _warmupBudgetRemainingMs = 15_000;

    // Track which channels are under software control
    private readonly HashSet<string> _softwareControlled = new();
    // Route, engine and watchdog threads all touch _softwareControlled; every access takes _softwareLock.
    private readonly object _softwareLock = new();
    private readonly ResumeRetakeTracker _retake = new();
    // Track which channel id-set we last logged so re-discovery on every
    // GetFanChannels call doesn't print the same 6-line block at the per-tick
    // poll rate. Only emit when the discovered set actually changes (channel
    // added / removed / renamed). Accessed only from DiscoverChannels(),
    // which itself only runs under _discoveryLock via EnsureDiscovered().
    private HashSet<string> _lastLoggedChannelIds = new(StringComparer.Ordinal);

    // Fans leased by an in-flight calibration, with the control state each held
    // when the lease was taken. A leased fan ignores every other duty write, and
    // the calibrator only writes while it still holds the lease - so the ramp
    // measures the duty it commanded and nothing else, and revoking the lease
    // (ReleaseAll, on shutdown or a profile switch) aborts the run. Both
    // directions are enforced here, at the write path, so no caller can opt out.
    private readonly Dictionary<string, (ChannelMapping Mapping, ControlMode Mode, float Value)> _calibrationLease = new(StringComparer.Ordinal);
    private readonly object _calibrationLock = new();

    // AMD cards whose fan ADLX drives, by LHM hardware identifier. A card that never opened retries a few
    // times (a service that autostarts can run before ADLX is ready); a card that lost its fan retries without a cap.
    private readonly Dictionary<string, (AdlxGpuFan Fan, long OpenedAtMs)> _amdFans = new(StringComparer.Ordinal);
    private readonly AdlxRecoveryTracker _amdRecovery = new();
    private AdlxGpuFans? _adlx;
    private const int ForceReinitAttempts = 3;
    private static readonly TimeSpan AmdReleaseWait = TimeSpan.FromSeconds(2);

    private readonly MultiplexHub _hub;

    public WindowsFanControlProvider(LhmComputer lhm, IConfigStore config, MultiplexHub hub, Nexus.Service.Peripherals.Nzxt.KrakenHub? kraken = null)
    {
        _kraken = kraken;
        _hub = hub;
        _lhm = lhm;
        _config = config;
    }

    private bool IsLeasedForCalibration(string channelId)
    {
        lock (_calibrationLock) return _calibrationLease.ContainsKey(channelId);
    }

    // ── IFanControlProvider ──

    public IReadOnlyList<FanChannel> GetFanChannels()
    {
        _lhm.Update();
        var mappings = EnsureDiscovered();
        var settings = _config.Load();
        var calibrations = settings.Cooling.FanCalibrations;
        // Fans bound to any curve output are reported as "Curve" so the sidebar
        // dot + Cooling view restoration can tell curve-driven fans apart from
        // user-set bias speeds. _softwareControlled alone cannot distinguish
        // them because the engine's DriveFanSpeed path adds to that set too.
        var curveOutputs = CurveModes.BoundFanIds(_config);
        var result = new List<FanChannel>(mappings.Count);

        foreach (var m in mappings)
        {
            string mode;
            if (curveOutputs.Contains(m.Id))
            {
                mode = FanModes.Curve;
            }
            else if (IsSoftwareControlled(m.Id))
            {
                mode = FanModes.Manual;
            }
            else
            {
                mode = FanModes.Auto;
            }
            var ch = new FanChannel
            {
                Id = m.Id,
                Name = m.Name,
                DutyPercent = (int)(m.ControlSensor.Value ?? 0f),
                Rpm = (int)(LhmWalkWatch.Shared.Read(m.FanSensor.Value) ?? 0f),
                Mode = mode,
                RpmSensorId = m.FanSensorId,
                IsGpu = m.IsGpu,
                DeviceId = m.DeviceId,
                DeviceName = m.DeviceName,
                ControlBlocked = m.AmdFan?.ControlBlocked ?? m.AmdBlocked,
            };
            if (calibrations.TryGetValue(m.Id, out var cal))
            {
                ch.MinRpm = cal.MinRpm;
                ch.MaxRpm = cal.MaxRpm;
                ch.MinDuty = cal.MinDuty;
                ch.Classification = cal.Classification;
            }
            result.Add(ch);
        }

        return result;
    }

    public IReadOnlyList<TemperatureSource> GetTemperatureSources()
    {
        _lhm.Update();
        var sources = new List<TemperatureSource>();

        foreach (var hw in _lhm.Instance.Hardware)
        {
            var category = MapCategory(hw.HardwareType);
            if (IsHubDrivenKraken(hw))
            {
                // A curve must never steer by LHM's value here, which stopped updating.
                AddHubLiquid(sources, hw, category);
                continue;
            }
            AddTempSensors(sources, hw, category);

            foreach (var sub in hw.SubHardware)
                AddTempSensors(sources, sub, category);
        }

        return sources;
    }

    public float? ReadTemperature(string sensorId)
    {
        _lhm.Update();

        foreach (var hw in _lhm.Instance.Hardware)
        {
            var sensor = FindSensorById(hw, sensorId);
            if (sensor is null) continue;

            return IsHubDrivenKraken(hw) ? KrakenLhmSensors.Liquid(_kraken!) : LhmWalkWatch.Shared.Read(sensor.Value, sensor.Identifier.ToString());
        }

        return null;
    }

    public int SetFanSpeed(string channelId, int dutyPercent)
    {
        var clamped = Math.Clamp(dutyPercent, 0, 100);
        // Dropped whole, not just the hardware write: recording ManualSpeeds
        // here would outlive the lease and contradict the state the calibration
        // restores.
        if (IsLeasedForCalibration(channelId)) return clamped;
        var mappings = EnsureDiscovered();
        var mapping = mappings.FirstOrDefault(m => m.Id == channelId);
        if (mapping is null) return clamped;

        _retake.Write(channelId, mapping.AmdFan is not null, () => WriteDefault(mapping), () => WriteDuty(mapping, clamped));
        MarkSoftwareControlled(channelId);
        _config.Update(s => s.Cooling.ManualSpeeds[channelId] = clamped);
        return clamped;
    }

    public void DriveFanSpeed(string channelId, int dutyPercent)
    {
        var clamped = Math.Clamp(dutyPercent, 0, 100);
        if (IsLeasedForCalibration(channelId)) return;
        var mappings = EnsureDiscovered();
        var mapping = mappings.FirstOrDefault(m => m.Id == channelId);
        if (mapping is null) return;
        // CurveEngine retries only a write that throws.
        if (!_retake.Write(channelId, mapping.AmdFan is not null, () => WriteDefault(mapping), () => WriteDuty(mapping, clamped))) throw new InvalidOperationException($"ADLX refused the fan write for {channelId}");
        MarkSoftwareControlled(channelId);
        // No ManualSpeeds write - see interface doc.
    }

    public void RetakeControlAfterResume()
    {
        string[] driven;
        lock (_softwareLock) { driven = _softwareControlled.ToArray(); }
        _retake.Arm(driven);
        // Sleep orphans every ADLX object, so the next discovery terminates and reinitializes ADLX.
        _amdRecovery.RequestReinit();
    }

    private void MarkSoftwareControlled(string channelId)
    {
        lock (_softwareLock) { _softwareControlled.Add(channelId); }
    }

    private bool IsSoftwareControlled(string channelId)
    {
        lock (_softwareLock) { return _softwareControlled.Contains(channelId); }
    }

    // WriteDefault returns the header to its SuperIO / driver default.
    public bool ReleaseRestoresHardwareControl(string channelId) => true;

    public void ReleaseFan(string channelId)
    {
        if (IsLeasedForCalibration(channelId)) return;
        var mappings = EnsureDiscovered();
        var mapping = mappings.FirstOrDefault(m => m.Id == channelId);
        if (mapping is null) return;

        WriteDefault(mapping);
        lock (_softwareLock) { _softwareControlled.Remove(channelId); }
        _retake.Forget(channelId);
        _config.Update(s => s.Cooling.ManualSpeeds.Remove(channelId));
    }

    public void ReleaseAll() => ReleaseAllCore(null);

    // releaseDeadlineTick bounds the ADLX waits of a stop, so every card's wait comes out of one shared deadline.
    private void ReleaseAllCore(long? releaseDeadlineTick)
    {
        // Revoke without restoring, before the loop below: this runs on shutdown
        // and profile switch, where every fan must end on BIOS control. Revoking
        // also stops an in-flight ramp from re-driving a fan after it is released.
        EndCalibrationLease(restorePriorState: false);
        // The last discovery, not a new one: discovery waits on the LHM update lock, and the
        // watchdog calls this while that update may be the thing that is stuck.
        var mappings = Volatile.Read(ref _channels) ?? EnsureDiscovered();
        // Board and NVIDIA fans first, and a bounded wait for ADLX/ADL: the watchdog must not hang behind a stuck driver call.
        foreach (var m in mappings.OrderBy(m => m.IsAmdGpu || m.AmdFan is not null))
        {
            try
            {
                if (m.IsGpu && m.DeviceId is { } card) _amdRecovery.ClearDuty(card);
                if (m.AmdFan is not { } amd)
                {
                    if (m.AmdBlocked is null)
                    {
                        if (m.IsAmdGpu)
                        {
                            if (!TryRunAmdOverdrive(AmdWaitFor(releaseDeadlineTick), () => m.ControlSensor.Control.SetDefault()))
                            {
                                ServiceLog.Warn($"[fan-control] {m.Id}: ADLX busy, Overdrive5 release skipped");
                            }
                        }
                        else
                        {
                            m.ControlSensor.Control.SetDefault();
                        }
                    }
                }
                else if (!amd.TryRelease(AmdWaitFor(releaseDeadlineTick)))
                {
                    ServiceLog.Warn($"[fan-control] {m.Id}: ADLX busy, release skipped");
                }
            }
            catch { /* swallow */ }
        }
        lock (_softwareLock) { _softwareControlled.Clear(); }
        _retake.Clear();
        // Cooling.ManualSpeeds is preserved: ReleaseAll runs on shutdown and
        // profile switch, where the persisted intent must survive so
        // CurveEngine's replay can re-apply it. The explicit per-fan BIOS
        // choice goes through ReleaseFan, which removes its entry.
    }

    private static TimeSpan AmdWaitFor(long? deadlineTick)
    {
        if (deadlineTick is not { } deadline) return AmdReleaseWait;
        var left = TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
        return left < AmdReleaseWait ? left : AmdReleaseWait;
    }

    // A card whose ADLX restore did not land (driver busy, write refused) keeps the duty Nexus gave it, and the retry
    // is a timer that dies with the process, so it is given a safe duty instead. Board and NVIDIA fans have no such gap:
    // their release is a SuperIO or driver default written inline.
    public void HandBackForShutdown(TimeSpan budget)
    {
        // Half of the budget for the releases and the rest for the safe-duty fallback, so a busy driver that burns the
        // release waits still leaves the fallback time to run inside the stop.
        var started = Environment.TickCount64;
        ReleaseAllCore(started + (long)(budget.TotalMilliseconds / 2));
        var mappings = Volatile.Read(ref _channels);
        if (mappings is null) return;
        foreach (var m in mappings)
        {
            try
            {
                var left = budget - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
                if (m.AmdFan is { } amd && !amd.TryHoldSafeDuty(ShutdownHandBack.SafeFanDuty, left > TimeSpan.Zero ? left : TimeSpan.Zero))
                {
                    ServiceLog.Warn($"[fan-control] {m.Id}: safe duty at stop not written (ADLX busy or refused)");
                }
            }
            catch { /* swallow */ }
        }
    }

    // ── Calibration ──

    public async Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds,
        IProgress<FanCalibrationProgress> progress,
        CancellationToken ct)
    {
        if (LhmWalkWatch.Shared.IsStale)
        {
            ServiceLog.Warn("[fan-control] calibration skipped: sensor readings are stale");
            return Array.Empty<FanCalibration>();
        }
        var mappings = EnsureDiscovered();
        var toCalibrate = fanIds.Count == 0
            ? mappings
            : mappings.Where(m => fanIds.Contains(m.Id)).ToList();

        FanCalibration[] results;
        BeginCalibrationLease(toCalibrate);
        try
        {
            var tasks = toCalibrate.Select(async m =>
            {
                try
                {
                    return await FanCalibrator.CalibrateOneAsync(
                        m.Id,
                        duty => WriteCalibrationDuty(m, duty),
                        () => ReadCalibrationRpm(m),
                        progress,
                        ct);
                }
                catch (CalibrationStaleReadException)
                {
                    // A 0 RPM taken from stale data would save the fan as Unresponsive.
                    ServiceLog.Warn($"[fan-control] calibration of {m.Id} aborted: sensor readings went stale");
                    return null;
                }
                catch (CalibrationWriteRefusedException)
                {
                    // A ramp the fan never followed would save a wrong curve over a valid one.
                    ServiceLog.Warn($"[fan-control] calibration of {m.Id} skipped: the fan refused a duty write");
                    return null;
                }
            });

            results = (await Task.WhenAll(tasks)).OfType<FanCalibration>().ToArray();
        }
        finally
        {
            EndCalibrationLease(restorePriorState: true);
        }

        // Entries for fans that no longer enumerate are left alone: they are
        // inert, since the only reader looks each one up by a live channel's id.
        // Pruning them is not safe - LHM activates a fan sensor only once its
        // tach reports, so a fan that is merely stopped is indistinguishable
        // from one that is gone.
        _config.Update(s =>
        {
            foreach (var r in results)
                s.Cooling.FanCalibrations[r.FanId] = r;
        });

        return results;
    }

    /// <summary>Takes the fans, recording the control state each held so the run
    /// can hand it back - which is what keeps _softwareControlled truthful across
    /// a calibration without any bookkeeping of its own. Single-flight:
    /// CalibrationRunner.Start admits one run at a time.</summary>
    private void BeginCalibrationLease(IReadOnlyList<ChannelMapping> toCalibrate)
    {
        // Snapshot before taking the lock so a throw mid-read cannot leave fans
        // half-leased, which would silently swallow every later write to them.
        var snapshot = new Dictionary<string, (ChannelMapping, ControlMode, float)>(toCalibrate.Count, StringComparer.Ordinal);
        foreach (var m in toCalibrate)
        {
            var (mode, value) = ReadControlState(m);
            snapshot[m.Id] = (m, mode, value);
        }

        lock (_calibrationLock)
        {
            _calibrationLease.Clear();
            foreach (var (id, entry) in snapshot) _calibrationLease[id] = entry;
        }
    }

    /// <summary>Hands the fans back. Idempotent: ReleaseAll revokes a live lease
    /// before CalibrateAsync's finally reaches it, and the second call no-ops.</summary>
    private void EndCalibrationLease(bool restorePriorState)
    {
        (ChannelMapping Mapping, ControlMode Mode, float Value)[] leased;
        lock (_calibrationLock)
        {
            if (_calibrationLease.Count == 0) return;
            leased = _calibrationLease.Values.ToArray();
            _calibrationLease.Clear();
        }

        if (!restorePriorState) return;

        foreach (var (mapping, mode, value) in leased)
        {
            try
            {
                if (mode == ControlMode.Software) WriteDuty(mapping, value);
                else WriteDefault(mapping);
            }
            catch { /* a header that vanished mid-ramp must not strand the others */ }
        }
    }

    private void WriteCalibrationDuty(ChannelMapping mapping, int duty)
    {
        lock (_calibrationLock)
        {
            // Revoked mid-ramp by ReleaseAll (shutdown or profile switch).
            // Aborting rather than skipping the write is what keeps the run from
            // completing: the remaining steps would sample whatever now drives
            // the fan and persist that over a valid calibration.
            if (!_calibrationLease.ContainsKey(mapping.Id))
                throw new OperationCanceledException($"calibration lease revoked for {mapping.Id}");
            if (!WriteDuty(mapping, Math.Clamp(duty, 0, 100), remember: false)) throw new CalibrationWriteRefusedException();
        }
    }

    private sealed class CalibrationWriteRefusedException : Exception;

    private sealed class CalibrationStaleReadException : Exception;

    private bool WriteDuty(ChannelMapping mapping, float duty, bool remember = true)
    {
        if (mapping.AmdFan is { } amd) return amd.SetDuty((int)MathF.Round(duty));
        if (mapping.AmdBlocked is not null)
        {
            // The Overdrive5 path is ignored by this card: refuse, and keep the latest request for a reopen after recovery.
            if (remember && mapping.DeviceId is { } card) _amdRecovery.NoteDuty(card, (int)MathF.Round(duty));
            return false;
        }
        if (mapping.IsAmdGpu)
        {
            RunAmdOverdrive(() => mapping.ControlSensor.Control.SetSoftware(duty));
        }
        else
        {
            mapping.ControlSensor.Control.SetSoftware(duty);
        }
        return true;
    }

    private void WriteDefault(ChannelMapping mapping)
    {
        if (mapping.IsGpu && mapping.DeviceId is { } card) _amdRecovery.ClearDuty(card);
        if (mapping.AmdFan is { } amd)
        {
            amd.Release();
        }
        else if (mapping.AmdBlocked is null)
        {
            if (mapping.IsAmdGpu)
            {
                RunAmdOverdrive(() => mapping.ControlSensor.Control.SetDefault());
            }
            else
            {
                mapping.ControlSensor.Control.SetDefault();
            }
        }
    }

    // Overdrive5 SetSoftware/SetDefault go through LHM's ADL2 context; serialize against ADLX under AdlxGpuFans.Sync.
    private static void RunAmdOverdrive(Action action)
    {
        var waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (AdlxGpuFans.Sync)
        {
            AdlxSync.RecordWait(isLhm: true, waitStart);
            AdlxBreadcrumb.SetLhmGpuPollInFlight(true);
            try
            {
                action();
            }
            finally
            {
                AdlxBreadcrumb.SetLhmGpuPollInFlight(false);
            }
        }
    }

    private static bool TryRunAmdOverdrive(TimeSpan wait, Action action)
    {
        var waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!Monitor.TryEnter(AdlxGpuFans.Sync, wait))
        {
            return false;
        }
        try
        {
            AdlxSync.RecordWait(isLhm: true, waitStart);
            AdlxBreadcrumb.SetLhmGpuPollInFlight(true);
            try
            {
                action();
            }
            finally
            {
                AdlxBreadcrumb.SetLhmGpuPollInFlight(false);
            }
            return true;
        }
        finally
        {
            Monitor.Exit(AdlxGpuFans.Sync);
        }
    }

    private static (ControlMode Mode, float Value) ReadControlState(ChannelMapping mapping)
    {
        if (mapping.AmdFan is { } amd)
            return amd.Duty is int duty ? (ControlMode.Software, duty) : (ControlMode.Default, 0f);
        var control = mapping.ControlSensor.Control;
        return (control.ControlMode, control.SoftwareValue);
    }

    private int ReadCalibrationRpm(ChannelMapping mapping)
    {
        _lhm.Update(SensorRefresh.Fast);
        if (LhmWalkWatch.Shared.IsStale) throw new CalibrationStaleReadException();
        return (int)(mapping.FanSensor.Value ?? 0f);
    }

    // ── ICoolingProvider ──

    public IReadOnlyList<CoolingComponent> GetAll()
    {
        _lhm.Update();
        var channels = GetFanChannels();
        if (channels.Count == 0) return Array.Empty<CoolingComponent>();

        var component = new CoolingComponent
        {
            Id = "motherboard-fans",
            Name = "Motherboard Fans",
            Type = "Motherboard",
            Devices = channels.Select(ch => new CoolingDevice
            {
                Id = ch.Id,
                Name = ch.Name,
                Type = "Fan",
                Speed = ch.DutyPercent,
                Rpm = ch.Rpm,
                Pwm = ch.DutyPercent,
            }).ToList(),
        };

        return new[] { component };
    }

    // ── Discovery ──

    private List<ChannelMapping> EnsureDiscovered()
    {
        // LHM surfaces motherboard SubHardware (SuperIO chips housing fan
        // controls) lazily -- the first Update() after process start often
        // yields GPU-only. Re-discovering on every call self-heals that,
        // because once LHM has enumerated the motherboard, subsequent calls
        // see the full topology. The cost is one LHM.Update plus a couple of
        // Linq passes per call; both are already in GetFanChannels' budget.
        //
        // Persisted manual duties are replayed by CurveEngine as channels
        // appear (presence-gated, per-channel), not here: a one-shot restore
        // pass keyed to the first non-empty discovery missed every channel
        // the partial first enumeration didn't include.
        lock (_discoveryLock)
        {
            _channels = DiscoverChannels();
            return _channels;
        }
    }

    private List<ChannelMapping> DiscoverChannels()
    {
        // LHM enumerates motherboard SubHardware (SuperIO chips that host fan
        // controls) lazily: the first Update() after process start can return
        // a motherboard node with an empty SubHardware array. Without a
        // warmup, we'd snapshot and cache a GPU-only topology. Poll briefly
        // each discovery call until motherboard SubHardware appears -- and
        // critically, do NOT mark warmup "done" if we time out. A later call
        // picks up where this one left off (drawing from a shared budget),
        // so slow-starting LHM environments self-heal as the user interacts.
        if (!_lhmWarmedUp && _warmupBudgetRemainingMs > 0)
        {
            var perCallCap = Math.Min(1500, _warmupBudgetRemainingMs);
            var start = Environment.TickCount;
            while (Environment.TickCount - start < perCallCap)
            {
                _lhm.Update(SensorRefresh.Force);
                var mobo = _lhm.Instance.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard);
                if (mobo is not null && mobo.SubHardware.Length > 0)
                {
                    _lhmWarmedUp = true;
                    break;
                }
                Thread.Sleep(150);
            }
            _warmupBudgetRemainingMs -= Environment.TickCount - start;
        }

        _lhm.Update();
        if (_amdRecovery.TakeReinit() && (_adlx is not null || _amdFans.Count > 0)) ReinitAdlx("system resume");
        var result = new List<ChannelMapping>();
        // Per-chip raw tach/control layout, logged only when the channel set
        // changes (below). This is the diagnostic for a tach/PWM index
        // mismatch - the class of bug the by-index pairing fixes.
        var layouts = new List<string>();

        foreach (var hw in _lhm.Instance.Hardware)
        {
            // Motherboard SubHardware (SuperIO chips) have the fan controls
            if (hw.HardwareType == HardwareType.Motherboard)
            {
                foreach (var sub in hw.SubHardware)
                    DiscoverFromHardware(result, sub, "Motherboard", layouts, isGpu: false, amdFan: null, amdBlocked: null);
            }

            // GPU fans
            if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                DiscoverFromHardware(result, hw, "GPU", layouts, isGpu: true, ResolveAmdFan(hw), AmdBlockedFor(hw));
        }

        var currentIds = new HashSet<string>(result.Select(c => $"{c.Id}|{c.Name}"), StringComparer.Ordinal);
        if (!currentIds.SetEquals(_lastLoggedChannelIds))
        {
            ServiceLog.Info($"[fan-control] discovered {result.Count} controllable fan channel(s)");
            foreach (var ch in result)
                ServiceLog.Info($"[fan-control]   {ch.Name} ({ch.Id})");
            foreach (var layout in layouts)
                ServiceLog.Info(layout);
            _lastLoggedChannelIds = currentIds;
        }

        return result;
    }

    /// <summary>Runs under _discoveryLock. Only cards with a fan load ADLX, so iGPU-only systems never touch it.</summary>
    private AdlxGpuFan? ResolveAmdFan(IHardware hw)
    {
        if (hw.HardwareType != HardwareType.GpuAmd || hw is not GenericGpu gpu
            || !hw.Sensors.Any(s => s.SensorType == SensorType.Fan))
        {
            return null;
        }
        var key = hw.Identifier.ToString();
        var now = Environment.TickCount64;
        if (_amdFans.TryGetValue(key, out var cached))
        {
            if (!cached.Fan.Dead)
            {
                cached.Fan.RetryPending();
                return cached.Fan;
            }
            // A fresh ADLX reopens the card, and its persisted takeover is handed back on open.
            _amdFans.Remove(key);
            if (cached.Fan.Duty is int last) _amdRecovery.NoteDuty(key, last);
            _amdRecovery.Died(key, cached.OpenedAtMs, now);
            // A retired fan was already replaced by a reinit that covered every card.
            if (cached.Fan.Retired)
            {
                ServiceLog.Info($"[amd-fan] '{key}': reopening after the ADLX reinit");
            }
            else
            {
                ServiceLog.Warn($"[amd-fan] '{key}': ADLX instance lost; reinitializing ADLX and retaking the fan");
                ReinitAdlx("ADLX reported its objects dead");
            }
            // Open pages refetch: the card now reports its recovery block in place of the dead fan's.
            if (cached.Fan.ControlBlocked is not null) OnControlBlockChanged();
        }
        if (!_amdRecovery.ShouldAttempt(key, now)) return null;
        _amdRecovery.Attempt(key, now);

        _adlx ??= AdlxGpuFans.TryCreate(OnControlBlockChanged);
        AdlxGpuFan? fan = null;
        var pnpMatched = false;
        var tunable = false;
        if (_adlx is not null) fan = _adlx.Find(gpu.DeviceId, out pnpMatched, out tunable);
        if (fan is not null)
        {
            _amdFans[key] = (fan, now);
            if (_amdRecovery.Opened(key) is int attempts)
            {
                var controls = hw.Sensors.Where(s => s.SensorType == SensorType.Control).Select(s => s.Identifier.ToString()).ToArray();
                bool software;
                lock (_softwareLock) { software = controls.Any(_softwareControlled.Contains); }
                bool leased;
                lock (_calibrationLock) { leased = controls.Any(_calibrationLease.ContainsKey); }
                var duty = _amdRecovery.TakeRedrive(key, software, leased);
                var driven = duty is int d && fan.SetDuty(d);
                ServiceLog.Info($"[amd-fan] '{key}': ADLX recovered after {attempts} attempt(s); {(driven ? $"fan retaken at {duty}%" : "waiting for the next duty write")}");
                OnControlBlockChanged();
            }
        }
        else
        {
            // ADLX can tune this fan, so the Overdrive5 path is no fallback while the open keeps failing.
            if (tunable) _amdRecovery.EnterRecovery(key);
            // A stale enumeration (card brought up after ADLX, or reopened from an orphaned snapshot) needs a fresh system.
            // Another card's healthy fan is spared until this card has failed repeatedly, then one reinit per recovery episode reopens it too.
            var otherLive = _amdFans.Any(kv => kv.Key != key && !kv.Value.Fan.Dead);
            if (_adlx is not null && (!pnpMatched || _amdRecovery.IsRecovering(key))
                && (!otherLive || _amdRecovery.TryForceReinit(key, ForceReinitAttempts)))
            {
                _adlx.Shutdown();
                _adlx = null;
            }
        }
        return fan;
    }

    /// <summary>Runs under _discoveryLock. Terminates the live ADLX instance so the next attempt initializes from scratch.</summary>
    private void ReinitAdlx(string reason)
    {
        ServiceLog.Info($"[amd-fan] reinitializing ADLX ({reason})");
        foreach (var (key, entry) in _amdFans)
        {
            if (entry.Fan.Duty is int duty) _amdRecovery.NoteDuty(key, duty);
        }
        _adlx?.Shutdown();
        _adlx = null;
    }

    private string? AmdBlockedFor(IHardware hw) =>
        hw.HardwareType == HardwareType.GpuAmd && ((AdlxGpuFans.LatchedOff && hw is GenericGpu { DeviceId: var pnp } && AmdGpuGeneration.IsRdna(pnp)) || _amdRecovery.IsRecovering(hw.Identifier.ToString()))
            && hw.Sensors.Any(s => s.SensorType == SensorType.Fan)
            ? FanControlBlocks.AmdDriverUnavailable : null;

    // Engine writes fire no route mutation, so the change is pushed here for open pages to refetch.
    private void OnControlBlockChanged() => PanelTopics.BroadcastCooling(_hub);

    private static void DiscoverFromHardware(List<ChannelMapping> result, IHardware hw, string prefix, List<string> layouts, bool isGpu, AdlxGpuFan? amdFan, string? amdBlocked)
    {
        var fans = hw.Sensors
            .Where(s => s.SensorType == SensorType.Fan)
            .OrderBy(s => s.Index)
            .ToList();

        var controls = hw.Sensors
            .Where(s => s.SensorType == SensorType.Control)
            .OrderBy(s => s.Index)
            .ToList();

        layouts.Add($"[fan-discovery] {prefix}/{hw.Identifier}: fans=[{string.Join(",", fans.Select(f => f.Index + ":" + f.Name))}] controls=[{string.Join(",", controls.Select(c => c.Index + ":" + c.Name + (c.Control is null ? "(ro)" : "")))}]");

        // Pair each tach (Fan) with the Control sharing its chip index.
        // Iterating fans - not controls - keeps phantom PWM outputs with no
        // fan attached out of the list; the by-index lookup fixes the old
        // Math.Min positional zip, which cross-wired a fan's RPM onto the
        // wrong control when tach and PWM indices are not contiguous
        // (IT8696E here: tachs at 0,1,2,4; PWM outputs 0-5, so position 3
        // paired tach index 4 with the dead control index 3).
        var controlsByIndex = new Dictionary<int, ISensor>();
        foreach (var c in controls) controlsByIndex[c.Index] = c;

        foreach (var fan in fans)
        {
            if (!controlsByIndex.TryGetValue(fan.Index, out var control) || control.Control is null)
                continue;

            var name = fan.Name;
            if (!name.Contains(prefix, StringComparison.OrdinalIgnoreCase) && prefix != "Motherboard")
                name = $"{prefix} {name}";

            result.Add(new ChannelMapping
            {
                Id = control.Identifier.ToString(),
                Name = name,
                FanSensor = fan,
                ControlSensor = control,
                IsGpu = isGpu,
                IsAmdGpu = hw.HardwareType == HardwareType.GpuAmd,
                // A card's fans group under the card, the way the Linux NVML
                // provider reports them; board headers carry no device.
                DeviceId = isGpu ? hw.Identifier.ToString() : null,
                DeviceName = isGpu ? hw.Name : null,
                AmdFan = amdFan,
                AmdBlocked = amdBlocked,
            });
        }
    }

    // ── Helpers ──

    private bool IsHubDrivenKraken(IHardware hw) =>
        _lhm.IsHubDriven(hw);

    private void AddHubLiquid(List<TemperatureSource> list, IHardware hw, string category)
    {
        if (KrakenLhmSensors.Liquid(_kraken!) is not { } liquid) return;
        foreach (var sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature) continue;
            list.Add(new TemperatureSource
            {
                Id = sensor.Identifier.ToString(),
                Name = sensor.Name,
                Category = category,
                Value = liquid,
            });
        }
    }

    private static void AddTempSensors(List<TemperatureSource> list, IHardware hw, string category)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature) continue;
            var value = LhmWalkWatch.Shared.Read(sensor.Value) ?? 0f;
            // Skip disconnected/disabled channels (e.g. unpopulated DIMM SPD
            // temps read 0 / ~0.25°C) so they never become curve inputs -
            // same gate every platform's provider applies. See TemperatureSourceFilter.
            if (!TemperatureSourceFilter.IsPlausible(value)) continue;
            list.Add(new TemperatureSource
            {
                Id = sensor.Identifier.ToString(),
                Name = sensor.Name,
                Category = category,
                Value = value,
            });
        }
    }

    private static ISensor? FindSensorById(IHardware hw, string sensorId)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (sensor.Identifier.ToString() == sensorId)
                return sensor;
        }
        foreach (var sub in hw.SubHardware)
        {
            var found = FindSensorById(sub, sensorId);
            if (found is not null) return found;
        }
        return null;
    }

    private static string MapCategory(HardwareType type) => type switch
    {
        HardwareType.Cpu => "CPU",
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => "GPU",
        HardwareType.Motherboard => "Motherboard",
        HardwareType.Storage => "Storage",
        HardwareType.Psu => "PSU",
        _ => "Other",
    };

    private sealed class ChannelMapping
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required ISensor FanSensor { get; init; }
        public required ISensor ControlSensor { get; init; }

        /// <summary>Enumerated from a GPU hardware node, not matched on the name.</summary>
        public required bool IsGpu { get; init; }

        /// <summary>True when backed by an LHM AMD GPU node (Overdrive5 ADL2 control when <see cref="AmdFan"/> is null).</summary>
        public bool IsAmdGpu { get; init; }

        /// <summary>The GPU this channel sits on; null for a motherboard header.</summary>
        public string? DeviceId { get; init; }

        /// <summary>Product name of <see cref="DeviceId"/>; null for a motherboard header.</summary>
        public string? DeviceName { get; init; }

        /// <summary>Set when ADLX drives this AMD card's fan instead of <see cref="ControlSensor"/>.</summary>
        public AdlxGpuFan? AmdFan { get; init; }

        /// <summary>A <see cref="FanControlBlocks"/> value while ADLX is being recovered and <see cref="AmdFan"/> is not yet available.</summary>
        public string? AmdBlocked { get; init; }

        /// <summary>The join key monitoring sensors carry; <see cref="Id"/> is the control sensor.</summary>
        public string FanSensorId => FanSensor.Identifier.ToString();
    }
}
