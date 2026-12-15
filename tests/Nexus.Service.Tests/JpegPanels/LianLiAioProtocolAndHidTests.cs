using System;
using System.Collections.Generic;
using System.Text;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Xunit;

namespace Nexus.Service.Tests.JpegPanels;

/// <summary>
/// Unit tests for PR 2: 2nd firmware packet drain, full 512B HID IN read buffers,
/// classified ACK parsing, optional post-frame ACK drain mode, and HidIoTraceRing.
/// </summary>
public class LianLiAioProtocolAndHidTests
{
    private const int ReportLength = 1024;

    [Fact]
    public void Reference_session_drains_second_firmware_date_packet_and_keeps_queue_aligned()
    {
        long now = 5000;
        var handshake = new LianLiAioHandshake("lianli-hydroshift-lcd", 24, referenceSession: true, (_, _) => { }, () => now);
        var device = new QueuedReplyHidDevice();
        // Exact FW 1.3 sequence: two 0x86 replies (version + build date), then 0x81 status reply.
        device.Enqueue(AResponse(0x86, "N9,01,HS,SQ,HydroShift,V3.0C.013,1.3"));
        device.Enqueue(AResponse(0x86, "2024-09-25 14:30:00"));
        device.Enqueue(AResponse(0x81, "ok"));

        Assert.True(handshake.OnAttach(device, ReportLength));
        Assert.Equal("N9,01,HS,SQ,HydroShift,V3.0C.013,1.3", handshake.FirmwareVersion);
        Assert.Equal("2024-09-25 14:30:00", handshake.FirmwareDate);
        // All 3 queued replies were consumed cleanly during attach (no leftover 2nd firmware packet).
        Assert.Empty(device.PendingReplies);
    }

