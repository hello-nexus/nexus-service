#if WINDOWS
using System;
using System.Collections.Generic;
using Microsoft.Win32;
using Nexus.Service.Devices.Detection.Native;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>
/// The COM ports of a USB VID/PID. The CDC port of a composite board is its
/// "&amp;MI_nn" function devnode, which holds the port name; the serial number
/// is the instance id tail of the composite parent, and only when the hub
/// driver built it from the device's iSerialNumber (CM_DEVCAP_UNIQUEID).
/// </summary>
internal static class WindowsNollieSerialDiscovery
{
    internal static List<(string Port, string Serial)> Find(int vendorId, int productId)
    {
        var result = new List<(string, string)>();
        var prefix = $@"USB\VID_{vendorId:X4}&PID_{productId:X4}";
        foreach (var instanceId in CfgMgr32.GetPresentDeviceIds("USB"))
        {
            if (!instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var port = PortName(instanceId);
            if (port.Length == 0) continue;
            result.Add((port, SerialOf(instanceId)));
        }
        return result;
    }

    /// <summary>The port a serial-class driver published for this devnode, or "" when it has none; a registry failure throws.</summary>
    private static string PortName(string instanceId)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
        return key?.GetValue("PortName") as string ?? "";
    }

    /// <summary>"" when the hub driver generated the id tail; throws when a present devnode cannot be located.</summary>
    private static string SerialOf(string instanceId)
    {
        if (CfgMgr32.LocateDevNode(instanceId, out var devInst) != CfgMgr32.CR_SUCCESS)
            throw new InvalidOperationException($"CM_Locate_DevNode failed for {instanceId}");
        var deviceId = CfgMgr32.GetUsbDeviceNodeInstanceId(devInst, instanceId);
        if (CfgMgr32.LocateDevNode(deviceId, out var deviceInst) != CfgMgr32.CR_SUCCESS)
            throw new InvalidOperationException($"CM_Locate_DevNode failed for {deviceId}");
        if (!CfgMgr32.TryGetUInt32Property(deviceInst, in CfgMgr32.DEVPKEY_Device_Capabilities, out var caps)) return "";
        if ((caps & CfgMgr32.CM_DEVCAP_UNIQUEID) == 0) return "";
        var slash = deviceId.LastIndexOf('\\');
        return slash >= 0 && slash < deviceId.Length - 1 ? deviceId[(slash + 1)..] : "";
    }
}
#endif
