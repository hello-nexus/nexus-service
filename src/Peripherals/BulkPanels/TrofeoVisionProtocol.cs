using System;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Thermalright Trofeo Vision 9.16 (USB 0416:5408). Decoded from a USB capture of the vendor's
/// own app, never run against the glass from this side. Every packet in either direction is 512
/// bytes: a 16-byte header, then up to 496 payload bytes. Frames are JPEG, sent stop-and-wait:
/// the glass acknowledges each frame and the vendor app never starts the next before the ack.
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

    /// <summary>The short final write holds up to this many packets.</summary>
    private const int ShortWritePackets = 4;

    /// <summary>The glass reports 480 tall but the vendor app renders and sends 462.</summary>
    public const int FrameWidth = 1920;

    public const int FrameHeight = 462;

    private const byte CommandFrame = 0x01;
    private const byte CommandQuery = 0x02;
    private const byte CommandReply = 0x03;
    private const byte Constant = 0xFF;

    public static int PacketCount(int jpegLength) => (jpegLength + PayloadPerPacket - 1) / PayloadPerPacket;

    /// <summary>The device-info query: one 2048-byte write, zero except the command and a constant 01 at byte 8.</summary>
    public static byte[] EncodeInitRequest()
    {
        var request = new byte[PacketSize * 4];
        request[0] = CommandQuery;
        request[1] = Constant;
        request[8] = 0x01;
        return request;
    }

    /// <summary>True for a 512-byte-class reply to the query: opens with 03 FF.</summary>
    public static bool IsInitReply(ReadOnlySpan<byte> reply) =>
        reply.Length >= 32 && reply[0] == CommandReply && reply[1] == Constant;

    /// <summary>Width and height the glass reports (u32 at bytes 24 and 28), or null when the reply is not an init reply.</summary>
    public static (int Width, int Height)? DecodeReportedSize(ReadOnlySpan<byte> reply)
    {
        if (!IsInitReply(reply))
        {
            return null;
        }
        return ((int)ReadU32(reply, 24), (int)ReadU32(reply, 28));
    }

    /// <summary>The per-frame ack opens with 03 FF; the capture shows 01 at byte 8 and zeros elsewhere.</summary>
    public static bool IsFrameAck(ReadOnlySpan<byte> reply) =>
        reply.Length >= 9 && reply[0] == CommandReply && reply[1] == Constant && reply[8] == 0x01;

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
    /// write, except the last, which the vendor app zero-pads to 2048 bytes for up to four
    /// packets and to 4096 for more.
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
