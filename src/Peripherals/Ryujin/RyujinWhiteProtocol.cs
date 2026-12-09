using System;
using System.Text;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// The ROG Ryujin III White Edition's screen over HID report 0xEC and its WinUSB bulk pipe: display status,
/// display mode, the stored-GIF upload with its events, and play. Pump, fan and sensors are shared with the
/// Extreme and live in <see cref="RyujinCoolingProtocol"/>.
/// </summary>
internal static class RyujinWhiteProtocol
{
    private const byte Id = RyujinCoolingProtocol.ReportId;
    private const byte EventId = 0xEE;

    public const int Width = 320;
    public const int Height = 240;
    public const byte BulkWritePipe = 0x01;
    public const byte BulkReadPipe = 0x81;
    public const int ChunkBytes = 4096;

    /// <summary>How many GIF files the cooler stores.</summary>
    public const int StoredSlots = 10;

    /// <summary>The most frames the vendor app accepts in one GIF.</summary>
    public const int MaxFrames = 2000;

    /// <summary>The size command carries 24 bits, so one file cannot be larger than that.</summary>
    public const int MaxFileBytes = 0xFFFFFF;

    /// <summary>Slot Nexus uses. The vendor app applies slot 0 at every start, so Nexus stays off it.</summary>
    public const int DefaultSlot = 1;

    /// <summary>The status of an <c>EE 13</c> erase event for a slot the firmware refuses to erase.</summary>
    public const byte StatusSlotNotReady = 0x10;

    public const byte ModePlayStored = 0x10;
    public const byte ModeSlideshow = 0x1F;

    /// <summary>Bytes of the display status a read returns and a write carries, report id included.</summary>
    public const int StatusLength = 16;

    private const int StatusCodeOffset = 2;
    private const int BacklightOffset = 4;
    private const int BrightnessOffset = 7;

    public const byte EventDisk = 0x12;
    public const byte EventFile = 0x13;
    public const byte EventChunk = 0x14;

    public static byte[] EncodeDisplayStatusRead() => Report(0xDC);

    public static byte[] EncodeDisplayModeRead() => Report(0xD0);

    public static byte[] EncodeFirmwareRead() => Report(0x82);

    /// <summary>The 16 status bytes from an <c>EC 5C</c> reply; false for any other report.</summary>
    public static bool TryParseDisplayStatus(ReadOnlySpan<byte> report, out byte[] status)
    {
        status = Array.Empty<byte>();
        if (report.Length < StatusLength || report[0] != Id || report[1] != 0x5C)
        {
            return false;
        }
        status = report[..StatusLength].ToArray();
        return true;
    }

