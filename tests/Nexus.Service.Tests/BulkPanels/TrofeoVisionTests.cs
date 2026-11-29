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
    public void A_frame_ack_is_not_an_init_reply_size_and_a_command_echo_is_neither()
    {
        Assert.Null(TrofeoVisionProtocol.DecodeReportedSize(new byte[512]));
        Assert.Null(TrofeoVisionProtocol.DecodeReportedSize(Ack().AsSpan(0, 16)));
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
        Assert.Equal(Nexus.Service.Models.Panel.PanelSurfaces.LcdWide, driver.Surface);
        Assert.False(((IBulkPanelDriver)driver).SupportsPortrait);
    }

    [Fact]
    public void Connect_sends_the_query_and_streams_1920x462_whatever_height_the_glass_reports()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { Replies = { InitReply() } };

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
    public void SendFrame_writes_whole_frame_then_waits_for_the_ack()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { Replies = { InitReply(), Ack() } };
        driver.Connect(pipe, null);
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame()));

        Assert.NotEmpty(pipe.Writes);
        Assert.All(pipe.Writes.GetRange(0, pipe.Writes.Count - 1), w => Assert.Equal(4096, w.Length));
        Assert.Contains(pipe.Writes[^1].Length, new[] { 2048, 4096 });
        Assert.Equal(0x01, pipe.Writes[0][0]);
        Assert.Equal(0xFF, pipe.Writes[0][1]);
        int total = pipe.Writes[0][2] | (pipe.Writes[0][3] << 8) | (pipe.Writes[0][4] << 16);
        int count = pipe.Writes[0][9] | (pipe.Writes[0][10] << 8);
        Assert.Equal(TrofeoVisionProtocol.PacketCount(total), count);
        Assert.Equal(0, pipe.PendingReplies);
    }

    [Fact]
    public void SendFrame_reports_failure_when_no_ack_arrives_and_reads_the_late_ack_before_the_next_frame()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { Replies = { InitReply() } };
        driver.Connect(pipe, null);

        Assert.False(driver.SendFrame(pipe, null, Frame()));

        // The late ack for frame one arrives, then the ack for frame two.
        pipe.Replies.Add(Ack());
        pipe.Replies.Add(Ack());
        pipe.Writes.Clear();

        Assert.True(driver.SendFrame(pipe, null, Frame()));
        Assert.Equal(0, pipe.PendingReplies);
    }

    [Fact]
    public void SendFrame_clears_a_stalled_write_endpoint()
    {
        var driver = new TrofeoVisionPanelDriver();
        var pipe = new ScriptedPipe { Replies = { InitReply() } };
        driver.Connect(pipe, null);
        pipe.FailWrites = true;

        Assert.False(driver.SendFrame(pipe, null, Frame()));
        Assert.Equal(new byte[] { 0x09 }, pipe.ClearedHalts);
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
        private int _next;

        public List<byte[]> Writes { get; } = new();
        public List<byte[]> Replies { get; } = new();
        public bool FailWrites { get; set; }
        public List<byte> ClearedHalts { get; } = new();
        public int PendingReplies => Replies.Count - _next;

        public bool Write(ReadOnlySpan<byte> data)
        {
            if (FailWrites)
            {
                return false;
            }
            Writes.Add(data.ToArray());
            return true;
        }

        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => Write(data);

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (_next >= Replies.Count)
            {
                // Honors the timeout without sleeping the whole of it.
                return 0;
            }
            var reply = Replies[_next++];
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
    }
}
