using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>Per-period record of what the receiver returned to device-list polls, so the host health line shows deaf periods that upload counters hide.</summary>
internal sealed class Slv3ReceptionHealth
{
    internal readonly record struct Summary(int Heard, int NoData, int Other, int ChainsHeard, long StalledMs);

    private readonly object _gate = new();
    private readonly HashSet<string> _chains = new(StringComparer.OrdinalIgnoreCase);
    private int _heard, _noData, _other;
    private long _heardTotal, _noDataTotal, _otherTotal;
    private long _lastHeardMs = -1;
    private long _firstPollMs = -1;
    private bool _lastPollHeard;

    internal void OnReply(long nowMs, Slv3ReplyKind kind)
    {
        lock (_gate)
        {
            if (_firstPollMs < 0) _firstPollMs = nowMs;
            _lastPollHeard = kind == Slv3ReplyKind.Ok;
            switch (kind)
            {
                case Slv3ReplyKind.Ok:
                    _heard++;
                    _heardTotal++;
                    _lastHeardMs = nowMs;
                    break;
                // A valid reply listing no devices is an RF sampling gap, the same silence as no data.
                case Slv3ReplyKind.NoData:
                case Slv3ReplyKind.Empty:
                    _noData++;
                    _noDataTotal++;
                    break;
                default:
                    _other++;
                    _otherTotal++;
                    break;
            }
        }
    }

    /// <summary>Reply counts since the service started, so two loss lines can be compared.</summary>
    internal string DescribeTotals(long nowMs)
    {
        lock (_gate)
        {
            var last = _lastHeardMs < 0 ? "never" : $"{nowMs - _lastHeardMs} ms ago";
            return $"rx replies heard={_heardTotal} nodata={_noDataTotal} other={_otherTotal} lastHeard={last}";
        }
    }

    internal void OnChainHeard(string key)
    {
        lock (_gate) _chains.Add(key);
    }

    /// <summary>Counters since the last call, then reset. StalledMs is how long no poll has returned records, 0 while the last poll did.</summary>
    internal Summary Take(long nowMs)
    {
        lock (_gate)
        {
            var since = _lastHeardMs >= 0 ? _lastHeardMs : _firstPollMs;
            var stalled = _lastPollHeard || since < 0 ? 0 : nowMs - since;
            var s = new Summary(_heard, _noData, _other, _chains.Count, stalled);
            _heard = _noData = _other = 0;
            _chains.Clear();
            return s;
        }
    }
}
