using System;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Reads off packets a cut-short RX read left on the dongle before each GetDev, and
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
    private int _polls, _pollsWithLeftovers, _packets;

    internal Slv3RxDrain(Action<string>? log = null)
    {
        _log = log ?? Nexus.Service.Platform.ServiceLog.Info;
    }

    internal static bool IsEnabledAt(DateTime utcNow) => !AlternateByUtcHour || utcNow.Hour % 2 == 0;

    /// <summary>Whether this poll should drain; logs on the first call and at every flip.</summary>
    internal bool ShouldDrain(DateTime utcNow)
    {
        var enabled = IsEnabledAt(utcNow);
        lock (_gate)
        {
            if (_lastEnabled != enabled)
            {
                _lastEnabled = enabled;
                _log($"[slv3-rx-drain] {(enabled ? "on" : "off")} (hour ab)");
            }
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
            _polls++;
            if (drained > 0)
            {
                _pollsWithLeftovers++;
                _packets += drained;
            }
            if (nowMs - _periodStartMs >= LogIntervalMs)
            {
                line = $"[slv3-rx-drain] {(drainEnabled ? "on" : "off")} polls={_polls} withLeftovers={_pollsWithLeftovers} drainedPackets={_packets} in {nowMs - _periodStartMs} ms";
                _periodStartMs = nowMs;
                _polls = _pollsWithLeftovers = _packets = 0;
            }
        }
        if (line != null)
        {
            _log(line);
        }
    }
}
