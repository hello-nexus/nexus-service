using System;
using System.Collections.Generic;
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
    /// <summary>Throws when the OS lookup itself fails, which the caller must not read as the board being gone.</summary>
    IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId);

    /// <summary>Null when the port cannot be opened (gone, held by another program, serial support unavailable); the implementation logs why.</summary>
    INollieLink? Open(NollieSerialPortInfo port);
}

/// <summary>The OS serial ports: SetupAPI/CfgMgr on Windows, sysfs on Linux, IOKit on macOS.</summary>
public sealed class NollieSerialPorts : INollieSerialPorts
{
    // Ports whose open failure is already logged; cleared when the port opens. Worker thread only.
    private readonly HashSet<string> _openFailureLogged = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<NollieSerialPortInfo> Find(int vendorId, int productId)
    {
        var result = new List<NollieSerialPortInfo>();
        // Compile-time: a published binary carries only its own OS's discovery.
#if LINUX
            foreach (var m in Hyte.LinuxSerialDiscovery.FindOrThrow(vendorId, productId))
                result.Add(new NollieSerialPortInfo(m.PortName, m.Serial));
#elif MACOS
            foreach (var (port, serial) in Nexus.Service.Devices.Detection.MacUsbEnumerator.FindSerialPorts(vendorId, productId))
                result.Add(new NollieSerialPortInfo(port, serial));
#elif WINDOWS
            foreach (var (port, serial) in WindowsNollieSerialDiscovery.Find(vendorId, productId))
                result.Add(new NollieSerialPortInfo(port, serial));
#endif
        return result;
    }

    public INollieLink? Open(NollieSerialPortInfo port)
    {
        try
        {
            var link = new NollieSerialLink(port.PortName, port.Serial);
            _openFailureLogged.Remove(port.PortName);
            return link;
        }
        catch (Exception ex)
        {
            // Includes the type-load and platform failures of the native serial helper, not only a busy port.
            if (_openFailureLogged.Add(port.PortName))
            {
                ServiceLog.Warn($"[nollie] {port.PortName} could not be opened ({ex.GetType().Name}: {ex.Message}); retrying");
            }
            return null;
        }
    }
}

/// <summary>
/// One NollieOS 3 board's CDC port, opened as the reference driver opens it:
/// 8N1, no flow control, DTR and RTS off. Write only; the 1- and 8-channel
/// firmware answers nothing on this port.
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
            // A board that stops reading fails the write, which counts toward the detach.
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
        catch (Exception)
        {
            // Also the close racing a write from the sender thread.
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
