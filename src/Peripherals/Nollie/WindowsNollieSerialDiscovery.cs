using System;
using System.Collections.Generic;
#if WINDOWS
using Microsoft.Win32;
using Nexus.Service.Devices.Detection.Native;
#endif

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>
/// The COM ports of a USB VID/PID. The CDC port of a composite board is its
/// "&amp;MI_nn" function devnode, which holds the port name; the serial number
/// is the instance id tail of the composite parent, and only when the hub
/// driver built it from the device's iSerialNumber (CM_DEVCAP_UNIQUEID).
/// </summary>
internal static class WindowsNollieSerialDiscovery
{
    // CfgMgr32 values.
    internal const uint CrSuccess = 0x00;
    internal const uint CrNoSuchDevnode = 0x0D;
    internal const uint DevcapUniqueId = 0x10;

    /// <summary>The devnode reads <see cref="FindIn"/> needs; each throws when the OS query itself fails.</summary>
    internal interface IDevnodes
    {
        IEnumerable<string> PresentUsbIds();

        /// <summary>"" when the devnode published no port.</summary>
        string PortName(string instanceId);

        /// <summary>A CR code: CM_Locate_DevNode for a present devnode.</summary>
        uint Locate(string instanceId, out uint devInst);

        /// <summary>The composite parent's instance id, or <paramref name="instanceId"/> for a single-function device.</summary>
        string UsbDeviceId(uint devInst, string instanceId);

        bool TryCapabilities(uint devInst, out uint caps);
    }

    /// <summary>A devnode that leaves mid-walk is skipped; any other failed read throws, so the caller can tell a failed lookup from a board that left.</summary>
    internal static List<(string Port, string Serial)> FindIn(IDevnodes devnodes, int vendorId, int productId)
    {
        var result = new List<(string, string)>();
        var prefix = $@"USB\VID_{vendorId:X4}&PID_{productId:X4}";
        foreach (var instanceId in devnodes.PresentUsbIds())
        {
            if (!instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var port = devnodes.PortName(instanceId);
            if (port.Length == 0) continue;
            if (SerialOf(devnodes, instanceId) is { } serial) result.Add((port, serial));
        }
        return result;
    }

    /// <summary>"" when the hub driver generated the id tail; null when the devnode left.</summary>
    private static string? SerialOf(IDevnodes devnodes, string instanceId)
    {
        if (!Located(devnodes, instanceId, out var devInst)) return null;
        var deviceId = devnodes.UsbDeviceId(devInst, instanceId);
        if (!Located(devnodes, deviceId, out var deviceInst)) return null;
        if (!devnodes.TryCapabilities(deviceInst, out var caps) || (caps & DevcapUniqueId) == 0) return "";
        var slash = deviceId.LastIndexOf('\\');
        return slash >= 0 && slash < deviceId.Length - 1 ? deviceId[(slash + 1)..] : "";
    }

    private static bool Located(IDevnodes devnodes, string instanceId, out uint devInst)
    {
        var cr = devnodes.Locate(instanceId, out devInst);
        if (cr == CrSuccess) return true;
        if (cr == CrNoSuchDevnode) return false;
        throw new InvalidOperationException($"CM_Locate_DevNode failed for {instanceId} (CR=0x{cr:X2})");
    }

#if WINDOWS
    internal static List<(string Port, string Serial)> Find(int vendorId, int productId)
        => FindIn(Native.Instance, vendorId, productId);

    private sealed class Native : IDevnodes
    {
        public static readonly Native Instance = new();

        public IEnumerable<string> PresentUsbIds() => CfgMgr32.GetPresentDeviceIds("USB");

        public string PortName(string instanceId)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
            return key?.GetValue("PortName") as string ?? "";
        }

        public uint Locate(string instanceId, out uint devInst) => CfgMgr32.LocateDevNode(instanceId, out devInst);

        public string UsbDeviceId(uint devInst, string instanceId) => CfgMgr32.GetUsbDeviceNodeInstanceId(devInst, instanceId);

        public bool TryCapabilities(uint devInst, out uint caps)
            => CfgMgr32.TryGetUInt32Property(devInst, in CfgMgr32.DEVPKEY_Device_Capabilities, out caps);
    }
#endif
}
