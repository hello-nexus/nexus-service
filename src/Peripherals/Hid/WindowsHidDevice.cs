#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NativeApi = Nexus.Service.Peripherals.Hid.WindowsHidEnumerator.Native;

namespace Nexus.Service.Peripherals.Hid;

/// <summary>
/// Windows HID device handle wrapper. Feature reports use the synchronous HidD_* API unless
/// <see cref="BoundControlTransfers"/> was called on an overlapped handle.
/// Interrupt-IN reads use overlapped I/O when the handle was opened <c>forInput</c>,
/// so <see cref="Read"/> honors its timeout (waits on the completion event, cancels
/// on timeout) instead of returning instantly and letting the caller spin a core.
/// </summary>
public sealed class WindowsHidDevice : IHidDevice, IHidFeatureCaps, IHidControlTimeout
{
    private const int ERROR_IO_PENDING = 997;
    private const uint WAIT_OBJECT_0 = 0x0;
    private const uint WAIT_TIMEOUT = 0x102;
    private const uint WAIT_FAILED = 0xFFFFFFFF;
    private const int WaitAbandonedCode = -3;

    private const int WriteTimeoutMs = 1000;
    private const int ERROR_TIMEOUT = 1460;

    private const int ControlTimeoutLogIntervalMs = 5000;

    // Zero: control transfers go through the synchronous HidD_* calls, which wait as long as the USB stack does.
    private int _controlTimeoutMs;
    private int _lastControlError;
    private readonly object _controlLock = new();
    private long _controlTimeoutLoggedTs;
    private int _controlTimeoutsUnlogged;

    private int _lastWriteError;
    public int LastWriteError => Volatile.Read(ref _lastWriteError);

    private IntPtr _handle;
    // Every call into the handle runs inside the gate; Dispose cancels pending I/O and waits the gate empty before
    // closing, since a handle or event closed under a pending overlapped call lets the kernel complete into freed memory.
    private readonly Nexus.Service.Peripherals.IoSafety.IoGate _gate = new();
    private const int DisposeStallLogMs = 3000;
    private int _disposedFlag;
    private readonly bool _overlapped;
    private readonly IntPtr _readEvent;  // manual-reset completion event; only set when overlapped
    private readonly IntPtr _writeEvent; // separate completion event for overlapped writes
    private readonly IntPtr _controlEvent; // completion event for bounded control transfers, used under _controlLock
    private readonly byte[] _readBuf;   // reused per read, sized to the input report length
    // HIDP_CAPS report lengths; every control-path call pads to them (see HidReportPadding).
    private readonly int _inputReportLen;
    private readonly int _outputReportLen;
    private readonly int _featureReportLen;
    public int VendorId { get; }
    public int ProductId { get; }
    public string Path { get; }
    public string? Serial { get; }
    public int UsagePage { get; }
    public int Usage { get; }

    internal WindowsHidDevice(IntPtr handle, string path, int vid, int pid, string? serial,
        int usagePage, int usage, int inputReportLen, int outputReportLen, int featureReportLen, bool overlapped)
    {
        _handle = handle;
        Path = path;
        VendorId = vid;
        ProductId = pid;
        Serial = serial;
        UsagePage = usagePage;
        Usage = usage;
        _overlapped = overlapped;
        _inputReportLen = inputReportLen;
        _outputReportLen = outputReportLen;
        _featureReportLen = featureReportLen;
        // ReadFile needs a buffer >= the device's input report length or it fails
        // immediately with ERROR_INVALID_USER_BUFFER (which is what turned the input
        // read loop into a 100%-core spin). Size once, reuse; 64-byte floor covers
        // devices whose caps didn't enumerate.
        _readBuf = new byte[Math.Max(inputReportLen, 64)];
        if (overlapped)
        {
            _readEvent = NativeApi.CreateEventW(IntPtr.Zero, true, false, null);
            _writeEvent = NativeApi.CreateEventW(IntPtr.Zero, true, false, null);
            _controlEvent = NativeApi.CreateEventW(IntPtr.Zero, true, false, null);
        }
    }

    public int LastControlError => Volatile.Read(ref _lastControlError);

    private bool ControlFailed()
    {
        Volatile.Write(ref _lastControlError, -1);
        return false;
    }

