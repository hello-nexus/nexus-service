using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.QSeries;

/// <summary>
/// Tracks the qshell process per panel so a restart that leaves USB alone (install -r, force-stop, a crash)
/// is noticed. Two clocks are kept apart. The liveness anchor moves on every restart: a socket the old page
/// opened and closed must not prove the new one live. The episode clock (grace windows, the last-resort
/// bound) is the watcher's first-sighting time, and a restart resets it only when the page had been proven
/// live since the previous anchor, so a crash loop never resets the clock that ends in a reboot.
/// </summary>
internal sealed class QshellEpisodeTracker
{
    internal enum Change
    {
        /// <summary>No restart seen, or the pid could not be read.</summary>
        None,
        /// <summary>The process restarted without the page having been live: only the liveness anchor moved.</summary>
        AnchorMoved,
        /// <summary>The process restarted after the page had been live: a fresh episode.</summary>
        NewEpisode,
    }

    private readonly Dictionary<string, int> _pidBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _anchorBySerial = new(StringComparer.Ordinal);

    /// <summary>The first pid after any re-arm of first sighting is a baseline, never a restart.</summary>
    public void Baseline(string serial, int? pid, long nowMs)
    {
        if (pid is { } p) _pidBySerial[serial] = p;
        else _pidBySerial.Remove(serial);
        _anchorBySerial[serial] = nowMs;
    }

    public long AnchorMs(string serial, long fallbackMs) => _anchorBySerial.TryGetValue(serial, out var ms) ? ms : fallbackMs;

    /// <summary>
    /// One pid read. <paramref name="lastSocketOpenedMs"/> is when the page last opened its socket; at or after the
    /// previous anchor it proves the page live since then.
    /// </summary>
    public Change Observe(string serial, int? pid, long nowMs, long lastSocketOpenedMs)
    {
        if (pid is not { } current) return Change.None;
        var last = _pidBySerial.TryGetValue(serial, out var p) ? p : (int?)null;
        _pidBySerial[serial] = current;
        if (last is null || last == current) return Change.None;
        var previousAnchor = AnchorMs(serial, 0);
        _anchorBySerial[serial] = nowMs;
        return lastSocketOpenedMs > 0 && lastSocketOpenedMs >= previousAnchor ? Change.NewEpisode : Change.AnchorMoved;
    }

    public void Prune(HashSet<string> seen)
    {
        foreach (var key in _pidBySerial.Keys.Where(k => !seen.Contains(k)).ToList()) _pidBySerial.Remove(key);
        foreach (var key in _anchorBySerial.Keys.Where(k => !seen.Contains(k)).ToList()) _anchorBySerial.Remove(key);
    }
}
