using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Cooling;

/// <summary>
/// Bridges the HYTE Q-series (Q60 / Q80) AIO into the cooling subsystem. The pump
/// head and every fan on the two Nexus Link channels are controllable <see cref="FanChannel"/>s:
/// Manual / Curve drive them under software control, BIOS hands them to the
/// motherboard, FW Control runs the onboard firmware curve.
///
/// The cooler has a SINGLE hub-wide control mode shared by the pump and every fan, so
/// the mode (software / motherboard / firmware) is shared while each channel keeps
/// its own duty. <see cref="QSeriesCoolerHub.DesiredControlMode"/> is the pinned
/// mode the engine must not override: while it is a non-software mode, duty writes
/// are swallowed so the engine doesn't flip a user-chosen BIOS/FW mode back to
/// software. A hand-back (<see cref="HandBackMode"/>) never pins, and clears the
/// pin, so a released hub accepts its next assignment. Mirrors <see cref="Np50CoolingProvider"/>. A Q80 second pump is
/// surfaced read-only. Channel ids: <c>qseries:&lt;serial&gt;:pump</c> / <c>:pump2</c>;
/// a fan is <c>qseries:&lt;serial&gt;:p&lt;channel&gt;:&lt;slot&gt;</c> for a solo FT12 unit, with a
/// trailing <c>:&lt;fanIdx&gt;</c> for a Duo/Trio slot's individual fans. Coolant sensor ids:
/// <c>:coolant-in</c> / <c>:coolant-out</c>.
/// </summary>
public sealed class QSeriesCoolerCoolingProvider : IFanControlProvider, ICoolingProvider
{
    private const string IdPrefix = "qseries:";
    private const string PumpSuffix = ":pump";

    /// <summary><see cref="CoolingSettings.HubControlModes"/> values.</summary>
    public const string HandBackFirmware = "firmware";
    public const string HandBackMotherboard = "motherboard";
    // Pre-per-fan-enumeration channel id. A curve/manual-speed binding to it is
    // migrated onto the discovered channel-2 fans the first time they enumerate.
    private const string LegacyFanId = "fans";

    private readonly QSeriesCoolerHub _hub;
    private readonly IConfigStore _store;
    private readonly FeatureGates _gates;

    // Channels under active software control (Manual/Curve). The pump and every fan
    // share the hub's one mode, so the hub stays in software while any channel is
    // driven and reverts to motherboard once all are released. _pumpDuty/_fanDuty
    // are the last commanded duties so GetFanChannels can report them back.
    private readonly object _ctrlLock = new();
    private readonly HashSet<string> _softwareControlled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _fanDuty = new(StringComparer.Ordinal);
    private int _pumpDuty = 50;

    // Fan writes force the hub into software mode, which takes the pump off the
    // cooler's firmware curve. While no pump assignment drives it, the pump is
    // held on that stored curve instead; the hub dedupes the wire writes. The cached
    // curve is touched by the engine, heartbeat and route threads, so _curveLock guards it.
    private const long CurveRetryMs = 30_000;
    private readonly object _curveLock = new();
    private QSeriesFirmwareCurvePoint[]? _storedCurve;
    private int _storedCurveVersion;
    private long _curveRetryAtMs;

    // Serials whose legacy ":fans" assignment has already been migrated (or confirmed
    // absent). Concurrent so overlapping GetFanChannels calls from different requests
    // never race the underlying set's internals.
    private readonly ConcurrentDictionary<string, byte> _legacyMigratedSerials = new(StringComparer.Ordinal);

    private readonly Func<long> _clock;