    // Reads the Win32 error straight after the HidD_* call, before another P/Invoke can overwrite it.
    private bool Recorded(bool ok)
    {
        Volatile.Write(ref _lastControlError, ok ? 0 : Marshal.GetLastPInvokeError());
        return ok;
    }

    public bool BoundControlTransfers(int timeoutMs)
    {
        if (!_overlapped || _controlEvent == IntPtr.Zero || timeoutMs <= 0) return false;
        Volatile.Write(ref _controlTimeoutMs, timeoutMs);
        return true;
    }

    public bool SetFeature(ReadOnlySpan<byte> report)
    {
        if (!_gate.TryEnter()) return ControlFailed();
        try { return SetFeatureCore(report); }
        finally { _gate.Exit(); }
    }

    private bool SetFeatureCore(ReadOnlySpan<byte> report)
    {
        if (_handle == IntPtr.Zero) return ControlFailed();
        var buf = HidReportPadding.Pad(report, _featureReportLen);
        if (Volatile.Read(ref _controlTimeoutMs) > 0) return ControlBounded(NativeApi.IOCTL_HID_SET_FEATURE, buf, readBack: false);
        return Recorded(NativeApi.HidD_SetFeature(_handle, buf, (uint)buf.Length));
    }

    public bool GetFeature(Span<byte> buffer)
    {
        if (!_gate.TryEnter()) return ControlFailed();
        try { return GetFeatureCore(buffer); }
        finally { _gate.Exit(); }
    }

    private bool GetFeatureCore(Span<byte> buffer)
    {
        if (_handle == IntPtr.Zero) return ControlFailed();
        var buf = new byte[Math.Max(buffer.Length, _featureReportLen)];
        buf[0] = buffer[0]; // report id must be preset on input
        var ok = Volatile.Read(ref _controlTimeoutMs) > 0
            ? ControlBounded(NativeApi.IOCTL_HID_GET_FEATURE, buf, readBack: true)
            : Recorded(NativeApi.HidD_GetFeature(_handle, buf, (uint)buf.Length));
        if (ok)
        {
            buf.AsSpan(0, buffer.Length).CopyTo(buffer);
        }
        return ok;
    }

    /// <summary>Feature value caps via HidP_GetValueCaps; HIDP_VALUE_CAPS fields are read at their fixed offsets.</summary>
    public IReadOnlyList<HidValueCap>? ReadFeatureValueCaps()
    {
        if (!_gate.TryEnter()) return null;
        try { return ReadFeatureValueCapsCore(); }
        finally { _gate.Exit(); }
    }

    private IReadOnlyList<HidValueCap>? ReadFeatureValueCapsCore()
    {
        if (_handle == IntPtr.Zero) return null;
        if (!NativeApi.HidD_GetPreparsedData(_handle, out var preparsed)) return null;
        try
        {
            var caps = new NativeApi.HIDP_CAPS();
            if (NativeApi.HidP_GetCaps(preparsed, ref caps) != NativeApi.HIDP_STATUS_SUCCESS) return null;
            var count = caps.NumberFeatureValueCaps;
            if (count == 0) return Array.Empty<HidValueCap>();
            var raw = new byte[count * NativeApi.ValueCapsSize];
            if (NativeApi.HidP_GetValueCaps(NativeApi.HidP_Feature, raw, ref count, preparsed) != NativeApi.HIDP_STATUS_SUCCESS) return null;
            var list = new List<HidValueCap>(count);
            for (var i = 0; i < count; i++)
            {
                var o = i * NativeApi.ValueCapsSize;
                list.Add(new HidValueCap(
                    ReportId: raw[o + 2],
                    UsagePage: BitConverter.ToUInt16(raw, o),
                    Usage: BitConverter.ToUInt16(raw, o + 56),
                    LinkUsagePage: BitConverter.ToUInt16(raw, o + 10),
                    LinkUsage: BitConverter.ToUInt16(raw, o + 8),
                    BitSize: BitConverter.ToUInt16(raw, o + 18),
                    ReportCount: BitConverter.ToUInt16(raw, o + 20),
                    UsageMax: BitConverter.ToUInt16(raw, o + 58),
                    IsRange: raw[o + 12] != 0,
                    LinkCollection: BitConverter.ToUInt16(raw, o + 6)));
            }
            return list;
        }
        finally
        {
            NativeApi.HidD_FreePreparsedData(preparsed);
        }
    }

