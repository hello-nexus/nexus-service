using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Ryujin;

namespace Nexus.Service.Devices.Handlers;

/// <summary>
/// The ROG Ryujin III Extreme, White Edition, and screenless Ryujin II: pump and fan control, plus the
/// Extreme and White screen settings. Its own handler id, apart from the 360's live-panel one, because none take live frames.
/// </summary>
public sealed class RyujinExtremeHandler : IDeviceHandler
{
    private readonly RyujinCoolingHub _hub;
    private readonly HardwarePresence _presence;

    public RyujinExtremeHandler(RyujinCoolingHub hub, HardwarePresence presence)
    {
        _hub = hub;
        _presence = presence;
        Identifiers = RyujinCoolingProtocol.ProductIds.Select(pid => new UsbId(RyujinCoolingProtocol.VendorId, pid)).ToArray();
    }

    public string Id => RyujinCoolingProtocol.HandlerId;
    // Read from the bus at the moment of the call. A name remembered from an earlier IsConnected call is
    // the Extreme's until that call has happened, and the device list reads Name before it.
    public string Name => "ASUS " + RyujinCoolingProtocol.ModelName(RyujinDisplayProfile.ProductIdInUse(_hub, _presence));
    public string Category => "cooler";

    public IReadOnlyList<UsbId> Identifiers { get; }

    public bool IsConnected(IReadOnlyList<UsbDeviceEntry> detectedDevices) =>
        _hub.IsConnected
        || detectedDevices.Any(d => d.VendorId == RyujinCoolingProtocol.VendorId && RyujinCoolingProtocol.IsSupportedProduct(d.ProductId));

    public string GetFirmwareVersion() => _hub.Firmware;
}
