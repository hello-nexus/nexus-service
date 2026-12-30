using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace Nexus.Service.Devices.Detection;

/// <summary>
/// macOS USB enumeration: IOKit's IOUSBHostDevice registry entries first
/// (idVendor/idProduct/USB Product Name/USB Serial Number/locationID), with
/// the system_profiler SPUSBDataType -json parser as the fallback - on macOS
/// 26 system_profiler prints an empty USB tree.
/// </summary>
public sealed unsafe class MacUsbEnumerator : IUsbEnumerator
{
    public List<UsbDeviceEntry> Enumerate()
    {
        try
        {
            var native = EnumerateIoKit();
            if (native.Count > 0)
            {
                return native;
            }
            var json = ShellOut("/usr/sbin/system_profiler", "SPUSBDataType", "-json");
            return ParseJson(json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[usb-enum] macOS enumeration failed: {ex.Message}");
            return new List<UsbDeviceEntry>();
        }
    }

    private static List<UsbDeviceEntry> EnumerateIoKit()
    {
        var result = new List<UsbDeviceEntry>();
        if (!OperatingSystem.IsMacOS())
        {
            return result;
        }
        var matching = IOServiceMatching("IOUSBHostDevice");
        if (matching == IntPtr.Zero)
        {
            return result;
        }
        uint iterator;
        // IOServiceGetMatchingServices consumes the matching dictionary.
        if (IOServiceGetMatchingServices(0, matching, &iterator) != 0)
        {
            return result;
        }
        try
        {
            for (var service = IOIteratorNext(iterator); service != 0; service = IOIteratorNext(iterator))
            {
                try
                {
                    var vid = IntProperty(service, "idVendor");
                    var pid = IntProperty(service, "idProduct");
                    if (vid is null || pid is null || vid <= 0 || pid <= 0)
                    {
                        continue;
                    }
                    var location = IntProperty(service, "locationID");
                    var product = StringProperty(service, "USB Product Name");
                    var manufacturer = StringProperty(service, "USB Vendor Name");
                    result.Add(new UsbDeviceEntry
                    {
                        VendorId = vid.Value,
                        ProductId = pid.Value,
                        Name = product,
                        Manufacturer = manufacturer,
                        ManufacturerString = manufacturer,
                        ProductString = product,
                        Serial = StringProperty(service, "USB Serial Number"),
                        Location = location is null ? "" : $"0x{location.Value:x8}",
                        Class = "",
                        Speed = "",
                        Driver = "",
                        HardwareId = $"USB\\VID_{vid.Value:X4}&PID_{pid.Value:X4}",
                    });
                }
                finally
                {
                    IOObjectRelease(service);
                }
            }
        }
        finally
        {
            IOObjectRelease(iterator);
        }
        return result;
    }

    /// <summary>Known devices with the entries above them in the IOService plane that carry a USB identity (hubs); read-only IORegistry walk.</summary>
    internal static List<Nexus.Service.Diagnostics.UsbTopologyDevice> ReadTopology(Func<int, int, bool> isKnown)
    {
        var result = new List<Nexus.Service.Diagnostics.UsbTopologyDevice>();
        if (!OperatingSystem.IsMacOS())
        {
            return result;
        }
        var matching = IOServiceMatching("IOUSBHostDevice");
        uint iterator;
        if (matching == IntPtr.Zero || IOServiceGetMatchingServices(0, matching, &iterator) != 0)
        {
            return result;
        }
        try
        {
            for (var service = IOIteratorNext(iterator); service != 0; service = IOIteratorNext(iterator))
            {
                try
                {
                    var node = TopologyNode(service);
                    var vid = IntProperty(service, "idVendor") ?? 0;
                    var pid = IntProperty(service, "idProduct") ?? 0;
                    if (node is null || !isKnown(vid, pid))
                    {
                        continue;
                    }
                    var device = new Nexus.Service.Diagnostics.UsbTopologyDevice { Device = node };
                    var current = service;
                    var ownsCurrent = false;
                    for (var depth = 0; depth < 16; depth++)
                    {
                        uint parent;
                        var rc = IORegistryEntryGetParentEntry(current, "IOService", &parent);
                        if (ownsCurrent)
                        {
                            IOObjectRelease(current);
                            ownsCurrent = false;
                        }
                        if (rc != 0)
                        {
                            break;
                        }
                        current = parent;
                        ownsCurrent = true;
                        if (TopologyNode(current) is { } hub)
                        {
                            device.Parents.Add(hub);
                        }
                    }
                    if (ownsCurrent)
                    {
                        IOObjectRelease(current);
                    }
                    result.Add(device);
                }
                finally
                {
                    IOObjectRelease(service);
                }
            }
        }
        finally
        {
            IOObjectRelease(iterator);
        }
        return result;
    }

    /// <summary>
    /// Callout devices (/dev/cu.*) of the serial ports whose USB device is
    /// <paramref name="vendorId"/>:<paramref name="productId"/>, with that
    /// device's USB Serial Number: each IOSerialBSDClient walked up the
    /// IOService plane to its IOUSBHostDevice. Read-only; throws when IOKit
    /// refuses the query.
    /// </summary>
    internal static List<(string Port, string Serial)> FindSerialPorts(int vendorId, int productId)
    {
        var result = new List<(string, string)>();
        if (!OperatingSystem.IsMacOS())
        {
            return result;
        }
        var matching = IOServiceMatching("IOSerialBSDClient");
        uint iterator;
        // A failed IOKit query is not an empty bus: the caller keeps attached boards on a throw.
        if (matching == IntPtr.Zero || IOServiceGetMatchingServices(0, matching, &iterator) != 0)
        {
            throw new InvalidOperationException("IOKit serial port lookup failed");
        }
        try
        {
            for (var service = IOIteratorNext(iterator); service != 0; service = IOIteratorNext(iterator))
            {
                try
                {
                    var port = StringProperty(service, "IOCalloutDevice");
                    if (port.Length == 0)
                    {
                        continue;
                    }
                    var current = service;
                    var ownsCurrent = false;
                    for (var depth = 0; depth < 16; depth++)
                    {
                        uint parent;
                        var rc = IORegistryEntryGetParentEntry(current, "IOService", &parent);
                        if (ownsCurrent)
                        {
                            IOObjectRelease(current);
                            ownsCurrent = false;
                        }
                        if (rc != 0)
                        {
                            break;
                        }
                        current = parent;
                        ownsCurrent = true;
                        // The interface above the serial driver carries idVendor/idProduct too; the serial lives on the device.
                        if (IOObjectConformsTo(current, "IOUSBHostDevice") == 0)
                        {
                            continue;
                        }
                        if (IntProperty(current, "idVendor") == vendorId && IntProperty(current, "idProduct") == productId)
                        {
                            result.Add((port, StringProperty(current, "USB Serial Number")));
                        }
                        break;
                    }
                    if (ownsCurrent)
                    {
                        IOObjectRelease(current);
                    }
                }
                finally
                {
                    IOObjectRelease(service);
                }
            }
        }
        finally
        {
            IOObjectRelease(iterator);
        }
        return result;
    }

    private static Nexus.Service.Diagnostics.UsbTopologyNode? TopologyNode(uint entry)
    {
        var vid = IntProperty(entry, "idVendor");
        var pid = IntProperty(entry, "idProduct");
        if (vid is null || pid is null)
        {
            return null;
        }
        var location = IntProperty(entry, "locationID");
        var serial = StringProperty(entry, "USB Serial Number");
        var speed = IntProperty(entry, "Device Speed") switch
        {
            0 => "1.5 Mb/s",
            1 => "12 Mb/s",
            2 => "480 Mb/s",
            3 => "5000 Mb/s",
            4 => "10000 Mb/s",
            _ => "",
        };
        return new Nexus.Service.Diagnostics.UsbTopologyNode
        {
            Id = Nexus.Service.Diagnostics.UsbTopology.ShortHash(serial.Length > 0 ? $"{vid:x4}{pid:x4}{serial}" : $"{vid:x4}{pid:x4}{location:x8}"),
            VidPid = $"{vid:X4}:{pid:X4}",
            Name = StringProperty(entry, "USB Product Name"),
            Speed = speed,
            Port = location is null ? "" : $"0x{location.Value:x8}",
        };
    }

    private static int? IntProperty(uint service, string key)
    {
        var cfKey = CFStringCreateWithCString(IntPtr.Zero, key, KCfStringEncodingUtf8);
        try
        {
            var value = IORegistryEntryCreateCFProperty(service, cfKey, IntPtr.Zero, 0);
            if (value == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                if (CFGetTypeID(value) != CFNumberGetTypeID())
                {
                    return null;
                }
                int n;
                return CFNumberGetValue(value, KCfNumberSInt32Type, &n) ? n : null;
            }
            finally
            {
                CFRelease(value);
            }
        }
        finally
        {
            CFRelease(cfKey);
        }
    }

    private static string StringProperty(uint service, string key)
    {
        var cfKey = CFStringCreateWithCString(IntPtr.Zero, key, KCfStringEncodingUtf8);
        try
        {
            var value = IORegistryEntryCreateCFProperty(service, cfKey, IntPtr.Zero, 0);
            if (value == IntPtr.Zero)
            {
                return "";
            }
            try
            {
                if (CFGetTypeID(value) != CFStringGetTypeID())
                {
                    return "";
                }
                var buffer = stackalloc byte[512];
                if (!CFStringGetCString(value, buffer, 512, KCfStringEncodingUtf8))
                {
                    return "";
                }
                return System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)buffer)?.Trim() ?? "";
            }
            finally
            {
                CFRelease(value);
            }
        }
        finally
        {
            CFRelease(cfKey);
        }
    }

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint KCfStringEncodingUtf8 = 0x08000100;
    private const int KCfNumberSInt32Type = 3;

    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern IntPtr IOServiceMatching([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStr)] string name);
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern int IOServiceGetMatchingServices(uint mainPort, IntPtr matching, uint* iterator);
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern uint IOIteratorNext(uint iterator);
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern int IOObjectRelease(uint obj);
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern int IORegistryEntryGetParentEntry(uint entry, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStr)] string plane, uint* parent);
    // boolean_t is a 32-bit int.
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern int IOObjectConformsTo(uint obj, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStr)] string className);
    [System.Runtime.InteropServices.DllImport(IOKit)] private static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStr)] string str, uint encoding);
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr cf);
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] private static extern bool CFNumberGetValue(IntPtr number, nint type, int* valuePtr);
    [System.Runtime.InteropServices.DllImport(CoreFoundation)] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] private static extern bool CFStringGetCString(IntPtr str, byte* buffer, nint bufferSize, uint encoding);

    /// <summary>Pure parser exposed for unit tests.</summary>
    internal static List<UsbDeviceEntry> ParseJson(string json)
    {
        var result = new List<UsbDeviceEntry>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("SPUSBDataType", out var root))
        {
            foreach (var controller in root.EnumerateArray())
            {
                CollectDevices(controller, result);
            }
        }
        return result;
    }

    private static void CollectDevices(JsonElement element, List<UsbDeviceEntry> result)
    {
        if (element.TryGetProperty("vendor_id", out var vidEl) &&
            element.TryGetProperty("product_id", out var pidEl))
        {
            var vid = ParseHexId(vidEl.GetString());
            var pid = ParseHexId(pidEl.GetString());
            if (vid > 0 && pid > 0)
            {
                var name = TryGetString(element, "_name");
                var manufacturer = ExtractManufacturer(vidEl.GetString(), element);
                var serial = TryGetString(element, "serial_num");
                var location = TryGetString(element, "location_id");
                var speed = TryGetString(element, "speed");

                result.Add(new UsbDeviceEntry
                {
                    VendorId = vid,
                    ProductId = pid,
                    Name = name,
                    Manufacturer = manufacturer,
                    Serial = serial,
                    Location = location,
                    Class = "",
                    Speed = speed,
                    Driver = "",
                    HardwareId = $"USB\\VID_{vid:X4}&PID_{pid:X4}",
                });
            }
        }

        if (element.TryGetProperty("_items", out var items))
        {
            foreach (var child in items.EnumerateArray())
            {
                CollectDevices(child, result);
            }
        }
    }

    /// <summary>
    /// system_profiler puts manufacturer inline in vendor_id: "0x3402 (HYTE)".
    /// Fall back to a "manufacturer" key when present (some entries have both).
    /// </summary>
    private static string ExtractManufacturer(string? vendorRaw, JsonElement element)
    {
        var mfg = TryGetString(element, "manufacturer");
        if (!string.IsNullOrEmpty(mfg))
        {
            return mfg;
        }
        if (string.IsNullOrEmpty(vendorRaw))
        {
            return "";
        }
        var openParen = vendorRaw.IndexOf('(');
        var closeParen = vendorRaw.IndexOf(')');
        if (openParen > 0 && closeParen > openParen)
        {
            return vendorRaw.Substring(openParen + 1, closeParen - openParen - 1).Trim();
        }
        return "";
    }

    private static string TryGetString(JsonElement element, string key)
    {
        return element.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }

    private static int ParseHexId(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return 0;
        }
        var hex = raw.Trim();
        var spaceIdx = hex.IndexOf(' ');
        if (spaceIdx > 0)
        {
            hex = hex.Substring(0, spaceIdx);
        }
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            hex = hex.Substring(2);
        }
        return int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var val) ? val : 0;
    }

    private static string ShellOut(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return "";
            }

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(10000);
            return output;
        }
        catch
        {
            return "";
        }
    }
}