    public bool GetInputReport(Span<byte> buffer)
    {
        if (!_gate.TryEnter()) return ControlFailed();
        try { return GetInputReportCore(buffer); }
        finally { _gate.Exit(); }
    }

    private bool GetInputReportCore(Span<byte> buffer)
    {
        if (_handle == IntPtr.Zero) return ControlFailed();
        var buf = new byte[Math.Max(buffer.Length, _inputReportLen)];
        buf[0] = buffer[0]; // report id must be preset on input
        var ok = Volatile.Read(ref _controlTimeoutMs) > 0
            ? ControlBounded(NativeApi.IOCTL_HID_GET_INPUT_REPORT, buf, readBack: true)
            : Recorded(NativeApi.HidD_GetInputReport(_handle, buf, (uint)buf.Length));
        if (ok)
        {
            buf.AsSpan(0, buffer.Length).CopyTo(buffer);
        }
        return ok;
    }

    public bool Write(ReadOnlySpan<byte> report)
    {
        if (!_gate.TryEnter())
        {
            Volatile.Write(ref _lastWriteError, -1);
            return false;
        }
        try { return WriteCore(report); }
        finally { _gate.Exit(); }
    }

    private bool WriteCore(ReadOnlySpan<byte> report)
    {
        if (_handle == IntPtr.Zero)
        {
            Volatile.Write(ref _lastWriteError, -1);
            return false;
        }
        var buf = HidReportPadding.Pad(report, _outputReportLen);
        if (!_overlapped)
        {
            var okSync = NativeApi.WriteFile(_handle, buf, (uint)buf.Length, out _, IntPtr.Zero);
            Volatile.Write(ref _lastWriteError, okSync ? 0 : Marshal.GetLastWin32Error());
            return okSync;
        }
        return WriteOverlapped(buf);
    }

    // A FILE_FLAG_OVERLAPPED handle (opened forInput for interrupt-IN reads) rejects a
    // synchronous WriteFile, so the output report must be issued overlapped and waited on.
    private unsafe bool WriteOverlapped(byte[] buf)
    {
        fixed (byte* pbuf = buf)
        {
            var ov = default(NativeOverlapped);
            ov.EventHandle = _writeEvent;
            NativeApi.ResetEvent(_writeEvent);

            if (!NativeApi.WriteFileOverlapped(_handle, pbuf, (uint)buf.Length, IntPtr.Zero, &ov))
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING)
                {
                    Volatile.Write(ref _lastWriteError, err);
                    return false;
                }

                var wait = NativeApi.WaitForSingleObject(_writeEvent, WriteTimeoutMs);
                var waitError = wait == WAIT_FAILED ? Marshal.GetLastWin32Error() : 0;
                if (wait != WAIT_OBJECT_0)
                {
                    NativeApi.CancelIo(_handle);
                    NativeApi.GetOverlappedResult(_handle, &ov, out _, true);
                    Volatile.Write(ref _lastWriteError, wait switch
                    {
                        WAIT_TIMEOUT => ERROR_TIMEOUT,
                        WAIT_FAILED => waitError,
                        _ => WaitAbandonedCode,
                    });
                    return false;
                }
            }

