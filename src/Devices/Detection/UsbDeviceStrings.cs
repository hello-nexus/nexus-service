using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Devices.Detection;

/// <summary>
/// The maker and serial Connected Devices and telemetry show for a USB device.
/// DeviceManufacturer is only the device's own iManufacturer string: empty when
/// it has none, null when the read failed. Manufacturer may name a driver package instead.
/// </summary>
public readonly record struct UsbDeviceLabels(string Manufacturer, string Serial, string? DeviceManufacturer)
{
    /// <summary>The read failed and will not be repeated for this arrival.</summary>
    public bool DeviceReadExhausted { get; init; }
}

/// <summary>The device's own manufacturer and serial strings, for display and reporting only; device matching reads <see cref="UsbDeviceEntry"/>.</summary>
public interface IUsbDeviceStrings
{
    UsbDeviceLabels Read(UsbDeviceEntry entry);
}

/// <summary>macOS (IOKit USB Vendor Name / USB Serial Number) and Linux (sysfs manufacturer / serial) entries already carry the device's own strings.</summary>
public sealed class EntryUsbDeviceStrings : IUsbDeviceStrings
{
    public static readonly EntryUsbDeviceStrings Instance = new();

    public UsbDeviceLabels Read(UsbDeviceEntry entry) => new(entry.Manufacturer, entry.Serial, entry.ManufacturerString);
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
        return new UsbDeviceLabels(manufacturer, serial, deviceManufacturer);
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
    /// <summary>USB_NODE_CONNECTION_INFORMATION_EX up to its PipeList.</summary>
    public const int ConnectionInfoExSize = 35;

    /// <summary>Output buffer as USBView sizes it: sizeof(USB_NODE_CONNECTION_INFORMATION_EX), PipeList[1] included, plus 30 more USB_PIPE_INFO (11 bytes each).</summary>
    public const int ConnectionInfoExBufferSize = ConnectionInfoExSize + 31 * 11;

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

/// <summary>A hub read's result: Manufacturer null = the read failed, "" = the device has no string.</summary>
internal readonly record struct UsbHubRead(string? Manufacturer, bool SerialIsUnique);

/// <summary>
/// One hub read per device arrival. Callers for the same device wait on its read;
/// other devices do not. A failed read is retried, spaced out, a bounded number of times.
/// </summary>
internal sealed class UsbDeviceStringCache : IUsbDeviceStrings
{
    // Shared by every caller on purpose: it bounds the GET_DESCRIPTOR traffic a device receives, and fleet telemetry falls back to its last delivered strings.
    internal const int MaxAttempts = 3;
    internal const long RetryAfterMs = 30_000;

    // Bounds memory across replugs; a refill costs one read per present device.
    internal const int MaxCached = 256;

    private readonly Func<string, int, int, UsbHubRead> _read;
    private readonly Func<string, long> _arrival;
    private readonly Func<long> _nowMs;
    private readonly object _lock = new();
    private readonly Dictionary<string, Cached> _cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Cached(long Arrival, int Attempt, long StartedMs, Lazy<UsbHubRead> Value)
    {
        public bool Failed => Value.IsValueCreated && Value.Value.Manufacturer is null;
    }

    /// <param name="read">Reads (device instance id, vid, pid) from the hub.</param>
    /// <param name="arrival">The device's last-arrival stamp; it changes on every re-enumeration.</param>
    public UsbDeviceStringCache(Func<string, int, int, UsbHubRead> read, Func<string, long> arrival, Func<long> nowMs)
    {
        _read = read;
        _arrival = arrival;
        _nowMs = nowMs;
    }

    public UsbDeviceLabels Read(UsbDeviceEntry entry)
    {
        var id = entry.DeviceInstanceId;
        if (id.Length == 0) return UsbDeviceLabelRules.Resolve(entry, "", false);
        var arrival = _arrival(id);
        var now = _nowMs();
        Lazy<UsbHubRead> pending;
        int attempt;
        lock (_lock)
        {
            if (!_cache.TryGetValue(id, out var cached) || cached.Arrival != arrival)
            {
                if (_cache.Count >= MaxCached) _cache.Clear();
                cached = Start(entry, arrival, 1, now);
                _cache[id] = cached;
            }
            else if (cached.Failed && cached.Attempt < MaxAttempts && now - cached.StartedMs >= RetryAfterMs)
            {
                cached = Start(entry, arrival, cached.Attempt + 1, now);
                _cache[id] = cached;
            }
            pending = cached.Value;
            attempt = cached.Attempt;
        }
        var result = pending.Value;
        return UsbDeviceLabelRules.Resolve(entry, result.Manufacturer, result.SerialIsUnique) with
        {
            DeviceReadExhausted = result.Manufacturer is null && attempt >= MaxAttempts,
        };
    }

    private Cached Start(UsbDeviceEntry entry, long arrival, int attempt, long now)
    {
        var id = entry.DeviceInstanceId;
        var vid = entry.VendorId;
        var pid = entry.ProductId;
        return new Cached(arrival, attempt, now, new Lazy<UsbHubRead>(
            () =>
            {
                try { return _read(id, vid, pid); }
                catch (Exception) { return new UsbHubRead(null, false); }
            },
            System.Threading.LazyThreadSafetyMode.ExecutionAndPublication));
    }
}
