using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class TrofeoVisionTests
{
    [Fact]
    public void Init_request_is_2048_bytes_with_only_the_command_and_the_constant_set()
    {
        var request = TrofeoVisionProtocol.EncodeInitRequest();

        Assert.Equal(2048, request.Length);
        Assert.Equal(0x02, request[0]);
        Assert.Equal(0xFF, request[1]);
        Assert.Equal(0x01, request[8]);
        for (int i = 0; i < request.Length; i++)
        {
            if (i is not (0 or 1 or 8))
            {
                Assert.Equal(0, request[i]);
            }
        }
    }

    [Fact]
    public void Init_reply_decodes_the_reported_size_from_bytes_24_and_28()
    {
        var reply = InitReply();

        Assert.True(TrofeoVisionProtocol.IsInitReply(reply));
        Assert.Equal((1920, 480), TrofeoVisionProtocol.DecodeReportedSize(reply));
    }

    [Fact]
    public void A_full_ack_carries_no_size_so_it_is_not_an_init_reply()
    {
        Assert.Null(TrofeoVisionProtocol.DecodeReportedSize(new byte[512]));
        Assert.Null(TrofeoVisionProtocol.DecodeReportedSize(Ack()));
        Assert.False(TrofeoVisionProtocol.IsInitReply(Ack()));
    }

    [Fact]
    public void An_init_reply_is_not_taken_for_a_frame_ack()
    {
        Assert.False(TrofeoVisionProtocol.IsFrameAck(InitReply()));
    }

    [Fact]
    public void Frame_ack_is_03_FF_with_01_at_byte_8()
    {
        Assert.True(TrofeoVisionProtocol.IsFrameAck(Ack()));
        Assert.False(TrofeoVisionProtocol.IsFrameAck(new byte[512]));
        var wrongCommand = Ack();
        wrongCommand[0] = 0x01;
        Assert.False(TrofeoVisionProtocol.IsFrameAck(wrongCommand));
    }

    [Fact]
    public void Packet_header_matches_the_captured_first_packet_of_a_229990_byte_frame()
    {
        var packet = new byte[512];

        TrofeoVisionProtocol.WritePacketHeader(packet, jpegLength: 229_990, payloadLength: 496, packetCount: 464, index: 0);

        Assert.Equal(
            new byte[] { 0x01, 0xFF, 0x66, 0x82, 0x03, 0x00, 0xF0, 0x01, 0x01, 0xD0, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00 },
            packet[..16]);
    }

    [Fact]
    public void Packet_header_for_the_last_packet_carries_the_remainder_and_the_final_index()
    {
        var packet = new byte[512];

        TrofeoVisionProtocol.WritePacketHeader(packet, 229_990, payloadLength: 342, packetCount: 464, index: 463);

        Assert.Equal(
            new byte[] { 0x01, 0xFF, 0x66, 0x82, 0x03, 0x00, 0x56, 0x01, 0x01, 0xD0, 0x01, 0xCF, 0x01, 0x00, 0x00, 0x00 },
            packet[..16]);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(496, 1)]
    [InlineData(497, 2)]
    [InlineData(229_990, 464)]
    public void Packet_count_is_the_ceiling_of_the_length_over_496(int length, int count)
    {
        Assert.Equal(count, TrofeoVisionProtocol.PacketCount(length));
    }

    [Theory]
    [InlineData(1, 2048)]
    [InlineData(2, 2048)]
    [InlineData(3, 2048)]
    [InlineData(4, 2048)]
    [InlineData(5, 4096)]
    [InlineData(6, 4096)]
    [InlineData(7, 4096)]
    [InlineData(8, 4096)]
    [InlineData(9, 2048)]
    [InlineData(13, 4096)]
    [InlineData(16, 4096)]
    [InlineData(464, 4096)]
    [InlineData(463, 4096)]
    [InlineData(465, 2048)]
    public void Final_write_is_padded_to_2048_for_up_to_four_packets_else_4096(int packetCount, int finalLength)
    {
        int lastFirst = (packetCount - 1) / 8 * 8;

        Assert.Equal(finalLength, TrofeoVisionProtocol.WriteLength(packetCount, lastFirst));
        if (lastFirst > 0)
        {
            Assert.Equal(4096, TrofeoVisionProtocol.WriteLength(packetCount, 0));
        }
    }

    [Fact]
    public void Writes_chunk_the_jpeg_in_496_bytes_and_zero_pad_the_tail()
    {
        // 10 packets: 9 full and a 100-byte remainder, so a full write then a 2-packet write.
        var jpeg = new byte[9 * 496 + 100];
        for (int i = 0; i < jpeg.Length; i++)
        {
            jpeg[i] = (byte)(i % 251 + 1);
        }
        int count = TrofeoVisionProtocol.PacketCount(jpeg.Length);
        Assert.Equal(10, count);
        var buffer = new byte[4096];

        int first = TrofeoVisionProtocol.EncodeWrite(jpeg, count, 0, buffer);

        Assert.Equal(4096, first);
        Assert.Equal(jpeg.AsSpan(0, 496).ToArray(), buffer[16..512]);
        Assert.Equal(jpeg.AsSpan(7 * 496, 496).ToArray(), buffer[(7 * 512 + 16)..(8 * 512)]);
        Assert.Equal(7, buffer[7 * 512 + 11]);

        int last = TrofeoVisionProtocol.EncodeWrite(jpeg, count, 8, buffer);

        Assert.Equal(2048, last);
        Assert.Equal(8, buffer[11]);
        Assert.Equal(9, buffer[512 + 11]);
        Assert.Equal(100, buffer[512 + 6]);
        Assert.Equal(jpeg.AsSpan(9 * 496, 100).ToArray(), buffer[(512 + 16)..(512 + 116)]);
        Assert.All(buffer[(512 + 116)..2048], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Driver_claims_only_0416_5408_on_endpoints_09_and_81()
    {
        var driver = new TrofeoVisionPanelDriver();

        Assert.Equal(0x0416, driver.VendorId);
        Assert.Equal(new[] { 0x5408 }, driver.ProductIds);
        Assert.Equal((byte)0x09, driver.WritePipeId);
        Assert.Equal((byte)0x81, driver.ReadPipeId);
        Assert.Equal(Nexus.Service.Models.Panel.PanelSurfaces.Monitor, driver.Surface);
        Assert.Equal(216, driver.Dpi);
        Assert.Equal(200, driver.KeepaliveMs);
        Assert.False(((IBulkPanelDriver)driver).SupportsPortrait);
    }

    [Fact]
    public void Connect_sends_the_query_and_streams_1920x462_whatever_height_the_display_reports()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { OnInit = { InitReply() } };

        var geometry = driver.Connect(pipe, null);

        Assert.Equal((1920, 462), geometry);
        Assert.Equal(TrofeoVisionProtocol.EncodeInitRequest(), Assert.Single(pipe.Writes));
    }

    [Fact]
    public void Connect_without_a_valid_reply_fails_after_retrying()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe();

        Assert.Null(driver.Connect(pipe, null));
        Assert.Equal(3, pipe.Writes.Count);
    }

    [Fact]
    public void Connect_reads_out_a_queued_stale_ack_instead_of_taking_it_for_the_init_reply()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { OnInit = { InitReply() } };
        pipe.Inbox.Enqueue(Ack());

        Assert.Equal((1920, 462), driver.Connect(pipe, null));

        pipe.AckFrames = true;
        Assert.True(driver.SendFrame(pipe, null, Frame()));
        Assert.Empty(pipe.Inbox);
    }

    [Fact]
    public void SendFrame_writes_whole_frame_then_waits_for_the_ack()
    {
        var (driver, pipe) = Connected();

        Assert.True(driver.SendFrame(pipe, null, Frame()));

        Assert.NotEmpty(pipe.Writes);
        Assert.All(pipe.Writes.GetRange(0, pipe.Writes.Count - 1), w => Assert.Equal(4096, w.Length));
        Assert.Contains(pipe.Writes[^1].Length, new[] { 2048, 4096 });
        Assert.Equal(0x01, pipe.Writes[0][0]);
        Assert.Equal(0xFF, pipe.Writes[0][1]);
        int total = pipe.Writes[0][2] | (pipe.Writes[0][3] << 8) | (pipe.Writes[0][4] << 16);
        int count = pipe.Writes[0][9] | (pipe.Writes[0][10] << 8);
        Assert.Equal(TrofeoVisionProtocol.PacketCount(total), count);
        Assert.Empty(pipe.Inbox);
    }

    [Fact]
    public void An_init_shaped_reply_where_an_ack_is_expected_is_skipped_until_the_real_ack()
    {
        var (driver, pipe) = Connected();
        pipe.AfterFrame = () => new[] { InitReply(), Ack() };

        Assert.True(driver.SendFrame(pipe, null, Frame()));
        Assert.Empty(pipe.Inbox);
    }

    [Fact]
    public void A_missed_ack_fails_that_frame_then_the_next_frame_goes_out_without_waiting_on_the_debt()
    {
        var (driver, pipe) = Connected();
        pipe.AckFrames = false;

        Assert.False(driver.SendFrame(pipe, null, Frame()));

        // The late ack arrives after the timeout; it must not stand in for the next frame's.
        pipe.Inbox.Enqueue(Ack());
        pipe.AckFrames = true;
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame()));
        Assert.NotEmpty(pipe.Writes);
        Assert.Empty(pipe.Inbox);
    }

    [Fact]
    public void A_frame_that_is_never_acked_does_not_wedge_the_stream()
    {
        var (driver, pipe) = Connected();
        pipe.AckFrames = false;

        Assert.False(driver.SendFrame(pipe, null, Frame()));
        pipe.Writes.Clear();
        Assert.False(driver.SendFrame(pipe, null, Frame()));
        Assert.NotEmpty(pipe.Writes);

        pipe.AckFrames = true;
        Assert.True(driver.SendFrame(pipe, null, Frame()));
    }

    [Fact]
    public void Resend_sends_the_last_frame_again_and_is_a_no_op_before_any_frame()
    {
        var (driver, pipe) = Connected();

        Assert.True(driver.Resend(pipe, null));
        Assert.Empty(pipe.Writes);

        driver.SendFrame(pipe, null, Frame());
        var first = pipe.Writes.ConvertAll(w => w);
        pipe.Writes.Clear();

        Assert.True(driver.Resend(pipe, null));
        Assert.Equal(first.Count, pipe.Writes.Count);
        for (int i = 0; i < first.Count; i++)
        {
            Assert.Equal(first[i], pipe.Writes[i]);
        }
    }

    [Fact]
    public void Repeated_failed_resends_run_the_init_handshake_again()
    {
        var (driver, pipe) = Connected();
        driver.SendFrame(pipe, null, Frame());
        pipe.AckFrames = false;
        pipe.Writes.Clear();

        Assert.False(driver.Resend(pipe, null));
        Assert.False(driver.Resend(pipe, null));
        Assert.DoesNotContain(pipe.Writes, w => w[0] == 0x02);

        Assert.False(driver.Resend(pipe, null));
        Assert.Contains(pipe.Writes, w => w[0] == 0x02);
    }

    [Fact]
    public void SendFrame_clears_a_stalled_write_endpoint()
    {
        var (driver, pipe) = Connected();
        pipe.FailWrites = true;

        Assert.False(driver.SendFrame(pipe, null, Frame()));
        Assert.Equal(new byte[] { 0x09 }, pipe.ClearedHalts);
    }

    private static (TrofeoVisionPanelDriver Driver, ScriptedPipe Pipe) Connected()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { OnInit = { InitReply() } };
        driver.Connect(pipe, null);
        pipe.Writes.Clear();
        pipe.AckFrames = true;
        return (driver, pipe);
    }

    private static byte[] Frame()
    {
        var frame = new byte[1920 * 462 * 4];
        for (int i = 0; i < frame.Length; i += 4)
        {
            frame[i] = (byte)(i >> 12);
            frame[i + 1] = 0x80;
            frame[i + 2] = (byte)(i >> 9);
            frame[i + 3] = 0xFF;
        }
        return frame;
    }

    private static byte[] Ack()
    {
        var ack = new byte[512];
        ack[0] = 0x03;
        ack[1] = 0xFF;
        ack[8] = 0x01;
        return ack;
    }

    private static byte[] InitReply()
    {
        var reply = new byte[512];
        reply[0] = 0x03;
        reply[1] = 0xFF;
        reply[8] = 0x01;
        reply[24] = 0x80;
        reply[25] = 0x07;
        reply[28] = 0xE0;
        reply[29] = 0x01;
        return reply;
    }

    private sealed class ScriptedPipe : IBulkUsbPipe
    {
        public List<byte[]> Writes { get; } = new();

        /// <summary>Replies the display queues in answer to the init query.</summary>
        public List<byte[]> OnInit { get; } = new();

        /// <summary>Bytes the host can read now, oldest first.</summary>
        public Queue<byte[]> Inbox { get; } = new();

        public bool AckFrames { get; set; }
        public Func<byte[][]>? AfterFrame { get; set; }
        public bool FailWrites { get; set; }
        public List<byte> ClearedHalts { get; } = new();

        public bool Write(ReadOnlySpan<byte> data)
        {
            if (FailWrites)
            {
                return false;
            }
            var copy = data.ToArray();
            Writes.Add(copy);
            if (copy[0] == 0x02)
            {
                OnInit.ForEach(Inbox.Enqueue);
            }
            else if (EndsFrame(copy))
            {
                if (AfterFrame is not null)
                {
                    foreach (var reply in AfterFrame())
                    {
                        Inbox.Enqueue(reply);
                    }
                }
                else if (AckFrames)
                {
                    Inbox.Enqueue(Ack());
                }
            }
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => Write(data);

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (!Inbox.TryDequeue(out var reply))
            {
                return 0;
            }
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public bool ClearHalt(byte pipeId)
        {
            ClearedHalts.Add(pipeId);
            return true;
        }

        public void Dispose()
        {
        }

        private static bool EndsFrame(byte[] write)
        {
            for (int offset = 0; offset + 13 <= write.Length; offset += 512)
            {
                if (write[offset] != 0x01)
                {
                    break;
                }
                int count = write[offset + 9] | (write[offset + 10] << 8);
                int index = write[offset + 11] | (write[offset + 12] << 8);
                if (index == count - 1)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