            if (!NativeApi.GetOverlappedResult(_handle, &ov, out var transferred, false))
            {
                Volatile.Write(ref _lastWriteError, Marshal.GetLastWin32Error());
                return false;
            }
            Volatile.Write(ref _lastWriteError, transferred > 0 ? 0 : -2);
            return transferred > 0;
        }
    }

    public bool SetOutputReport(ReadOnlySpan<byte> report)
    {
        if (!_gate.TryEnter()) return ControlFailed();
        try { return SetOutputReportCore(report); }
        finally { _gate.Exit(); }
    }

    private bool SetOutputReportCore(ReadOnlySpan<byte> report)
    {
        if (_handle == IntPtr.Zero) return ControlFailed();
        var buf = HidReportPadding.Pad(report, _outputReportLen);
        if (Volatile.Read(ref _controlTimeoutMs) > 0) return ControlBounded(NativeApi.IOCTL_HID_SET_OUTPUT_REPORT, buf, readBack: false);
        return Recorded(NativeApi.HidD_SetOutputReport(_handle, buf, (uint)buf.Length));
    }

    // The IOCTLs the HidD_* report calls issue, sent overlapped so a device that stops answering control transfers
    // fails at the bound instead of at the USB stack's own timeout. Layout as hid.dll issues them: set reports pass
    // the report as input only; get reports pass the same buffer in and out, report id preset.
    private unsafe bool ControlBounded(uint ioctl, byte[] buf, bool readBack)
    {
        lock (_controlLock)
        {
            if (_gate.Closing) return ControlFailed();
            fixed (byte* pbuf = buf)
            {
                var ov = default(NativeOverlapped);
                ov.EventHandle = _controlEvent;
                NativeApi.ResetEvent(_controlEvent);

                var len = (uint)buf.Length;
                if (!NativeApi.DeviceIoControl(_handle, ioctl, pbuf, len, readBack ? pbuf : null, readBack ? len : 0, IntPtr.Zero, &ov))
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err != ERROR_IO_PENDING)
                    {
                        Volatile.Write(ref _lastControlError, err);
                        return false;
                    }

                    var timeoutMs = Volatile.Read(ref _controlTimeoutMs);
                    var wait = NativeApi.WaitForSingleObject(_controlEvent, (uint)timeoutMs);
                    if (wait != WAIT_OBJECT_0)
                    {
                        var waitError = wait == WAIT_FAILED ? Marshal.GetLastPInvokeError() : 0;
                        var cancelTs = System.Diagnostics.Stopwatch.GetTimestamp();
                        NativeApi.CancelIoExOverlapped(_handle, &ov);
                        // True when the request completed before the cancel reached it; the transfer then stands.
                        if (NativeApi.GetOverlappedResult(_handle, &ov, out _, true))
                        {
                            Volatile.Write(ref _lastControlError, 0);
                            return true;
                        }
                        if (wait == WAIT_TIMEOUT)
                        {
                            NoteControlTimeout(ioctl, timeoutMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(cancelTs).TotalMilliseconds);
                        }
                        Volatile.Write(ref _lastControlError, wait switch
                        {
                            WAIT_TIMEOUT => ERROR_TIMEOUT,
                            WAIT_FAILED => waitError,
                            _ => WaitAbandonedCode,
                        });
                        return false;
                    }
                }

                return Recorded(NativeApi.GetOverlappedResult(_handle, &ov, out _, false));
            }
        }
    }

    // cancelMs is how long the driver took to honor the cancel; a large value means the bound did not hold.
    private void NoteControlTimeout(uint ioctl, int timeoutMs, long cancelMs)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _controlTimeoutLoggedTs);
        if (last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < ControlTimeoutLogIntervalMs && cancelMs < timeoutMs)
        {
            Interlocked.Increment(ref _controlTimeoutsUnlogged);
            return;
        }
        Volatile.Write(ref _controlTimeoutLoggedTs, now);
        var skipped = Interlocked.Exchange(ref _controlTimeoutsUnlogged, 0);
        var what = ioctl switch
        {
            NativeApi.IOCTL_HID_SET_FEATURE => "set-feature",
            NativeApi.IOCTL_HID_GET_FEATURE => "get-feature",
            NativeApi.IOCTL_HID_SET_OUTPUT_REPORT => "set-output",
            _ => "get-input",
        };
        Nexus.Service.Platform.ServiceLog.Warn($"[hid] {Path}: {what} not answered within {timeoutMs} ms, cancelled in {cancelMs} ms"
            + (skipped > 0 ? $" ({skipped} more timed out since the last line)" : ""));
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (!_gate.TryEnter()) return -1;
        try { return ReadCore(buffer, timeoutMs); }
        finally { _gate.Exit(); }
    }

    private int ReadCore(Span<byte> buffer, int timeoutMs)
    {
        if (_handle == IntPtr.Zero) return -1;
        return _overlapped ? ReadOverlapped(buffer, timeoutMs) : ReadBlocking(buffer);
    }

    // Overlapped interrupt-IN read: issue the read, wait up to timeoutMs on the
    // completion event, cancel on timeout. >0 = bytes read; 0 = idle/timeout;
    // -1 = device gone (caller tears the handle down instead of spinning).
    private unsafe int ReadOverlapped(Span<byte> buffer, int timeoutMs)
    {
        fixed (byte* pbuf = _readBuf)
        {
            var ov = default(NativeOverlapped);
            ov.EventHandle = _readEvent;
            NativeApi.ResetEvent(_readEvent);

            if (!NativeApi.ReadFileOverlapped(_handle, pbuf, (uint)_readBuf.Length, IntPtr.Zero, &ov))
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING) return -1; // immediate failure → device gone

                // Sliced so a teardown that cancelled before this read was queued still ends the wait.
                var remaining = timeoutMs < 0 ? int.MaxValue : timeoutMs;
                uint wait;
                do
                {
                    var slice = Math.Min(remaining, 250);
                    wait = NativeApi.WaitForSingleObject(_readEvent, (uint)slice);
                    if (wait != WAIT_TIMEOUT) break;
                    if (remaining != int.MaxValue) remaining -= slice;
                }
                while (remaining > 0 && !_gate.Closing);
                if (wait == WAIT_TIMEOUT)
                {
                    // Nothing arrived in the window. Cancel and drain so the
                    // OVERLAPPED/buffer are free before the next iteration.
                    NativeApi.CancelIo(_handle);
                    NativeApi.GetOverlappedResult(_handle, &ov, out _, true);
                    return 0;
                }
                if (wait != WAIT_OBJECT_0)
                {
                    NativeApi.CancelIo(_handle);
                    NativeApi.GetOverlappedResult(_handle, &ov, out _, true);
                    return -1;
                }
            }

            if (!NativeApi.GetOverlappedResult(_handle, &ov, out var transferred, false)) return -1;
            var n = (int)transferred;
            if (n <= 0) return 0;
            var copy = Math.Min(n, buffer.Length);
            _readBuf.AsSpan(0, copy).CopyTo(buffer);
            return copy;
        }
    }

    // Synchronous read on a feature-report (non-overlapped) handle. Used only for the
    // settings/device-info read-back, which is always preceded by a feature trigger so
    // a report is already pending; ReadFile blocks until it arrives. -1 on failure.
    private int ReadBlocking(Span<byte> buffer)
    {
        if (!NativeApi.ReadFile(_handle, _readBuf, (uint)_readBuf.Length, out var read, IntPtr.Zero)) return -1;
        var n = (int)read;
        if (n <= 0) return 0;
        var copy = Math.Min(n, buffer.Length);
        _readBuf.AsSpan(0, copy).CopyTo(buffer);
        return copy;
    }

    // Never blocks: callers hold their own locks when they drop a device. CancelIoEx marks every pending
    // request on the handle for cancellation, whichever thread issued it and synchronous ones included
    // (lpOverlapped NULL); Microsoft documents that it does not wait and that some requests only end once
    // the driver completes them. The handle and events are therefore closed by the last call to leave the
    // gate, which is this call when none is inside.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        var handle = _handle;
        _gate.Close(() =>
        {
            if (handle != IntPtr.Zero && handle != (IntPtr)(-1))
            {
                NativeApi.CancelIoEx(handle, IntPtr.Zero);
            }
        }, CloseNative);
        if (!_gate.Released)
        {
            _ = Task.Delay(DisposeStallLogMs).ContinueWith(_ =>
            {
                if (!_gate.Released)
                {
                    Nexus.Service.Platform.ServiceLog.Warn($"[hid] {Path}: a call is still inside the handle {DisposeStallLogMs} ms after cancel; it closes when that call returns");
                }
            }, TaskScheduler.Default);
        }
    }

    private void CloseNative()
    {
        if (_handle != IntPtr.Zero && _handle != (IntPtr)(-1))
        {
            NativeApi.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
        if (_readEvent != IntPtr.Zero)
        {
            NativeApi.CloseHandle(_readEvent);
        }
        if (_writeEvent != IntPtr.Zero)
        {
            NativeApi.CloseHandle(_writeEvent);
        }
        if (_controlEvent != IntPtr.Zero)
        {
            NativeApi.CloseHandle(_controlEvent);
        }
    }
}
#endif