    public QSeriesCoolerCoolingProvider(QSeriesCoolerHub hub, IConfigStore store, FeatureGates? gates = null, Func<long>? clock = null)
    {
        _clock = clock ?? (() => Environment.TickCount64);
        _hub = hub;
        _store = store;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    public static bool IsQSeriesId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith(IdPrefix, StringComparison.Ordinal);

    // ":pump" excludes ":pump2" (EndsWith).
    private static bool IsPumpControlId(string id) =>
        IsQSeriesId(id) && id.EndsWith(PumpSuffix, StringComparison.Ordinal);

    // ── IFanControlProvider ──

    public IReadOnlyList<FanChannel> GetFanChannels()
    {
        var serial = _hub.State.Serial;
        if (!_hub.IsConnected || string.IsNullOrEmpty(serial)) return Array.Empty<FanChannel>();

        // Snapshot once: State.Channel{1,2}Devices publishes a fresh list per poll rather
        // than mutating in place, so one read per channel here is a complete, stable view
        // for the rest of this call - a second read could observe a different snapshot if
        // PollTelemetry runs concurrently.
        var channel1 = _hub.State.Channel1Devices;
        var channel2 = _hub.State.Channel2Devices;

        MigrateLegacyFanAssignments(serial, channel2);

        var pumpId = PumpId(serial, "pump");
        bool pumpSw; int pumpDuty;
        lock (_ctrlLock)
        {
            pumpSw = _softwareControlled.Contains(pumpId);
            pumpDuty = _pumpDuty;
        }

        var deviceId = _hub.DeviceId;
        var deviceName = _hub.ProductName;
        var result = new List<FanChannel>
        {
            new FanChannel
            {
                Id = pumpId,
                Name = "Pump",
                Kind = FanKinds.Pump,
                ReadOnly = false,
                Rpm = _hub.State.PumpRpm,
                DutyPercent = pumpSw ? pumpDuty : 0,
                Mode = pumpSw ? FanModes.Manual : FanModes.Auto,
                DeviceId = deviceId,
                DeviceName = deviceName,
                PortLabel = "Pump",
            },
        };
        if (_hub.State.HasPump2)
        {
            result.Add(new FanChannel
            {
                Id = PumpId(serial, "pump2"),
                Name = "Pump 2",
                Kind = FanKinds.Pump,
                ReadOnly = true,
                Rpm = _hub.State.Pump2Rpm,
                Mode = FanModes.Auto,
                DeviceId = deviceId,
                DeviceName = deviceName,
                PortLabel = "Pump 2",
            });
        }
        AddChannelFans(result, serial, 1, channel1, deviceId, deviceName);
        AddChannelFans(result, serial, 2, channel2, deviceId, deviceName);
        return result;
    }

    private void AddChannelFans(List<FanChannel> result, string serial, int channel,
        IReadOnlyList<QSeriesLinkDevice> devices, string deviceId, string deviceName)
    {
        foreach (var dev in devices)
        {
            if (dev.FanCount <= 0) continue;
            for (var fanIdx = 1; fanIdx <= dev.FanCount; fanIdx++)
            {
                var id = FanId(serial, channel, dev.Slot, dev.FanCount, fanIdx);
                bool sw; int duty;
                lock (_ctrlLock)
                {
                    sw = _softwareControlled.Contains(id);
                    duty = _fanDuty.TryGetValue(id, out var d) ? d : 0;
                }
                result.Add(new FanChannel
                {
                    Id = id,
                    Name = FanName(dev.Model, channel, dev.Slot, dev.FanCount, fanIdx),
                    Kind = FanKinds.Fan,
                    ReadOnly = false,
                    Rpm = fanIdx - 1 < dev.FanRpm.Length ? dev.FanRpm[fanIdx - 1] : 0,
                    DutyPercent = sw ? duty : 0,
                    Mode = sw ? FanModes.Manual : FanModes.Auto,
                    DeviceId = deviceId,
                    DeviceName = deviceName,
                    PortLabel = $"Port {channel}",
                    FanModel = dev.Model,
                    Orientation = dev.Orientation,
                });
            }
        }
    }

    public IReadOnlyList<TemperatureSource> GetTemperatureSources()
    {
        var serial = _hub.State.Serial;
        if (!_hub.IsConnected || string.IsNullOrEmpty(serial)) return Array.Empty<TemperatureSource>();

        // A probeless input saturates the thermistor table, which the decode already drops.
        var result = new List<TemperatureSource>();
        if (_hub.State.CoolantTempInC is { } inC)
            result.Add(CoolantSource(serial, "coolant-in", "Coolant in", inC));
        if (_hub.State.CoolantTempOutC is { } outC)
            result.Add(CoolantSource(serial, "coolant-out", "Coolant out", outC));
        AddChannelTemperatures(result, serial, 1, _hub.State.Channel1Devices);
        AddChannelTemperatures(result, serial, 2, _hub.State.Channel2Devices);
        return result;
    }

    private void AddChannelTemperatures(List<TemperatureSource> result, string serial, int channel, IReadOnlyList<QSeriesLinkDevice> devices)
    {
        foreach (var dev in devices)
        {
            if (dev.TemperatureC is not { } t) continue;
            result.Add(new TemperatureSource
            {
                Id = $"{IdPrefix}{serial}:p{channel}:{dev.Slot}:temp",
                Name = $"{dev.Model} probe (Port {channel} #{dev.Slot})",
                Category = "Cooler",
                Value = t,
                DeviceId = _hub.DeviceId,
                DeviceName = _hub.ProductName,
            });
        }
    }

    private TemperatureSource CoolantSource(string serial, string suffix, string name, float value) => new()
    {
        Id = PumpId(serial, suffix),
        Name = name,
        Category = "Cooler",
        Value = value,
        DeviceId = _hub.DeviceId,
        DeviceName = _hub.ProductName,
    };

    public float? ReadTemperature(string sensorId)
    {
        if (!IsQSeriesId(sensorId)) return null;
        foreach (var s in GetTemperatureSources())
            if (s.Id == sensorId) return s.Value;
        return null;
    }

    public int SetFanSpeed(string channelId, int dutyPercent)
    {
        var clamped = Math.Clamp(dutyPercent, 0, 100);
        ApplyChannelWrite(channelId, clamped);
        return clamped;
    }

    public void DriveFanSpeed(string channelId, int dutyPercent) =>
        ApplyChannelWrite(channelId, Math.Clamp(dutyPercent, 0, 100));

    public void ReleaseFan(string channelId)
    {
        if (!IsPumpControlId(channelId) && !TryParseFanId(channelId, out _, out _, out _)) return;
        bool empty;
        lock (_ctrlLock)
        {
            _softwareControlled.Remove(channelId);
            empty = _softwareControlled.Count == 0;
        }
        // Hub mode is shared: only hand back once every channel is released, so
        // releasing one doesn't yank PWM from the rest. A user pin stays: the
        // cooling page's Hardware-control pick pins through the route and releases
        // the fan as separate calls, and an engine tick between the two empties the
        // set through the swallow path without ending the pick.
        if (empty)
        {
            HandBack(dropUserPin: false);
        }
        else if (IsPumpControlId(channelId))
        {
            // Fans stay driven, so the hub stays in software: put the released pump back on the curve.
            HoldPumpOnStoredCurve();
        }
    }

    /// <summary>
    /// Heartbeat hook: re-evaluates the stored-curve pump hold while fans are driven and the pump
    /// is not. The engine skips writes whose duty is unchanged, so fan writes alone never follow coolant.
    /// </summary>
    public void RefreshStoredCurvePump()
    {
        // Cheap pre-check so an idle hub never reads the curve; the hub re-checks under its lock.
        if (_hub.IsConnected && FansDrivenPumpNot()) HoldPumpOnStoredCurve();
    }

    private bool FansDrivenPumpNot()
    {
        lock (_ctrlLock)
        {
            return _softwareControlled.Count > 0
                && !_softwareControlled.Contains(PumpId(_hub.State.Serial, "pump"));
        }
    }

    public void ReleaseAll()
    {
        bool any;
        lock (_ctrlLock)
        {
            any = _softwareControlled.Count > 0;
            _softwareControlled.Clear();
        }
        // Cooling off forbids any fan write. The toggle-off release itself still
        // hands back (it had channels to release); a later ReleaseAll with
        // nothing driven, such as shutdown, must stay silent.
        if (!any && !_gates.Cooling) return;
        // A bulk release (profile switch, cooling reset, shutdown) ends whatever
        // the user pinned: the incoming settings decide the mode now.
        HandBack(dropUserPin: true);
    }

    /// <summary>
    /// Each connect of the hub: hand it back so the cooler runs its stock mode.
    /// Skipped while Cooling is off (no fan write), and when the settings assign
    /// any channel the hub currently exposes: the engine claims the hub within a
    /// tick, and a hand-back first would only add a mode transition.
    /// </summary>
    public void OnHubConnected()
    {
        lock (_curveLock)
        {
            _storedCurve = null;
            _curveRetryAtMs = 0;
        }
        _redriveArmed = false;
        _backoffWarned = false;
        _redriveBackoffMs = RedriveMinIntervalMs;
        _softwareSinceMs = 0;
        _rpmWatch.Clear();
        ResetRpmBackoff();
        if (!_gates.Cooling) return;
        if (HasPersistedAssignments())
        {
            // The engine skips writes whose duty is unchanged, so a reconnect would leave
            // the fans where the cooler booted. Replay what Nexus was driving.
            if (HasDrivenChannels() && !(_hub.DesiredControlMode is byte pin && pin != QSeriesCoolerProtocol.ControlModeSoftware))
            {
                _nextRedriveAtMs = _clock() + RedriveMinIntervalMs;
                Redrive("hub connected");
            }
            return;
        }
        HandBack(dropUserPin: false);
    }

    private const long RedriveMinIntervalMs = 10_000;
    private const long RedriveMaxIntervalMs = 300_000;
    private const long RedriveStableMs = 60_000;
    private long _nextRedriveAtMs;
    private long _redriveBackoffMs = RedriveMinIntervalMs;
    private long _softwareSinceMs;
    private bool _redriveArmed;
    private bool _backoffWarned;

    /// <summary>
    /// Heartbeat hook: when Nexus drives a channel but the polled control mode is no longer
    /// software (and the user pinned nothing else), the cooler left software control on its
    /// own. The engine dedupes unchanged duties, so replay the stored frames here. A device
    /// that keeps flipping is replayed on a doubling interval, reset once software mode holds.
    /// </summary>
    public void RedriveIfControlDropped()
    {
        if (!_hub.IsConnected || !_gates.Cooling) return;
        if (_hub.DesiredControlMode is byte pinned && pinned != QSeriesCoolerProtocol.ControlModeSoftware) return;
        var now = _clock();
        var observed = _hub.State.ControlMode;
        if (observed == QSeriesCoolerProtocol.ControlModeSoftware)
        {
            if (_softwareSinceMs == 0) _softwareSinceMs = now;
            if (_redriveArmed && now - _softwareSinceMs >= Math.Max(RedriveStableMs, _redriveBackoffMs * 2))
            {
                _redriveArmed = false;
                _backoffWarned = false;
                _redriveBackoffMs = RedriveMinIntervalMs;
            }
            return;
        }
        _softwareSinceMs = 0;
        if (!HasDrivenChannels()) return;
        if (!TryBeginRedrive(now)) return;
        Redrive($"control mode left software (raw 0x{observed:X2})");
    }

    // Gates a replay on the shared interval and doubles it while the device keeps needing replays.
    private bool TryBeginRedrive(long now)
    {
        if (now < _nextRedriveAtMs) return false;
        if (_redriveArmed)
        {
            _redriveBackoffMs = Math.Min(_redriveBackoffMs * 2, RedriveMaxIntervalMs);
            if (!_backoffWarned)
            {
                _backoffWarned = true;
                ServiceLog.Warn("[qseries-cooler] cooler keeps leaving software control; backing off re-drives");
            }
        }
        _redriveArmed = true;
        _nextRedriveAtMs = now + _redriveBackoffMs;
        // Stability is measured from the last replay, so software mode must hold a full stable window after it.
        _softwareSinceMs = now;
        return true;
    }

    private const long RpmSettleMs = 10_000;
    private const int RpmBaselineSamples = 3;
    private const int RpmStrikesToReplay = 2;

    private sealed class FanRpmWatch
    {
        public int Duty = -1;
        public long ChangedAtMs;
        public readonly List<int> Samples = new();
        public int Baseline;
        public int Strikes;
    }

    private readonly Dictionary<string, FanRpmWatch> _rpmWatch = new(StringComparer.Ordinal);
    private bool _logRpmAfterReplay;
    private const long RpmLogIntervalMs = 60_000;
    private long _rpmLogAtMs;
    // The RPM replay path backs off on its own state, apart from the mode-flip backoff above.
    private long _rpmNextReplayAtMs;
    private long _rpmBackoffMs = RedriveMinIntervalMs;
    private bool _rpmEpisodeArmed;

    private void ResetRpmBackoff()
    {
        _rpmEpisodeArmed = false;
        _rpmBackoffMs = RedriveMinIntervalMs;
        _rpmNextReplayAtMs = 0;
    }

    /// <summary>
    /// Heartbeat hook: a driven fan whose RPM climbs well above what the same duty gave once settled
    /// while the mode is still software has lost its duty without any mode change. After consecutive
    /// polls it logs the raw status (rate-limited) and replays the fan frames on a doubling interval.
    /// No baseline yet (duty just changed, or too few settled polls) means no action.
    /// </summary>
    public void RedriveIfFanRpmAbnormal()
    {
        if (!_hub.IsConnected || !_gates.Cooling) { _rpmWatch.Clear(); return; }
        var rpms = FanRpmsById();
        if (_logRpmAfterReplay)
        {
            _logRpmAfterReplay = false;
            ServiceLog.Info($"[qseries-cooler] rpm after re-drive: [{string.Join(", ", rpms.Select(kv => $"{kv.Key}={kv.Value}"))}]");
        }
        if (_hub.DesiredControlMode is byte pinned && pinned != QSeriesCoolerProtocol.ControlModeSoftware) return;
        var now = _clock();
        var softwareMode = _hub.State.ControlMode == QSeriesCoolerProtocol.ControlModeSoftware;
        var abnormal = false;
        var anyExcess = false;
        lock (_ctrlLock)
        {
            foreach (var stale in _rpmWatch.Keys.Where(k => !_softwareControlled.Contains(k)).ToList()) _rpmWatch.Remove(stale);
            foreach (var id in _softwareControlled)
            {
                if (!TryParseFanId(id, out _, out _, out _) || !rpms.TryGetValue(id, out var rpm)) continue;
                // The wire duty, so a turbo toggle that changes the off-turbo cap restarts the baseline.
                var duty = QSeriesCoolerProtocol.CapFanDutyForTurbo(_fanDuty.GetValueOrDefault(id, -1), _hub.State.TurboOn);
                if (!_rpmWatch.TryGetValue(id, out var w)) _rpmWatch[id] = w = new FanRpmWatch();
                if (w.Duty != duty)
                {
                    w.Duty = duty; w.ChangedAtMs = now; w.Samples.Clear(); w.Baseline = 0; w.Strikes = 0;
                    continue;
                }
                if (w.Baseline == 0)
                {
                    if (now - w.ChangedAtMs < RpmSettleMs || rpm <= 0) continue;
                    w.Samples.Add(rpm);
                    if (w.Samples.Count >= RpmBaselineSamples)
                    {
                        var sorted = w.Samples.OrderBy(x => x).ToList();
                        w.Baseline = sorted[sorted.Count / 2];
                    }
                    continue;
                }
                if (softwareMode && rpm > w.Baseline * 3 / 2 && rpm > w.Baseline + 400)
                {
                    w.Strikes++;
                    anyExcess = true;
                }
                else
                {
                    w.Strikes = 0;
                }
                if (w.Strikes >= RpmStrikesToReplay) abnormal = true;
            }
        }
        // Back near baseline in software mode: the episode is over, the next excess replays at once.
        if (!anyExcess && softwareMode) ResetRpmBackoff();
        if (!abnormal) return;
        string baselines;
        lock (_ctrlLock)
        {
            baselines = string.Join(" ", _rpmWatch.Select(kv => $"{kv.Key}:base={kv.Value.Baseline},duty={kv.Value.Duty}"));
            foreach (var w in _rpmWatch.Values) w.Strikes = 0;
        }
        // The replay also rewrites the pump, so a persistent excess is capped: the first replay of an
        // episode fires at once, later ones on a doubling interval.
        if (_rpmEpisodeArmed)
        {
            if (now < _rpmNextReplayAtMs) return;
            _rpmBackoffMs = Math.Min(_rpmBackoffMs * 2, RedriveMaxIntervalMs);
        }
        _rpmEpisodeArmed = true;
        _rpmNextReplayAtMs = now + _rpmBackoffMs;
        var logNow = _rpmLogAtMs == 0 || now - _rpmLogAtMs >= RpmLogIntervalMs;
        if (logNow)
        {
            _rpmLogAtMs = now;
            ServiceLog.Info($"[qseries-cooler] fan rpm above baseline at unchanged duty: {baselines} rpm=[{string.Join(", ", rpms.Select(kv => $"{kv.Key}={kv.Value}"))}] "
                + $"turbo={_hub.State.TurboOn} coolant={_hub.State.CoolantTempInC}/{_hub.State.CoolantTempOutC} "
                + $"port0={Convert.ToHexString(_hub.LastPort0Raw)} ch2={Convert.ToHexString(_hub.LastFanChannelRaw)}");
        }
        _logRpmAfterReplay = logNow;
        Redrive("fan rpm above baseline", logNow);
    }

    /// <summary>Heartbeat hook: resends the driven fan frames when this tick's poll succeeded in software mode; never switches mode.</summary>
    public void RefreshDrivenFans(bool pollSucceeded)
    {
        if (!pollSucceeded || !_hub.IsConnected || !_gates.Cooling) return;
        if (_hub.State.ControlMode != QSeriesCoolerProtocol.ControlModeSoftware) return;
        if (!HasDrivenChannels()) return;
        // Same lock order as Redrive: hub lock, then _ctrlLock, and never _curveLock.
        _hub.RunLocked(() =>
        {
            if (_hub.DesiredControlMode is byte pinned && pinned != QSeriesCoolerProtocol.ControlModeSoftware) return;
            var channels = new SortedSet<int>();
            lock (_ctrlLock)
            {
                foreach (var id in _softwareControlled)
                {
                    if (TryParseFanId(id, out var ch, out _, out _)) channels.Add(ch);
                }
            }
            foreach (var ch in channels) SendChannelFrame(ch, allowModeSwitch: false);
        });
    }

    private Dictionary<string, int> FanRpmsById()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var serial = _hub.State.Serial;
        void Add(int channel, IReadOnlyList<QSeriesLinkDevice> devices)
        {
            foreach (var dev in devices)
            {
                for (var i = 1; i <= dev.FanCount; i++)
                    map[FanId(serial, channel, dev.Slot, dev.FanCount, i)] = i - 1 < dev.FanRpm.Length ? dev.FanRpm[i - 1] : 0;
            }
        }
        Add(1, _hub.State.Channel1Devices);
        Add(2, _hub.State.Channel2Devices);
        return map;
    }

