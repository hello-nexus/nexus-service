using System;
using System.Collections.Generic;
using System.Text;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Platform;

namespace Nexus.Service.Sensors.Astral;

/// <summary>
/// Per-adapter gate + cache for the Astral 12VHPWR supplement. Detection is
/// list-free: any NVIDIA GPU whose PCI subsystem vendor is ASUS gets probed
/// for the Astral power-monitor IC; a failed probe (non-Astral ASUS card, or
/// any NVAPI error) leaves the adapter with no synthesized sensors. AIB name
/// enrichment (<see cref="AstralAibVendors"/>) applies to every recognized
/// vendor regardless of whether the Astral probe ever succeeds.
///
/// State is keyed by the stable LHM hardware id and belongs to one card object;
/// a new card under a reused id starts fresh. Every read asks the caller's
/// index source for the GPU's current NvAPI_EnumPhysicalGPUs position, which
/// IAstralNvApiClient re-enumerates per call, so a rescan that reorders GPUs
/// never points a read at another card.
/// </summary>
internal sealed class AstralGpuSupplement : IDisposable
{
    // The G-sensor retry delay doubles per miss up to this many doublings.
    private const int MaxGSensorBackoffShift = 6;
    // The GPU list counts as driving the read while it probed within this many intervals.
    internal const int ExternalSilenceIntervals = 3;
    // A card that has not answered for this many intervals drops the fallback to the slow retry.
    private const int LapseIntervals = 60;
    private static readonly TimeSpan SlowRetry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TickWarnEvery = TimeSpan.FromMinutes(1);

    private readonly IAstralNvApiClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _probeInterval;
    private readonly AstralMonitor? _monitor;
    private readonly object _lock = new();
    private readonly long _stamp0;
    private readonly DateTimeOffset _wall0;
    private ITimer? _fallback;
    private bool _disposed;
    private bool _slow;
    private bool _lapseLogged;
    private DateTimeOffset _lastTickWarn = DateTimeOffset.MinValue;
    private readonly Dictionary<string, GpuState> _states = new();

    public AstralGpuSupplement(IAstralNvApiClient client, AstralMonitor? monitor = null)
        : this(client, TimeProvider.System, TimeSpan.FromSeconds(1), monitor)
    {
    }

    internal AstralGpuSupplement(IAstralNvApiClient client, TimeProvider timeProvider, TimeSpan probeInterval, AstralMonitor? monitor = null)
    {
        _monitor = monitor;
        monitor?.ProbeInterval = probeInterval;
        _stamp0 = timeProvider.GetTimestamp();
        _wall0 = timeProvider.GetUtcNow();
        _client = client;
        _timeProvider = timeProvider;
        _probeInterval = probeInterval;
    }

    private sealed class GpuState
    {
        public object Card = null!;
        public Func<int> AdapterIndex = () => -1;
        public bool HasSubSystemId;
        public uint SubSystemId;
        public DateTimeOffset NextProbeUtc;
        public bool LoggedFirstAttempt;
        public bool LoggedFirstGSensor;
        public int GSensorMisses;
        public DateTimeOffset NextGSensorUtc;
        public string HwId = "";
        public string HwName = "";
        public string? Name;
        public string? CalibrationKey;
        public DateTimeOffset DrivenUtc;
        public DateTimeOffset LastGoodUtc;
        public AstralTelemetryParser.AstralReadout? LastReadout;
    }

    /// <summary>
    /// AIB-enriched display name for the NVIDIA GPU <paramref name="hwId"/> (LHM hardware object <paramref name="card"/>), whose current NVAPI index <paramref name="adapterIndex"/> returns (-1 once gone).
    /// Returns <paramref name="lhmName"/> unchanged when the subsystem vendor
    /// can't be read or isn't recognized.
    /// </summary>
    public string EnrichName(string hwId, object card, Func<int> adapterIndex, string lhmName)
    {
        // LibreHardwareSensorProvider is a DI singleton; GetGpus() is called
        // from both the monitoring broadcaster's background loop and HTTP
        // request threads, so all reads/writes of _states go through this lock.
        lock (_lock)
        {
            if (!TryGetState(hwId, card, adapterIndex, out var state))
            {
                return lhmName;
            }
            return AstralAibVendors.EnrichName(lhmName, state.SubSystemId, state.LastReadout.HasValue);
        }
    }

