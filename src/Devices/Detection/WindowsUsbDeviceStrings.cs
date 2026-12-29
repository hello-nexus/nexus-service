#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nexus.Service.Devices.Detection.Native;

namespace Nexus.Service.Devices.Detection;

/// <summary>
/// Reads a device's iManufacturer through its parent hub's node connection, as
/// USBView does: no handle is opened on the device, but the hub does send it one
/// GET_DESCRIPTOR(STRING) request (plus the LANGID list when en-US fails), once per
/// arrival and never for a zero iManufacturer. The device descriptor comes from
/// the hub's cache and the serial from PnP, so neither costs a request.
/// </summary>
internal sealed partial class WindowsUsbDeviceStrings : IUsbDeviceStrings
{
    // usbioctl.h: CTL_CODE(FILE_DEVICE_USB, USB_GET_NODE_CONNECTION_INFORMATION_EX, METHOD_BUFFERED, FILE_ANY_ACCESS)
    private const uint IoctlGetNodeConnectionInformationEx = 0x220448;
    // usbioctl.h: CTL_CODE(FILE_DEVICE_USB, USB_GET_DESCRIPTOR_FROM_NODE_CONNECTION, METHOD_BUFFERED, FILE_ANY_ACCESS)
    private const uint IoctlGetDescriptorFromNodeConnection = 0x220410;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;

    // usbiodef.h: GUID_DEVINTERFACE_USB_HUB
    private static readonly Guid UsbHubInterfaceClass = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");

    // A string descriptor's bLength is one byte.
    private const int MaxStringDescriptorLength = 255;

    // Bounds memory across replugs; a refill costs one read per present device.
    private const int MaxCached = 256;

    // A failed read (device busy right after arrival) is retried a few times, spaced out.
    private const int MaxAttempts = 3;
    private const long RetryAfterMs = 30_000;

    private readonly object _lock = new();
    private readonly Dictionary<string, Cached> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null Manufacturer = the read failed; "" = the device has no string.</summary>
    private sealed record HubRead(string? Manufacturer, bool SerialIsUnique);