    /// <summary>
    /// The write for a status just read: every byte is carried over, the write marker is set, and only the
    /// brightness changes. The vendor app writes the backlight and brightness bytes with the same value and
    /// nothing shows which one the screen follows, so both are set. Zero is never written: that is a dark screen
    /// the vendor app then refuses to repair.
    /// </summary>
    public static byte[] EncodeDisplayStatusWrite(ReadOnlySpan<byte> status, int? brightnessPercent)
    {
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        status[..Math.Min(status.Length, StatusLength)].CopyTo(report);
        report[StatusCodeOffset] = 0x01;
        if (brightnessPercent is { } percent)
        {
            if (percent is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(brightnessPercent), percent, "brightness is 1 to 100");
            }
            report[BacklightOffset] = (byte)percent;
            report[BrightnessOffset] = (byte)percent;
        }
        return report;
    }

    public static int Brightness(ReadOnlySpan<byte> status) => status[BrightnessOffset];

    public static int Backlight(ReadOnlySpan<byte> status) => status[BacklightOffset];

    // Two image groups (mode, source, index) the vendor app's boot and standby image setting writes alike; the
    // cooler shows that image while the PC is off and plays it at power-on.
    private const int StandbyImageA = 8;
    private const int StandbyImageB = 13;

    /// <summary>The standby image for a stored GIF slot: <c>10 01 &lt;slot&gt;</c>.</summary>
    public static byte[] StandbyStored(int slot) => new[] { ModePlayStored, (byte)0x01, (byte)slot };

    /// <summary>The standby image for the built-in animation: <c>14 00 00</c>.</summary>
    public static readonly byte[] StandbyBuiltIn = { 0x14, 0x00, 0x00 };

    public static bool HasStandbyImage(ReadOnlySpan<byte> status, ReadOnlySpan<byte> image) =>
        status.Slice(StandbyImageA, 3).SequenceEqual(image) && status.Slice(StandbyImageB, 3).SequenceEqual(image);

    /// <summary>The write for a status just read with only both standby image groups changed.</summary>
    public static byte[] EncodeStandbyImageWrite(ReadOnlySpan<byte> status, ReadOnlySpan<byte> image)
    {
        var report = EncodeDisplayStatusWrite(status, null);
        image.CopyTo(report.AsSpan(StandbyImageA, 3));
        image.CopyTo(report.AsSpan(StandbyImageB, 3));
        return report;
    }

    /// <summary>True when a read-back carries the bytes that were written (the status code byte aside).</summary>
    public static bool StatusMatches(ReadOnlySpan<byte> written, ReadOnlySpan<byte> readBack)
    {
        for (int i = 0; i < StatusLength; i++)
        {
            if (i != StatusCodeOffset && written[i] != readBack[i])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The reply to <c>EC D0</c>: <c>EC 50 00 01 30 &lt;mode&gt; &lt;arg&gt; &lt;arg&gt; 01</c>. The upload acts on it: a stored-slot or slideshow mode makes it move the screen off the slot before erasing; byte meanings are inferred.</summary>
    public static bool TryParseDisplayMode(ReadOnlySpan<byte> report, out byte mode, out byte arg1, out byte arg2)
    {
        mode = arg1 = arg2 = 0;
        if (report.Length < 8 || report[0] != Id || report[1] != 0x50 || report[2] != 0x00 || report[4] != 0x30)
        {
            return false;
        }
        mode = report[5];
        arg1 = report[6];
        arg2 = report[7];
        return true;
    }

    /// <summary>The firmware string of an <c>EC 02 00</c> reply, ASCII from byte 3; null when the report is another or empty.</summary>
    public static string? TryParseFirmware(ReadOnlySpan<byte> report)
    {
        if (report.Length < 4 || report[0] != Id || report[1] != 0x02)
        {
            return null;
        }
        int end = 3;
        while (end < report.Length && report[end] is >= 0x20 and < 0x7F)
        {
            end++;
        }
        return end > 3 ? Encoding.ASCII.GetString(report[3..end]) : null;
    }

    /// <summary>Plays the GIF in <paramref name="slot"/>: a one-item list, then the mode that repeats its reference.</summary>
    public static byte[][] EncodePlayStored(int slot)
    {
        var list = Report(0x5D);
        list[2] = 0x00;
        list[3] = 0x01;
        list[4] = 0x10;
        list[5] = 0x01;
        list[6] = (byte)slot;
        list[7] = 0x05;
        var mode = Report(0x51);
        mode[2] = 0x10;
        mode[3] = 0x01;
        mode[4] = (byte)slot;
        return new[] { list, mode };
    }

    /// <summary>The built-in default animation, which Armoury Crate falls back to when no custom media is applied.</summary>
    public static byte[][] EncodePlayDefault()
    {
        var list = Report(0x5D);
        list[2] = 0x00;
        list[3] = 0x01;
        list[4] = 0x14;
        list[7] = 0x05;
        var mode = Report(0x51);
        mode[2] = 0x14;
        return new[] { list, mode };
    }

    public static byte[] EncodeDiskRefresh()
    {
        var report = Report(0x71);
        report[2] = 0x01;
        report[3] = 0x01;
        return report;
    }

    public static byte[] EncodeDiskRead() => Report(0xF1);

    public static byte[] EncodeSelectFile(int slot)
    {
        var report = Report(0x72);
        report[2] = 0x01;
        report[3] = 0x02;
        report[4] = (byte)slot;
        return report;
    }

    public static byte[] EncodeFileBegin()
    {
        var report = Report(0x73);
        report[2] = 0x01;
        return report;
    }

    public static byte[] EncodeFileEnd()
    {
        var report = Report(0x73);
        report[2] = 0xFF;
        return report;
    }

    /// <summary>Declares a stored file of <paramref name="length"/> bytes (24-bit little endian).</summary>
    public static byte[] EncodeStoredSize(int length)
    {
        if (length is <= 0 or > 0xFFFFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }
        var report = Report(0x7F);
        report[2] = 0x02;
        report[3] = (byte)length;
        report[4] = (byte)(length >> 8);
        report[5] = (byte)(length >> 16);
        return report;
    }

    /// <summary>The reply to the size declaration: <c>EC 7F 00 &lt;chunk size LE16&gt;</c>. False when the cooler refused it.</summary>
    public static bool TryParseStoredSizeReply(ReadOnlySpan<byte> report, out int chunkBytes)
    {
        chunkBytes = 0;
        if (report.Length < 5 || report[0] != Id || report[1] != 0x7F || report[2] != 0x00)
        {
            return false;
        }
        chunkBytes = report[3] | (report[4] << 8);
        return true;
    }

    /// <summary>The file in chunks of <see cref="ChunkBytes"/>; the last is short, with no padding.</summary>
    public static System.Collections.Generic.IEnumerable<byte[]> Chunks(byte[] file)
    {
        for (int at = 0; at < file.Length; at += ChunkBytes)
        {
            yield return file.AsSpan(at, Math.Min(ChunkBytes, file.Length - at)).ToArray();
        }
    }

    /// <summary>Event kind, status and argument of an <c>EE</c> report (with or without a leading <c>EC</c>); null for anything else.</summary>
    public static (byte Kind, byte Status, byte Arg)? TryParseEvent(ReadOnlySpan<byte> report)
    {
        int at = report.Length >= 4 && report[0] == Id && report[1] == EventId ? 2 : report.Length >= 3 && report[0] == EventId ? 1 : -1;
        if (at < 0 || report.Length < at + 3)
        {
            return null;
        }
        return (report[at], report[at + 1], report[at + 2]);
    }

    private static byte[] Report(byte header)
    {
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        report[0] = Id;
        report[1] = header;
        return report;
    }
}
