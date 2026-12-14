using System;
using System.Globalization;
using System.Text;
using Nexus.Service.Persistence;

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
    public const byte ModeHwMonitor = 0x21;

    public const int HwMonitorSlots = 4;
    public const int HwMonitorThemeMin = 0;
    public const int HwMonitorThemeMax = 2;
    public const int HwMonitorRefreshMs = 5700;

    /// <summary>Bytes of the display status a read returns and a write carries, report id included.</summary>
    public const int StatusLength = 16;

    private const int StatusCodeOffset = 2;
    private const int BacklightOffset = 4;
    private const int RotationOffset = 5;
    private const int BrightnessOffset = 7;

    private const int HwLabelOffset = 3;
    private const int HwValueOffset = 39;

    private const string DegreeCelsius = "℃";
    private const string DegreeFahrenheit = "F";
    private const string RpmGlyph = "↌";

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
    /// requested fields (brightness and/or rotation on byte 5: 0x01 default, 0x00 flipped) change.
    /// Zero brightness is never written: that is a dark screen the vendor app then refuses to repair.
    /// </summary>
    public static byte[] EncodeDisplayStatusWrite(ReadOnlySpan<byte> status, int? brightnessPercent, int? rotationDegrees = null)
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
        if (rotationDegrees is { } degrees)
        {
            if (degrees is not (0 or 180))
            {
                throw new ArgumentOutOfRangeException(nameof(rotationDegrees), degrees, "rotation is 0 or 180");
            }
            report[RotationOffset] = (byte)(degrees == 180 ? 0x00 : 0x01);
        }
        return report;
    }

    public static int Brightness(ReadOnlySpan<byte> status) => status[BrightnessOffset];

    /// <summary>EC 5C byte 5 orientation: 0x01 is the default orientation (0), 0x00 is flipped (180).</summary>
    public static int RotationDegrees(ReadOnlySpan<byte> status) => status[RotationOffset] == 0x00 ? 180 : 0;

    public static int NormalizeHwMonitorTheme(int theme) => theme is >= HwMonitorThemeMin and <= HwMonitorThemeMax ? theme : HwMonitorThemeMin;

    /// <summary>One hardware-monitor slot (0..3): UTF-8 label in bytes 3..38 and value with unit in bytes 39..64.</summary>
    public static byte[] EncodeHwMonitorSlot(int slot, string label, string value)
    {
        if (slot is < 0 or >= HwMonitorSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "slot is 0 to 3");
        }
        var report = Report(0x53);
        report[2] = (byte)slot;
        WriteUtf8(report, HwLabelOffset, HwValueOffset - HwLabelOffset, label);
        WriteUtf8(report, HwValueOffset, RyujinCoolingProtocol.ReportLength - HwValueOffset, value);
        return report;
    }

    /// <summary>Hardware-monitor layout and theme (0..2) for 4 sensors.</summary>
    public static byte[] EncodeHwMonitorLayout(int theme)
    {
        int normalized = NormalizeHwMonitorTheme(theme);
        var report = Report(0x52);
        report[2] = (byte)normalized;
        report[3] = HwMonitorSlots - 1;
        report[4] = 0x02;
        report[5] = 0x02;
        if (normalized == 2)
        {
            report.AsSpan(9, 17).Fill(0xFF);
        }
        else
        {
            for (int group = 0; group < 3; group++)
            {
                int at = 10 + group * 4;
                report[at] = 0xFF;
                report[at + 1] = 0xFF;
                report[at + 2] = 0xFF;
            }
        }
        return report;
    }

    /// <summary>Commits the hardware-monitor screen (<c>EC 51 21</c>).</summary>
    public static byte[] EncodeHwMonitorCommit()
    {
        var report = Report(0x51);
        report[2] = ModeHwMonitor;
        return report;
    }

    public static string FormatTemperature(double celsius, UnitsSettings? units)
    {
        bool fahrenheit = string.Equals(units?.MonitoringTempUnit, "f", StringComparison.OrdinalIgnoreCase);
        double value = fahrenheit ? celsius * 9.0 / 5.0 + 32.0 : celsius;
        string fmt = units?.MonitoringWholeNumbers == true ? "0" : "0.0";
        string number = FormatDecimal(value.ToString(fmt, CultureInfo.InvariantCulture), units?.NumberFormat);
        return number + (fahrenheit ? DegreeFahrenheit : DegreeCelsius);
    }

    public static string FormatRpm(int rpm) =>
        rpm.ToString(CultureInfo.InvariantCulture) + RpmGlyph;

    private static string FormatDecimal(string invariantText, string? numberFormat)
    {
        bool comma = string.Equals(numberFormat, "comma", StringComparison.OrdinalIgnoreCase)
            || (!string.Equals(numberFormat, "dot", StringComparison.OrdinalIgnoreCase)
                && CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == ",");
        return comma ? invariantText.Replace('.', ',') : invariantText;
    }

    private static void WriteUtf8(byte[] report, int offset, int capacity, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        int len = Math.Min(bytes.Length, capacity);
        // Avoid splitting a multi-byte UTF-8 sequence at the boundary.
        while (len > 0 && len < bytes.Length && (bytes[len] & 0xC0) == 0x80)
        {
            len--;
        }
        Array.Copy(bytes, 0, report, offset, len);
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

    /// <summary>The file in chunks of <see cref="ChunkBytes"/>; pads the last chunk with zeros only when requested.</summary>
    public static System.Collections.Generic.IEnumerable<byte[]> Chunks(byte[] file, bool padLastChunk = false)
    {
        for (int at = 0; at < file.Length; at += ChunkBytes)
        {
            int len = Math.Min(ChunkBytes, file.Length - at);
            if (padLastChunk && len < ChunkBytes)
            {
                var padded = new byte[ChunkBytes];
                file.AsSpan(at, len).CopyTo(padded);
                yield return padded;
            }
            else
            {
                yield return file.AsSpan(at, len).ToArray();
            }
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
