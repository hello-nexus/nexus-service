using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using Nexus.Service.Peripherals.IoSafety;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>A CDC serial port whose USB device matched a Nollie VID/PID.</summary>
/// <param name="PortName">"COM6", "/dev/ttyACM0" or "/dev/cu.usbmodem*".</param>
/// <param name="Serial">The USB device's serial number string, or empty when it reports none.</param>
public readonly record struct NollieSerialPortInfo(string PortName, string Serial);

/// <summary>Finds and opens the CDC serial ports of NollieOS 3 boards.</summary>
public interface INollieSerialPorts
{
    IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId);

    /// <summary>Null when the port cannot be opened (gone, or held by another program).</summary>
    INollieLink? Open(NollieSerialPortInfo port);
}

/// <summary>The OS serial ports: SetupAPI/CfgMgr on Windows, sysfs on Linux, IOKit on macOS.</summary>
public sealed class NollieSerialPorts : INollieSerialPorts
{
    public IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId)
    {
        var result = new List<NollieSerialPortInfo>();
        try
        {
            // Compile-time: a published binary carries only its own OS's discovery.
#if LINUX
            foreach (var m in Hyte.LinuxSerialDiscovery.Find(vendorId, productId))
                result.Add(new NollieSerialPortInfo(m.PortName, m.Serial));
#elif MACOS
            foreach (var (port, serial) in Nexus.Service.Devices.Detection.MacUsbEnumerator.FindSerialPorts(vendorId, productId))
                result.Add(new NollieSerialPortInfo(port, serial));
#elif WINDOWS
            foreach (var (port, serial) in WindowsNollieSerialDiscovery.Find(vendorId, productId))
                result.Add(new NollieSerialPortInfo(port, serial));
#endif
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[nollie] serial port lookup for {vendorId:X4}:{productId:X4} failed: {ex.Message}");
        }
        return result;
    }

    public INollieLink? Open(NollieSerialPortInfo port)
    {
        try
        {
            return new NollieSerialLink(port.PortName, port.Serial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// One NollieOS 3 board's CDC port, opened as the reference driver opens it:
/// 115200 8N1, no flow control, DTR and RTS off. Write only; the 1- and
/// 8-channel firmware answers nothing on this port.
/// </summary>
public sealed class NollieSerialLink : INollieLink
{
    private readonly SerialPort _port;
    private bool _disposed;

    public NollieSerialLink(string portName, string serial)
    {
        Path = portName;
        Serial = serial;
        _port = new SerialPort(portName, NollieProtocol.SerialBaudRate, Parity.None, dataBits: 8, StopBits.One)
        {
            // A board that stops reading must fail the write, not wedge the 30 Hz writer.
            WriteTimeout = 500,
            ReadTimeout = 500,
        };
        SerialPortSafety.OpenAndClear(_port);
    }

    public string Path { get; }
    public string? Serial { get; }

    public bool Write(ReadOnlySpan<byte> data)
    {
        if (_disposed) return false;
        try
        {
            _port.BaseStream.Write(data);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SerialPortSafety.Close(_port);
    }
}
