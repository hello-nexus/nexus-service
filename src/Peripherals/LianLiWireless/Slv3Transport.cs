using System;
using System.Collections.Generic;
using System.IO;
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>Which physical dongle a discovered device-interface path belongs to.</summary>
public enum Slv3DongleRole
{
    Tx,
    Rx,
}

/// <summary>
/// A dongle open that failed at the OS layer. Carries the Win32 error (Linux: the
/// errno) so the hub can tell "another app holds the interface" from any other failure.
/// </summary>
public sealed class Slv3OpenException : IOException
{
    // What CreateFileW returns when the device will not open for us. Measured
    // against L-Connect holding the dongles on the Y70: ERROR_ACCESS_DENIED.
    // Neither code proves a competing app (permissions and a wedged device raise
    // them too), so 'busy' is the likeliest cause, not a proven one.
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    // usbfs CLAIMINTERFACE when another process (or a kernel driver) holds it.
    private const int LinuxEbusy = 16;

    public Slv3OpenException(string message, int errorCode)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public int ErrorCode { get; }

    public bool IsInUseByAnotherApp => OperatingSystem.IsLinux()
        ? ErrorCode == LinuxEbusy
        : ErrorCode is ErrorAccessDenied or ErrorSharingViolation;
}

public interface ISlv3Discovery
{
    IReadOnlyList<Slv3PortInfo> Discover();
}

public sealed class Slv3PortInfo
{
    public required string PortName { get; init; }
    public string Serial { get; init; } = "";
    public Slv3DongleRole Role { get; init; }
}

/// <summary>One open SLV3 dongle (TX or RX): a WinUSB pipe pair, EP 0x01 OUT / EP 0x81 IN.</summary>
public interface ISlv3Transport : IDisposable
{
    bool IsOpen { get; }
    Slv3DongleRole Role { get; }
    string PortName { get; }

    /// <summary>Writes one 64-byte USB frame. False on a transport failure.</summary>
    bool RfSend(ReadOnlySpan<byte> frame);

    /// <summary>True when the last <see cref="RfSend"/> failed by running into the pipe's write timeout rather than by an error.</summary>
    bool LastWriteTimedOut => false;

    /// <summary>Milliseconds the last <see cref="RfSend"/> spent draining stale packets before writing, so a caller can leave that out of its poll latency.</summary>
    long LastSendDrainMs => 0;

    /// <summary>
    /// Reassembles a reply from 64-byte interrupt reads up to <paramref name="expectedLen"/>
    /// bytes (the decompiled RfRead/ReadAll loop): stops early on a zero-length or short
    /// read. A first frame opening with 0 is the firmware's no-data signal and is returned
    /// on its own, so a caller can tell "nothing to report" from no reply at all.
    /// Returns only the bytes actually received.
    /// </summary>
    byte[] RfRead(int expectedLen);
}

#if WINDOWS
/// <summary>
/// WinUSB-backed transport for one SLV3 dongle. CreateFileW requires
/// FILE_FLAG_OVERLAPPED for WinUsb_Initialize to accept the handle; passing
/// IntPtr.Zero as the OVERLAPPED parameter to WinUsb_ReadPipe/WritePipe then
/// makes each call synchronous (WinUSB manages the overlapped I/O internally).
/// </summary>
public sealed class Slv3Transport : ISlv3Transport
{
    // Bounds a stalled read so RfRead's reassembly loop treats a timeout as
    // "no more data" instead of blocking indefinitely.
    private const uint TxPipeTimeoutMs = 500;
    // A GetDev reply is on the pipe within a millisecond, in 64-byte packets
    // padded out to the page length; the RX sometimes sends one padding packet
    // fewer, and the read of the missing one then runs to this timeout, so it
    // is L-Connect's short one (Y70 USBPcap 2026-09-04).
    private const uint RxPipeTimeoutMs = 100;
    private const uint DrainTimeoutMs = 5;

    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _fileHandle;
    private readonly IntPtr _winUsbHandle;
    private const int ErrorSemTimeout = 121;

    private readonly object _ioLock = new();
    private bool _disposed;
    private bool _dead;
    private readonly Slv3RxDrain _rxDrain = new();
    // The drain's short read timeout is set and the normal one is not back yet; retried on every poll whatever the A/B arm.
    private bool _readTimeoutShort;
    private bool _restoreFailLogged;
    // Dev probe: the plan of the device-list poll whose reply the next RfRead collects (null outside a probe poll).
    private Slv3PollPlan? _probePlan;

