using System;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>Byte pipe to one controller: a HID interface (report id at byte 0) or a CDC serial port.</summary>
public interface INollieLink : IDisposable
{
    /// <summary>HID path or serial port name; unique per attached unit.</summary>
    string Path { get; }

    /// <summary>USB serial number, or null/empty when the device reports none.</summary>
    string? Serial { get; }

    bool Write(ReadOnlySpan<byte> data);
}

/// <summary>Passes reports straight to the HID device.</summary>
internal sealed class HidNollieLink : INollieLink
{
    private readonly IHidDevice _device;

    public HidNollieLink(IHidDevice device) => _device = device;

    public string Path => _device.Path;
    public string? Serial => _device.Serial;
    public bool Write(ReadOnlySpan<byte> data) => _device.Write(data);
    public void Dispose() => _device.Dispose();
}