    /// <summary>One read per device; callers for the same device wait on it, other devices do not.</summary>
    private sealed record Cached(long Arrival, int Attempt, long StartedMs, Lazy<HubRead> Value)
    {
        public bool Failed => Value.IsValueCreated && Value.Value.Manufacturer is null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateFile(string fileName, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(nint device, uint code, byte* inBuffer, int inSize,
        byte* outBuffer, int outSize, out uint returned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    public UsbDeviceLabels Read(UsbDeviceEntry entry)
    {
        var id = entry.DeviceInstanceId;
        if (id.Length == 0) return UsbDeviceLabelRules.Resolve(entry, null, false);
        CfgMgr32.TryGetLastArrival(id, out var arrival);
        var now = Environment.TickCount64;
        Lazy<HubRead> pending;
        lock (_lock)
        {
            if (!_cache.TryGetValue(id, out var cached) || cached.Arrival != arrival)
            {
                if (_cache.Count >= MaxCached) _cache.Clear();
                cached = Start(id, entry.VendorId, entry.ProductId, arrival, 1, now);
                _cache[id] = cached;
            }
            else if (cached.Failed && cached.Attempt < MaxAttempts && now - cached.StartedMs >= RetryAfterMs)
            {
                cached = Start(id, entry.VendorId, entry.ProductId, arrival, cached.Attempt + 1, now);
                _cache[id] = cached;
            }
            pending = cached.Value;
        }
        var read = pending.Value;
        return UsbDeviceLabelRules.Resolve(entry, read.Manufacturer, read.SerialIsUnique);
    }

    private static Cached Start(string id, int vid, int pid, long arrival, int attempt, long now)
        => new(arrival, attempt, now, new Lazy<HubRead>(
            () =>
            {
                try { return new HubRead(ReadManufacturerFromHub(id, vid, pid), SerialIsUnique(id)); }
                catch (Exception) { return new HubRead(null, false); }
            },
            System.Threading.LazyThreadSafetyMode.ExecutionAndPublication));

    private static bool SerialIsUnique(string instanceId)
        => CfgMgr32.LocateDevNode(instanceId, out var devInst) == CfgMgr32.CR_SUCCESS
            && CfgMgr32.TryGetUInt32Property(devInst, in CfgMgr32.DEVPKEY_Device_Capabilities, out var caps)
            && (caps & CfgMgr32.CM_DEVCAP_UNIQUEID) != 0;

    private static unsafe string? ReadManufacturerFromHub(string instanceId, int vid, int pid)
    {
        if (!CfgMgr32.TryGetUsbHubPort(instanceId, out var hubInstanceId, out var port)) return null;
        var hubPath = CfgMgr32.GetInterfacePath(hubInstanceId, UsbHubInterfaceClass);
        if (hubPath.Length == 0) return null;
        var hub = CreateFile(hubPath, GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
        if (hub == -1 || hub == 0) return null;
        try
        {
            var info = new byte[UsbDescriptorParser.ConnectionInfoExSize];
            BitConverter.TryWriteBytes(info.AsSpan(0, 4), port);
            fixed (byte* p = info)
            {
                if (!DeviceIoControl(hub, IoctlGetNodeConnectionInformationEx, p, info.Length, p, info.Length, out var returned, 0)
                    || returned < UsbDescriptorParser.ConnectionInfoExSize)
                {
                    return null;
                }
            }
            // A port that now holds another device must not lend it its strings.
            if (!UsbDescriptorParser.TryParseConnectionInfo(info, out var device)
                || device.VendorId != vid || device.ProductId != pid)
            {
                return null;
            }
            if (device.ManufacturerIndex == 0) return "";

            var text = ReadString(hub, port, device.ManufacturerIndex, UsbDescriptorParser.LangIdEnglishUs);
            if (text is not null) return text;
            var languages = ReadStringDescriptor(hub, port, 0, 0);
            var lang = languages is null ? UsbDescriptorParser.LangIdEnglishUs : UsbDescriptorParser.PickLanguage(languages);
            return lang == UsbDescriptorParser.LangIdEnglishUs ? null : ReadString(hub, port, device.ManufacturerIndex, lang);
        }
        finally
        {
            CloseHandle(hub);
        }
    }

    private static string? ReadString(nint hub, uint port, byte index, ushort lang)
    {
        var descriptor = ReadStringDescriptor(hub, port, index, lang);
        return descriptor is null ? null : UsbDescriptorParser.ParseString(descriptor);
    }

    /// <summary>GET_DESCRIPTOR(STRING, index, lang) through the hub; the descriptor bytes, or null on failure.</summary>
    private static unsafe byte[]? ReadStringDescriptor(nint hub, uint port, byte index, ushort lang)
    {
        const int header = UsbDescriptorParser.DescriptorRequestHeaderSize;
        var buffer = new byte[header + MaxStringDescriptorLength];
        var span = buffer.AsSpan();
        BitConverter.TryWriteBytes(span[..4], port);
        span[4] = 0x80; // bmRequest: device-to-host, standard, device
        span[5] = 0x06; // bRequest: GET_DESCRIPTOR
        BitConverter.TryWriteBytes(span.Slice(6, 2), (ushort)((3 << 8) | index));
        BitConverter.TryWriteBytes(span.Slice(8, 2), lang);
        BitConverter.TryWriteBytes(span.Slice(10, 2), (ushort)MaxStringDescriptorLength);
        uint returned;
        fixed (byte* p = buffer)
        {
            if (!DeviceIoControl(hub, IoctlGetDescriptorFromNodeConnection, p, buffer.Length, p, buffer.Length, out returned, 0))
            {
                return null;
            }
        }
        if (returned <= header) return null;
        return buffer.AsSpan(header, (int)Math.Min(returned - header, (uint)MaxStringDescriptorLength)).ToArray();
    }
}
#endif