    [Fact]
    public void All_reads_request_a_full_512_byte_input_buffer()
    {
        long now = 1000;
        var handshake = new LianLiAioHandshake("lianli-hydroshift-lcd", 24, referenceSession: true, (_, _) => { }, () => now);
        var device = new QueuedReplyHidDevice();
        device.Enqueue(AResponse(0x86, "N9,01,HS,SQ,HydroShift,V3.0C.013,1.3"));
        device.Enqueue(AResponse(0x86, "2024-09-25"));
        device.Enqueue(AResponse(0x81, "ok"));
        device.Enqueue(BResponse(0x0E)); // frame ack
        device.Enqueue(BResponse(0x0C)); // brightness ack

        Assert.True(handshake.OnAttach(device, ReportLength));
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2000));
        handshake.SetBrightness(75);
        Assert.True(handshake.ApplyBrightness(device, ReportLength));

        Assert.True(device.ReadBufferLengths.Count >= 5);
        Assert.All(device.ReadBufferLengths, len => Assert.Equal(512, len));
    }

    [Fact]
    public void Reply_classifier_distinguishes_frame_acks_from_status_and_timeouts()
    {
        long now = 1000;
        var handshake = new LianLiAioHandshake("lianli-hydroshift-lcd", 24, referenceSession: true, (_, _) => { }, () => now);
        var device = new QueuedReplyHidDevice();
        device.Enqueue(AResponse(0x86, "V3.0C.013,1.3"));
        device.Enqueue(AResponse(0x86, "2024-09-25"));
        device.Enqueue(AResponse(0x81, "ok"));
        Assert.True(handshake.OnAttach(device, ReportLength));

        // 1) Valid JPEG frame ACK (Report 0x02, cmd 0x0E) -> increments ValidFrameAckCount & updates timestamp.
        device.Enqueue(BResponse(0x0E));
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2000));
        Assert.Equal(LianLiAioReplyKind.FrameAck, handshake.LastReplyKind);
        Assert.Equal(1, handshake.ValidFrameAckCount);
        Assert.Equal(2000, handshake.LastValidFrameAckMs);

        // 2) Valid H.264 512B frame ACK (Report 0x03, cmd 0x0D) -> also valid FrameAck.
        var cAck = new byte[512];
        cAck[0] = 0x03;
        cAck[1] = 0x0D;
        device.Enqueue(cAck);
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2042));
        Assert.Equal(LianLiAioReplyKind.FrameAck, handshake.LastReplyKind);
        Assert.Equal(2, handshake.ValidFrameAckCount);
        Assert.Equal(2042, handshake.LastValidFrameAckMs);

        // 3) Unexpected status reply (Report 0x01, cmd 0x81) -> does NOT advance LastValidFrameAckMs!
        device.Enqueue(AResponse(0x81, "telemetry"));
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2084));
        Assert.Equal(LianLiAioReplyKind.Status, handshake.LastReplyKind);
        Assert.Equal(2, handshake.ValidFrameAckCount);
        Assert.Equal(2042, handshake.LastValidFrameAckMs);
        Assert.Equal(1, handshake.UnexpectedReplyCount);

        // 4) ControlAck (Report 0x02, cmd 0x0C) -> updates LastValidControlAckMs ONLY, NOT LastValidFrameAckMs!
        device.Enqueue(BResponse(0x0C));
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2100));
        Assert.Equal(LianLiAioReplyKind.ControlAck, handshake.LastReplyKind);
        Assert.Equal(2100, handshake.LastValidControlAckMs);
        Assert.Equal(2042, handshake.LastValidFrameAckMs);

        // 5) Timeout (0 bytes) -> increments AckTimeoutCount, does NOT advance LastValidFrameAckMs.
        Assert.True(handshake.BeforeFrame(device, ReportLength, 2126));
        Assert.Equal(LianLiAioReplyKind.None, handshake.LastReplyKind);
        Assert.Equal(1, handshake.AckTimeoutCount);
        Assert.Equal(2042, handshake.LastValidFrameAckMs);
    }

    [Fact]
    public void Older_firmware_without_second_0x86_packet_still_attaches_cleanly()
    {
        long now = 1000;
        var handshake = new LianLiAioHandshake("lianli-hydroshift-lcd", 24, referenceSession: true, (_, _) => { }, () => now);
        var device = new QueuedReplyHidDevice();
        // Only one 0x86 packet queued; 2nd drain read times out (0), then 0x81 succeeds.
        device.Enqueue(AResponse(0x86, "N9,01,HS,SQ,HydroShift,V3.A.008,0.3"));

        Assert.True(handshake.OnAttach(device, ReportLength));
        Assert.Equal("N9,01,HS,SQ,HydroShift,V3.A.008,0.3", handshake.FirmwareVersion);
        Assert.Null(handshake.FirmwareDate);
    }

    [Fact]
    public void Hid_io_trace_ring_latches_first_error_snapshot_against_subsequent_traffic()
    {
        var ring = new HidIoTraceRing(capacity: 8);
        ring.Record(new HidIoTraceEntry
        {
            TimestampUs = 1000,
            ThreadId = 4,
            HandleGeneration = 1,
            Op = HidIoOp.Write,
            Phase = HidIoPhase.OverlappedError,
            CancelReason = HidCancelReason.None,
            ReportId = 0x02,
            CommandByte = 0x0E,
            LogicalLength = 1024,
            ApiBufferLength = 1024,
            TransferredBytes = 0,
            Win32Error = 31,
        });

        Assert.NotNull(ring.FirstErrorSnapshot);
        string latched = ring.FirstErrorSnapshot!;
        Assert.Contains("err=31", latched);

        // Flood 50 subsequent recovery records -> original error snapshot stays intact.
        for (int i = 0; i < 50; i++)
        {
            ring.Record(new HidIoTraceEntry
            {
                TimestampUs = 2000 + i * 100,
                ThreadId = 4,
                HandleGeneration = 1,
                Op = HidIoOp.Read,
                Phase = HidIoPhase.TimeoutCancelled,
                CancelReason = HidCancelReason.Timeout,
                CancelWin32Error = 1168,
            });
        }

        Assert.Equal(latched, ring.FirstErrorSnapshot);
        Assert.Contains("cancel=Timeout(1168)", ring.FormatRecent(4));
    }

    [Fact]
    public void Post_frame_ack_drain_reads_immediately_after_frame_instead_of_before()
    {
        long now = 1000;
        var handshake = new LianLiAioHandshake("lianli-hydroshift-lcd", 24, referenceSession: true, (_, _) => { }, () => now)
        {
            PostFrameAckDrain = true,
        };
        var model = JpegPanelModel.HydroShiftLcd with { Handshake = handshake };
        using var hub = new JpegPanelHub(model) { Clock = () => now };
        var device = new QueuedReplyHidDevice();
        device.Enqueue(AResponse(0x86, "V3.0C.013,1.3"));
        device.Enqueue(AResponse(0x86, "2024-09-25"));
        device.Enqueue(AResponse(0x81, "ok"));
        Assert.True(hub.Attach(device));

        device.ReadBufferLengths.Clear();
        device.Writes.Clear();
        device.Enqueue(BResponse(0x0E));

        now += 42;
        Assert.True(hub.SendFrame(new byte[1500]));
        Assert.Equal(2, device.Writes.Count); // 1500B -> 2 chunks
        Assert.Single(device.ReadBufferLengths); // 1 read AFTER chunks
        Assert.Equal(1, handshake.ValidFrameAckCount);
        Assert.Equal(now, handshake.LastValidFrameAckMs);
    }

    [Fact]
    public void Hid_io_trace_ring_wraps_cleanly_and_formats_microsecond_deltas()
    {
        var ring = new HidIoTraceRing(capacity: 4);
        for (int i = 0; i < 6; i++)
        {
            ring.Record(new HidIoTraceEntry
            {
                TimestampUs = 10_000 + i * 250,
                ThreadId = 7,
                HandleGeneration = 2,
                Op = i % 2 == 0 ? HidIoOp.Write : HidIoOp.Read,
                Phase = i == 5 ? HidIoPhase.OverlappedError : HidIoPhase.CompletedAsync,
                ReportId = 0x02,
                CommandByte = 0x0E,
                LogicalLength = 512,
                ApiBufferLength = 1024,
                TransferredBytes = i == 5 ? 0 : 1024,
                Win32Error = i == 5 ? 31 : 0,
            });
        }

        Assert.Equal(4, ring.Count);
        var snap = ring.Snapshot(4);
        Assert.Equal(4, snap.Length);
        Assert.Equal(10_500, snap[0].TimestampUs);
        Assert.Equal(11_250, snap[3].TimestampUs);
        Assert.Equal(31, snap[3].Win32Error);

        string formatted = ring.FormatRecent(4);
        Assert.Contains("+0us g2 t7 Write[CompletedAsync] r=02/0E len=512/1024 xfer=1024", formatted);
        Assert.Contains("+750us g2 t7 Read[OverlappedError] r=02/0E len=512/1024 xfer=0 err=31", formatted);
    }

    private static byte[] AResponse(byte cmd, string text)
    {
        var frame = new byte[64];
        frame[0] = 0x01;
        frame[1] = cmd;
        var payload = Encoding.ASCII.GetBytes(text);
        frame[5] = (byte)payload.Length;
        payload.CopyTo(frame, 6);
        return frame;
    }

    private static byte[] BResponse(byte cmd)
    {
        var frame = new byte[512];
        frame[0] = 0x02;
        frame[1] = cmd;
        return frame;
    }

    private sealed class QueuedReplyHidDevice : IHidDevice
    {
        public Queue<byte[]> PendingReplies { get; } = new();
        public List<byte[]> Writes { get; } = new();
        public List<int> ReadBufferLengths { get; } = new();

        public int VendorId => 0x0416;
        public int ProductId => 0x7398;
        public string Path => @"\\?\hid#vid_0416&pid_7398#proto-test";
        public string? Serial => "PROTO-TEST";
        public int UsagePage => 0xFF1A;
        public int Usage => 0x93;

        public void Enqueue(byte[] reply) => PendingReplies.Enqueue(reply);

        public bool Write(ReadOnlySpan<byte> report)
        {
            Writes.Add(report.ToArray());
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            ReadBufferLengths.Add(buffer.Length);
            if (PendingReplies.Count == 0)
            {
                return 0;
            }
            var reply = PendingReplies.Dequeue();
            int copy = Math.Min(reply.Length, buffer.Length);
            reply.AsSpan(0, copy).CopyTo(buffer);
            return copy;
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;
        public void Dispose() { }
    }
}
