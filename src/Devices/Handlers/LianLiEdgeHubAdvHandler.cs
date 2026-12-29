using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.LianLiEdgeHubAdv;

namespace Nexus.Service.Devices.Handlers;

/// <summary>
/// Read-only temperature hub (Lian Li EDGE Hub ADV, 39B0:0101). Exposes two cooler
/// temperature probes with no lighting, no fan control, and no dedicated device page;
/// appears in device inventory and Settings -> Devices / Nexus Control.
/// </summary>
public sealed class LianLiEdgeHubAdvHandler : IDeviceHandler
{
    private readonly LianLiEdgeHubAdvHub _hub;

    public LianLiEdgeHubAdvHandler(LianLiEdgeHubAdvHub hub)
    {
        _hub = hub;
    }

    public string Id => LianLiEdgeHubAdvProtocol.DeviceId;
    public string Name => LianLiEdgeHubAdvProtocol.ProductName;
    public string Category => "hub";

    /// <summary>Sensor-only hub: probes appear in Monitoring and Cooling curves, with no device page.</summary>
    public bool HasPage => false;

    public bool DrivesDisplay(IReadOnlyList<UsbDeviceEntry> detectedDevices) => false;

    public IReadOnlyList<UsbId> Identifiers { get; } = new[]
    {
        new UsbId(LianLiEdgeHubAdvProtocol.VendorId, LianLiEdgeHubAdvProtocol.ProductId),
    };

    public bool IsConnected(IReadOnlyList<UsbDeviceEntry> detectedDevices) =>
        _hub.IsConnected || detectedDevices.Any(d => LianLiEdgeHubAdvProtocol.IsSupported(d.VendorId, d.ProductId));

    public string GetFirmwareVersion() => "";
}
