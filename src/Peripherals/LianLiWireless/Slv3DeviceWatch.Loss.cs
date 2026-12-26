using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>Diagnostic only. One event for a loss that hits every chain at once, with the dongle state at its start, while it lasts and at its end.</summary>
internal sealed partial class Slv3DeviceWatch
{
    // This many echoes within the stuck threshold mean the chain is back; single echoes also land during a loss.
    private const int EchoesToReturn = 3;
    // A chain nothing was sent to for this long says nothing about the link.
    private const long LossIdleMs = 60_000;
    // A chain missing from the receiver's lists this long is lost along with chains that miss their uploads; ordinary list gaps are shorter.
    private const long LossSilentMs = 10_000;
    // Once a chain is back, chains that left the list or are no longer sent to are waited for this long before the event ends without them.
    private const long LossRejoinMs = 60_000;
    internal const long LossLinePeriodMs = 10_000;
    private const int LossFastLines = 12;
    private const long LossSlowLinePeriodMs = 300_000;

    private sealed class LossTrack
    {
        public long LastSentMs;
        public long WindowUnechoedSinceMs;
        public readonly long[] EchoMs = new long[EchoesToReturn];
        public int EchoNext;
        public int Windows, Live, LiveEchoes, Heard;
        public bool Lost;
        public long LostSinceMs, FoundMs;
        public int EchoesAtLoss;
        // Counters when the event started, or when the chain joined it.
        public bool InEvent;
        public int Windows0, WindowEchoes0, Live0, LiveEchoes0, Heard0;
    }

    /// <summary>Dongle state for a loss line; the same rules as <see cref="WedgeContext"/>.</summary>
    internal Func<long, string>? LossContext { get; set; }
    /// <summary>The transmitter clock alone, for the start and end lines past the detail limit.</summary>
    internal Func<long, string>? LossClock { get; set; }

    // Every event logs its start and end; only the per-chain and dongle detail and the progress lines are limited.
    private readonly Slv3LineBudget _lossDetail = new(15);

    // Chains of the open event that left the list, so they rejoin it with their counters.
    private readonly Dictionary<string, LossTrack> _lossLeft = new(StringComparer.OrdinalIgnoreCase);
    private bool _lossOpen;
    private long _lossStartMs;
    private long _lossNextLineMs;
    private int _lossLines;
    private int _polls, _polls0;

    // Caller holds _gate.
    private static void NoteLossSent(Chain c, bool live, long nowMs)
    {
        var t = c.Loss;
        t.LastSentMs = nowMs;
        if (live)
        {
            t.Live++;
            return;
        }
        t.Windows++;
        if (t.WindowUnechoedSinceMs == 0) t.WindowUnechoedSinceMs = nowMs;
    }

    // Caller holds _gate.
    private static void NoteLossEcho(Chain c, bool live, long nowMs)
    {
        var t = c.Loss;
        t.EchoMs[t.EchoNext] = nowMs;
        t.EchoNext = (t.EchoNext + 1) % EchoesToReturn;
        if (live) t.LiveEchoes++;
        else t.WindowUnechoedSinceMs = 0;
    }

    // Caller holds _gate. EchoNext is the oldest of the kept echoes.
    private static bool IsLost(Chain c, long nowMs)
    {
        var t = c.Loss;
        var oldestEcho = t.EchoMs[t.EchoNext];
        var returned = oldestEcho != 0 && nowMs - oldestEcho < StuckAfterMs;
        if (!t.Lost)
        {
            var since = t.WindowUnechoedSinceMs == 0 ? c.UnconfirmedSinceMs
                : c.UnconfirmedSinceMs == 0 ? t.WindowUnechoedSinceMs
                : Math.Min(t.WindowUnechoedSinceMs, c.UnconfirmedSinceMs);
            if (returned || since == 0 || nowMs - since < StuckAfterMs)
            {
                return false;
            }
            t.Lost = true;
            t.LostSinceMs = since;
            t.EchoesAtLoss = c.WindowEchoes;
            t.FoundMs = 0;
            return true;
        }
        if (c.WindowEchoes != t.EchoesAtLoss || (c.UnconfirmedSinceMs == 0 && c.LastConfirmMs > t.LostSinceMs && nowMs - c.LastConfirmMs >= StuckAfterMs))
        {
            t.FoundMs = c.LastConfirmMs;
        }
        else if (returned)
        {
            t.FoundMs = oldestEcho;
        }
        else
        {
            return true;
        }
        t.Lost = false;
        t.WindowUnechoedSinceMs = 0;
        return false;
    }

    /// <summary>Opens, reports and closes the all-chains loss event; runs after every device-list poll, answered or not.</summary>
    internal void CheckLoss(long nowMs, Func<string, bool> isBound, Action<string> log)
    {
        lock (_gate)
        {
            var lost = 0;
            var silent = 0;
            var active = 0;
            var left = _lossLeft.Count;
            var since = long.MaxValue;
            var foundMs = 0L;
            foreach (var (mac, c) in _chains)
            {
                var t = c.Loss;
                // A chain of an open event stays in it without traffic, since uploads are held while the receiver is silent.
                if (!(_lossOpen && t.InEvent) && (t.LastSentMs == 0 || nowMs - t.LastSentMs > LossIdleMs || !isBound(mac)))
                {
                    t.Lost = false;
                    continue;
                }
                active++;
                if (_lossOpen && !t.InEvent) JoinLoss(c);
                if (IsLost(c, nowMs))
                {
                    if (_lossOpen && (!isBound(mac) || nowMs - t.LastSentMs > LossIdleMs)) left++;
                    else lost++;
                    since = Math.Min(since, t.LostSinceMs);
                }
                else if (nowMs - c.LastReportMs >= LossSilentMs)
                {
                    silent++;
                }
                foundMs = Math.Max(foundMs, t.FoundMs);
            }
            if (!_lossOpen)
            {
                if (active >= 2 && lost > 0 && lost + silent == active) StartLoss(nowMs, since, active, log);
                return;
            }
            if (lost == 0 && foundMs != 0 && (left == 0 || nowMs - foundMs >= LossRejoinMs))
            {
                EndLoss(nowMs, log);
                return;
            }
            if (nowMs < _lossNextLineMs) return;
            _lossNextLineMs = nowMs + (++_lossLines < LossFastLines ? LossLinePeriodMs : LossSlowLinePeriodMs);
            if (!_lossDetail.Take(nowMs)) return;
            log($"[slv3-loss] ongoing for {nowMs - _lossStartMs} ms, {lost + left} of {active + _lossLeft.Count} chains lost{(left > 0 ? $" ({left} not listed or not sent to)" : "")}: {LossState(nowMs)}");
        }
    }