    private bool HasDrivenChannels()
    {
        lock (_ctrlLock) return _softwareControlled.Count > 0;
    }

    // Runs under the hub lock, so the pin and driven checks, the duty snapshot and every write are one
    // step: a release, pin or engine write cannot land between them. Pump first, as a normal fan write
    // does, so the mode switch carries the right pump byte.
    private void Redrive(string reason, bool log = true)
    {
        // Resolved before taking the hub lock: the curve read takes it too.
        var curve = StoredCurve();
        _hub.RunLocked(() =>
        {
            if (_hub.DesiredControlMode is byte pinned && pinned != QSeriesCoolerProtocol.ControlModeSoftware) return;
            bool pumpDriven; int pumpDuty;
            var channels = new SortedSet<int>();
            var duties = new List<string>();
            lock (_ctrlLock)
            {
                if (_softwareControlled.Count == 0) return;
                pumpDriven = _softwareControlled.Contains(PumpId(_hub.State.Serial, "pump"));
                pumpDuty = _pumpDuty;
                foreach (var id in _softwareControlled)
                {
                    if (TryParseFanId(id, out var ch, out _, out _))
                    {
                        channels.Add(ch);
                        duties.Add($"{id}={_fanDuty.GetValueOrDefault(id)}%");
                    }
                }
            }
            var rpms = string.Join(",", _hub.State.Channel1Devices.Concat(_hub.State.Channel2Devices)
                .SelectMany(d => d.FanRpm));
            if (log) ServiceLog.Info($"[qseries-cooler] re-drive ({reason}): pump={(pumpDriven ? pumpDuty + "%" : "curve")} fans=[{string.Join(" ", duties)}] rpm=[{rpms}]");
            if (pumpDriven) _hub.SetPumpSpeed(pumpDuty);
            else HoldPumpOnCurve(curve);
            foreach (var ch in channels) SendChannelFrame(ch);
        });
    }

