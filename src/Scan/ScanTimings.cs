using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nexus.Service.Scan;

/// <summary>Wall-clock time per scan phase and a few plain counters, formatted into the one log line a scan writes. Holds no names or paths.</summary>
public sealed class ScanTimings
{
    private readonly object _gate = new();
    private readonly List<string> _order = new();
    private readonly Dictionary<string, (long Ticks, int Calls)> _spans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

    public void Measure(string name, Action work)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            work();
        }
        finally
        {
            Add(name, Stopwatch.GetTimestamp() - start);
        }
    }

    public T Measure<T>(string name, Func<T> work)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            return work();
        }
        finally
        {
            Add(name, Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>Adds stopwatch ticks to a named span; repeated calls accumulate and are counted.</summary>
    public void Add(string name, long ticks)
    {
        lock (_gate)
        {
            if (!_spans.TryGetValue(name, out var span))
            {
                _order.Add(name);
            }
            _spans[name] = (span.Ticks + ticks, span.Calls + 1);
        }
    }

    public void Count(string name, long amount)
    {
        lock (_gate)
        {
            if (!_counts.TryGetValue(name, out var current))
            {
                _order.Add(name);
            }
            _counts[name] = current + amount;
        }
    }

    public void Merge(string prefix, ScanTimings other)
    {
        List<string> names;
        lock (other._gate)
        {
            names = new List<string>(other._order);
        }
        foreach (var name in names)
        {
            (long Ticks, int Calls) span;
            long count;
            bool isSpan;
            lock (other._gate)
            {
                isSpan = other._spans.TryGetValue(name, out span);
                other._counts.TryGetValue(name, out count);
            }
            if (isSpan)
            {
                lock (_gate)
                {
                    var key = prefix + name;
                    if (!_spans.TryGetValue(key, out var mine))
                    {
                        _order.Add(key);
                    }
                    _spans[key] = (mine.Ticks + span.Ticks, mine.Calls + span.Calls);
                }
            }
            else
            {
                Count(prefix + name, count);
            }
        }
    }

    public long Ms(string name)
    {
        lock (_gate)
        {
            return _spans.TryGetValue(name, out var span) ? ToMs(span.Ticks) : 0;
        }
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        lock (_gate)
        {
            foreach (var name in _order)
            {
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(name).Append('=');
                if (_spans.TryGetValue(name, out var span))
                {
                    sb.Append(ToMs(span.Ticks).ToString(CultureInfo.InvariantCulture)).Append("ms");
                    if (span.Calls > 1)
                    {
                        sb.Append('/').Append(span.Calls.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else
                {
                    sb.Append(_counts[name].ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        return sb.ToString();
    }

    private static long ToMs(long ticks) => ticks * 1000 / Stopwatch.Frequency;
}
