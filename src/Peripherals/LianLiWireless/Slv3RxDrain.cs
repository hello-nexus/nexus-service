using System;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Reads off packets a cut-short RX read left on the dongle before each device-list poll (GetDev), and
/// counts them. FlushPipe drops only what the host buffered, so a stale page tail on
/// the device would head every later reply and leave the receiver deaf until it clears.
/// </summary>
internal sealed class Slv3RxDrain
{
    // Every packet of the largest GetDev reply, so a read cut short on its first packet is cleared in one pass.
    internal const int MaxPackets = (Slv3Hub.MaxDeviceListPages * Slv3Protocol.PageLength + Slv3Protocol.UsbPacketSize - 1) / Slv3Protocol.UsbPacketSize;

    private const long LogIntervalMs = 60_000;

    private readonly Action<string> _log;
    private readonly object _gate = new();
    private long _periodStartMs = -1;
    private int _polls, _pollsWithLeftovers, _packets, _failed;
    private long _totalLeftoverPolls, _totalPackets, _totalFailed;
    private long _nextFailLogMs;

    internal Slv3RxDrain(Action<string>? log = null)
    {
        _log = log ?? Nexus.Service.Platform.ServiceLog.Info;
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

    /// <summary>Records one drained poll; logs the period once per log interval if it found leftovers or had undrained polls.</summary>
    internal void NotePoll(long nowMs, int drained)
    {
        string? line = null;
        lock (_gate)
        {
            StartPeriodLocked(nowMs);
            _polls++;
            if (drained > 0)
            {
                _pollsWithLeftovers++;
                _packets += drained;
                _totalLeftoverPolls++;
                _totalPackets += drained;
            }
            line = TakePeriodLineLocked(nowMs);
        }
        if (line != null)
        {
            _log(line);
        }
    }

    /// <summary>The open period's counts and the totals since the link opened, without resetting anything.</summary>
    internal string Describe(long nowMs)
    {
        lock (_gate)
        {
            var periodMs = _periodStartMs < 0 ? 0 : nowMs - _periodStartMs;
            return $"polls={_polls} withLeftovers={_pollsWithLeftovers} packets={_packets} undrained={_failed} periodMs={periodMs} totalWithLeftovers={_totalLeftoverPolls} totalPackets={_totalPackets} totalUndrained={_totalFailed}";
        }
    }

    /// <summary>A poll that could not drain because a read timeout could not be set; logged at most once per log interval.</summary>
    internal void NoteDrainFailed(long nowMs, int error)
    {
        string? failLine = null;
        string? periodLine = null;
        lock (_gate)
        {
            StartPeriodLocked(nowMs);
            _failed++;
            _totalFailed++;
            if (nowMs >= _nextFailLogMs)
            {
                _nextFailLogMs = nowMs + LogIntervalMs;
                failLine = $"[slv3-rx-drain] could not set the rx read timeout ({error}), undrained polls in the current period: {_failed}";
            }
            periodLine = TakePeriodLineLocked(nowMs);
        }
        if (failLine != null)
        {
            _log(failLine);
        }
        if (periodLine != null)
        {
            _log(periodLine);
        }
    }

    // Caller holds _gate.
    private void StartPeriodLocked(long nowMs)
    {
        if (_periodStartMs < 0)
        {
            _periodStartMs = nowMs;
        }
    }

    // Caller holds _gate. Quiet periods (every poll clean) are reset without a line.
    private string? TakePeriodLineLocked(long nowMs)
    {
        if (nowMs - _periodStartMs < LogIntervalMs)
        {
            return null;
        }
        string? line = null;
        if (_pollsWithLeftovers > 0 || _failed > 0)
        {
            line = $"[slv3-rx-drain] polls={_polls} withLeftovers={_pollsWithLeftovers} drainedPackets={_packets} undrained={_failed} in {nowMs - _periodStartMs} ms";
        }
        _polls = _pollsWithLeftovers = _packets = _failed = 0;
        _periodStartMs = nowMs;
        return line;
    }
}