    /// <summary>
    /// Appends the Astral 12VHPWR sensors to <paramref name="result"/> if this
    /// adapter's subsystem vendor is ASUS and a probe has ever succeeded.
    /// Probes at most once per <see cref="_probeInterval"/> per adapter.
    /// </summary>
    public void AppendSensors(string hwId, object card, Func<int> adapterIndex, string hwName, List<HardwareSensor> result)
    {
        Span<float> amps = stackalloc float[AstralTelemetryParser.PinCount];
        Delivery delivery = default;
        lock (_lock)
        {
            if (!TryGetState(hwId, card, adapterIndex, out var state))
            {
                return;
            }

            if ((state.SubSystemId & 0xFFFF) != AstralAibVendors.AsusVendorId)
            {
                return;
            }

            state.HwName = hwName;
            var now = Mono();
            if (now >= state.NextProbeUtc)
            {
                state.NextProbeUtc = now + _probeInterval;
                state.DrivenUtc = now;
                delivery = ReadAndPrepare(state, now, amps);
            }

            if (state.LastReadout is { } readout)
            {
                AstralSensorBuilder.Append(hwId, hwName, readout, result);
                _monitor?.AppendLevelSensors(hwId, hwName, result);
            }
        }

        // The monitor writes settings and raises alerts, so it runs outside the lock.
        Deliver(delivery, amps);
    }

    // Everything the monitor is handed after a read, resolved under the lock.
    private readonly record struct Delivery(
        string HwId, string Name, string Key, bool Pins, AstralAngles? Angles);

    // Probes the card. Only a successful read is handed on: a failed one must not
    // replay the retained readout as a fresh sample. The G-sensor backs off after misses.
    private Delivery ReadAndPrepare(GpuState state, DateTimeOffset now, Span<float> amps)
    {
        var index = state.AdapterIndex();
        if (index < 0)
        {
            // The GPU is gone; one that takes its id later starts fresh.
            _states.Remove(state.HwId);
            return default;
        }
        if (!Probe(state, index, out var readout) || _monitor is null)
        {
            return default;
        }

        state.LastGoodUtc = now;
        EnsureFallback();
        state.Name ??= AstralAibVendors.EnrichName(state.HwName, state.SubSystemId, true);
        state.CalibrationKey ??= CalibrationKey(state.HwId, state.SubSystemId);
        for (var i = 0; i < amps.Length; i++)
        {
            amps[i] = readout.Pins[i].CurrentAmps;
        }

        AstralAngles? angles = null;
        if (now >= state.NextGSensorUtc)
        {
            var ok = _client.TryReadGSensorBlock(index, out var block);
            angles = ok ? AstralGSensorParser.Parse(block) : null;
            if (!state.LoggedFirstGSensor)
            {
                state.LoggedFirstGSensor = true;
                ServiceLog.Info($"[astral] gpu{index} first G-sensor read {(angles is null ? "failed" : "ok")}, raw={Convert.ToHexString(block)}");
            }
            if (angles is null)
            {
                state.GSensorMisses = Math.Min(state.GSensorMisses + 1, MaxGSensorBackoffShift);
                state.NextGSensorUtc = now + TimeSpan.FromSeconds(1 << state.GSensorMisses);
            }
            else
            {
                state.GSensorMisses = 0;
            }
        }
        return new Delivery(state.HwId, state.Name, state.CalibrationKey, true, angles);
    }

    private void Deliver(Delivery d, ReadOnlySpan<float> amps)
    {
        if (!d.Pins || _monitor is null)
        {
            return;
        }
        _monitor.Feed(d.HwId, d.Name, d.Key, amps);
        if (d.Angles is { } a)
        {
            _monitor.FeedAngles(d.HwId, a);
        }
    }

    // A card is protected only while its pins are read. The GPU list drives the read when
    // something asks for it; this timer covers the rest. It exists only once a card has
    // answered, reads nothing while the list is driving, and slows to a retry once the card
    // stops answering so protection resumes on its own.
    private void EnsureFallback()
    {
        if (_disposed)
        {
            return;
        }
        if (_fallback is null)
        {
            _fallback = _timeProvider.CreateTimer(_ => FallbackTick(), null, _probeInterval, _probeInterval);
        }
        else if (_slow)
        {
            _slow = false;
            _fallback.Change(_probeInterval, _probeInterval);
            if (_lapseLogged)
            {
                _lapseLogged = false;
                ServiceLog.Info("[astral] card answers again, power protection resumed");
            }
        }
    }

