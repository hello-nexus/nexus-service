using System;
using System.Text;

namespace Nexus.Service.Devices.Detection;

/// <summary>The maker and serial Connected Devices and telemetry show for a USB device.</summary>
public readonly record struct UsbDeviceLabels(string Manufacturer, string Serial);

/// <summary>The device's own manufacturer and serial strings, for display and reporting only; device matching reads <see cref="UsbDeviceEntry"/>.</summary>
public interface IUsbDeviceStrings
{
    UsbDeviceLabels Read(UsbDeviceEntry entry);
}

/// <summary>macOS (IOKit USB Vendor Name / USB Serial Number) and Linux (sysfs manufacturer / serial) entries already carry the device's own strings.</summary>
public sealed class EntryUsbDeviceStrings : IUsbDeviceStrings
{
    public static readonly EntryUsbDeviceStrings Instance = new();

    public UsbDeviceLabels Read(UsbDeviceEntry entry) => new(entry.Manufacturer, entry.Serial);
}


internal static class UsbDeviceLabelRules
{
    /// <summary>
    /// The device's iManufacturer, else the PnP manufacturer only when a
    /// third-party driver package supplied it. The serial is the instance id
    /// tail only when the hub driver built it from the device's iSerialNumber
    /// (CM_DEVCAP_UNIQUEID); otherwise Windows generated it.
    /// </summary>
    public static UsbDeviceLabels Resolve(UsbDeviceEntry entry, string? deviceManufacturer, bool serialIsUnique)
    {
        var manufacturer = !string.IsNullOrEmpty(deviceManufacturer) ? deviceManufacturer
            : IsThirdPartyDriverPackage(entry.Driver) ? entry.Manufacturer : "";
        var serial = serialIsUnique ? InstanceIdTail(entry.DeviceInstanceId) : "";
        return new UsbDeviceLabels(manufacturer, serial);
    }

    /// <summary>
    /// Windows publishes every third-party driver package as oem&lt;N&gt;.inf. An inbox
    /// INF's Manufacturer names the driver, not the device ("WinUsb Device",
    /// "(Standard system devices)", "(Standard USB HUBs)").
    /// </summary>
    internal static bool IsThirdPartyDriverPackage(string infPath)
    {
        var name = infPath.AsSpan();
        var slash = name.LastIndexOfAny('\\', '/');
        if (slash >= 0) name = name[(slash + 1)..];
        if (name.Length < 8
            || !name.StartsWith("oem", StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (var c in name[3..^4])
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    private static string InstanceIdTail(string instanceId)
    {
        var slash = instanceId.LastIndexOf('\\');
        return slash >= 0 ? instanceId[(slash + 1)..] : "";
    }
}

/// <summary>Parsers for the usbioctl.h hub node-connection buffers (all byte-packed).</summary>
internal static class UsbDescriptorParser
{
    /// <summary>USB_NODE_CONNECTION_INFORMATION_EX without its PipeList.</summary>
    public const int ConnectionInfoExSize = 35;

    /// <summary>USB_DESCRIPTOR_REQUEST header: ConnectionIndex (4) + setup packet (8).</summary>
    public const int DescriptorRequestHeaderSize = 12;

    public const ushort LangIdEnglishUs = 0x0409;

    private const byte StringDescriptorType = 3;
    private const int DeviceConnected = 1;

    public readonly record struct ConnectedDevice(int VendorId, int ProductId, byte ManufacturerIndex);

    /// <summary>
    /// ConnectionIndex @0, USB_DEVICE_DESCRIPTOR @4 (idVendor +8, idProduct +10,
    /// iManufacturer +14), ConnectionStatus @31. False unless a device is
    /// connected on the port.
    /// </summary>
    public static bool TryParseConnectionInfo(ReadOnlySpan<byte> buffer, out ConnectedDevice device)
    {
        device = default;
        if (buffer.Length < ConnectionInfoExSize) return false;
        if (BitConverter.ToInt32(buffer.Slice(31, 4)) != DeviceConnected) return false;
        var d = buffer.Slice(4, 18);
        device = new ConnectedDevice(
            d[8] | (d[9] << 8),
            d[10] | (d[11] << 8),
            d[14]);
        return true;
    }

    /// <summary>
    /// A string descriptor (bLength, bDescriptorType = 3, UTF-16LE text) as text,
    /// cut at the first NUL with control characters removed and whitespace
    /// trimmed. Null when the bytes are not a string descriptor.
    /// </summary>
    public static string? ParseString(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < 2 || descriptor[1] != StringDescriptorType) return null;
        int length = descriptor[0];
        if (length < 2 || length > descriptor.Length) return null;
        var text = Encoding.Unicode.GetString(descriptor.Slice(2, (length - 2) & ~1));
        var nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>From string descriptor 0 (the LANGID list): en-US when listed, else the first; en-US when unreadable or empty.</summary>
    public static ushort PickLanguage(ReadOnlySpan<byte> string0)
    {
        if (string0.Length < 4 || string0[1] != StringDescriptorType) return LangIdEnglishUs;
        var length = Math.Min((int)string0[0], string0.Length);
        ushort first = 0;
        for (var i = 2; i + 1 < length; i += 2)
        {
            var lang = (ushort)(string0[i] | (string0[i + 1] << 8));
            if (lang == LangIdEnglishUs) return lang;
            if (first == 0) first = lang;
        }
        return first != 0 ? first : LangIdEnglishUs;
    }
}
