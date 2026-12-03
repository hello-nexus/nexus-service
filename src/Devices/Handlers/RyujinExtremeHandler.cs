using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.Ryujin;

namespace Nexus.Service.Devices.Handlers;

/// <summary>
/// The ROG Ryujin III Extreme and White Edition: pump and fan control plus its built-in hardware-monitor screen.
/// Its own handler id, apart from the 360's live-panel one, because the Extreme takes no live frames.
/// </summary>
public sealed class RyujinExtremeHandler : IDeviceHandler
{
    private readonly RyujinCoolingHub _hub;
    private volatile int _seenProductId = RyujinCoolingProtocol.ProductId;

    public RyujinExtremeHandler(RyujinCoolingHub hub)
    {
        _hub = hub;
        Identifiers = RyujinCoolingProtocol.ProductIds.Select(pid => new UsbId(RyujinCoolingProtocol.VendorId, pid)).ToArray();
    }

    public string Id => RyujinCoolingProtocol.HandlerId;
    public string Name => "ASUS " + RyujinCoolingProtocol.ModelName(_hub.IsConnected ? _hub.ProductId : _seenProductId);
    public string Category => "cooler";

    public IReadOnlyList<UsbId> Identifiers { get; }

    public bool IsConnected(IReadOnlyList<UsbDeviceEntry> detectedDevices)
    {
        var seen = detectedDevices.FirstOrDefault(d => d.VendorId == RyujinCoolingProtocol.VendorId && RyujinCoolingProtocol.IsSupportedProduct(d.ProductId));
        if (seen is not null)
        {
            _seenProductId = seen.ProductId;
        }
        return _hub.IsConnected || seen is not null;
    }

    public string GetFirmwareVersion() => "";
}
