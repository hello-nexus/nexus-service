using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Calendar.Ics;

/// <summary>Converts wall-clock times in one zone to and from instants.</summary>
internal interface IIcsZone
{
    /// <summary>A wall time inside a spring-forward gap resolves as if the clock had already moved.</summary>
    long LocalToUtcMs(DateTime local);

    DateTime UtcMsToLocal(long utcMs);
}

internal sealed class TimeZoneInfoZone : IIcsZone
{
    private readonly TimeZoneInfo _tz;

    public TimeZoneInfoZone(TimeZoneInfo tz) => _tz = tz;

    public long LocalToUtcMs(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (_tz.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }
        var utc = TimeZoneInfo.ConvertTimeToUtc(local, _tz);
        return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    public DateTime UtcMsToLocal(long utcMs) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(utcMs).UtcDateTime, _tz);
}

/// <summary>A zone built from the feed's own VTIMEZONE observances.</summary>
internal sealed class VTimeZoneZone : IIcsZone
{
    private readonly IcsZoneDef _def;
    private readonly int _initialOffset;
    private readonly List<(DateTime OnsetLocal, int OffsetTo, int OffsetFrom)> _staticTransitions;
    private readonly List<int> _untilYears;
    private readonly Dictionary<int, List<(DateTime OnsetLocal, int OffsetTo, int OffsetFrom)>> _byYear = new();

