using System;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Reads off packets a cut-short RX read left on the dongle before each device-list poll (GetDev), and
/// counts them. FlushPipe drops only what the host buffered, so a stale page tail on
/// the device would head every later reply.
/// </summary>
internal sealed class Slv3RxDrain
{
    internal const int MaxPackets = 16;

    // Diagnostic A/B for the customer build: drain on during even UTC hours, off during odd.
    // Landing: set false (or delete the alternation) to keep the drain always on.
    internal const bool AlternateByUtcHour = true;

    private const long LogIntervalMs = 60_000;

    private readonly Action<string> _log;
    private readonly object _gate = new();
    private bool? _lastEnabled;
    private long _periodStartMs = -1;
    private int _polls, _pollsWithLeftovers, _packets, _failed;
    private long _lastPollMs;
    private long _nextFailLogMs;

    internal Slv3RxDrain(Action<string>? log = null)
    {
        _log = log ?? Nexus.Service.Platform.ServiceLog.Info;
    }

    internal static bool IsEnabledAt(DateTime utcNow) => !AlternateByUtcHour || utcNow.Hour % 2 == 0;

    /// <summary>Whether this poll should drain; logs on the first call and at every flip. A forced arm (the dev probe) replaces the hourly A/B.</summary>
    internal bool ShouldDrain(DateTime utcNow, bool? forced = null)
    {
        var enabled = forced ?? IsEnabledAt(utcNow);
        string? flushed = null;
        string? flip = null;
        lock (_gate)
        {
            if (_lastEnabled != enabled)
            {
                // Counters so far belong to the arm that just ended, so no line mixes arms.
                if (_lastEnabled is { } previous && _periodStartMs >= 0)
                {
                    flushed = PeriodLine(previous, _lastPollMs);
                }
                ResetPeriod();
                _lastEnabled = enabled;
                flip = $"[slv3-rx-drain] {(enabled ? "on" : "off")} ({(forced.HasValue ? "probe" : "hour ab")})";
            }
        }
        if (flushed != null)
        {
            _log(flushed);
        }
        if (flip != null)
        {
            _log(flip);
        }
        return enabled;
    }

    /// <summary>Calls tryReadStale until it reports no packet or the cap is hit; returns the packets drained.</summary>
    internal int Drain(Func<bool> tryReadStale)
    {
        var drained = 0;
        while (drained < MaxPackets && tryReadStale())
        {
            drained++;
        }
        return drained;
    }

    /// <summary>Records one poll (drained is 0 when the drain is off or found nothing) and emits the per-minute line.</summary>
    internal void NotePoll(long nowMs, int drained, bool drainEnabled)
    {
        string? line = null;
        lock (_gate)
        {
            if (_periodStartMs < 0)
            {
                _periodStartMs = nowMs;
            }
            _lastPollMs = nowMs;
            _polls++;
            if (drained > 0)
            {
                _pollsWithLeftovers++;
                _packets += drained;
            }
            if (nowMs - _periodStartMs >= LogIntervalMs)
            {
                line = PeriodLine(drainEnabled, nowMs);
                ResetPeriod();
                _periodStartMs = nowMs;
            }
        }
        if (line != null)
        {
            _log(line);
        }
    }

    /// <summary>The short read timeout could not be set: the poll is not counted as a drain; logged at most once a minute.</summary>
    internal void NoteDrainFailed(long nowMs, int error)
    {
        string? line = null;
        lock (_gate)
        {
            _failed++;
            // A period with failures only still has a start, so a flip flushes its count.
            if (_periodStartMs < 0)
            {
                _periodStartMs = nowMs;
            }
            _lastPollMs = nowMs;
            if (nowMs >= _nextFailLogMs)
            {
                _nextFailLogMs = nowMs + LogIntervalMs;
                line = $"[slv3-rx-drain] could not set the drain read timeout ({error}), undrained polls in the current period: {_failed}";
            }
        }
        if (line != null)
        {
            _log(line);
        }
    }

    // Caller holds _gate.
    private string PeriodLine(bool enabled, long nowMs) =>
        $"[slv3-rx-drain] {(enabled ? "on" : "off")} polls={_polls} withLeftovers={_pollsWithLeftovers} drainedPackets={_packets} undrained={_failed} in {nowMs - _periodStartMs} ms";

    // Caller holds _gate.
    private void ResetPeriod()
    {
        _polls = _pollsWithLeftovers = _packets = _failed = 0;
        _periodStartMs = -1;
    }
}
