using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Devices.Handlers;

namespace Nexus.Service.Platform.Linux;

/// <summary>Kernel input nodes read from sysfs, to tell the Y70 digitizer from other touch devices.</summary>
internal static class LinuxInputDevices
{
    private const int CorsairVendor = 0x1B1C;
    private const int CorsairEdgeEndpoint = 0x1D0D;

    /// <summary>
    /// One kernel event node (<c>/dev/input/eventN</c>) of a Y70 digitizer, which has several, including a
    /// "Mouse" one. UsbDevice is the sysfs path of the USB device they share, or empty when not found.
    /// </summary>
    internal readonly record struct TouchNode(string EventName, string Name, int VendorId, int ProductId, string UsbDevice);

    /// <summary>Only the distinct device names from <see cref="ReadY70TouchNodes"/>, for Hyprland, which configures touch devices by name.</summary>
    internal static List<string> ReadY70TouchNames(string sysRoot = "/sys")
        => ReadY70TouchNodes(sysRoot).Select(n => n.Name).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// One entry per event node carrying a Y70 digitizer id, for callers that must identify the exact device (X11). The Xeneon Edge shares the
    /// 27C0:0859 id and is told apart by a Corsair endpoint on the same internal hub.
    /// </summary>
    internal static List<TouchNode> ReadY70TouchNodes(string sysRoot = "/sys")
    {
        var nodes = new List<TouchNode>();
        try
        {
            var input = Path.Combine(sysRoot, "class", "input");
            if (!Directory.Exists(input))
                return nodes;
            foreach (var dir in Directory.GetDirectories(input, "event*"))
            {
                var device = Path.Combine(dir, "device");
                var vid = LinuxSysfs.ReadHex(Path.Combine(device, "id", "vendor"));
                var pid = LinuxSysfs.ReadHex(Path.Combine(device, "id", "product"));
                if (vid is null || pid is null || !Y70Handler.TouchDigitizers.Any(t => t.VendorId == vid && t.ProductId == pid))
                    continue;
                if (LinuxSysfs.ReadText(Path.Combine(device, "name")) is not { Length: > 0 } name)
                    continue;
                if (HasEdgeCompanion(dir))
                    continue;
                nodes.Add(new TouchNode(Path.GetFileName(dir), name, vid.Value, pid.Value, UsbDevice(dir)?.FullName ?? ""));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[touch-map] reading input devices failed: {ex.Message}");
            return [];
        }
        return nodes;
    }

    /// <summary>True when a Corsair Xeneon Edge endpoint sits on the same USB hub as this event node's device.</summary>
    internal static bool HasEdgeCompanion(string eventDir)
    {
        if (UsbDevice(eventDir)?.Parent is not { } hub)
            return false;
        foreach (var sibling in hub.GetDirectories())
        {
            if (LinuxSysfs.ReadHex(Path.Combine(sibling.FullName, "idVendor")) == CorsairVendor
                && LinuxSysfs.ReadHex(Path.Combine(sibling.FullName, "idProduct")) == CorsairEdgeEndpoint)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The USB device behind an event node. <paramref name="eventDir"/> is the class entry, itself a
    /// symlink; its relative <c>device</c> link only resolves from the real directory.
    /// </summary>
    private static DirectoryInfo? UsbDevice(string eventDir)
    {
        var realEvent = Directory.ResolveLinkTarget(eventDir, returnFinalTarget: true)?.FullName ?? eventDir;
        var deviceLink = Path.Combine(realEvent, "device");
        var real = Directory.ResolveLinkTarget(deviceLink, returnFinalTarget: true)?.FullName ?? deviceLink;
        var usb = new DirectoryInfo(real);
        while (usb is not null && !File.Exists(Path.Combine(usb.FullName, "idVendor")))
            usb = usb.Parent;
        return usb;
    }
}
