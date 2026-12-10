using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Diagnostic only. Pairs each effect index we upload with the effect index the chain
/// reports back in its device-list record, so a chain that stops echoing shows up even
/// while every USB write succeeds. Nothing reads this to decide behavior.
/// </summary>
internal sealed class Slv3DeviceWatch
{
    /// <summary>Unconfirmed this long reads as a stuck chain.</summary>
    internal const long StuckAfterMs = 3_000;

    private const int SentRingSize = 6;
    private const long EpisodeWindowMs = 60_000;
    private const int EpisodesPerWindow = 3;

    /// <summary>Unconfirmed this long opens a gap line, well below the stuck threshold.</summary>
    internal const long GapAfterMs = 1_000;

    private const long LineWindowMs = 60_000;
    private const int GapLinesPerWindow = 20;
    // Anomalies only (never echoed, overtaken, slow); the rest of the echo record rolls into the per-chain minute line.
    private const int EchoLinesPerWindow = 20;
    /// <summary>An echo later than this gets its own line.</summary>
    internal const long SlowEchoMs = 1_000;

    internal readonly record struct Summary(
        int Sent, int Confirmed, int Unconfirmed, long LatencyAvgMs, long LatencyMaxMs,
        int Reports, int IdxChanges, string LastReportedIdx, long SinceConfirmMs, long PendingMs, int StuckEvents, int Suppressed, int SendFailed);

    private sealed class Chain
    {
        public readonly string[] Ring = new string[SentRingSize];
        public readonly long[] RingMs = new long[SentRingSize];
        public readonly bool[] RingLive = new bool[SentRingSize];
        public int RingNext;
        public string Reported = "";
        public long LastConfirmMs;
        public long UnconfirmedSinceMs;
        public bool Stuck;
        public bool StuckSilent;
        public long EpisodeWindowStartMs;
        public int EpisodesInWindow, Suppressed, SendFailed, FailSinceConfirm;
        public long StuckSinceMs;
        public int Sent, Confirmed, Unconfirmed, Reports, IdxChanges, StuckEvents;
        // Echoes of window uploads only; a live frame's echo does not end a revert recovery. The window sends
        // keep their own slots so the live frames a reverted chain streams cannot evict them from the ring.
        public int WindowEchoes;
        public readonly string[] WindowSent = { "", "", "" };
        public int WindowSentNext;
        public long LatencySum, LatencyMax;
        public string OldestIdx = "";
        public bool GapOpen;
        public long GapStartMs;
        public string GapStartIdx = "";
        public int GapSent, GapReports, GapFails;
        public long LineWindowStartMs;
        public int GapLines, GapSuppressed, EchoLines, EchoSuppressed;
        public long RevertWindowStartMs;
        public int RevertLines;
        public long LastResendMs;
        // The forced upload still waiting for its echo, and its log budget.
        public string ForcedIdx = "";
        public long ForcedSentMs;
        public bool ForcedLogged;
        public long ForcedWindowStartMs;
        public int ForcedLines;
        public bool ResendPending;
        // Set by a revert, not by a stall-end replay: only a revert earns late passes outside the air budget.
        public bool ResendPriority;
        public readonly int[] RingPackets = new int[SentRingSize];
        public readonly string[] RingLate = new string[SentRingSize];
        // Detail of the upload the chain last echoed, kept after its ring slot is released.
        public int ShownPackets = -1;
        public string ShownLate = "unknown";
        // From the revert to a bare idx until the chain next echoes an upload.
        public bool WedgeOpen;
        public bool WedgeLogged;
        public long WedgeStartMs;
        public long WedgeWindowStartMs;
        public int WedgeLines;
    }

    /// <summary>
    /// Least gap between forced re-uploads for one chain. A window lands with about this much margin before the chain
    /// reverts, so a resend inside it would revert again before the chain could have played the fresh window.
    /// </summary>
    internal const long ResendMinIntervalMs = 3_000;

    private const int RevertLinesPerWindow = 10;
    private const int WedgeLinesPerWindow = 10;

    /// <summary>Supplies the TX and RX dongle state for a wedge line; called with the watch's lock held, so it must not call back in.</summary>
    internal Func<long, string>? WedgeContext { get; set; }

