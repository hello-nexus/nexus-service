using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Diagnostic only. Pairs each effect index we upload with the effect index the chain
/// reports back in its device-list record, so a chain that stops echoing shows up even
/// while every USB write succeeds. Nothing reads this to decide behavior.
/// </summary>
internal sealed partial class Slv3DeviceWatch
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

    internal enum RescueState
    {
        None,
        Pending,
        Echoed,
    }

    private sealed class Chain
    {
        public LossTrack Loss = new();
        public readonly string[] Ring = new string[SentRingSize];
        public readonly long[] RingMs = new long[SentRingSize];
        public readonly bool[] RingLive = new bool[SentRingSize];
        // When the upload's last pass was written; 0 while it is still going out.
        public readonly long[] RingDoneMs = new long[SentRingSize];
        public long LastReportMs;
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
        // First live frame since the last echo, and how often a live echo ended a silence of the stuck threshold.
        public long LiveUnechoedSinceMs;
        public int LiveReturns;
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
        // The rescue being started, then the one waiting for its outcome: the lost upload it doubles and its own idx.
        public string NextRescueOrigIdx = "";
        public long NextRescueOrigSentMs;
        public RescueState Rescue;
        public string RescueIdx = "";
        public string RescueOrigIdx = "";
        public long RescueSentMs;
        public long RescueOrigSentMs;
        public long RescueDoneMs;
        public bool RescueProven;
        public int RescuesSinceEcho;
        public bool RescueLogged;
        public long RescueWindowStartMs;
        public int RescueLines;
        public int StatRescues, StatSaved, StatSpurious, StatLost, StatUnknown;
    }

    /// <summary>
    /// Least gap between forced re-uploads for one chain. A window lands with about this much margin before the chain
    /// reverts, so a resend inside it would revert again before the chain could have played the fresh window.
    /// </summary>
    internal const long ResendMinIntervalMs = 3_000;

    private const int RevertLinesPerWindow = 10;
    private const int WedgeLinesPerWindow = 10;
    // Over all chains, on top of the per-chain limits. An end or outcome line follows its logged start without asking.
    private readonly Slv3LineBudget _rescueLines = new(20);
    private readonly Slv3LineBudget _wedgeLines = new(20);
    private readonly Slv3LineBudget _revertDetail = new(20);
    private readonly Slv3LineBudget _backoffLines = new(20);

    /// <summary>A chain whose rescues went unechoed this many times in a row is deaf, so it is not rescued again until it echoes.</summary>
    internal const int MaxRescuesWithoutEcho = 3;

    private const int RescueLinesPerWindow = 10;

    /// <summary>A chain that still reports an older idx this long after an upload's last pass did not take it: nearly every echo comes sooner.</summary>
    internal const long EchoWaitMs = 1_300;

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
            if (_lossLeft.Remove(mac, out var loss)) c.Loss = loss;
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
            NoteLossSent(c, live, nowMs);
            if (live && c.LiveUnechoedSinceMs == 0)
            {
                c.LiveUnechoedSinceMs = nowMs;
            }
            if (!live)
            {
                c.WindowSent[c.WindowSentNext] = idxHex;
                c.WindowSentNext = (c.WindowSentNext + 1) % c.WindowSent.Length;
            }
            if (!live)
            {
                if (c.Rescue == RescueState.Pending)
                {
                    var heard = StillOlder(c, c.RescueDoneMs);
                    ResolveRescue(c, mac, heard
                        ? "lost, the chain still showed an older window after it"
                        : "outcome unknown, no report from the chain in time before the next upload", log);
                    if (heard) c.StatLost++;
                    else c.StatUnknown++;
                }
                c.Rescue = RescueState.None;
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
            c.RingDoneMs[c.RingNext] = 0;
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

    /// <summary>The last pass of the window upload carrying <paramref name="idxHex"/> was written.</summary>
    internal void NoteUploadDone(string mac, string idxHex, long nowMs)
    {
        lock (_gate)
        {
            var c = For(mac);
            for (var i = 0; i < SentRingSize; i++)
            {
                if (string.Equals(c.Ring[i], idxHex, StringComparison.OrdinalIgnoreCase)) c.RingDoneMs[i] = nowMs;
            }
            if (string.Equals(c.RescueIdx, idxHex, StringComparison.OrdinalIgnoreCase)) c.RescueDoneMs = nowMs;
        }
    }

    // Caller holds _gate, with the upload not echoed. A missing report proves nothing: the receiver skips lists on its own.
    private static bool StillOlder(Chain c, long doneMs) => doneMs != 0 && c.LastReportMs - doneMs >= EchoWaitMs;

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

    /// <summary>Times a live frame's echo ended a silence of <see cref="StuckAfterMs"/> or more: the chain hears us again.</summary>
    internal int LiveReturnCount(string mac)
    {
        lock (_gate) return _chains.TryGetValue(mac, out var c) ? c.LiveReturns : 0;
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
                EndLoss(nowMs, log, "link");
            }
            _lossOpen = false;
            _lossLeft.Clear();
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
            c.Loss.Heard++;
            c.LastReportMs = nowMs;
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
            if (c.Rescue == RescueState.Pending)
            {
                if (string.Equals(c.RescueIdx, idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    ResolveRescue(c, mac, c.RescueProven
                        ? $"echoed after {nowMs - c.RescueSentMs} ms, original idx={c.RescueOrigIdx} was lost"
                        : $"echoed after {nowMs - c.RescueSentMs} ms, original idx={c.RescueOrigIdx} unknown", log);
                    if (c.RescueProven) c.StatSaved++;
                    else c.StatUnknown++;
                    c.Rescue = RescueState.Echoed;
                }
                else if (string.Equals(c.RescueOrigIdx, idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    ResolveRescue(c, mac, $"spurious, original idx={c.RescueOrigIdx} echoed {nowMs - c.RescueOrigSentMs} ms after its send", log);
                    c.StatSpurious++;
                    c.Rescue = RescueState.Echoed;
                }
            }
            if (IsRevert(previous, idxHex))
            {
                var rescue = c.Rescue switch
                {
                    RescueState.Echoed => "echoed",
                    RescueState.Pending => $"sent {nowMs - c.RescueSentMs} ms ago",
                    _ => "none",
                };
                var logged = LogRevert(c, mac, previous, idxHex, nowMs, log, rescue);
                if (c.Rescue == RescueState.Pending)
                {
                    ResolveRescue(c, mac, "lost, the chain reverted", log);
                    c.StatLost++;
                    c.Rescue = RescueState.None;
                }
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
                    NoteLossEcho(c, live: false, nowMs);
                    c.WindowSent[i] = "";
                    if (c.ResendPriority)
                    {
                        c.ResendPending = false;
                        c.ResendPriority = false;
                    }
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
            if (c.RingLive[slot] && c.LiveUnechoedSinceMs != 0 && nowMs - c.LiveUnechoedSinceMs >= StuckAfterMs)
            {
                c.LiveReturns++;
            }
            c.LiveUnechoedSinceMs = 0;
            if (c.RingLive[slot]) NoteLossEcho(c, live: true, nowMs);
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
            c.RescuesSinceEcho = 0;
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
            _polls++;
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

    /// <summary>
    /// True with the send time and idx of the newest window upload when the chain provably did not take it: it reported an
    /// older window once the upload had time to echo. A rescue is never itself a candidate.
    /// </summary>
    internal bool TryGetUnechoedRegular(string mac, out long sentMs, out string idx)
    {
        sentMs = 0;
        idx = "";
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c) || c.LastConfirmMs == 0 || c.Reported.Length == 0 || IsBareIdx(c.Reported))
            {
                return false;
            }
            var slot = -1;
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && !c.RingLive[i] && (slot < 0 || c.RingMs[i] > c.RingMs[slot]))
                {
                    slot = i;
                }
            }
            if (slot < 0 || string.Equals(c.Ring[slot], c.RescueIdx, StringComparison.OrdinalIgnoreCase) || !StillOlder(c, c.RingDoneMs[slot]))
            {
                return false;
            }
            sentMs = c.RingMs[slot];
            idx = c.Ring[slot];
            return true;
        }
    }

    /// <summary>False once the chain has had <see cref="MaxRescuesWithoutEcho"/> rescues in a row with no echo between.</summary>
    internal bool RescueAllowed(string mac)
    {
        lock (_gate)
        {
            return !_chains.TryGetValue(mac, out var c) || c.RescuesSinceEcho < MaxRescuesWithoutEcho;
        }
    }

    /// <summary>A rescue of the upload <paramref name="origIdx"/>, sent at <paramref name="origSentMs"/>, is starting.</summary>
    internal void NoteRescueStart(string mac, string origIdx, long origSentMs)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.RescuesSinceEcho++;
            c.NextRescueOrigIdx = origIdx;
            c.NextRescueOrigSentMs = origSentMs;
        }
    }

    /// <summary>A rescue the TX budget did not admit sent nothing, so it is taken back off the cap.</summary>
    internal void NoteRescueNotAdmitted(string mac, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                return;
            }
            c.RescuesSinceEcho = Math.Max(0, c.RescuesSinceEcho - 1);
            if (RescueLineAllowed(c, nowMs))
            {
                log($"[slv3-rescue] chain {mac} not sent, no room in the air budget in time or its content changed, original idx={c.NextRescueOrigIdx}");
            }
        }
    }

    /// <summary>The window upload carrying <paramref name="idxHex"/> is a rescue; its outcome is logged when it is known.</summary>
    internal void NoteRescueUpload(string mac, string idxHex, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.Rescue = RescueState.Pending;
            c.RescueIdx = idxHex;
            c.RescueOrigIdx = c.NextRescueOrigIdx;
            c.RescueOrigSentMs = c.NextRescueOrigSentMs;
            c.RescueSentMs = nowMs;
            c.RescueDoneMs = 0;
            c.RescueProven = false;
            for (var i = 0; i < SentRingSize; i++)
            {
                if (string.Equals(c.Ring[i], c.RescueOrigIdx, StringComparison.OrdinalIgnoreCase)) c.RescueProven = StillOlder(c, c.RingDoneMs[i]);
            }
            c.StatRescues++;
            c.RescueLogged = RescueLineAllowed(c, nowMs);
            if (c.RescueLogged)
            {
                log($"[slv3-rescue] chain {mac} newest window upload unechoed, re-sent at age {nowMs - c.RescueOrigSentMs} ms, original idx={c.RescueOrigIdx} rescue idx={idxHex}, rescues without echo={c.RescuesSinceEcho}, chain shows {(c.Reported.Length > 0 ? c.Reported : "none")}{SkippedText(_rescueLines)}");
            }
        }
    }

    /// <summary>Rescues, and how many saved a lost upload, were spurious (the original echoed), were lost too, or cannot be told; reset by the call.</summary>
    internal (int Rescues, int Saved, int Spurious, int Lost, int Unknown) TakeRescueStats(string mac)
    {
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                return default;
            }
            var s = (c.StatRescues, c.StatSaved, c.StatSpurious, c.StatLost, c.StatUnknown);
            c.StatRescues = c.StatSaved = c.StatSpurious = c.StatLost = c.StatUnknown = 0;
            return s;
        }
    }

    private static string SkippedText(Slv3LineBudget budget) => budget.TakeSkipped() is > 0 and var n ? $", not logged before={n}" : "";

    /// <summary>Whether another ended-backoff line fits the limit over all chains.</summary>
    internal bool BackoffLineAllowed(long nowMs)
    {
        lock (_gate) return _backoffLines.Take(nowMs);
    }

    // Caller holds _gate.
    private bool RescueLineAllowed(Chain c, long nowMs)
    {
        if (nowMs - c.RescueWindowStartMs >= LineWindowMs)
        {
            c.RescueWindowStartMs = nowMs;
            c.RescueLines = 0;
        }
        return ++c.RescueLines <= RescueLinesPerWindow && _rescueLines.Take(nowMs);
    }

    // Caller holds _gate.
    private static void ResolveRescue(Chain c, string mac, string outcome, Action<string>? log)
    {
        if (c.RescueLogged)
        {
            log?.Invoke($"[slv3-rescue] chain {mac} rescue idx={c.RescueIdx} {outcome}");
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
                LeaveLoss(mac, gapChain);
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
    private bool LogRevert(Chain c, string mac, string previous, string current, long nowMs, Action<string> log, string rescue)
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
        var detail = _revertDetail.Take(nowMs) ? $", window {previous} packets={c.ShownPackets} late passes={c.ShownLate}" : "";
        // The upload the chain was last showing, not a newer one that may still be in flight.
        log($"[slv3-revert] chain {mac} idx {previous} -> {current} at {Stamp()}: last upload {sinceSend} ago, last echo {sinceConfirm} ago, uploads={c.Sent} echoes={c.Confirmed}{detail}, rescue={rescue}");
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
    private static void EndGap(Chain c, string mac, long nowMs, string endedBy, string confirmedIdx, Action<string> log)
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
        log($"[slv3-gap] chain {mac} start={WallStamp(c.GapStartMs, nowMs)} end={WallStamp(nowMs, nowMs)} durMs={nowMs - c.GapStartMs} sentIdx={c.GapStartIdx} confirmedIdx={(confirmedIdx.Length > 0 ? confirmedIdx : "none")} endedBy={endedBy} sentInGap={c.GapSent} reportsInGap={c.GapReports} sendFailInGap={c.GapFails} lastConfirmBeforeMs={beforeMs}{(skipped > 0 ? $" suppressedBefore={skipped}" : "")}");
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
        c.WedgeLogged = ++c.WedgeLines <= WedgeLinesPerWindow && _wedgeLines.Take(nowMs);
        if (c.WedgeLogged)
        {
            log($"[slv3-wedge] onset chain {mac} idx {previous} -> {current} at {Stamp()}{SkippedText(_wedgeLines)}: {WedgeContext?.Invoke(nowMs) ?? "no dongle state"}");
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