    private bool HasPersistedAssignments()
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in GetFanChannels()) present.Add(ch.Id);
        var cooling = _store.Load().Cooling;
        foreach (var id in cooling.ManualSpeeds.Keys)
        {
            if (present.Contains(id)) return true;
        }
        foreach (var curve in cooling.Curves)
        {
            foreach (var o in curve.Outputs)
            {
                if (present.Contains(o.Id)) return true;
            }
        }
        return false;
    }

    /// <summary>The mode a released hub runs: the persisted choice, else firmware where the cooler has a curve.</summary>
    public byte HandBackMode()
    {
        var choice = _store.Load().Cooling.HubControlModes.GetValueOrDefault(_hub.DeviceId);
        if (choice == HandBackMotherboard) return QSeriesCoolerProtocol.ControlModeMotherboard;
        return _hub.SupportsFirmwareCurve
            ? QSeriesCoolerProtocol.ControlModeFirmware
            : QSeriesCoolerProtocol.ControlModeMotherboard;
    }

    // The "nothing driven" check runs under the hub lock (hub lock, then
    // _ctrlLock; no path takes them the other way round), so an engine claim
    // cannot slip between it and the control write.
    private void HandBack(bool dropUserPin)
    {
        if (!_hub.IsConnected) return;
        _hub.HandBackControlMode(HandBackMode(), NothingDriven, dropUserPin);
    }

    private bool NothingDriven()
    {
        lock (_ctrlLock) return _softwareControlled.Count == 0;
    }

    /// <summary>Remember a control-mode pick as the hub's hand-back: Motherboard or Firmware is stored, Software clears the entry (the next assignment implies it), Mix is a live mode only.</summary>
    public static void RecordHandBackChoice(IConfigStore store, string deviceId, byte mode)
    {
        store.Update(s =>
        {
            switch (mode)
            {
                case QSeriesCoolerProtocol.ControlModeMotherboard:
                    s.Cooling.HubControlModes[deviceId] = HandBackMotherboard;
                    break;
                case QSeriesCoolerProtocol.ControlModeFirmware:
                    s.Cooling.HubControlModes[deviceId] = HandBackFirmware;
                    break;
                case QSeriesCoolerProtocol.ControlModeSoftware:
                    s.Cooling.HubControlModes.Remove(deviceId);
                    break;
            }
        });
    }

    public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());

    // ── ICoolingProvider ──

    public IReadOnlyList<CoolingComponent> GetAll()
    {
        var serial = _hub.State.Serial;
        if (!_hub.IsConnected || string.IsNullOrEmpty(serial)) return Array.Empty<CoolingComponent>();

        var devices = new List<CoolingDevice>
        {
            new CoolingDevice
            {
                Id = PumpId(serial, "pump"),
                Name = "Pump",
                Type = "Pump",
                Rpm = _hub.State.PumpRpm,
                Temperature = _hub.State.CoolantTempInC,
                PumpTempIn = _hub.State.CoolantTempInC,
                PumpTempOut = _hub.State.CoolantTempOutC,
            },
        };
        if (_hub.State.HasPump2)
            devices.Add(new CoolingDevice { Id = PumpId(serial, "pump2"), Name = "Pump 2", Type = "Pump", Rpm = _hub.State.Pump2Rpm });
        AddChannelCoolingDevices(devices, serial, 1, _hub.State.Channel1Devices);
        AddChannelCoolingDevices(devices, serial, 2, _hub.State.Channel2Devices);

        return new[]
        {
            new CoolingComponent
            {
                Id = _hub.DeviceId,
                Name = _hub.ProductName,
                Type = _hub.Variant == QSeriesCoolerProtocol.VariantQ80 ? "Q80" : "Q60",
                Devices = devices,
            },
        };
    }

    private void AddChannelCoolingDevices(List<CoolingDevice> devices, string serial, int channel, IReadOnlyList<QSeriesLinkDevice> list)
    {
        foreach (var dev in list)
        {
            if (dev.FanCount <= 0) continue;
            for (var fanIdx = 1; fanIdx <= dev.FanCount; fanIdx++)
            {
                devices.Add(new CoolingDevice
                {
                    Id = FanId(serial, channel, dev.Slot, dev.FanCount, fanIdx),
                    Name = FanName(dev.Model, channel, dev.Slot, dev.FanCount, fanIdx),
                    Type = "Fan",
                    Rpm = fanIdx - 1 < dev.FanRpm.Length ? dev.FanRpm[fanIdx - 1] : 0,
                    Temperature = dev.TemperatureC,
                });
            }
        }
    }

    // ── Internals ──

    private void ApplyChannelWrite(string channelId, int duty)
    {
        var isPump = IsPumpControlId(channelId);
        var channel = 0;
        var isFan = !isPump && TryParseFanId(channelId, out channel, out _, out _);
        if (!isPump && !isFan) return;
        if (!_hub.IsConnected) return;

        // User pinned a non-software mode (BIOS = motherboard, FW Control =
        // firmware): swallow the duty write so the engine's next tick doesn't
        // flip the shared pump+fan hub back to software. Drop the channel from
        // the software-control set so GetFanChannels reports its pinned state.
        if (_hub.DesiredControlMode is byte pinned && pinned != QSeriesCoolerProtocol.ControlModeSoftware)
        {
            lock (_ctrlLock)
            {
                _softwareControlled.Remove(channelId);
            }
            return;
        }

        bool added;
        lock (_ctrlLock)
        {
            added = _softwareControlled.Add(channelId);
            if (isPump) _pumpDuty = duty; else _fanDuty[channelId] = duty;
        }
        // Later duty changes can come every tick under a Linear curve, so only a claim is logged.
        if (added) ServiceLog.Info($"[qseries-cooler] driving {channelId} at {duty}%");
        // Driving implies software control; latch it so a sibling channel's write
        // (or this one's next tick) isn't swallowed.
        _hub.MarkDesiredControlMode(QSeriesCoolerProtocol.ControlModeSoftware);
        if (isPump)
        {
            _hub.SetPumpSpeed(duty);
            return;
        }
        HoldPumpOnStoredCurve();

        SendChannelFrame(channel);
    }

    // Builds and sends one channel's full per-slot duty frame from the stored duties.
    private bool SendChannelFrame(int channel, bool allowModeSwitch = true)
    {
        // Snapshot once: reading the property twice in this method could observe two
        // different published lists if PollTelemetry runs concurrently.
        var devices = channel == 1 ? _hub.State.Channel1Devices : _hub.State.Channel2Devices;
        var serial = _hub.State.Serial;

        // BuildSetChannelFanSpeeds maps slotDuties[i] to wire block i = chain position
        // i+1 (legacy SmartHubCommandBase.SetFanSpeedByChannel indexes by position, and a
        // light strip still occupies a block even though it carries no duty). Index by
        // dev.Slot - 1, not by a compacted "fans only" position, or a duty meant for a
        // fan chained behind a strip lands in the strip's block instead.
        var maxSlot = 0;
        foreach (var dev in devices) if (dev.Slot > maxSlot) maxSlot = dev.Slot;
        var slots = new QSeriesCoolerProtocol.QSeriesFanSlotDuty[maxSlot];
        foreach (var dev in devices)
        {
            if (dev.FanCount <= 0) continue;
            var idx = dev.Slot - 1;
            if (idx < 0 || idx >= slots.Length) continue; // defensive: malformed slot index
            slots[idx] = new QSeriesCoolerProtocol.QSeriesFanSlotDuty(
                DutyOf(serial, channel, dev, 1),
                dev.FanCount >= 2 ? DutyOf(serial, channel, dev, 2) : 0,
                dev.FanCount >= 3 ? DutyOf(serial, channel, dev, 3) : 0);
        }
        return _hub.SetChannelFanSpeeds((byte)channel, slots, allowModeSwitch);
    }

    // Called before a fan frame (the first one switches the hub to software), on each heartbeat and
    // when a user pump duty is released. The hub decides under its lock whether to hold, and writes
    // only when the pump byte changes. An unreadable curve holds the pump at full.
    private void HoldPumpOnStoredCurve() => HoldPumpOnCurve(StoredCurve());

    private void HoldPumpOnCurve(QSeriesFirmwareCurvePoint[]? stored)
    {
        var curve = stored ?? Array.Empty<QSeriesFirmwareCurvePoint>();
        var inC = _hub.State.CoolantTempInC;
        var outC = _hub.State.CoolantTempOutC;
        float? coolant = inC is { } a ? (outC is { } b ? Math.Max(a, b) : a) : outC;
        _hub.HoldPumpOnCurve(curve, coolant, FansDrivenPumpNot);
    }

    // Read once per connect (OnHubConnected clears it) and again after the curve is rewritten.
    // Firmware without a stored curve uses the factory curve; a failed read retries after a pause.
    // Never holds _curveLock across hub I/O: the hub lock and _curveLock must not nest in either order.
    private QSeriesFirmwareCurvePoint[]? StoredCurve()
    {
        int version;
        lock (_curveLock)
        {
            version = _hub.FirmwareCurveVersion;
            if (version != _storedCurveVersion)
            {
                _storedCurveVersion = version;
                _storedCurve = null;
                _curveRetryAtMs = 0;
            }
            if (_storedCurve is { } cached) return cached;
            if (!_hub.SupportsFirmwareCurve)
            {
                var factory = QSeriesCoolerProtocol.DefaultFirmwareCurve();
                // Not cached until the version poll has answered, or a missed poll would pin the factory curve.
                if (!string.IsNullOrEmpty(_hub.State.FirmwareVersion)) _storedCurve = factory;
                return factory;
            }
            if (Environment.TickCount64 < _curveRetryAtMs) return null;
        }
        var ok = _hub.TryReadFirmwareCurve(out var points) && points.Length > 0;
        lock (_curveLock)
        {
            // A rewrite or reconnect during the read makes this result stale; use it once, cache nothing.
            if (version == _storedCurveVersion)
            {
                if (ok) _storedCurve = points;
                else _curveRetryAtMs = Environment.TickCount64 + CurveRetryMs;
            }
        }
        return ok ? points : null;
    }

    private int DutyOf(string serial, int channel, QSeriesLinkDevice dev, int fanIdx)
    {
        var id = FanId(serial, channel, dev.Slot, dev.FanCount, fanIdx);
        lock (_ctrlLock) return _fanDuty.TryGetValue(id, out var d) ? d : 0;
    }

    // A user who had a curve/profile bound to the pre-enumeration "qseries:<serial>:fans"
    // id must not silently lose fan control once it splits into per-fan channels. Runs
    // once the first time channel-2 fans enumerate for this serial (or confirms there is
    // nothing to migrate); a later reconnect of the same serial is a no-op. Covers every
    // per-channel binding that can carry a fan id EXCEPT FanNames, which names the old
    // aggregate specifically and must not be stamped onto five fans - that entry is just
    // deleted.
    private void MigrateLegacyFanAssignments(string serial, IReadOnlyList<QSeriesLinkDevice> channel2)
    {
        if (_legacyMigratedSerials.ContainsKey(serial)) return;

        var newIds = new List<string>();
        foreach (var dev in channel2)
        {
            if (dev.FanCount <= 0) continue;
            for (var fanIdx = 1; fanIdx <= dev.FanCount; fanIdx++)
                newIds.Add(FanId(serial, 2, dev.Slot, dev.FanCount, fanIdx));
        }
        if (newIds.Count == 0) return; // channel 2 hasn't enumerated yet; retry next call

        var legacyId = $"{IdPrefix}{serial}:{LegacyFanId}";
        var settings = _store.Load();
        var cooling = settings.Cooling;
        var anyLegacyBinding =
            cooling.ManualSpeeds.ContainsKey(legacyId) ||
            cooling.CustomManualSpeeds.ContainsKey(legacyId) ||
            cooling.FanOffsets.ContainsKey(legacyId) ||
            cooling.FanPinOverrides.ContainsKey(legacyId) ||
            cooling.FanRoles.ContainsKey(legacyId) ||
            cooling.CustomFanCurveAssignments.ContainsKey(legacyId) ||
            cooling.UncontrolledFanChannels.Contains(legacyId) ||
            (cooling.FanChannelOrder?.Contains(legacyId) ?? false) ||
            cooling.FanNames.ContainsKey(legacyId) ||
            cooling.Curves.Exists(c => c.Outputs.Exists(o => o.Id == legacyId)) ||
            cooling.Presets.Exists(p =>
                p.FanCurveAssignments.ContainsKey(legacyId) ||
                p.ManualSpeeds.ContainsKey(legacyId) ||
                p.FanOffsets.ContainsKey(legacyId));

        if (anyLegacyBinding)
        {
            using var cause = CoolingChangeCause.Begin(CoolingChangeCause.FanIdUpdate);
            _store.Update(s =>
            {
                MigrateMap(s.Cooling.ManualSpeeds, legacyId, newIds);
                MigrateMap(s.Cooling.CustomManualSpeeds, legacyId, newIds);
                MigrateMap(s.Cooling.FanOffsets, legacyId, newIds);
                MigrateMap(s.Cooling.FanPinOverrides, legacyId, newIds);
                MigrateMap(s.Cooling.FanRoles, legacyId, newIds);
                MigrateMap(s.Cooling.CustomFanCurveAssignments, legacyId, newIds);
                MigrateIdList(s.Cooling.UncontrolledFanChannels, legacyId, newIds);
                MigrateOrderList(s.Cooling.FanChannelOrder, legacyId, newIds);
                s.Cooling.FanNames.Remove(legacyId);

                s.Cooling.ClearHeal("qseries-migration");
                foreach (var curve in s.Cooling.Curves)
                {
                    var legacyOutput = curve.Outputs.Find(o => o.Id == legacyId);
                    if (legacyOutput is null) continue;
                    curve.Outputs.RemoveAll(o => o.Id == legacyId);
                    foreach (var id in newIds)
                    {
                        if (!curve.Outputs.Exists(o => o.Id == id))
                            curve.Outputs.Add(new CurveOutputDocument { Id = id, Type = legacyOutput.Type });
                    }
                }
                foreach (var preset in s.Cooling.Presets)
                {
                    MigrateMap(preset.FanCurveAssignments, legacyId, newIds);
                    MigrateMap(preset.ManualSpeeds, legacyId, newIds);
                    MigrateMap(preset.FanOffsets, legacyId, newIds);
                }
            });
        }
        _legacyMigratedSerials.TryAdd(serial, 0);
    }

    // Replaces legacyId with newIds in a fan-id-keyed map, copying the legacy value onto every new id.
    private static void MigrateMap<TValue>(Dictionary<string, TValue> map, string legacyId, IReadOnlyList<string> newIds)
    {
        if (!map.TryGetValue(legacyId, out var value)) return;
        map.Remove(legacyId);
        foreach (var id in newIds) map[id] = value;
    }

    // Replaces legacyId with newIds in an unordered fan-id list.
    private static void MigrateIdList(List<string> list, string legacyId, IReadOnlyList<string> newIds)
    {
        if (!list.Remove(legacyId)) return;
        foreach (var id in newIds)
            if (!list.Contains(id)) list.Add(id);
    }

    // Replaces legacyId with newIds in place, preserving display order.
    private static void MigrateOrderList(List<string>? list, string legacyId, IReadOnlyList<string> newIds)
    {
        if (list is null) return;
        var idx = list.IndexOf(legacyId);
        if (idx < 0) return;
        list.RemoveAt(idx);
        foreach (var id in newIds)
        {
            if (list.Contains(id)) continue;
            list.Insert(idx, id);
            idx++;
        }
    }

    private static string PumpId(string serial, string suffix) => $"{IdPrefix}{serial}:{suffix}";

    private static string FanId(string serial, int channel, int slot, int fanCount, int fanIdx) =>
        fanCount <= 1 ? $"{IdPrefix}{serial}:p{channel}:{slot}" : $"{IdPrefix}{serial}:p{channel}:{slot}:{fanIdx}";

    private static string FanName(string model, int channel, int slot, int fanCount, int fanIdx) =>
        fanCount <= 1 ? $"{model} (Port {channel} #{slot})" : $"{model} (Port {channel} #{slot}-{fanIdx})";

    // channelId shape: "qseries:<serial>:p<channel>:<slot>[:<fanIdx>]", channel restricted
    // to the two physical Nexus Link connectors this hub actually has.
    private static bool TryParseFanId(string channelId, out int channel, out int slot, out int fanIdx)
    {
        channel = 0; slot = 0; fanIdx = 1;
        if (!IsQSeriesId(channelId)) return false;
        var parts = channelId.Split(':');
        if (parts.Length < 4 || parts.Length > 5) return false;
        var portPart = parts[2];
        if (portPart.Length < 2 || portPart[0] != 'p') return false;
        if (!int.TryParse(portPart.AsSpan(1), out channel)) return false;
        if (channel != 1 && channel != 2) return false;
        if (!int.TryParse(parts[3], out slot)) return false;
        if (parts.Length == 5 && !int.TryParse(parts[4], out fanIdx)) return false;
        return true;
    }
}