    // Scheduling runs on the monotonic clock so a wall-clock step never stalls reads.
    private DateTimeOffset Mono() => _wall0 + _timeProvider.GetElapsedTime(_stamp0);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _fallback?.Dispose();
            _fallback = null;
        }
    }

    internal void FallbackTick()
    {
        try
        {
            TickCore();
        }
        catch (Exception ex)
        {
            var now = Mono();
            if (now - _lastTickWarn >= TickWarnEvery)
            {
                _lastTickWarn = now;
                ServiceLog.Warn($"[astral] fallback read failed: {ex.Message}");
            }
            // A read that throws every tick counts as a card that stopped answering.
            try
            {
                lock (_lock)
                {
                    SlowIfLapsed(now);
                }
            }
            catch (Exception inner)
            {
                ServiceLog.Warn($"[astral] fallback backoff failed: {inner.Message}");
            }
        }
    }

    private void TickCore()
    {
        Span<float> amps = stackalloc float[AstralTelemetryParser.PinCount];
        while (true)
        {
            Delivery delivery;
            lock (_lock)
            {
                var now = Mono();
                var state = NextFallbackState(now);
                if (state is null)
                {
                    SlowIfLapsed(now);
                    return;
                }
                state.NextProbeUtc = now + _probeInterval;
                delivery = ReadAndPrepare(state, now, amps);
            }
            Deliver(delivery, amps);
        }
    }

    private void SlowIfLapsed(DateTimeOffset now)
    {
        if (_fallback is null || _slow || AnyAnswering(now))
        {
            return;
        }
        _slow = true;
        _fallback.Change(SlowRetry, SlowRetry);
        if (_monitor?.ShutdownEnabled() == true)
        {
            _lapseLogged = true;
            ServiceLog.Warn("[astral] card stopped answering: power protection is paused until it answers again");
        }
    }

    private GpuState? NextFallbackState(DateTimeOffset now)
    {
        foreach (var state in _states.Values)
        {
            // A tick that fires a little early still reads; the margin is less than one interval so a read never repeats within a tick.
            if (state.LastReadout is not null && now + _probeInterval / 2 >= state.NextProbeUtc && now - state.DrivenUtc >= _probeInterval * ExternalSilenceIntervals)
            {
                return state;
            }
        }
        return null;
    }

    private bool AnyAnswering(DateTimeOffset now)
    {
        foreach (var state in _states.Values)
        {
            if (state.LastReadout is not null && now - state.LastGoodUtc < _probeInterval * LapseIntervals)
            {
                return true;
            }
        }
        return false;
    }

    // The id's number is unique among present GPUs and equals the NVAPI index at startup, so keys saved before ids
    // were made unique still match.
    internal static string CalibrationKey(string hwId, uint subSystemId)
    {
        var slash = hwId.LastIndexOf('/');
        var tail = slash >= 0 ? hwId[(slash + 1)..] : hwId;
        return $"gpu{tail}:{subSystemId:X8}";
    }

    private bool TryGetState(string hwId, object card, Func<int> adapterIndex, out GpuState state)
    {
        state = null!;
        var index = adapterIndex();
        if (string.IsNullOrEmpty(hwId) || index < 0)
        {
            return false;
        }

        if (!_states.TryGetValue(hwId, out var existing) || !ReferenceEquals(existing.Card, card))
        {
            existing = new GpuState { HwId = hwId, Card = card };
            _states[hwId] = existing;
        }
        state = existing;
        state.AdapterIndex = adapterIndex;

        if (!state.HasSubSystemId && _client.TryGetPciSubsystemId(index, out var subSystemId))
        {
            state.HasSubSystemId = true;
            state.SubSystemId = subSystemId;
        }

        return state.HasSubSystemId;
    }

    private bool Probe(GpuState state, int adapterIndex, out AstralTelemetryParser.AstralReadout readout)
    {
        var ok = _client.TryReadAstralBlock(adapterIndex, out var block);
        AstralTelemetryParser.AstralReadout? parsed = null;
        if (ok)
        {
            try
            {
                parsed = AstralTelemetryParser.Parse(block);
            }
            catch (ArgumentException)
            {
                ok = false;
            }
        }

        if (!state.LoggedFirstAttempt)
        {
            state.LoggedFirstAttempt = true;
            LogFirstAttempt(adapterIndex, ok, block, parsed);
        }

        if (ok)
        {
            state.LastReadout = parsed;
        }
        readout = parsed.GetValueOrDefault();
        return ok;
    }

    private static void LogFirstAttempt(
        int adapterIndex, bool ok, byte[] block, AstralTelemetryParser.AstralReadout? readout)
    {
        var hex = Convert.ToHexString(block);
        if (!ok || readout is not { } r)
        {
            ServiceLog.Info($"[astral] gpu{adapterIndex} first 0x56 read failed, raw={hex}");
            return;
        }

        var summary = new StringBuilder();
        for (var i = 0; i < r.Pins.Length; i++)
        {
            var pin = r.Pins[i];
            summary.Append($"pin{i + 1}={pin.VoltageVolts:F3}V/{pin.CurrentAmps:F3}A ");
        }
        summary.Append($"connector={r.ConnectorCurrentAmps:F3}A/{r.ConnectorPowerWatts:F1}W");

        ServiceLog.Info($"[astral] gpu{adapterIndex} first 0x56 read ok, raw={hex}, {summary}");
    }
}
