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
    internal const long LossLinePeriodMs = 10_000;
    private const int LossFastLines = 12;
    private const long LossSlowLinePeriodMs = 60_000;
    private const long LossEventWindowMs = 600_000;
    private const int LossEventsPerWindow = 10;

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

    private bool _lossOpen;
    private bool _lossLogged;
    private long _lossStartMs;
    private long _lossNextLineMs;
    private int _lossLines;
    private long _lossWindowStartMs = long.MinValue;
    private int _lossEvents, _lossSuppressed;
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
        if (c.WindowEchoes != t.EchoesAtLoss || (c.UnconfirmedSinceMs == 0 && nowMs - c.LastConfirmMs >= StuckAfterMs))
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
            var active = 0;
            var since = long.MaxValue;
            foreach (var (mac, c) in _chains)
            {
                if (c.Loss.LastSentMs == 0 || nowMs - c.Loss.LastSentMs > LossIdleMs || !isBound(mac))
                {
                    c.Loss.Lost = false;
                    continue;
                }
                active++;
                if (_lossOpen && !c.Loss.InEvent) JoinLoss(c);
                if (!IsLost(c, nowMs)) continue;
                lost++;
                since = Math.Min(since, c.Loss.LostSinceMs);
            }
            if (!_lossOpen)
            {
                if (active >= 2 && lost == active) StartLoss(nowMs, since, active, log);
                return;
            }
            if (lost == 0)
            {
                EndLoss(nowMs, log);
                return;
            }
            if (!_lossLogged || nowMs < _lossNextLineMs) return;
            _lossNextLineMs = nowMs + (++_lossLines < LossFastLines ? LossLinePeriodMs : LossSlowLinePeriodMs);
            log($"[slv3-loss] ongoing for {nowMs - _lossStartMs} ms, {lost} of {active} chains lost: {LossContext?.Invoke(nowMs) ?? "no dongle state"}{LossChains(nowMs)}");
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
            if (c.Loss.Lost) JoinLoss(c);
        }
        if (_lossWindowStartMs == long.MinValue || nowMs - _lossWindowStartMs >= LossEventWindowMs)
        {
            _lossWindowStartMs = nowMs;
            _lossEvents = 0;
        }
        _lossLogged = ++_lossEvents <= LossEventsPerWindow;
        if (!_lossLogged)
        {
            _lossSuppressed++;
            return;
        }
        var skipped = _lossSuppressed;
        _lossSuppressed = 0;
        log($"[slv3-loss] start all {active} chains lost since {WallStamp(sinceMs, nowMs)}, {nowMs - sinceMs} ms ago{(skipped > 0 ? $", events not logged before={skipped}" : "")}: {LossContext?.Invoke(nowMs) ?? "no dongle state"}{LossChains(nowMs)}");
    }

    // Caller holds _gate. The end is the last chain's return, not the poll that noticed it.
    private void EndLoss(long nowMs, Action<string>? log, string? reason = null)
    {
        if (!_lossOpen)
        {
            return;
        }
        _lossOpen = false;
        var found = _chains.Values.Where(c => c.Loss.InEvent).Select(c => c.Loss.FoundMs).DefaultIfEmpty(0).Max();
        var endMs = found == 0 ? nowMs : found;
        if (_lossLogged)
        {
            log?.Invoke($"[slv3-loss] end durMs={endMs - _lossStartMs} at {WallStamp(endMs, nowMs)}, {nowMs - endMs} ms ago, endedBy={reason ?? (found == 0 ? "no traffic" : "echo")}: {LossContext?.Invoke(nowMs) ?? "no dongle state"}{LossChains(nowMs)}");
        }
        foreach (var c in _chains.Values) c.Loss.InEvent = false;
    }

    // Caller holds _gate. Records carry no signal strength, so the polls that missed a chain stand in for reception.
    private string LossChains(long nowMs)
    {
        var inv = CultureInfo.InvariantCulture;
        var polls = _polls - _polls0;
        var parts = new List<string>();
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
