using System;
using System.Collections.Generic;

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
    private readonly Dictionary<string, (Stamp Stamp, ScanSignerInfo Info)> _entries = new(StringComparer.OrdinalIgnoreCase);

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
                    return hit.Info;
                }
            }
        }
        var info = read(path);
        if (stamp is { } fresh && info.State != ScanSignStates.Unknown)
        {
            lock (_gate)
            {
                if (_entries.Count >= MaxEntries)
                {
                    _entries.Clear();
                }
                _entries[path] = (fresh, info);
            }
        }
        return info;
    }
}