    public VTimeZoneZone(IcsZoneDef def)
    {
        _def = def;
        _initialOffset = def.Observances.OrderBy(o => o.StartTicks).First().OffsetFromSeconds;
        _staticTransitions = new List<(DateTime, int, int)>();
        var untilYears = new HashSet<int>();
        var maxDate = new DateTime(9998, 12, 31, 23, 59, 59);
        foreach (var o in def.Observances)
        {
            var start = new DateTime(Math.Clamp(o.StartTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Unspecified);
            _staticTransitions.Add((start, o.OffsetToSeconds, o.OffsetFromSeconds));
            foreach (var r in o.RdateTicks)
            {
                var rd = new DateTime(Math.Clamp(r, 0, DateTime.MaxValue.Ticks), DateTimeKind.Unspecified);
                _staticTransitions.Add((rd, o.OffsetToSeconds, o.OffsetFromSeconds));
            }
            if (o.Rrule is not null)
            {
                var rule = RecurrenceRule.Parse(o.Rrule);
                if (rule.Supported)
                {
                    var until = TryUntil(rule.Until, o.OffsetFromSeconds);
                    if (rule.Count is not null)
                    {
                        foreach (var onset in RecurrenceExpander.Expand(start, rule, until, start, until ?? maxDate))
                        {
                            _staticTransitions.Add((onset, o.OffsetToSeconds, o.OffsetFromSeconds));
                        }
                    }
                    else if (until is { } u)
                    {
                        untilYears.Add(u.Year);
                    }
                }
            }
        }
        _staticTransitions.Sort((a, b) => a.OnsetLocal.CompareTo(b.OnsetLocal));
        _untilYears = untilYears.ToList();
    }

    public static bool IsSupported(IcsZoneDef def) =>
        def.Observances.Count > 0 && def.Observances.All(o => !o.OffsetsMissing && (o.Rrule is null || RecurrenceRule.Parse(o.Rrule).Supported));

    public long LocalToUtcMs(DateTime local)
    {
        var offset = OffsetForConversion(local);
        var utcTicks = local.Ticks - offset * TimeSpan.TicksPerSecond;
        return new DateTimeOffset(new DateTime(Math.Clamp(utcTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    }

    public DateTime UtcMsToLocal(long utcMs)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(utcMs).UtcDateTime;
        // The offset in effect for the instant: accept any candidate offset that maps back to a
        // real wall time (rejecting spring-forward gaps and accepting both passes of a fall-back overlap).
        foreach (var offset in CandidateOffsets(utc.Year))
        {
            var local = utc.AddSeconds(offset);
            if (!IsInSpringForwardGap(local)
                && (OffsetForLocal(local) == offset || FallBackOverlapOffset(local) == offset))
            {
                return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            }
        }
        return DateTime.SpecifyKind(utc.AddSeconds(OffsetForLocal(utc)), DateTimeKind.Unspecified);
    }

    private bool IsInSpringForwardGap(DateTime local)
    {
        var (onset, offsetTo, offsetFrom, found) = LatestTransition(local);
        return found && offsetTo > offsetFrom && local < onset.AddSeconds(offsetTo - offsetFrom);
    }

    private IEnumerable<int> CandidateOffsets(int year)
    {
        var seen = new HashSet<int>();
        foreach (var t in Transitions(year))
        {
            if (seen.Add(t.OffsetTo))
            {
                yield return t.OffsetTo;
            }
        }
        foreach (var o in _def.Observances)
        {
            if (seen.Add(o.OffsetToSeconds))
            {
                yield return o.OffsetToSeconds;
            }
        }
    }

    /// <summary>
    /// The offset for converting a wall time to an instant. Matches <see cref="TimeZoneInfoZone"/>:
    /// a wall time inside a spring-forward gap uses the pre-transition offset (shifting forward),
    /// and an ambiguous wall time inside a fall-back overlap uses the post-transition (standard) offset.
    /// </summary>
    private int OffsetForConversion(DateTime local)
    {
        var (onset, offsetTo, offsetFrom, found) = LatestTransition(local);
        if (found && offsetTo > offsetFrom && local < onset.AddSeconds(offsetTo - offsetFrom))
        {
            return offsetFrom;
        }
        if (FallBackOverlapOffset(local) is { } fallBackOffset)
        {
            return fallBackOffset;
        }
        return found ? offsetTo : _initialOffset;
    }

    private int? FallBackOverlapOffset(DateTime local)
    {
        int? match = null;
        DateTime bestOnset = default;
        void Consider((DateTime OnsetLocal, int OffsetTo, int OffsetFrom) t)
        {
            if (t.OnsetLocal > local
                && t.OffsetTo < t.OffsetFrom
                && local >= t.OnsetLocal.AddSeconds(t.OffsetTo - t.OffsetFrom)
                && (match is null || t.OnsetLocal < bestOnset))
            {
                bestOnset = t.OnsetLocal;
                match = t.OffsetTo;
            }
        }
        var nextStatic = LastStaticAtOrBefore(local) + 1;
        if (nextStatic >= 0 && nextStatic < _staticTransitions.Count)
        {
            Consider(_staticTransitions[nextStatic]);
        }
        for (var y = local.Year; y <= Math.Min(9998, local.Year + 1); y++)
        {
            foreach (var t in Transitions(y))
            {
                Consider(t);
            }
        }
        return match;
    }

    private (DateTime Onset, int OffsetTo, int OffsetFrom, bool Found) LatestTransition(DateTime local)
    {
        // Transitions are in the wall time of the offset they leave, so the latest one at or before
        // the wall time decides the offset. Check precomputed static/COUNT transitions by binary search,
        // open-ended RRULE transitions in neighbouring years, and any RRULE UNTIL year so a rule that
        // ended in a prior year still governs later years.
        var best = default((DateTime OnsetLocal, int OffsetTo, int OffsetFrom));
        var found = false;
        void Consider((DateTime OnsetLocal, int OffsetTo, int OffsetFrom) t)
        {
            if (t.OnsetLocal <= local && (!found || t.OnsetLocal > best.OnsetLocal))
            {
                best = t;
                found = true;
            }
        }
        var staticIdx = LastStaticAtOrBefore(local);
        if (staticIdx >= 0)
        {
            Consider(_staticTransitions[staticIdx]);
        }
        for (var y = local.Year - 1; y <= local.Year; y++)
        {
            foreach (var t in Transitions(y))
            {
                Consider(t);
            }
        }
        foreach (var uy in _untilYears)
        {
            if (uy < local.Year - 1)
            {
                foreach (var t in Transitions(uy))
                {
                    Consider(t);
                }
            }
        }
        return (best.OnsetLocal, best.OffsetTo, best.OffsetFrom, found);
    }

    private int LastStaticAtOrBefore(DateTime local)
    {
        int lo = 0, hi = _staticTransitions.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_staticTransitions[mid].OnsetLocal <= local)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    private int OffsetForLocal(DateTime local)
    {
        var (_, offsetTo, _, found) = LatestTransition(local);
        return found ? offsetTo : _initialOffset;
    }

    private List<(DateTime OnsetLocal, int OffsetTo, int OffsetFrom)> Transitions(int year)
    {
        lock (_byYear)
        {
            if (_byYear.TryGetValue(year, out var cached))
            {
                return cached;
            }
        }
        var list = new List<(DateTime, int, int)>();
        var from = new DateTime(Math.Max(1, year), 1, 1);
        var to = new DateTime(Math.Min(9998, year), 12, 31, 23, 59, 59);
        foreach (var o in _def.Observances)
        {
            var start = new DateTime(Math.Clamp(o.StartTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Unspecified);
            if (o.Rrule is not null && start <= to)
            {
                var rule = RecurrenceRule.Parse(o.Rrule);
                if (rule.Supported && rule.Count is null)
                {
                    DateTime? until = TryUntil(rule.Until, o.OffsetFromSeconds);
                    foreach (var onset in RecurrenceExpander.Expand(start, rule, until, from, to))
                    {
                        list.Add((onset, o.OffsetToSeconds, o.OffsetFromSeconds));
                    }
                }
            }
        }
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        lock (_byYear)
        {
            _byYear[year] = list;
        }
        return list;
    }

    private static DateTime? TryUntil(string? until, int offsetFromSeconds)
    {
        if (until is not null && IcsParser.TryDateTime(until, out var ticks, out var utc, out _))
        {
            var dt = new DateTime(ticks, DateTimeKind.Unspecified);
            return utc ? dt.AddSeconds(offsetFromSeconds) : dt;
        }
        return null;
    }
}

internal sealed class FixedUtcZone : IIcsZone
{
    public static readonly FixedUtcZone Instance = new();

    public long LocalToUtcMs(DateTime local) =>
        new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public DateTime UtcMsToLocal(long utcMs) =>
        DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeMilliseconds(utcMs).UtcDateTime, DateTimeKind.Unspecified);
}

/// <summary>
/// Looks a TZID up in this order: the feed's own VTIMEZONE (authoritative for
/// the feed, so provider tzdata updates apply even when the host OS or name
/// map lags behind), the host's own database, the Windows/IANA name map, then
/// the PC's local zone. The map step exists because invariant globalization
/// drops the ICU id conversion on both sides.
/// </summary>
internal sealed class IcsZoneResolver
{
    private readonly IReadOnlyList<IcsZoneDef> _defs;
    private readonly string? _defaultTz;
    private readonly Func<string, TimeZoneInfo?> _findSystemZone;
    private readonly TimeZoneInfo _localZone;
    private readonly Dictionary<string, IIcsZone> _cache = new(StringComparer.Ordinal);

    public IcsZoneResolver(IcsFeed feed, Func<string, TimeZoneInfo?>? findSystemZone = null, TimeZoneInfo? localZone = null)
    {
        _defs = feed.Zones;
        _defaultTz = feed.DefaultTz;
        _findSystemZone = findSystemZone ?? TryNative;
        _localZone = localZone ?? TimeZoneInfo.Local;
    }

    /// <summary>Distinct TZIDs that fell through to the local zone.</summary>
    public int Fallbacks { get; private set; }

    public IIcsZone Resolve(string? tz)
    {
        if (tz == "UTC")
        {
            return FixedUtcZone.Instance;
        }
        var key = string.IsNullOrWhiteSpace(tz) ? (_defaultTz ?? "") : tz;
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var zone = key.Length == 0 ? new TimeZoneInfoZone(_localZone) : Lookup(key);
        _cache[key] = zone;
        return zone;
    }

    private IIcsZone Lookup(string tzid)
    {
        var def = _defs.FirstOrDefault(d => string.Equals(d.Tzid, tzid, StringComparison.OrdinalIgnoreCase));
        if (def is not null && VTimeZoneZone.IsSupported(def))
        {
            return new VTimeZoneZone(def);
        }
        if (_findSystemZone(tzid) is { } direct)
        {
            return new TimeZoneInfoZone(direct);
        }
        var mapped = WindowsZoneMap.ToIanaCandidates(tzid).Select(_findSystemZone).FirstOrDefault(z => z is not null)
            ?? (WindowsZoneMap.LegacyWindowsFallback(tzid) is { } legacy ? _findSystemZone(legacy) : null)
            ?? WindowsZoneMap.ToWindowsCandidates(tzid).Select(_findSystemZone).FirstOrDefault(z => z is not null);
        if (mapped is not null)
        {
            return new TimeZoneInfoZone(mapped);
        }
        Fallbacks++;
        return new TimeZoneInfoZone(_localZone);
    }

    private static TimeZoneInfo? TryNative(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
        catch (System.Security.SecurityException)
        {
            return null;
        }
    }
}