    public Slv3Transport(string devicePath, Slv3DongleRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(devicePath);
        Role = role;
        PortName = devicePath;

        _fileHandle = Slv3WinUsbInterop.CreateFileW(
            devicePath,
            Slv3WinUsbInterop.GENERIC_READ | Slv3WinUsbInterop.GENERIC_WRITE,
            Slv3WinUsbInterop.FILE_SHARE_READ | Slv3WinUsbInterop.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Slv3WinUsbInterop.OPEN_EXISTING,
            Slv3WinUsbInterop.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);
        if (_fileHandle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            _fileHandle.Dispose();
            throw new Slv3OpenException($"CreateFileW failed for {devicePath}: {err}", err);
        }

        if (!Slv3WinUsbInterop.WinUsb_Initialize(_fileHandle, out _winUsbHandle))
        {
            var err = Marshal.GetLastWin32Error();
            _fileHandle.Dispose();
            throw new Slv3OpenException($"WinUsb_Initialize failed for {devicePath}: {err}", err);
        }

        var writeTimeout = TxPipeTimeoutMs;
        var readTimeout = role == Slv3DongleRole.Rx ? RxPipeTimeoutMs : TxPipeTimeoutMs;
        if (!Slv3WinUsbInterop.WinUsb_SetPipePolicy(_winUsbHandle, Slv3Protocol.WritePipeId,
            Slv3WinUsbInterop.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref writeTimeout))
        {
            Nexus.Service.Platform.ServiceLog.Warn(
                $"[lianli-wireless] SetPipePolicy (write timeout) failed for {devicePath}: {Marshal.GetLastWin32Error()}");
        }
        if (!Slv3WinUsbInterop.WinUsb_SetPipePolicy(_winUsbHandle, Slv3Protocol.ReadPipeId,
            Slv3WinUsbInterop.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref readTimeout))
        {
            Nexus.Service.Platform.ServiceLog.Warn(
                $"[lianli-wireless] SetPipePolicy (read timeout) failed for {devicePath}: {Marshal.GetLastWin32Error()}");
        }
    }

    public bool IsOpen => !_disposed && !_dead && !_fileHandle.IsInvalid && !_fileHandle.IsClosed;
    public Slv3DongleRole Role { get; }
    public string PortName { get; }

    public bool LastWriteTimedOut { get; private set; }
    public long LastSendDrainMs { get; private set; }

    public bool RfSend(ReadOnlySpan<byte> frame)
    {
        if (_disposed)
        {
            return false;
        }
        var buffer = frame.ToArray();
        lock (_ioLock)
        {
            LastWriteTimedOut = false;
            LastSendDrainMs = 0;
            if (Role == Slv3DongleRole.Rx)
            {
                // A GetDev reply arrives as 64-byte packets; whatever a previous
                // poll's read left buffered (the master's own record, a late
                // packet) would otherwise head the next reply and fail its
                // command-echo check. L-Connect flushes before every poll.
                Slv3WinUsbInterop.WinUsb_FlushPipe(_winUsbHandle, Slv3Protocol.ReadPipeId);
                // Only device-list polls: the RX also gets UsbResetAnother, which is no poll.
                if (buffer.Length > 0 && buffer[0] == Slv3Protocol.UsbSendRf)
                {
                    var plan = Slv3RxProbe.Shared.PlanPoll(DateTime.UtcNow);
                    _probePlan = plan.HalfRead || plan.Count ? plan : null;
                    var drainStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    var restored = DrainRxLocked(plan.ForcedDrain);
                    LastSendDrainMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(drainStart).TotalMilliseconds;
                    if (!restored)
                    {
                        // Same as any RX write failure: the hub's reset escalation decides, the handle is not closed here.
                        return false;
                    }
                }
            }
            if (Slv3WinUsbInterop.WinUsb_WritePipe(
                _winUsbHandle, Slv3Protocol.WritePipeId, buffer, (uint)buffer.Length, out _, IntPtr.Zero))
            {
                return true;
            }
            // The RX reset (UsbResetAnother) re-enumerates the TX, after which
            // every write on the old TX handle fails; anything but a timeout
            // closes this handle so the hub reopens the TX. RX failures keep
            // the hub's own reset escalation.
            var err = Marshal.GetLastWin32Error();
            LastWriteTimedOut = err == ErrorSemTimeout;
            if (Role == Slv3DongleRole.Tx && err != ErrorSemTimeout && !_dead)
            {
                _dead = true;
                Nexus.Service.Platform.ServiceLog.Warn(
                    $"[lianli-wireless] TX write failed ({err}), reopening it");
            }
            return false;
        }
    }

    // A read that stopped on a leading 00 packet leaves the rest of a page on the dongle.
    // False when the normal read timeout could not be restored.
    private bool DrainRxLocked(bool? forcedDrain)
    {
        if (_readTimeoutShort && !RestoreReadTimeoutLocked())
        {
            return false;
        }
        var enabled = _rxDrain.ShouldDrain(DateTime.UtcNow, forcedDrain);
        var drained = 0;
        var failed = false;
        if (enabled)
        {
            var timeout = DrainTimeoutMs;
            if (!Slv3WinUsbInterop.WinUsb_SetPipePolicy(_winUsbHandle, Slv3Protocol.ReadPipeId,
                Slv3WinUsbInterop.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref timeout))
            {
                _rxDrain.NoteDrainFailed(Environment.TickCount64, Marshal.GetLastWin32Error());
                return true;
            }
            var stale = new byte[Slv3Protocol.UsbPacketSize];
            drained = _rxDrain.Drain(() =>
                Slv3WinUsbInterop.WinUsb_ReadPipe(_winUsbHandle, Slv3Protocol.ReadPipeId, stale, (uint)stale.Length, out var read, IntPtr.Zero)
                && read > 0);
            _readTimeoutShort = true;
            failed = !RestoreReadTimeoutLocked();
        }
        _rxDrain.NotePoll(Environment.TickCount64, drained, enabled);
        return !failed;
    }