    internal const long ReplayAllMinIntervalMs = 60_000;
    private long? _lastReplayAllMs;

    private readonly Dictionary<string, Chain> _chains = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private Chain For(string mac)
    {
        if (!_chains.TryGetValue(mac, out var c))
        {
            c = new Chain();
            Array.Fill(c.Ring, "");
            _chains[mac] = c;
        }
        return c;
    }

    /// <summary>An upload carrying <paramref name="idxHex"/> was fully written to the TX.</summary>
    internal void NoteSent(string mac, string idxHex, long nowMs, Action<string>? log = null, bool live = false)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.Sent++;
            if (!live)
            {
                c.WindowSent[c.WindowSentNext] = idxHex;
                c.WindowSentNext = (c.WindowSentNext + 1) % c.WindowSent.Length;
            }
            if (!live && c.ForcedIdx.Length > 0 && !string.Equals(c.ForcedIdx, idxHex, StringComparison.OrdinalIgnoreCase))
            {
                ResolveForced(c, mac, "not echoed before the next upload", nowMs, log);
            }
            if (c.GapOpen)
            {
                c.GapSent++;
            }
            if (c.UnconfirmedSinceMs == 0)
            {
                c.UnconfirmedSinceMs = nowMs;
                c.OldestIdx = idxHex;
            }
            if (log is not null && c.Ring[c.RingNext].Length > 0 && !c.RingLive[c.RingNext])
            {
                // The slot is reused, so this upload was never echoed.
                LogEcho(c, mac, "never", c.Ring[c.RingNext], c.RingMs[c.RingNext], nowMs, log);
            }
            c.RingPackets[c.RingNext] = -1;
            c.RingLate[c.RingNext] = null!;
            c.Ring[c.RingNext] = idxHex;
            c.RingMs[c.RingNext] = nowMs;
            c.RingLive[c.RingNext] = live;
            c.RingNext = (c.RingNext + 1) % SentRingSize;
        }
    }

    /// <summary>Records the packet count and late-pass outcome of the window upload carrying <paramref name="idxHex"/>, for the revert probe line.</summary>
    internal void NoteWindowDetail(string mac, string idxHex, int packets, string late)
    {
        lock (_gate)
        {
            var c = For(mac);
            for (var i = 0; i < SentRingSize; i++)
            {
                if (string.Equals(c.Ring[i], idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    c.RingPackets[i] = packets;
                    c.RingLate[i] = late;
                }
            }
            if (string.Equals(c.Reported, idxHex, StringComparison.OrdinalIgnoreCase))
            {
                c.ShownPackets = packets;
                c.ShownLate = late;
            }
        }
    }

    /// <summary>A forced window upload carrying <paramref name="idxHex"/> was just sent; its echo or loss is logged later.</summary>
    internal void NoteForcedStart(string mac, string idxHex, int packets, string late, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.ForcedIdx = idxHex;
            c.ForcedSentMs = nowMs;
            c.ForcedLogged = ForcedLineAllowed(c, nowMs);
            if (c.ForcedLogged)
            {
                log($"[slv3-resend] chain {mac} start window {idxHex} packets={packets} late={late}");
            }
        }
    }

    /// <summary>
    /// A busy spell ended, so reverts during it went unseen: asks for a window re-upload on every chain seen so far.
    /// Ignores the per-chain interval so none is dropped, and restarts it so a revert right after does not hammer.
    /// At most once per <see cref="ReplayAllMinIntervalMs"/>. The resends carry no late-pass priority.
    /// </summary>
    internal void RequestResendAll(long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            // A replay's own air load can start the next busy spell, so replays are spaced.
            if (_lastReplayAllMs is { } last && nowMs - last < ReplayAllMinIntervalMs)
            {
                return;
            }
            _lastReplayAllMs = nowMs;
            foreach (var c in _chains.Values)
            {
                c.ResendPending = true;
                c.LastResendMs = nowMs;
            }
            log($"[slv3-resend] busy spell ended, window re-upload requested for {_chains.Count} chain(s)");
        }
    }

    // Caller holds _gate.
    private static bool ForcedLineAllowed(Chain c, long nowMs)
    {
        if (nowMs - c.ForcedWindowStartMs >= LineWindowMs)
        {
            c.ForcedWindowStartMs = nowMs;
            c.ForcedLines = 0;
        }
        return ++c.ForcedLines <= RevertLinesPerWindow;
    }

    // Caller holds _gate.
    private static void ResolveForced(Chain c, string mac, string outcome, long nowMs, Action<string>? log)
    {
        if (c.ForcedLogged && log is not null)
        {
            log($"[slv3-resend] chain {mac} window {c.ForcedIdx} {outcome}");
        }
        c.ForcedIdx = "";
        c.ForcedLogged = false;
    }

    /// <summary>True once per revert the chain has not had a resend for yet; the writer then re-uploads the chain's window.</summary>
    internal bool TakeResend(string mac) => TakeResend(mac, out _);

    /// <summary><paramref name="priority"/> is true when a revert asked for it, false when only a stall-end replay did.</summary>
    internal bool TakeResend(string mac, out bool priority)
    {
        lock (_gate)
        {
            priority = false;
            if (!_chains.TryGetValue(mac, out var c) || !c.ResendPending)
            {
                return false;
            }
            c.ResendPending = false;
            priority = c.ResendPriority;
            c.ResendPriority = false;
            return true;
        }
    }

    /// <summary>The chain's last reported idx and ms since its last confirmed echo (-1 when none), without resetting any counter.</summary>
    internal (string Reported, long SinceConfirmMs) Peek(string mac, long nowMs)
    {
        lock (_gate)
        {
            return _chains.TryGetValue(mac, out var c) ? (c.Reported, c.LastConfirmMs == 0 ? -1 : nowMs - c.LastConfirmMs) : ("", -1);
        }
    }

    /// <summary>Whether the chain still has a record; false once it left the device list or the link went down.</summary>
    internal bool Knows(string mac)
    {
        lock (_gate)
        {
            return _chains.ContainsKey(mac);
        }
    }

    /// <summary>Count of window uploads the chain has echoed; a rise means the chain plays a window again.</summary>
    internal int WindowEchoCount(string mac)
    {
        lock (_gate)
        {
            return _chains.TryGetValue(mac, out var c) ? c.WindowEchoes : 0;
        }
    }

    /// <summary>An upload to the chain failed before it was fully written.</summary>
    internal void NoteSendFailed(string mac)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.SendFailed++;
            c.FailSinceConfirm++;
            if (c.GapOpen)
            {
                c.GapFails++;
            }
        }
    }

    /// <summary>Forgets every chain, for a link that went down.</summary>
    internal void Clear(long nowMs = 0, Action<string>? log = null)
    {
        lock (_gate)
        {
            if (log is not null)
            {
                foreach (var (mac, c) in _chains)
                {
                    EndGap(c, mac, nowMs, "link", "", log);
                    EndWedge(c, mac, nowMs, "link", "", log);
                }
            }
            _chains.Clear();
        }
    }

    /// <summary>The chain's record in a device-list reply reported <paramref name="idxHex"/>.</summary>
    internal void NoteReported(string mac, string idxHex, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.Reports++;
            if (c.GapOpen)
            {
                c.GapReports++;
            }
            if (string.Equals(c.Reported, idxHex, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var previous = c.Reported;
            c.Reported = idxHex;
            c.IdxChanges++;
            if (c.ForcedIdx.Length > 0)
            {
                ResolveForced(c, mac, string.Equals(c.ForcedIdx, idxHex, StringComparison.OrdinalIgnoreCase)
                    ? $"echoed after {nowMs - c.ForcedSentMs} ms"
                    : $"not echoed, chain reported {idxHex}", nowMs, log);
            }
            if (IsRevert(previous, idxHex))
            {
                var logged = LogRevert(c, mac, previous, idxHex, nowMs, log);
                StartWedge(c, mac, previous, idxHex, nowMs, log);
                if (nowMs - c.LastResendMs >= ResendMinIntervalMs || c.LastResendMs == 0)
                {
                    c.LastResendMs = nowMs;
                    c.ResendPending = true;
                    c.ResendPriority = true;
                    if (logged)
                    {
                        log($"[slv3-resend] chain {mac} window re-upload requested after revert to {idxHex}");
                    }
                }
            }
            for (var i = 0; i < c.WindowSent.Length; i++)
            {
                if (c.WindowSent[i].Length > 0 && string.Equals(c.WindowSent[i], idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    c.WindowEchoes++;
                    c.WindowSent[i] = "";
                    break;
                }
            }
            var slot = -1;
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && string.Equals(c.Ring[i], idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
            {
                if (!IsBareIdx(idxHex))
                {
                    EndWedge(c, mac, nowMs, "report", idxHex, log);
                }
                return;
            }
            var latency = nowMs - c.RingMs[slot];
            LogEcho(c, mac, "ok", c.Ring[slot], c.RingMs[slot], nowMs, log, latency);
            c.Confirmed++;
            c.ShownPackets = c.RingPackets[slot];
            c.ShownLate = c.RingLate[slot] ?? "unknown";
            c.LatencySum += latency;
            c.LatencyMax = Math.Max(c.LatencyMax, latency);
            // Uploads older than the confirmed one were overtaken, so they never will.
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && c.RingMs[i] <= c.RingMs[slot])
                {
                    if (i != slot)
                    {
                        c.Unconfirmed++;
                        if (!c.RingLive[i]) LogEcho(c, mac, "superseded", c.Ring[i], c.RingMs[i], nowMs, log);
                    }
                    c.Ring[i] = "";
                }
            }
            c.LastConfirmMs = nowMs;
            var oldest = 0L;
            var oldestIdx = "";
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && (oldest == 0 || c.RingMs[i] < oldest))
                {
                    oldest = c.RingMs[i];
                    oldestIdx = c.Ring[i];
                }
            }
            EndGap(c, mac, nowMs, "echo", idxHex, log);
            EndWedge(c, mac, nowMs, "echo", idxHex, log);
            c.UnconfirmedSinceMs = oldest;
            c.OldestIdx = oldestIdx;
            c.FailSinceConfirm = 0;
            if (c.Stuck)
            {
                c.Stuck = false;
                if (c.StuckSilent)
                {
                    return;
                }
                log($"[lianli-wireless] chain {mac} RECOVERED at {Stamp()}: device echoed idx={idxHex} after {nowMs - c.StuckSinceMs} ms stuck");
            }
        }
    }

    /// <summary>Raises a stuck event for each chain whose oldest unconfirmed upload passed the threshold.</summary>
    internal void Check(long nowMs, Func<string, bool> isBound, Action<string> log)
    {
        lock (_gate)
        {
            foreach (var (mac, c) in _chains)
            {
                if (!c.GapOpen && c.UnconfirmedSinceMs != 0 && nowMs - c.UnconfirmedSinceMs >= GapAfterMs && isBound(mac))
                {
                    c.GapOpen = true;
                    c.GapStartMs = c.UnconfirmedSinceMs;
                    c.GapStartIdx = c.OldestIdx;
                    c.GapSent = c.GapReports = c.GapFails = 0;
                }
                if (c.Stuck || c.UnconfirmedSinceMs == 0 || nowMs - c.UnconfirmedSinceMs < StuckAfterMs || !isBound(mac))
                {
                    continue;
                }
                c.Stuck = true;
                c.StuckSinceMs = c.UnconfirmedSinceMs;
                c.StuckEvents++;
                if (nowMs - c.EpisodeWindowStartMs > EpisodeWindowMs)
                {
                    c.EpisodeWindowStartMs = nowMs;
                    c.EpisodesInWindow = 0;
                }
                c.StuckSilent = ++c.EpisodesInWindow > EpisodesPerWindow;
                if (c.StuckSilent)
                {
                    c.Suppressed++;
                    continue;
                }
                log($"[lianli-wireless] chain {mac} STUCK at {Stamp()}: no device echo for {nowMs - c.UnconfirmedSinceMs} ms (uploads written={c.Sent} this period, write failures since last echo={c.FailSinceConfirm}, device idx={(c.Reported.Length > 0 ? c.Reported : "none")}, last confirmed {(c.LastConfirmMs == 0 ? "never" : $"{nowMs - c.LastConfirmMs} ms ago")}, reports={c.Reports})");
            }
        }
    }

    /// <summary>The chain left the list; a stuck state ends with it.</summary>
    internal void Remove(string mac, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            if (_chains.TryGetValue(mac, out var gapChain))
            {
                EndGap(gapChain, mac, nowMs, "drop", "", log);
                EndWedge(gapChain, mac, nowMs, "drop", "", log);
            }
            if (_chains.Remove(mac, out var c) && c.Stuck && !c.StuckSilent)
            {
                log($"[lianli-wireless] chain {mac} STUCK ended at {Stamp()}: chain dropped after {nowMs - c.StuckSinceMs} ms stuck");
            }
        }
    }

    /// <summary>Chains stuck now or wedged since a revert, with how long each has gone without an echo.</summary>
    internal List<(string Mac, long StuckMs)> StuckChains(long nowMs)
    {
        var stuck = new List<(string, long)>();
        lock (_gate)
        {
            foreach (var (mac, c) in _chains)
            {
                if (c.Stuck || c.WedgeOpen)
                {
                    stuck.Add((mac, nowMs - (c.Stuck ? c.StuckSinceMs : c.WedgeStartMs)));
                }
            }
        }
        return stuck;
    }

    /// <summary>Counters since the last call, then reset. Null for a chain never seen.</summary>
    internal Summary? Take(string mac, long nowMs)
    {
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                return null;
            }
            var s = new Summary(
                c.Sent, c.Confirmed, c.Unconfirmed,
                c.Confirmed > 0 ? c.LatencySum / c.Confirmed : 0, c.LatencyMax,
                c.Reports, c.IdxChanges, c.Reported,
                c.LastConfirmMs == 0 ? -1 : nowMs - c.LastConfirmMs,
                c.UnconfirmedSinceMs == 0 ? 0 : nowMs - c.UnconfirmedSinceMs,
                c.StuckEvents, c.Suppressed, c.SendFailed);
            c.Sent = c.Confirmed = c.Unconfirmed = c.Reports = c.IdxChanges = c.StuckEvents = c.Suppressed = c.SendFailed = 0;
            c.LatencySum = c.LatencyMax = 0;
            return s;
        }
    }

    /// <summary>TX-side context for the revert and gap lines, set by the hub; it must not take the watch's gate or the hub lock.</summary>
    internal Func<bool, string>? TxContext { get; set; }

    // Caller holds _gate. Opens a fresh budget window once the previous one has elapsed.
    private static void RollLineWindow(Chain c, long nowMs)
    {
        if (nowMs - c.LineWindowStartMs > LineWindowMs)
        {
            c.LineWindowStartMs = nowMs;
            c.GapLines = c.EchoLines = 0;
        }
    }

    // Caller holds _gate. One line per anomalous window upload: when it was sent, and when
    // (or whether) its echo landed.
    // A chain that held a real effect index and now reports a bare small value (0, 1) lost the effect on its own
    // side. Names how long after our last upload and last echo it happened, so a reset that follows our writes
    // reads differently from one that follows nothing.
    private static bool IsRevert(string previous, string current) =>
        previous.Length > 0 && !IsBareIdx(previous) && IsBareIdx(current);

    // Returns whether a line was written, so the resend line shares the revert line's rate limit.
    private bool LogRevert(Chain c, string mac, string previous, string current, long nowMs, Action<string> log)
    {
        if (nowMs - c.RevertWindowStartMs >= LineWindowMs)
        {
            c.RevertWindowStartMs = nowMs;
            c.RevertLines = 0;
        }
        if (++c.RevertLines > RevertLinesPerWindow)
        {
            return false;
        }
        var lastSend = 0L;
        for (var i = 0; i < SentRingSize; i++)
        {
            lastSend = Math.Max(lastSend, c.RingMs[i]);
        }
        var sinceSend = lastSend == 0 ? "none" : $"{nowMs - lastSend} ms";
        var sinceConfirm = c.LastConfirmMs == 0 ? "never" : $"{nowMs - c.LastConfirmMs} ms";
        // The upload the chain was last showing, not a newer one that may still be in flight.
        log($"[slv3-revert] chain {mac} idx {previous} -> {current} at {Stamp()}: last upload {sinceSend} ago, last echo {sinceConfirm} ago, uploads={c.Sent} echoes={c.Confirmed}, window {previous} packets={c.ShownPackets} late passes={c.ShownLate}");
        if (TxContext is { } context)
        {
            log($"[slv3-wedge-onset] chain {mac} {context(true)}");
        }
        return true;
    }

    private static bool IsBareIdx(string idxHex) => idxHex.StartsWith("000000", StringComparison.Ordinal);

    private static void LogEcho(Chain c, string mac, string result, string idx, long sentMs, long nowMs, Action<string> log, long latencyMs = -1)
    {
        if (result == "ok" && latencyMs < SlowEchoMs) return;
        RollLineWindow(c, nowMs);
        if (++c.EchoLines > EchoLinesPerWindow)
        {
            c.EchoSuppressed++;
            return;
        }
        var skipped = c.EchoSuppressed;
        c.EchoSuppressed = 0;
        var lat = latencyMs >= 0 ? $" latMs={latencyMs}" : $" ageMs={nowMs - sentMs}";
        log($"[slv3-echo] chain {mac} {result} idx={idx} sent={WallStamp(sentMs, nowMs)} now={WallStamp(nowMs, nowMs)}{lat}{(skipped > 0 ? $" suppressedBefore={skipped}" : "")}");
    }

    // Caller holds _gate. Closes an open gap with one line carrying both ends.
    private void EndGap(Chain c, string mac, long nowMs, string endedBy, string confirmedIdx, Action<string> log)
    {
        if (!c.GapOpen)
        {
            return;
        }
        c.GapOpen = false;
        RollLineWindow(c, nowMs);
        if (++c.GapLines > GapLinesPerWindow)
        {
            c.GapSuppressed++;
            return;
        }
        var skipped = c.GapSuppressed;
        c.GapSuppressed = 0;
        var beforeMs = c.LastConfirmMs == 0 ? "never" : $"{c.GapStartMs - c.LastConfirmMs}";
        log($"[slv3-gap] chain {mac} start={WallStamp(c.GapStartMs, nowMs)} end={WallStamp(nowMs, nowMs)} durMs={nowMs - c.GapStartMs} sentIdx={c.GapStartIdx} confirmedIdx={(confirmedIdx.Length > 0 ? confirmedIdx : "none")} endedBy={endedBy} sentInGap={c.GapSent} reportsInGap={c.GapReports} sendFailInGap={c.GapFails} lastConfirmBeforeMs={beforeMs}{(skipped > 0 ? $" suppressedBefore={skipped}" : "")}{(TxContext is { } txContext ? $" {txContext(false)}" : "")}");
    }

    // Caller holds _gate. Opens the wedge at the revert; one line says what the dongles were doing at that moment.
    private void StartWedge(Chain c, string mac, string previous, string current, long nowMs, Action<string> log)
    {
        if (c.WedgeOpen)
        {
            return;
        }
        c.WedgeOpen = true;
        c.WedgeStartMs = nowMs;
        if (nowMs - c.WedgeWindowStartMs >= LineWindowMs)
        {
            c.WedgeWindowStartMs = nowMs;
            c.WedgeLines = 0;
        }
        c.WedgeLogged = ++c.WedgeLines <= WedgeLinesPerWindow;
        if (c.WedgeLogged)
        {
            log($"[slv3-wedge] onset chain {mac} idx {previous} -> {current} at {Stamp()}: {WedgeContext?.Invoke(nowMs) ?? "no dongle state"}");
        }
    }

    // Caller holds _gate. Closes the wedge with one line, only when its onset was logged.
    private void EndWedge(Chain c, string mac, long nowMs, string endedBy, string idx, Action<string> log)
    {
        if (!c.WedgeOpen)
        {
            return;
        }
        c.WedgeOpen = false;
        if (!c.WedgeLogged)
        {
            return;
        }
        log($"[slv3-wedge] end chain {mac} endedBy={endedBy} idx={(idx.Length > 0 ? idx : "none")} durMs={nowMs - c.WedgeStartMs} at {Stamp()}: {WedgeContext?.Invoke(nowMs) ?? "no dongle state"}");
    }

    // Wall clock with milliseconds for a hub tick time, anchored on the current tick.
    private static string WallStamp(long tickMs, long nowTickMs) =>
        DateTime.UtcNow.AddMilliseconds(tickMs - nowTickMs).ToString("HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string Stamp() => DateTime.UtcNow.ToString("HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
