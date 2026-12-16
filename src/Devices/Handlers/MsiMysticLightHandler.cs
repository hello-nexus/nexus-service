using System;
using System.Collections.Generic;
using Nexus.Service.Lighting;

namespace Nexus.Service.Devices.Handlers;

/// <summary>
/// MSI 761-byte Mystic Light motherboards (0DB0:0076, HID usage 0xFF00:0x01).
/// Detected by HID usage page/usage so 185-byte MSI boards sharing 0DB0:0076
/// (usage 0x0001:0x00) never match. Nexus Control is toggled on the device page
/// (LightingPageSwitch -> POST /devices/control) and on the Lighting page, so
/// SupportsNexusControl is false here to keep the sidebar row visible without
/// a redundant off-state badge.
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
