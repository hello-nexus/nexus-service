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

    /// <summary>
    /// Fresh episodes allowed per <see cref="LoopWindow"/>. One more restart inside it is a crash loop: the episode
    /// clock is no longer reset, so a reload during its load gap (a fourth install -r in ten minutes) is rebooted once
    /// the grace from the last fresh episode passes. A panel reboot is the right recovery for a crash loop, and a
    /// developer iterating on qshell accepts it.
    /// </summary>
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

    internal bool Has(string serial) => _states.ContainsKey(serial);

    /// <summary>Fresh episodes started inside the loop window ending at <paramref name="nowMs"/>.</summary>
    public int EpisodesInWindow(string serial, long nowMs) =>
        _states.TryGetValue(serial, out var s) ? s.EpisodeStartsMs.Count(t => nowMs - t < (long)LoopWindow.TotalMilliseconds) : 0;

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
        SampleLive(s, nowMs, socketOpen, lastSocketOpenedMs);
        var previousObservedMs = s.LastObservedMs;
        s.LastObservedMs = nowMs;
        if (pid is not { } current) return Change.None;
        var last = s.Pid;
        s.Pid = current;
        if (last is null || last == current) return Change.None;

        // Accepted false negative: tick-granular anchoring has no per-socket attribution, so the old page's reconnect
        // between the previous observation and the kill can count as the new page live. A service-driven install
        // requests a reboot anyway.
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

    /// <summary>
    /// A tick whose pid read failed (an exception or the bound, which says nothing about the process): sample the page
    /// only. The observation time and the pid stay as they were, so the next good read still anchors the restart at the
    /// last tick that really saw the old process.
    /// </summary>
    public void Sample(string serial, long nowMs, bool socketOpen, long lastSocketOpenedMs)
    {
        if (_states.TryGetValue(serial, out var s)) SampleLive(s, nowMs, socketOpen, lastSocketOpenedMs);
    }

    private static void SampleLive(State s, long nowMs, bool socketOpen, long lastSocketOpenedMs)
    {
        var live = (lastSocketOpenedMs > 0 && lastSocketOpenedMs >= s.AnchorMs) || (!s.Restarted && socketOpen);
        if (!live) return;
        s.SeenLive = true;
        s.LastLiveMs = nowMs;
    }

    public void Prune(HashSet<string> seen)
    {
        foreach (var key in _states.Keys.Where(k => !seen.Contains(k)).ToList()) _states.Remove(key);
    }
}
