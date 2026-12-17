#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NativeApi = Nexus.Service.Peripherals.Hid.WindowsHidEnumerator.Native;

namespace Nexus.Service.Peripherals.Hid;

/// <summary>
/// Windows HID device handle wrapper. Feature reports use the synchronous HidD_* API.
/// Interrupt-IN reads use overlapped I/O when the handle was opened <c>forInput</c>,
/// so <see cref="Read"/> honors its timeout (waits on the completion event, cancels
/// on timeout) instead of returning instantly and letting the caller spin a core.
/// </summary>
public sealed class WindowsHidDevice : IHidDevice, IHidFeatureCaps, IHidDiagnosticTrace
{
    private const int ERROR_IO_PENDING = 997;
    private const int ERROR_OPERATION_ABORTED = 995;
    private const int ERROR_NOT_FOUND = 1168;
    private const uint WAIT_OBJECT_0 = 0x0;
    private const uint WAIT_TIMEOUT = 0x102;
    private const uint WAIT_FAILED = 0xFFFFFFFF;
    private const int WaitAbandonedCode = -3;
    private const int PartialWriteErrorCode = -2;

    private const int WriteTimeoutMs = 1000;
    private const int ERROR_TIMEOUT = 1460;

    private static long s_handleGeneration;
    private readonly long _handleGeneration;
    private readonly HidIoTraceRing _trace = new(256);

