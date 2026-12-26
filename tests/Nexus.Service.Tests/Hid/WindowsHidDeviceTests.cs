#if WINDOWS
using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.Hid;

public class WindowsHidDeviceTests
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint WAIT_ABANDONED = 0x80;
    private const uint WAIT_TIMEOUT = 0x102;
    private const uint WAIT_FAILED = 0xFFFFFFFF;
    private const int ERROR_GEN_FAILURE = 31;
    private const int ERROR_OPERATION_ABORTED = 995;
    private const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    private const int ERROR_TIMEOUT = 1460;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private static (NamedPipeServerStream Server, WindowsHidDevice Device) CreateOverlappedPipeDevice(
        int reportLen = 64, int pipeBufferSize = 4096)
    {
        var pipeName = "nexus-hid-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            pipeBufferSize, pipeBufferSize);
        IntPtr handle = IntPtr.Zero;
        try
        {
            var waitTask = server.WaitForConnectionAsync();

            var fullPath = @"\\.\pipe\" + pipeName;
            handle = CreateFileW(
                fullPath,
                GENERIC_READ | GENERIC_WRITE,
                0,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);
            Assert.NotEqual(IntPtr.Zero, handle);
            Assert.NotEqual((IntPtr)(-1), handle);

            Assert.True(waitTask.Wait(2000));
            var dev = new WindowsHidDevice(
                handle, fullPath, 0x0416, 0x7398, "PIPE", 0xFF00, 1,
                inputReportLen: reportLen, outputReportLen: reportLen, featureReportLen: 0, overlapped: true);
            handle = IntPtr.Zero; // ownership transferred to WindowsHidDevice
            return (server, dev);
        }
        catch
        {
            if (handle != IntPtr.Zero && handle != (IntPtr)(-1))
            {
                CloseHandle(handle);
            }
            server.Dispose();
            throw;
        }
    }

    [Fact]
    public void Cancelled_write_rescues_late_completion_and_reports_timeout_or_transport_error()
    {
        // CompletedDuringCancel with bytes transferred -> rescued as success.
        Assert.True(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_TIMEOUT, 0, lateOk: true, lateTransferred: 1024, completionError: 0, out int err));
        Assert.Equal(0, err);

        // Zero-byte completion during cancel -> NOT rescued, reported as -2 (same as normal path).
        Assert.False(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_TIMEOUT, 0, lateOk: true, lateTransferred: 0, completionError: 0, out err));
        Assert.Equal(-2, err);

        // Normal timeout cancellation (ERROR_OPERATION_ABORTED = 995) -> reported as ERROR_TIMEOUT (1460).
        Assert.False(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_TIMEOUT, 0, lateOk: false, lateTransferred: 0, completionError: ERROR_OPERATION_ABORTED, out err));
        Assert.Equal(ERROR_TIMEOUT, err);

        // Real transport error uncovered during timeout cancel -> preserved, not masked as timeout.
        Assert.False(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_TIMEOUT, 0, lateOk: false, lateTransferred: 0, completionError: ERROR_GEN_FAILURE, out err));
        Assert.Equal(ERROR_GEN_FAILURE, err);

        // WAIT_FAILED with a late completion -> rescued as success.
        Assert.True(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_FAILED, waitError: 6, lateOk: true, lateTransferred: 64, completionError: 0, out err));
        Assert.Equal(0, err);

        // WAIT_FAILED without completion -> propagates the wait error code.
        Assert.False(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_FAILED, waitError: 6, lateOk: false, lateTransferred: 0, completionError: ERROR_OPERATION_ABORTED, out err));
        Assert.Equal(6, err);

        // WAIT_ABANDONED without completion -> reported as WaitAbandonedCode (-3).
        Assert.False(WindowsHidDevice.ResolveCancelledWrite(
            WAIT_ABANDONED, waitError: 0, lateOk: false, lateTransferred: 0, completionError: ERROR_OPERATION_ABORTED, out err));
        Assert.Equal(-3, err);
    }

    [Fact]
    public void Cancelled_read_rescues_late_report_and_distinguishes_timeout_from_teardown_or_transport_error()
    {
        // Report arrived between WaitForSingleObject timeout and CancelIoEx(&ov) -> rescued.
        Assert.Equal(64, WindowsHidDevice.ResolveCancelledRead(
            lateOk: true, lateTransferred: 64, completionError: 0, gateClosing: false));

        // Normal idle timeout cancellation -> 0.
        Assert.Equal(0, WindowsHidDevice.ResolveCancelledRead(
            lateOk: false, lateTransferred: 0, completionError: ERROR_OPERATION_ABORTED, gateClosing: false));

        // Cancellation caused by handle Dispose -> -1 (dead/closing).
        Assert.Equal(-1, WindowsHidDevice.ResolveCancelledRead(
            lateOk: false, lateTransferred: 0, completionError: ERROR_OPERATION_ABORTED, gateClosing: true));

        // Real device disconnect during cancel -> -1, never mistaken for idle timeout.
        Assert.Equal(-1, WindowsHidDevice.ResolveCancelledRead(
            lateOk: false, lateTransferred: 0, completionError: ERROR_DEVICE_NOT_CONNECTED, gateClosing: false));

        // Zero-byte completion while closing -> -1; while open -> 0.
        Assert.Equal(-1, WindowsHidDevice.ResolveCancelledRead(
            lateOk: true, lateTransferred: 0, completionError: 0, gateClosing: true));
        Assert.Equal(0, WindowsHidDevice.ResolveCancelledRead(
            lateOk: true, lateTransferred: 0, completionError: 0, gateClosing: false));
    }

    [Fact]
    public async Task Overlapped_read_timeout_uses_targeted_cancel_and_leaves_handle_healthy_for_io()
    {
        var (server, dev) = CreateOverlappedPipeDevice(reportLen: 64);
        await using (server)
        using (dev)
        {
            var readBuf = new byte[64];
            // Idle read times out cleanly via targeted CancelIoEx(&ov).
            Assert.Equal(0, dev.Read(readBuf, timeoutMs: 25));

            // Subsequent overlapped write completes cleanly with exact padded length.
            var outgoing = new byte[64];
            outgoing[0] = 0x02;
            outgoing[1] = 0x0E;
            outgoing[63] = 0x5A;
            var serverRead = new byte[64];
            var serverReadTask = server.ReadExactlyAsync(serverRead).AsTask();
            Assert.True(dev.Write(outgoing));
            Assert.Equal(0, dev.LastWriteError);
            await serverReadTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(outgoing, serverRead);

            // Subsequent overlapped read receives server payload cleanly.
            var incoming = new byte[64];
            incoming[0] = 0x02;
            incoming[1] = 0x17;
            incoming[11] = 0x00;
            var serverWriteTask = server.WriteAsync(incoming).AsTask();

            int n = dev.Read(readBuf, timeoutMs: 1000);
            await serverWriteTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(64, n);
            Assert.Equal(incoming, readBuf);
        }
    }

    [Fact]
    public async Task Overlapped_write_timeout_uses_targeted_cancel_and_subsequent_write_succeeds()
    {
        // A 4096-byte write into a 64-byte inbound pipe buffer with no reader pends until
        // WriteOverlapped's 1 s timeout fires, exercising CancelIoEx(&ov) -> 995 -> ERROR_TIMEOUT (1460).
        var (server, dev) = CreateOverlappedPipeDevice(reportLen: 4096, pipeBufferSize: 64);
        await using (server)
        using (dev)
        {
            var blocked = new byte[4096];
            blocked[0] = 0x02;
            blocked[1] = 0x0E;
            Assert.False(dev.Write(blocked));
            Assert.Equal(ERROR_TIMEOUT, dev.LastWriteError);

            // Once the server is reading, a follow-up overlapped write on the same handle succeeds.
            var followUp = new byte[4096];
            followUp[0] = 0x02;
            followUp[1] = 0x0E;
            followUp[4095] = 0x7E;
            var received = new byte[4096];
            var serverReadTask = server.ReadExactlyAsync(received).AsTask();

            Assert.True(dev.Write(followUp));
            Assert.Equal(0, dev.LastWriteError);
            await serverReadTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(followUp, received);
        }
    }

    [Fact]
    public async Task Dispose_whole_handle_cancel_unblocks_in_flight_overlapped_read()
    {
        // Regression guard for Dispose's whole-handle CancelIoEx(handle, NULL) teardown path.
        var (server, dev) = CreateOverlappedPipeDevice(reportLen: 64);
        await using (server)
        using (var readStarted = new ManualResetEventSlim(false))
        {
            var readTask = Task.Run(() =>
            {
                var buf = new byte[64];
                readStarted.Set();
                return dev.Read(buf, timeoutMs: 5000);
            });

            Assert.True(readStarted.Wait(1000));
            await Task.Delay(40);
            dev.Dispose();

            int result = await readTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(-1, result);
        }
    }

    [Fact]
    public void Broken_pipe_read_and_write_report_transport_failure()
    {
        var (server, dev) = CreateOverlappedPipeDevice(reportLen: 64);
        using (dev)
        {
            server.Dispose();

            var readBuf = new byte[64];
            Assert.Equal(-1, dev.Read(readBuf, timeoutMs: 100));

            var report = new byte[64];
            report[0] = 0x02;
            Assert.False(dev.Write(report));
            Assert.NotEqual(0, dev.LastWriteError);
        }
    }
}
#endif
