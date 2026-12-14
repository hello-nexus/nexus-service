using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>
/// Remembers the signer of a file across scans, keyed by path and valid only while the file's size and write time are unchanged,
/// so a re-check re-reads only what was installed or updated. An unreadable or missing file is never remembered.
/// </summary>
public sealed class ScanSignerCache
{
    public const int MaxEntries = 8192;

    public readonly record struct Stamp(long Length, long WriteTicks);

    private readonly object _gate = new();
    private readonly Dictionary<string, (Stamp Stamp, ScanSignerInfo Info, long Used)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public ScanSignerInfo Get(string path, Func<string, Stamp?> stampOf, Func<string, ScanSignerInfo> read)
    {
        var stamp = stampOf(path);
        if (stamp is { } current)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(path, out var hit) && hit.Stamp == current)
                {
                    _entries[path] = (hit.Stamp, hit.Info, ++_clock);
                    return hit.Info;
                }
            }
        }
        var info = read(path);
        if (stamp is { } fresh && info.State != ScanSignStates.Unknown)
        {
            lock (_gate)
            {
                if (_entries.Count >= MaxEntries && !_entries.ContainsKey(path))
                {
                    // A quarter of the least recently used go, so a large PC keeps most of what it has learned.
                    foreach (var old in _entries.OrderBy(e => e.Value.Used).Take(MaxEntries / 4).Select(e => e.Key).ToList())
                    {
                        _entries.Remove(old);
                    }
                }
                _entries[path] = (fresh, info, ++_clock);
            }
        }
        return info;
    }
}
