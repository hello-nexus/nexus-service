using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.QSeries;

/// <summary>
/// Tracks the qshell process and the page's liveness per panel, sampled once per tick. Two clocks are kept
/// apart. The liveness anchor moves on every detected restart (a socket the old page opened and closed must
/// not prove the new one live) and is set to the previous observation time, since the restart happened after
/// it. The episode clock (grace windows, the last-resort bound) is the watcher's first-sighting time; a
/// restart resets it only when the page was seen live at a tick since the previous anchor, so a crash loop
/// cannot keep postponing the reboot, and a kill after a long healthy run starts a fresh episode.
/// </summary>
internal sealed class QshellEpisodeTracker
{
    internal enum Change
    {
        /// <summary>No restart seen, or no pid to compare.</summary>
        None,
        /// <summary>The process restarted and the page had not been live: only the liveness anchor moved.</summary>
        AnchorMoved,
        /// <summary>The process restarted after the page had been live: a fresh episode.</summary>
        NewEpisode,
        /// <summary>A restart that would start a fresh episode, held to anchor-only because episodes keep restarting.</summary>
        LoopBounded,
    }

    /// <summary>Fresh episodes allowed per <see cref="LoopWindow"/> before restarts stop resetting the episode clock.</summary>
    internal const int MaxEpisodesPerWindow = 3;

    internal static readonly TimeSpan LoopWindow = TimeSpan.FromMinutes(10);

    private sealed class State
    {
        public int? Pid;
        public long AnchorMs;
        public long LastObservedMs;
        public bool Restarted;
        public bool SeenLive;
        public long LastLiveMs;
        public readonly List<long> EpisodeStartsMs = new();
    }

    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// The first pid after any re-arm of first sighting is a baseline, never a restart. <paramref name="anchorMs"/>
    /// is the first-sighting time taken before the pid read, so a socket opened meanwhile counts.
    /// </summary>
    public void Baseline(string serial, int? pid, long anchorMs)
    {
        var episodes = _states.TryGetValue(serial, out var old) ? old.EpisodeStartsMs : new List<long>();
        _states[serial] = new State { Pid = pid, AnchorMs = anchorMs, LastObservedMs = anchorMs };
        _states[serial].EpisodeStartsMs.AddRange(episodes);
    }

    public bool Has(string serial) => _states.ContainsKey(serial);

    public long AnchorMs(string serial, long fallbackMs) => _states.TryGetValue(serial, out var s) ? s.AnchorMs : fallbackMs;

    /// <summary>True when the page was seen live within <paramref name="windowMs"/>: a dropped socket's reconnect gap is not a dead page.</summary>
    public bool RecentlyLive(string serial, long nowMs, long windowMs) =>
        _states.TryGetValue(serial, out var s) && s.LastLiveMs > 0 && nowMs - s.LastLiveMs < windowMs;

    /// <summary>
    /// One tick. <paramref name="socketOpen"/> and <paramref name="lastSocketOpenedMs"/> are the tunnel's page-socket
    /// state; after a restart only a socket opened since the anchor counts, since an open one is the old page's
    /// lingering socket.
    /// </summary>
    public Change Observe(string serial, int? pid, long nowMs, bool socketOpen, long lastSocketOpenedMs)
    {
        if (!_states.TryGetValue(serial, out var s)) return Change.None;
        var live = (lastSocketOpenedMs > 0 && lastSocketOpenedMs >= s.AnchorMs) || (!s.Restarted && socketOpen);
        if (live)
        {
            s.SeenLive = true;
            s.LastLiveMs = nowMs;
        }
        var previousObservedMs = s.LastObservedMs;
        s.LastObservedMs = nowMs;
        if (pid is not { } current) return Change.None;
        var last = s.Pid;
        s.Pid = current;
        if (last is null || last == current) return Change.None;

        s.AnchorMs = previousObservedMs;
        s.Restarted = true;
        s.LastLiveMs = 0;
        var wasLive = s.SeenLive;
        s.SeenLive = false;
        if (!wasLive) return Change.AnchorMoved;
        s.EpisodeStartsMs.RemoveAll(t => nowMs - t >= (long)LoopWindow.TotalMilliseconds);
        if (s.EpisodeStartsMs.Count >= MaxEpisodesPerWindow) return Change.LoopBounded;
        s.EpisodeStartsMs.Add(nowMs);
        return Change.NewEpisode;
    }

    public void Prune(HashSet<string> seen)
    {
        foreach (var key in _states.Keys.Where(k => !seen.Contains(k)).ToList()) _states.Remove(key);
    }
}
