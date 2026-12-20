using System;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Thermalright Trofeo Vision 9.16. Decoded from a USB capture of the vendor's own app, not yet
/// run against the screen from this side. Packets are fixed size with a short header, and frames
/// are JPEG sent stop-and-wait: the vendor app never starts a frame before the previous ack.
/// </summary>
public static class TrofeoVisionProtocol
{
    public const int VendorId = 0x0416;
    public const int ProductId = 0x5408;
    public const byte WritePipe = 0x09;
    public const byte ReadPipe = 0x81;

    public const int PacketSize = 512;
    public const int HeaderLength = 16;
    public const int PayloadPerPacket = PacketSize - HeaderLength;

    /// <summary>Packets batched into one bulk write.</summary>
    public const int PacketsPerWrite = 8;

    public const int WriteSize = PacketSize * PacketsPerWrite;

    /// <summary>The final write is padded short when it holds no more than this many packets.</summary>
    private const int ShortWritePackets = 4;

    /// <summary>The init reply reports a taller height than the vendor app renders and sends.</summary>
    public const int FrameWidth = 1920;

    public const int FrameHeight = 462;

    private const int ReportedWidthOffset = 24;
    private const int ReportedHeightOffset = 28;
    private const int ReportedSizeEnd = ReportedHeightOffset + 4;

    private const byte CommandFrame = 0x01;
    private const byte CommandQuery = 0x02;
    private const byte CommandReply = 0x03;
    private const byte Constant = 0xFF;

    public static int PacketCount(int jpegLength) => (jpegLength + PayloadPerPacket - 1) / PayloadPerPacket;

    /// <summary>The device-info query: four packets, zero except the command, the constant and one marker byte.</summary>
    public static byte[] EncodeInitRequest()
    {
        var request = new byte[PacketSize * 4];
        request[0] = CommandQuery;
        request[1] = Constant;
        request[8] = 0x01;
        return request;
    }

    /// <summary>An init reply and a frame ack share their opening bytes; only the reported size tells them apart.</summary>
    public static bool IsInitReply(ReadOnlySpan<byte> reply) =>
        DecodeReportedSize(reply) is not null;

    /// <summary>Width and height the display reports, or null when the reply carries no size.</summary>
    public static (int Width, int Height)? DecodeReportedSize(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < ReportedSizeEnd || reply[0] != CommandReply || reply[1] != Constant)
        {
            return null;
        }
        uint width = ReadU32(reply, ReportedWidthOffset);
        uint height = ReadU32(reply, ReportedHeightOffset);
        return width == 0 || height == 0 ? null : ((int)width, (int)height);
    }

    /// <summary>A frame ack is an init-shaped packet with no size fields set.</summary>
    public static bool IsFrameAck(ReadOnlySpan<byte> reply) =>
        reply.Length >= ReportedSizeEnd && reply[0] == CommandReply && reply[1] == Constant
        && reply[8] == 0x01 && !IsInitReply(reply);

    public static void WritePacketHeader(Span<byte> packet, int jpegLength, int payloadLength, int packetCount, int index)
    {
        packet[..HeaderLength].Clear();
        packet[0] = CommandFrame;
        packet[1] = Constant;
        WriteU32(packet, 2, (uint)jpegLength);
        packet[6] = (byte)payloadLength;
        packet[7] = (byte)(payloadLength >> 8);
        packet[8] = 0x01;
        packet[9] = (byte)packetCount;
        packet[10] = (byte)(packetCount >> 8);
        packet[11] = (byte)index;
        packet[12] = (byte)(index >> 8);
    }

    /// <summary>
    /// Bytes of the write that carries packets from <paramref name="firstPacket"/>: a full
    /// write, except the last, which the vendor app zero-pads to one of two sizes.
    /// </summary>
    public static int WriteLength(int packetCount, int firstPacket)
    {
        int remaining = packetCount - firstPacket;
        if (remaining > PacketsPerWrite)
        {
            return WriteSize;
        }
        return remaining <= ShortWritePackets ? PacketSize * ShortWritePackets : WriteSize;
    }

    /// <summary>Fills <paramref name="buffer"/> (at least <see cref="WriteSize"/>) with the write starting at <paramref name="firstPacket"/> and returns its length.</summary>
    public static int EncodeWrite(ReadOnlySpan<byte> jpeg, int packetCount, int firstPacket, Span<byte> buffer)
    {
        int length = WriteLength(packetCount, firstPacket);
        buffer[..length].Clear();
        int inWrite = Math.Min(PacketsPerWrite, packetCount - firstPacket);
        for (int i = 0; i < inWrite; i++)
        {
            int index = firstPacket + i;
            int offset = index * PayloadPerPacket;
            int payload = Math.Min(PayloadPerPacket, jpeg.Length - offset);
            var packet = buffer.Slice(i * PacketSize, PacketSize);
            WritePacketHeader(packet, jpeg.Length, payload, packetCount, index);
            jpeg.Slice(offset, payload).CopyTo(packet[HeaderLength..]);
        }
        return length;
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static void WriteU32(Span<byte> data, int offset, uint value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
        data[offset + 3] = (byte)(value >> 24);
    }
}
