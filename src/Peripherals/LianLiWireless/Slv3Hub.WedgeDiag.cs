using System;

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
}
