using System;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiWireless;

public sealed partial class Slv3Hub
{
    private readonly Slv3TxWriteLog _txLog = new();

    /// <summary>
    /// TX and RX dongle state for a wedge line. Called from the device-list poll, which holds the hub lock,
    /// so the chain count is read without taking it again.
    /// </summary>
    internal string DescribeWedgeContext(long nowMs) =>
        $"{_txLog.Describe(nowMs)}, rx drain {_rx?.DescribeRxDrain(nowMs) ?? "n/a"}, txThrottled={TxThrottled}, chains={_knownChains.Count}";

    /// <summary>TX, RX and link state for an all-chains loss line, from what the service already polls. Same locking as <see cref="DescribeWedgeContext"/>.</summary>
    internal string DescribeLossContext(long nowMs) =>
        $"{_txLog.DescribeClock(nowMs)}, {DescribeWedgeContext(nowMs)}, {Reception.DescribeTotals(nowMs)}, rxFailStreak={_rxFailStreak} rxBusyStreak={_rxBusyStreak} rxRecoveries={_rxRecoveries} txRecoveries={_txRecoveries} link={State.LinkStatus} channel={_channel} air={TxBudget.Count()}/s, signal=not reported by the receiver";

    private void CheckLossLocked() =>
        DeviceWatch.CheckLoss(_nowMs(), key => _knownChains.TryGetValue(key, out var k) && IsBoundToUsLocked(k.Record), ServiceLog.Info);
}
