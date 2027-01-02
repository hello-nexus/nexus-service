using System;
using System.Collections.Generic;

namespace Nexus.Service.Cooling;

/// <summary>What a blocked RAM temperature means for one curve this tick; ordered by severity.</summary>
internal enum RamLoss
{
    None,

    /// <summary>Inside the grace ticks: the curve keeps its last output.</summary>
    Held,

    /// <summary>The safe floor applies, from the end of the grace until reads have been good for the recovery period.</summary>
    Floored,
}

/// <summary>
/// The safe speed of curves whose RAM temperature reads are refused or paused, directly or through a mix.
/// Written by the engine tick; <see cref="Clear"/> can come from a route thread, hence the lock.
/// </summary>
internal sealed class RamReadFloor
{
    /// <summary>Unbroken good reads that end the floor: well past the few refusals that start it, and far below the pause between two probes of a blocked bus.</summary>
    internal const int RecoverySeconds = 30;

    private sealed class Source
    {
        public required string SensorId;
        public required int HoldTicks;
        public int Misses;
        public int GoodReads;
        public bool Floored;
    }

    private sealed class Floor
    {
        // Duty per channel when the reads were lost, taken once per episode.
        public Dictionary<string, double>? AtLoss;
        // The floor in force; once inactive it runs down to the curve at the curve's own slew rate.
        public Dictionary<string, double>? Duty;
        public bool Active;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Floor> _floors = new(StringComparer.Ordinal);

    /// <summary>
    /// Records this tick's read of a temperature curve's source. <paramref name="holdLast"/>: a mix still uses the curve's last output,
    /// for the grace ticks of the first loss, and after a good read inside an episode for <paramref name="holdTicks"/>, so alternating reads do not swing the mix.
    /// </summary>
    internal RamLoss Observe(string curveId, string sensorId, bool read, bool blocked, bool readLastTick, int graceTicks, int holdTicks, int recoveryTicks, out bool holdLast)
    {
        holdLast = false;
        lock (_gate)
        {
            if (_sources.TryGetValue(curveId, out var source) && source.SensorId != sensorId)
            {
                _sources.Remove(curveId);
                source = null;
            }
            if (blocked)
            {
                if (source is null)
                {
                    source = new Source { SensorId = sensorId, HoldTicks = readLastTick ? graceTicks - 1 : 0 };
                    _sources[curveId] = source;
                }
                source.Misses++;
                source.GoodReads = 0;
                source.Floored |= source.Misses >= graceTicks;
                holdLast = source.Misses <= source.HoldTicks;
                return source.Floored ? RamLoss.Floored : RamLoss.Held;
            }
            if (source is null)
            {
                return RamLoss.None;
            }
            // A source that is missing without being blocked (RAM temperatures switched off, stick gone) ends the episode at once.
            if (!read || !source.Floored || ++source.GoodReads >= recoveryTicks)
            {
                _sources.Remove(curveId);
                return RamLoss.None;
            }
            source.Misses = 0;
            source.HoldTicks = holdTicks;
            return RamLoss.Floored;
        }
    }

    /// <summary>
    /// Moves the curve's floor to this tick's state: true when the safe speed starts, false when it ends, null when neither.
    /// <paramref name="unreadable"/> with no RAM loss drops the floor, because the missing-source rule holds the fans then.
    /// </summary>
    internal bool? Track(string curveId, RamLoss loss, bool unreadable, IEnumerable<string> channels, Func<string, double> dutyNow)
    {
        lock (_gate)
        {
            _floors.TryGetValue(curveId, out var floor);
            if (loss == RamLoss.None)
            {
                if (floor is null)
                {
                    return null;
                }
                var ended = floor.Active;
                floor.Active = false;
                floor.AtLoss = null;
                if (unreadable || floor.Duty is null)
                {
                    _floors.Remove(curveId);
                }
                return ended ? false : null;
            }

            if (floor is null)
            {
                floor = new Floor();
                _floors[curveId] = floor;
            }
            floor.AtLoss ??= new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var id in channels)
            {
                if (!floor.AtLoss.ContainsKey(id))
                {
                    floor.AtLoss[id] = Math.Max(CurveEngine.MissingSourceDuty, dutyNow(id));
                }
            }
            if (loss != RamLoss.Floored || floor.Active)
            {
                return null;
            }
            floor.Duty = floor.AtLoss;
            floor.Active = true;
            return true;
        }
    }

    /// <summary>The duty after the curve's floor. Call once per channel and tick: a floor that ended steps down by <paramref name="releaseStep"/>.</summary>
    internal int Apply(string curveId, string channelId, int duty, double releaseStep)
    {
        lock (_gate)
        {
            if (!_floors.TryGetValue(curveId, out var floor) || floor.Duty is null || !floor.Duty.TryGetValue(channelId, out var min))
            {
                return duty;
            }
            if (!floor.Active)
            {
                min -= releaseStep;
                if (min <= duty)
                {
                    floor.Duty.Remove(channelId);
                    return duty;
                }
                floor.Duty[channelId] = min;
            }
            return Math.Max(duty, CoolingSafety.ClampDuty((int)Math.Round(min)));
        }
    }

    internal bool Tracks(string curveId)
    {
        lock (_gate) { return _floors.ContainsKey(curveId); }
    }

    internal bool IsActive(string curveId)
    {
        lock (_gate)
        {
            return _floors.TryGetValue(curveId, out var floor) && floor.Active;
        }
    }

    internal void Retain(HashSet<string> curves, HashSet<string> temperatureCurves)
    {
        lock (_gate)
        {
            foreach (var id in _sources.Keys)
            {
                if (!temperatureCurves.Contains(id))
                {
                    _sources.Remove(id);
                }
            }
            foreach (var id in _floors.Keys)
            {
                if (!curves.Contains(id))
                {
                    _floors.Remove(id);
                }
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _sources.Clear();
            _floors.Clear();
        }
    }
}