    // Caller holds _gate.
    private static void JoinLoss(Chain c)
    {
        var t = c.Loss;
        t.InEvent = true;
        t.FoundMs = 0;
        (t.Windows0, t.WindowEchoes0, t.Live0, t.LiveEchoes0, t.Heard0) = (t.Windows, c.WindowEchoes, t.Live, t.LiveEchoes, t.Heard);
    }

    // Caller holds _gate.
    private void StartLoss(long nowMs, long sinceMs, int active, Action<string> log)
    {
        _lossOpen = true;
        _lossStartMs = sinceMs;
        _lossNextLineMs = nowMs + LossLinePeriodMs;
        _lossLines = 0;
        _polls0 = _polls;
        foreach (var c in _chains.Values)
        {
            c.Loss.InEvent = false;
            if (!c.Loss.Lost && c.Loss.LastSentMs != 0 && nowMs - c.LastReportMs >= LossSilentMs)
            {
                (c.Loss.Lost, c.Loss.LostSinceMs, c.Loss.EchoesAtLoss) = (true, c.LastReportMs == 0 ? nowMs : c.LastReportMs, c.WindowEchoes);
            }
            if (c.Loss.Lost) JoinLoss(c);
        }
        log($"[slv3-loss] start all {active} chains lost since {WallStamp(sinceMs, nowMs)}, {nowMs - sinceMs} ms ago: {LossDetail(nowMs)}");
    }

    // Caller holds _gate. The end is the last chain's return, not the poll that noticed it.
    private void EndLoss(long nowMs, Action<string>? log, string? reason = null)
    {
        if (!_lossOpen)
        {
            return;
        }
        _lossOpen = false;
        var endMs = reason is null ? _chains.Values.Where(c => c.Loss.InEvent).Max(c => c.Loss.FoundMs) : nowMs;
        log?.Invoke($"[slv3-loss] end durMs={endMs - _lossStartMs} at {WallStamp(endMs, nowMs)}, {nowMs - endMs} ms ago, endedBy={reason ?? "echo"}: {LossDetail(nowMs)}");
        foreach (var c in _chains.Values) c.Loss.InEvent = false;
        _lossLeft.Clear();
    }

    // Caller holds _gate. The chain's own echo count starts again when it returns, so the event's bases move with it.
    private void LeaveLoss(string mac, Chain c)
    {
        if (!_lossOpen || !c.Loss.InEvent) return;
        c.Loss.WindowEchoes0 -= c.WindowEchoes;
        c.Loss.EchoesAtLoss -= c.WindowEchoes;
        if (!c.Loss.Lost) (c.Loss.Lost, c.Loss.LostSinceMs, c.Loss.EchoesAtLoss, c.Loss.FoundMs) = (true, c.LastReportMs, 0, 0);
        _lossLeft[mac] = c.Loss;
    }

    // Caller holds _gate.
    private string LossDetail(long nowMs) => _lossDetail.Take(nowMs) ? LossState(nowMs) : LossClock?.Invoke(nowMs) ?? "no dongle state";

    // Caller holds _gate.
    private string LossState(long nowMs) => (LossContext?.Invoke(nowMs) ?? "no dongle state") + LossChains(nowMs);

    // Caller holds _gate. Records carry no signal strength, so the polls that missed a chain stand in for reception.
    private string LossChains(long nowMs)
    {
        var inv = CultureInfo.InvariantCulture;
        var polls = _polls - _polls0;
        var parts = new List<string>();
        foreach (var (mac, t) in _lossLeft)
        {
            parts.Add(string.Create(inv, $" | {mac} not listed, lost {nowMs - t.LostSinceMs} ms missedPolls={Math.Max(0, polls - (t.Heard - t.Heard0))}/{polls}"));
        }
        foreach (var (mac, c) in _chains)
        {
            var t = c.Loss;
            if (!t.InEvent) continue;
            var state = t.Lost ? string.Create(inv, $"lost {nowMs - t.LostSinceMs} ms") : t.FoundMs == 0 ? "idle" : string.Create(inv, $"back at +{t.FoundMs - _lossStartMs} ms");
            parts.Add(string.Create(inv, $" | {mac} {state} idx={(c.Reported.Length > 0 ? c.Reported : "none")} missedPolls={Math.Max(0, polls - (t.Heard - t.Heard0))}/{polls} windows={c.WindowEchoes - t.WindowEchoes0}/{t.Windows - t.Windows0} live={t.LiveEchoes - t.LiveEchoes0}/{t.Live - t.Live0} echoed"));
        }
        return string.Concat(parts);
    }
}
