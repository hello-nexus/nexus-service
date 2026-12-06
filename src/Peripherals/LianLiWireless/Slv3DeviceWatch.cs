using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Pairs each effect index we upload with the effect index the chain reports back in its
/// device-list record, so a chain that stops echoing shows up even while every USB write
/// succeeds. Mostly diagnostic; the writer also asks it whether the newest regular upload is
/// still unechoed (rescue) and whether a chain that never echoes has used up its rescues.
/// </summary>
internal sealed class Slv3DeviceWatch
{
    /// <summary>Unconfirmed this long reads as a stuck chain.</summary>
    internal const long StuckAfterMs = 3_000;

    private const int SentRingSize = 6;
    private const int BlindRingSize = 4;
    private const int BlindLinesPerWindow = 10;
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
        // Window index of the last priority upload, so a rescue never counts its own re-upload as a regular one.
        public string PriorityIdx = "";
        public int RescuesSinceEcho;
        public long RescueWindowStartMs;
        public int RescueLines;
        // The rescue being started, then the one waiting for its outcome: the original upload it doubles and its own idx.
        public string NextRescueOrigIdx = "";
        public long NextRescueOrigSentMs;
        public long NextRescueAgeMs;
        public RescueState Rescue;
        public string RescueIdx = "";
        public string RescueOrigIdx = "";
        public long RescueSentMs;
        public long RescueOrigSentMs;
        public int StatRescues, StatSaved, StatSpurious, StatLost;
        // Blind resends are kept apart from the ring so a long spell cannot push the unechoed regular upload out of it.
        public readonly string[] BlindIdx = { "", "", "", "" };
        public readonly long[] BlindMs = new long[BlindRingSize];
        public int BlindNext;
        // Blind resends sent in the busy spell with this identity, and the hub time before which the chain gets no more.
        public long BlindSpellId = long.MinValue;
        public int BlindSpellSent;
        public long NextBlindMs;
        public long BlindWindowStartMs;
        public int BlindLines;
        // Set by a revert, not by a stall-end replay: only a revert earns late passes outside the air budget.
        public bool ResendPriority;
        public readonly int[] RingPackets = new int[SentRingSize];
        public readonly string[] RingLate = new string[SentRingSize];
        // Detail of the upload the chain last echoed, kept after its ring slot is released.
        public int ShownPackets = -1;
        public string ShownLate = "unknown";
    }

    /// <summary>
    /// Least gap between forced re-uploads for one chain. A window lands with about this much margin before the chain
    /// reverts, so a resend inside it would revert again before the chain could have played the fresh window.
    /// </summary>
    internal const long ResendMinIntervalMs = 3_000;

    private const int RevertLinesPerWindow = 10;

    /// <summary>A chain whose rescues went unechoed this many times in a row is deaf, so it is not rescued again until it echoes.</summary>
    internal const int MaxRescuesWithoutEcho = 3;

    private const int RescueLinesPerWindow = 10;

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
    internal void NoteSent(string mac, string idxHex, long nowMs, Action<string>? log = null, bool live = false, bool blind = false)
    {
        lock (_gate)
        {
            var c = For(mac);
            if (blind)
            {
                // Not an echo candidate and not a counted upload: only its idx is remembered, to read the chain's recovery.
                c.BlindIdx[c.BlindNext] = idxHex;
                c.BlindMs[c.BlindNext] = nowMs;
                c.BlindNext = (c.BlindNext + 1) % BlindRingSize;
                return;
            }
            c.Sent++;
            if (!live && c.Rescue == RescueState.Pending)
            {
                ResolveRescue(c, mac, "neither the original nor the rescue echoed before the next upload", nowMs, log, lost: true);
            }
            if (!live)
            {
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
            c.PriorityIdx = idxHex;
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
            if (c.Rescue == RescueState.Pending)
            {
                if (string.Equals(c.RescueIdx, idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    ResolveRescue(c, mac, $"echoed after {nowMs - c.RescueSentMs} ms, saved the chain (original idx={c.RescueOrigIdx} not echoed)", nowMs, log, saved: true);
                }
                else if (string.Equals(c.RescueOrigIdx, idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    ResolveRescue(c, mac, $"spurious, original idx={c.RescueOrigIdx} echoed {nowMs - c.RescueOrigSentMs} ms after its send ({nowMs - c.RescueSentMs} ms after the rescue)", nowMs, log, spurious: true);
                }
            }
            if (IsRevert(previous, idxHex))
            {
                var rescueLabel = c.Rescue switch
                {
                    RescueState.Echoed => "echoed",
                    RescueState.Pending when nowMs - c.RescueSentMs >= SlowEchoMs => "lost",
                    RescueState.Pending => "pending",
                    _ => "none",
                };
                if (rescueLabel == "lost")
                {
                    ResolveRescue(c, mac, "not echoed, chain reverted", nowMs, log, lost: true);
                }
                var logged = LogRevert(c, mac, previous, idxHex, nowMs, log, rescueLabel);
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
            var slot = -1;
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && string.Equals(c.Ring[i], idxHex, StringComparison.OrdinalIgnoreCase))
                {
                    slot = i;
                    break;
                }
            }
            long echoedSentMs;
            if (slot >= 0)
            {
                var latency = nowMs - c.RingMs[slot];
                LogEcho(c, mac, "ok", c.Ring[slot], c.RingMs[slot], nowMs, log, latency);
                c.Confirmed++;
                c.ShownPackets = c.RingPackets[slot];
                c.ShownLate = c.RingLate[slot] ?? "unknown";
                c.LatencySum += latency;
                c.LatencyMax = Math.Max(c.LatencyMax, latency);
                echoedSentMs = c.RingMs[slot];
            }
            else
            {
                // A blind resend echoing ends the unechoed streak like any echo, without entering the echo statistics.
                var blindSlot = -1;
                for (var i = 0; i < BlindRingSize; i++)
                {
                    if (c.BlindIdx[i].Length > 0 && string.Equals(c.BlindIdx[i], idxHex, StringComparison.OrdinalIgnoreCase))
                    {
                        blindSlot = i;
                        break;
                    }
                }
                if (blindSlot < 0)
                {
                    return;
                }
                echoedSentMs = c.BlindMs[blindSlot];
            }
            c.RescuesSinceEcho = 0;
            // Uploads older than the confirmed one were overtaken, so they never will.
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && c.RingMs[i] <= echoedSentMs)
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

    /// <summary>
    /// True when the newest regular window upload was fully sent and the chain has not echoed it, while the chain
    /// has echoed before and still shows a real window. A chain that never echoed is not a rescue candidate.
    /// </summary>
    internal bool HasUnechoedRegular(string mac) => TryGetUnechoedRegular(mac, out _, out _);

    /// <summary>As <see cref="HasUnechoedRegular"/>, with the hub-clock time that upload finished sending and its window index.</summary>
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
            if (slot < 0 || string.Equals(c.Ring[slot], c.PriorityIdx, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            sentMs = c.RingMs[slot];
            idx = c.Ring[slot];
            return true;
        }
    }

    /// <summary>Blind resends sent to the chain in the busy spell <paramref name="spellId"/>.</summary>
    internal int BlindSentInSpell(string mac, long spellId)
    {
        lock (_gate)
        {
            return _chains.TryGetValue(mac, out var c) && c.BlindSpellId == spellId ? c.BlindSpellSent : 0;
        }
    }

    /// <summary>Hub time before which the chain gets no further blind resend.</summary>
    internal long NextBlindMs(string mac)
    {
        lock (_gate)
        {
            return _chains.TryGetValue(mac, out var c) ? c.NextBlindMs : 0;
        }
    }

    /// <summary>A blind resend to the chain is starting in the busy spell <paramref name="spellId"/>; the count restarts with a new spell.</summary>
    internal void NoteBlindStart(string mac, long spellId, long nextBlindMs)
    {
        lock (_gate)
        {
            var c = For(mac);
            if (c.BlindSpellId != spellId)
            {
                c.BlindSpellId = spellId;
                c.BlindSpellSent = 0;
            }
            c.BlindSpellSent++;
            c.NextBlindMs = nextBlindMs;
        }
    }

    /// <summary>A blind resend carrying <paramref name="idxHex"/> went out during a busy spell that is <paramref name="spellAgeMs"/> old.</summary>
    internal void NoteBlindUpload(string mac, string idxHex, long nowMs, long spellAgeMs, Action<string> log)
    {
        lock (_gate)
        {
            var c = For(mac);
            if (nowMs - c.BlindWindowStartMs >= LineWindowMs)
            {
                c.BlindWindowStartMs = nowMs;
                c.BlindLines = 0;
            }
            if (++c.BlindLines <= BlindLinesPerWindow)
            {
                log($"[slv3-blind-resend] chain {mac} idx={idxHex} spellAgeMs={spellAgeMs}");
            }
        }
    }

    /// <summary>
    /// The newest non-live upload (a priority or rescue upload included, a blind resend never) when the chain
    /// has not echoed it. <paramref name="blindAfter"/> is whether a blind resend went out since that upload,
    /// <paramref name="everEchoed"/> whether the chain has echoed at all (a deaf one is not worth resending to).
    /// </summary>
    internal bool TryGetUnechoedNewest(string mac, out long sentMs, out string idx, out bool blindAfter, out bool everEchoed)
    {
        sentMs = 0;
        idx = "";
        blindAfter = false;
        everEchoed = false;
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                return false;
            }
            everEchoed = c.LastConfirmMs != 0;
            var slot = -1;
            for (var i = 0; i < SentRingSize; i++)
            {
                if (c.Ring[i].Length > 0 && !c.RingLive[i] && (slot < 0 || c.RingMs[i] > c.RingMs[slot]))
                {
                    slot = i;
                }
            }
            if (slot < 0)
            {
                return false;
            }
            sentMs = c.RingMs[slot];
            idx = c.Ring[slot];
            for (var i = 0; i < BlindRingSize; i++)
            {
                blindAfter |= c.BlindIdx[i].Length > 0 && c.BlindMs[i] >= sentMs;
            }
            return true;
        }
    }

    /// <summary>The window upload carrying <paramref name="idxHex"/> is a rescue: not a regular upload, and not a revert resend with its own line and budget.</summary>
    internal void NoteRescueUpload(string mac, string idxHex, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.PriorityIdx = idxHex;
            c.Rescue = RescueState.Pending;
            c.RescueIdx = idxHex;
            c.RescueOrigIdx = c.NextRescueOrigIdx;
            c.RescueOrigSentMs = c.NextRescueOrigSentMs;
            c.RescueSentMs = nowMs;
            c.StatRescues++;
            if (nowMs - c.RescueWindowStartMs >= LineWindowMs)
            {
                c.RescueWindowStartMs = nowMs;
                c.RescueLines = 0;
            }
            if (++c.RescueLines <= RescueLinesPerWindow)
            {
                log($"[slv3-rescue] chain {mac} newest window upload unechoed, re-sent age={c.NextRescueAgeMs} ms, original idx={c.RescueOrigIdx} rescue idx={idxHex}, rescues without echo={c.RescuesSinceEcho}, chain shows {(c.Reported.Length > 0 ? c.Reported : "none")}");
            }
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
    internal void NoteRescueStart(string mac, long nowMs, string origIdx, long origSentMs)
    {
        lock (_gate)
        {
            var c = For(mac);
            c.RescuesSinceEcho++;
            c.NextRescueOrigIdx = origIdx;
            c.NextRescueOrigSentMs = origSentMs;
            c.NextRescueAgeMs = nowMs - origSentMs;
        }
    }

    /// <summary>Rescue, saved (rescue echoed first), spurious (original echoed) and lost counts since the last call, then reset.</summary>
    internal (int Rescues, int Saved, int Spurious, int Lost) TakeRescueStats(string mac)
    {
        lock (_gate)
        {
            if (!_chains.TryGetValue(mac, out var c))
            {
                return default;
            }
            var s = (c.StatRescues, c.StatSaved, c.StatSpurious, c.StatLost);
            c.StatRescues = c.StatSaved = c.StatSpurious = c.StatLost = 0;
            return s;
        }
    }

    // Caller holds _gate.
    private static void ResolveRescue(Chain c, string mac, string outcome, long nowMs, Action<string>? log, bool lost = false, bool saved = false, bool spurious = false)
    {
        c.Rescue = saved || spurious ? RescueState.Echoed : RescueState.None;
        if (lost) c.StatLost++;
        if (saved) c.StatSaved++;
        if (spurious) c.StatSpurious++;
        log?.Invoke($"[slv3-rescue] chain {mac} rescue idx={c.RescueIdx} {outcome}");
    }

    /// <summary>The chain left the list; a stuck state ends with it.</summary>
    internal void Remove(string mac, long nowMs, Action<string> log)
    {
        lock (_gate)
        {
            if (_chains.TryGetValue(mac, out var gapChain))
            {
                EndGap(gapChain, mac, nowMs, "drop", "", log);
            }
            if (_chains.Remove(mac, out var c) && c.Stuck && !c.StuckSilent)
            {
                log($"[lianli-wireless] chain {mac} STUCK ended at {Stamp()}: chain dropped after {nowMs - c.StuckSinceMs} ms stuck");
            }
        }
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
    private static bool LogRevert(Chain c, string mac, string previous, string current, long nowMs, Action<string> log, string rescue)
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
        log($"[slv3-revert] chain {mac} idx {previous} -> {current} at {Stamp()}: last upload {sinceSend} ago, last echo {sinceConfirm} ago, uploads={c.Sent} echoes={c.Confirmed}, window {previous} packets={c.ShownPackets} late passes={c.ShownLate} rescue={rescue}");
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

    // Wall clock with milliseconds for a hub tick time, anchored on the current tick.
    private static string WallStamp(long tickMs, long nowTickMs) =>
        DateTime.UtcNow.AddMilliseconds(tickMs - nowTickMs).ToString("HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string Stamp() => DateTime.UtcNow.ToString("HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