    public long HandleGeneration => _handleGeneration;
    public string FormatRecentIoTrace(int maxEntries = 24) => _trace.FormatRecent(maxEntries);
    public string? FirstErrorTraceSnapshot => _trace.FirstErrorSnapshot;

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
        _handleGeneration = Interlocked.Increment(ref s_handleGeneration);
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
        }
    }

    public bool SetFeature(ReadOnlySpan<byte> report)
    {
        if (!_gate.TryEnter()) return false;
        try { return SetFeatureCore(report); }
        finally { _gate.Exit(); }
    }

    private bool SetFeatureCore(ReadOnlySpan<byte> report)
    {
        if (_handle == IntPtr.Zero) return false;
        var buf = HidReportPadding.Pad(report, _featureReportLen);
        return NativeApi.HidD_SetFeature(_handle, buf, (uint)buf.Length);
    }

    public bool GetFeature(Span<byte> buffer)
    {
        if (!_gate.TryEnter()) return false;
        try { return GetFeatureCore(buffer); }
        finally { _gate.Exit(); }
    }

    private bool GetFeatureCore(Span<byte> buffer)
    {
        if (_handle == IntPtr.Zero) return false;
        var buf = new byte[Math.Max(buffer.Length, _featureReportLen)];
        buf[0] = buffer[0]; // report id must be preset on input
        var ok = NativeApi.HidD_GetFeature(_handle, buf, (uint)buf.Length);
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
        if (!_gate.TryEnter()) return false;
        try { return GetInputReportCore(buffer); }
        finally { _gate.Exit(); }
    }

    private bool GetInputReportCore(Span<byte> buffer)
    {
        if (_handle == IntPtr.Zero) return false;
        var buf = new byte[Math.Max(buffer.Length, _inputReportLen)];
        buf[0] = buffer[0]; // report id must be preset on input
        var ok = NativeApi.HidD_GetInputReport(_handle, buf, (uint)buf.Length);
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
        byte reportId = report.Length > 0 ? report[0] : (byte)0;
        byte cmdByte = report.Length > 1 ? report[1] : (byte)0;
        if (_handle == IntPtr.Zero)
        {
            Volatile.Write(ref _lastWriteError, -1);
            RecordTrace(HidIoOp.Write, HidIoPhase.GateClosed, HidCancelReason.None, reportId, cmdByte, report.Length, _outputReportLen, 0, -1, 0);
            return false;
        }
        var buf = HidReportPadding.Pad(report, _outputReportLen);
        if (!_overlapped)
        {
            var okSync = NativeApi.WriteFile(_handle, buf, (uint)buf.Length, out var written, IntPtr.Zero);
            bool fullWrite = okSync && written == (uint)buf.Length;
            int err = fullWrite ? 0 : (okSync ? PartialWriteErrorCode : Marshal.GetLastWin32Error());
            Volatile.Write(ref _lastWriteError, err);
            RecordTrace(HidIoOp.Write, fullWrite ? HidIoPhase.CompletedSync : HidIoPhase.ImmediateError,
                HidCancelReason.None, reportId, cmdByte, report.Length, buf.Length, (int)written, err, 0);
            return fullWrite;
        }
        return WriteOverlapped(buf, report.Length, reportId, cmdByte);
    }

    // A FILE_FLAG_OVERLAPPED handle (opened forInput for interrupt-IN reads) rejects a
    // synchronous WriteFile, so the output report must be issued overlapped and waited on.
    private unsafe bool WriteOverlapped(byte[] buf, int logicalLength, byte reportId, byte cmdByte)
    {
        fixed (byte* pbuf = buf)
        {
            var ov = default(NativeOverlapped);
            ov.EventHandle = _writeEvent;
            NativeApi.ResetEvent(_writeEvent);
            bool wasPending = false;
            uint expectedBytes = (uint)buf.Length;

            if (!NativeApi.WriteFileOverlapped(_handle, pbuf, expectedBytes, IntPtr.Zero, &ov))
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING)
                {
                    Volatile.Write(ref _lastWriteError, err);
                    RecordTrace(HidIoOp.Write, HidIoPhase.ImmediateError, HidCancelReason.None, reportId, cmdByte, logicalLength, buf.Length, 0, err, 0);
                    return false;
                }
                wasPending = true;

                var wait = NativeApi.WaitForSingleObject(_writeEvent, WriteTimeoutMs);
                var waitError = wait == WAIT_FAILED ? Marshal.GetLastWin32Error() : 0;
                if (wait != WAIT_OBJECT_0)
                {
                    var cancelReason = _gate.Closing
                        ? HidCancelReason.Dispose
                        : (wait == WAIT_TIMEOUT ? HidCancelReason.Timeout : HidCancelReason.WaitFailed);
                    bool cancelIssued = NativeApi.CancelIoExOverlapped(_handle, &ov);
                    int cancelApiErr = cancelIssued ? 0 : Marshal.GetLastWin32Error();
                    // Regardless of CancelIoEx result (including ERROR_NOT_FOUND = 1168 when the I/O
                    // finished right before cancellation), always query GetOverlappedResult(wait: true).
                    bool lateOk = NativeApi.GetOverlappedResult(_handle, &ov, out var lateWritten, true);
                    if (lateOk && lateWritten == expectedBytes)
                    {
                        Volatile.Write(ref _lastWriteError, 0);
                        RecordTrace(HidIoOp.Write, HidIoPhase.CompletedDuringCancel, cancelReason, reportId, cmdByte, logicalLength, buf.Length, (int)lateWritten, 0, cancelApiErr);
                        return true;
                    }
                    int completionErr = lateOk ? PartialWriteErrorCode : Marshal.GetLastWin32Error();
                    int reportedErr = wait switch
                    {
                        WAIT_TIMEOUT => completionErr is ERROR_OPERATION_ABORTED ? ERROR_TIMEOUT : completionErr,
                        WAIT_FAILED => waitError,
                        _ => WaitAbandonedCode,
                    };
                    Volatile.Write(ref _lastWriteError, reportedErr);
                    RecordTrace(HidIoOp.Write, wait == WAIT_TIMEOUT ? HidIoPhase.TimeoutCancelled : HidIoPhase.WaitFailed,
                        cancelReason, reportId, cmdByte, logicalLength, buf.Length, (int)lateWritten, reportedErr, cancelApiErr);
                    return false;
                }
            }

            if (!NativeApi.GetOverlappedResult(_handle, &ov, out var transferred, false))
            {
                int ovErr = Marshal.GetLastWin32Error();
                Volatile.Write(ref _lastWriteError, ovErr);
                RecordTrace(HidIoOp.Write, HidIoPhase.OverlappedError,
                    _gate.Closing ? HidCancelReason.Dispose : HidCancelReason.None,
                    reportId, cmdByte, logicalLength, buf.Length, 0, ovErr, 0);
                return false;
            }
            bool fullTransfer = transferred == expectedBytes;
            int finalErr = fullTransfer ? 0 : PartialWriteErrorCode;
            Volatile.Write(ref _lastWriteError, finalErr);
            RecordTrace(HidIoOp.Write, fullTransfer ? (wasPending ? HidIoPhase.CompletedAsync : HidIoPhase.CompletedSync) : HidIoPhase.OverlappedError,
                HidCancelReason.None, reportId, cmdByte, logicalLength, buf.Length, (int)transferred, finalErr, 0);
            return fullTransfer;
        }
    }

    public bool SetOutputReport(ReadOnlySpan<byte> report)
    {
        if (!_gate.TryEnter()) return false;
        try { return SetOutputReportCore(report); }
        finally { _gate.Exit(); }
    }

    private bool SetOutputReportCore(ReadOnlySpan<byte> report)
    {
        if (_handle == IntPtr.Zero) return false;
        var buf = HidReportPadding.Pad(report, _outputReportLen);
        return NativeApi.HidD_SetOutputReport(_handle, buf, (uint)buf.Length);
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
    // completion event, cancel on timeout via targeted CancelIoEx. If a report arrived
    // between timeout and cancellation completing, return it rather than dropping an ACK.
    // >0 = bytes read; 0 = idle/timeout; -1 = device gone.
    private unsafe int ReadOverlapped(Span<byte> buffer, int timeoutMs)
    {
        fixed (byte* pbuf = _readBuf)
        {
            var ov = default(NativeOverlapped);
            ov.EventHandle = _readEvent;
            NativeApi.ResetEvent(_readEvent);
            bool wasPending = false;

            if (!NativeApi.ReadFileOverlapped(_handle, pbuf, (uint)_readBuf.Length, IntPtr.Zero, &ov))
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING)
                {
                    RecordTrace(HidIoOp.Read, HidIoPhase.ImmediateError, HidCancelReason.None, 0, 0, buffer.Length, _readBuf.Length, 0, err, 0);
                    return -1; // immediate failure -> device gone
                }
                wasPending = true;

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
                    // Nothing arrived in the window. Cancel ONLY this overlapped request and
                    // inspect GetOverlappedResult regardless of CancelIoEx's return value
                    // (ERROR_NOT_FOUND = 1168 is normal when the report completed just before cancel).
                    var cancelReason = _gate.Closing ? HidCancelReason.Dispose : HidCancelReason.Timeout;
                    bool cancelIssued = NativeApi.CancelIoExOverlapped(_handle, &ov);
                    int cancelApiErr = cancelIssued ? 0 : Marshal.GetLastWin32Error();
                    bool lateOk = NativeApi.GetOverlappedResult(_handle, &ov, out var lateTransferred, true);
                    if (lateOk && lateTransferred > 0)
                    {
                        var nLate = (int)lateTransferred;
                        var copyLate = Math.Min(nLate, buffer.Length);
                        _readBuf.AsSpan(0, copyLate).CopyTo(buffer);
                        byte rId = copyLate > 0 ? _readBuf[0] : (byte)0;
                        byte rCmd = copyLate > 1 ? _readBuf[1] : (byte)0;
                        RecordTrace(HidIoOp.Read, HidIoPhase.CompletedDuringCancel, cancelReason, rId, rCmd, buffer.Length, _readBuf.Length, copyLate, 0, cancelApiErr);
                        return copyLate;
                    }
                    if (!lateOk)
                    {
                        int completionErr = Marshal.GetLastWin32Error();
                        if (completionErr != ERROR_OPERATION_ABORTED)
                        {
                            RecordTrace(HidIoOp.Read, HidIoPhase.OverlappedError, cancelReason, 0, 0, buffer.Length, _readBuf.Length, 0, completionErr, cancelApiErr);
                            return -1;
                        }
                        if (_gate.Closing)
                        {
                            RecordTrace(HidIoOp.Read, HidIoPhase.TimeoutCancelled, HidCancelReason.Dispose, 0, 0, buffer.Length, _readBuf.Length, 0, completionErr, cancelApiErr);
                            return -1;
                        }
                    }
                    RecordTrace(HidIoOp.Read, HidIoPhase.TimeoutCancelled, cancelReason, 0, 0, buffer.Length, _readBuf.Length, 0, 0, cancelApiErr);
                    return 0;
                }
                if (wait != WAIT_OBJECT_0)
                {
                    int waitErr = wait == WAIT_FAILED ? Marshal.GetLastWin32Error() : WaitAbandonedCode;
                    bool cancelIssued = NativeApi.CancelIoExOverlapped(_handle, &ov);
                    int cancelApiErr = cancelIssued ? 0 : Marshal.GetLastWin32Error();
                    NativeApi.GetOverlappedResult(_handle, &ov, out _, true);
                    RecordTrace(HidIoOp.Read, HidIoPhase.WaitFailed, HidCancelReason.WaitFailed, 0, 0, buffer.Length, _readBuf.Length, 0, waitErr, cancelApiErr);
                    return -1;
                }
            }

            if (!NativeApi.GetOverlappedResult(_handle, &ov, out var transferred, false))
            {
                int ovErr = Marshal.GetLastWin32Error();
                RecordTrace(HidIoOp.Read, HidIoPhase.OverlappedError,
                    _gate.Closing ? HidCancelReason.Dispose : HidCancelReason.None,
                    0, 0, buffer.Length, _readBuf.Length, 0, ovErr, 0);
                return -1;
            }
            var n = (int)transferred;
            if (n <= 0)
            {
                RecordTrace(HidIoOp.Read, wasPending ? HidIoPhase.CompletedAsync : HidIoPhase.CompletedSync, HidCancelReason.None, 0, 0, buffer.Length, _readBuf.Length, 0, 0, 0);
                return 0;
            }
            var copy = Math.Min(n, buffer.Length);
            _readBuf.AsSpan(0, copy).CopyTo(buffer);
            byte repId = copy > 0 ? _readBuf[0] : (byte)0;
            byte repCmd = copy > 1 ? _readBuf[1] : (byte)0;
            RecordTrace(HidIoOp.Read, wasPending ? HidIoPhase.CompletedAsync : HidIoPhase.CompletedSync, HidCancelReason.None, repId, repCmd, buffer.Length, _readBuf.Length, copy, 0, 0);
            return copy;
        }
    }

    private void RecordTrace(HidIoOp op, HidIoPhase phase, HidCancelReason cancelReason, byte reportId, byte cmdByte,
        int logicalLength, int apiBufferLength, int transferredBytes, int win32Error, int cancelWin32Error)
    {
        _trace.Record(new HidIoTraceEntry
        {
            TimestampUs = HidIoTraceRing.NowUs(),
            ThreadId = Environment.CurrentManagedThreadId,
            HandleGeneration = _handleGeneration,
            Op = op,
            Phase = phase,
            CancelReason = cancelReason,
            ReportId = reportId,
            CommandByte = cmdByte,
            LogicalLength = logicalLength,
            ApiBufferLength = apiBufferLength,
            TransferredBytes = transferredBytes,
            Win32Error = win32Error,
            CancelWin32Error = cancelWin32Error,
        });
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
    }
}
#endif