    // Dev probe mode B: after a zero reply, read with the drain timeout until the pipe is empty and log what was there.
    private void CountLeftoversLocked(long poll, byte[] first)
    {
        var timeout = DrainTimeoutMs;
        if (!Slv3WinUsbInterop.WinUsb_SetPipePolicy(_winUsbHandle, Slv3Protocol.ReadPipeId,
            Slv3WinUsbInterop.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref timeout))
        {
            return;
        }
        Slv3RxProbe.Shared.CountLeftovers(poll, first, () =>
        {
            var extra = new byte[Slv3Protocol.UsbPacketSize];
            return Slv3WinUsbInterop.WinUsb_ReadPipe(_winUsbHandle, Slv3Protocol.ReadPipeId, extra, (uint)extra.Length, out var n, IntPtr.Zero) && n > 0
                ? extra
                : null;
        });
        _readTimeoutShort = true;
        RestoreReadTimeoutLocked();
    }

    private bool RestoreReadTimeoutLocked()
    {
        var timeout = RxPipeTimeoutMs;
        if (Slv3WinUsbInterop.WinUsb_SetPipePolicy(_winUsbHandle, Slv3Protocol.ReadPipeId,
            Slv3WinUsbInterop.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref timeout))
        {
            _readTimeoutShort = false;
            _restoreFailLogged = false;
            return true;
        }
        // Reads would keep the drain timeout and cut pages short.
        if (!_restoreFailLogged)
        {
            _restoreFailLogged = true;
            Nexus.Service.Platform.ServiceLog.Warn(
                $"[lianli-wireless] SetPipePolicy (read timeout restore) failed for {PortName}: {Marshal.GetLastWin32Error()}");
        }
        return false;
    }

    public byte[] RfRead(int expectedLen)
    {
        if (_disposed || expectedLen <= 0)
        {
            return Array.Empty<byte>();
        }
        var result = new byte[expectedLen];
        var offset = 0;
        lock (_ioLock)
        {
            var plan = _probePlan;
            _probePlan = null;
            while (offset < expectedLen)
            {
                var chunk = new byte[Slv3Protocol.UsbPacketSize];
                var ok = Slv3WinUsbInterop.WinUsb_ReadPipe(
                    _winUsbHandle, Slv3Protocol.ReadPipeId, chunk, (uint)chunk.Length, out var read, IntPtr.Zero);
                if (!ok || read == 0)
                {
                    break;
                }
                if (offset == 0 && chunk[0] == 0)
                {
                    var noData = Math.Min((int)read, expectedLen);
                    Array.Copy(chunk, result, noData);
                    offset = noData;
                    if (plan is { Count: true } countPlan)
                    {
                        CountLeftoversLocked(countPlan.Poll, chunk);
                    }
                    break;
                }
                if (plan is { } half && Slv3RxProbe.StopAfterFirstPacket(half.HalfRead, offset, chunk[0]))
                {
                    // Dev probe: the rest of this page stays on the dongle.
                    var firstLen = Math.Min((int)read, expectedLen);
                    Array.Copy(chunk, 0, result, 0, firstLen);
                    offset = firstLen;
                    Slv3RxProbe.Shared.NoteHalfRead(half.Poll);
                    break;
                }
                var copyLen = Math.Min((int)read, expectedLen - offset);
                Array.Copy(chunk, 0, result, offset, copyLen);
                offset += copyLen;
                if (read < Slv3Protocol.UsbPacketSize)
                {
                    break;
                }
            }
        }
        return offset == expectedLen ? result : result.AsSpan(0, offset).ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        lock (_ioLock)
        {
            if (_winUsbHandle != IntPtr.Zero)
            {
                Slv3WinUsbInterop.WinUsb_Free(_winUsbHandle);
            }
            _fileHandle.Dispose();
        }
    }
}
#else
/// <summary>
/// Inert: macOS has no SLV3 transport (Linux uses <see cref="LinuxSlv3Transport"/>).
/// Discovery never returns a port there, so this is never opened.
/// </summary>
public sealed class Slv3Transport : ISlv3Transport
{
    public Slv3Transport(string devicePath, Slv3DongleRole role)
    {
        PortName = devicePath;
        Role = role;
    }

    public bool IsOpen => false;
    public Slv3DongleRole Role { get; }
    public string PortName { get; }
    public bool RfSend(ReadOnlySpan<byte> frame) => false;
    public byte[] RfRead(int expectedLen) => Array.Empty<byte>();
    public void Dispose()
    {
    }
}
#endif
