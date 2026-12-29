using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.AsiahorseUmbra;

namespace Nexus.Service.Devices.Handlers;

public sealed class AsiahorseUmbraHandler : IDeviceHandler
{
    private readonly UmbraHub _hub;

    public AsiahorseUmbraHandler(UmbraHub hub)
    {
        _hub = hub;
        Identifiers = UmbraProtocol.ProductIds.Select(pid => new UsbId(UmbraProtocol.VendorId, pid)).ToArray();
    }

    public string Id => UmbraConnectionWorker.HandlerId;
    public string Name => _hub.IsConnected ? _hub.ModelName : UmbraProtocol.ModelNameFor(0);
    public string Category => "controller";

    public IReadOnlyList<UsbId> Identifiers { get; }

    public bool IsConnected(IReadOnlyList<UsbDeviceEntry> detectedDevices) =>
        _hub.IsConnected
        || detectedDevices.Any(d => d.VendorId == UmbraProtocol.VendorId && UmbraProtocol.IsSupportedProductId(d.ProductId));

    public string GetFirmwareVersion() => _hub.Snapshot.Firmware;
}
