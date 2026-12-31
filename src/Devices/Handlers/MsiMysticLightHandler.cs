using System;
using System.Collections.Generic;
using Nexus.Service.Lighting;

namespace Nexus.Service.Devices.Handlers;

/// <summary>
/// MSI 761-byte Mystic Light boards (0DB0:0076, HID usage 0xFF00:0x01; never 185-byte 0x0001:0x00).
/// SupportsNexusControl is false so the sidebar stays visible regardless of Nexus Control while
/// the page reads nexusControl from GET /devices/msi-mystic-light/lighting.
/// </summary>
public sealed class MsiMysticLightHandler : IDeviceHandler
{
    public const string HandlerId = "msi-mystic-light";

    private readonly MsiMysticLightService _service;

    public MsiMysticLightHandler(MsiMysticLightService service)
    {
        _service = service;
    }

    public string Id => HandlerId;
    public string Name => "MSI Mystic Light";
    public string Category => "motherboard";
    public IReadOnlyList<UsbId> Identifiers => Array.Empty<UsbId>();
    public bool SupportsNexusControl => false;
    public bool HasPage => true;

    public bool IsConnected(IReadOnlyList<UsbDeviceEntry> detectedDevices) => _service.IsConnected();

    public string GetFirmwareVersion() => "";
}
