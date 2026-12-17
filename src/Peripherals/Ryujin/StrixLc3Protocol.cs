using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Wire framing for the ASUS ROG STRIX LC III LCD (0B05:1B4F) over HID report 0xEC and WinUSB bulk pipe 0x02,
/// decoded from Armoury Crate captures. Shared commands (disk refresh/read, file begin/end, size declaration,
/// firmware query, display status read, async EE events) reuse <see cref="RyujinWhiteProtocol"/>.
/// </summary>
internal static class StrixLc3Protocol
{
    private const byte Id = RyujinCoolingProtocol.ReportId;

    public const int Width = 480;
    public const int Height = 480;
    public const int Fps = 25;
    /// <summary>Observed in Capture 2 MJPEG AVI header (<c>avih.dwMaxBytesPerSec = 4,320,000</c>).</summary>
    public const uint MaxBytesPerSec = 0x41EB00;
    public const byte BulkWritePipe = 0x02;
    public const byte BulkReadPipe = 0x82;
    public const int ChunkBytes = 4096;
    public const int MaxFileBytes = 0xFFFFFF;

    /// <summary>17 non-zero bytes (offsets 0..16) in the <c>EC DC</c> / <c>EC 5C</c> status report.</summary>
    public const int StatusLength = 17;

    /// <summary>Stored animated MJPEG AVI bank (<c>EC 72 01 00 01</c>, seen in Capture 3).</summary>
    public const int SlotAnimation = 0x00;

    /// <summary>Stored still JPEG bank (<c>EC 72 01 01 00</c>, seen in Capture 1).</summary>
    public const int SlotImage = 0x01;

    /// <summary>Custom animation file index in <c>EC 72 01 00 01</c>, <c>EC 5D ... 14 01 01 ... 01</c>, and <c>EC 51 14 01 01</c> (Capture 3).</summary>
    public const byte AnimationFileIndex = 0x01;

    public static bool IsValidRotation(int degrees) => degrees is 0 or 90 or 180 or 270;

    public const byte ModeHeaderByte = 0x31;
    public const byte ModePlayImage = 0x11;
    public const byte ModeDefault = 0x14;

    /// <summary>Reply to <c>EC DC</c>: 17 non-zero bytes <c>EC 5C 00 [rotLo] [rotHi] b1 00 00 00 b2 14 00 00 00 00 b3 14</c> (bytes 3-4 are rotation degrees as u16 LE).</summary>
    public static bool TryParseDisplayStatus(ReadOnlySpan<byte> report, out byte[] status)
    {
        if (report.Length < StatusLength || report[0] != Id || report[1] != 0x5C || report[2] != 0x00)
        {
            status = Array.Empty<byte>();
            return false;
        }
        status = report[..StatusLength].ToArray();
        return true;
    }

    /// <summary>Brightness percent in the 17-byte status report (bytes 5, 9, 15 hold the same percent in steady state).</summary>
    public static int Brightness(ReadOnlySpan<byte> status) => status.Length >= StatusLength ? status[5] : 0;

    /// <summary>Raw u16 LE rotation degrees in bytes 3-4 of the 17-byte status report, or -1 if truncated.</summary>
    public static int RawRotation(ReadOnlySpan<byte> status) =>
        status.Length >= StatusLength ? BinaryPrimitives.ReadUInt16LittleEndian(status.Slice(3, 2)) : -1;

    /// <summary>Rotation degrees in bytes 3-4 of the 17-byte status report (0, 90, 180, or 270), or null if outside those four.</summary>
    public static int? Rotation(ReadOnlySpan<byte> status)
    {
        int raw = RawRotation(status);
        return IsValidRotation(raw) ? raw : null;
    }

    /// <summary>Step 1 of Armoury Crate's brightness write: echoes the 17-byte status unchanged with write flag <c>0x01</c>.</summary>
    public static byte[] EncodeDisplayStatusWrite(ReadOnlySpan<byte> before)
    {
        var report = Report(0x5C);
        before[..Math.Min(before.Length, StatusLength)].CopyTo(report);
        report[0] = Id;
        report[1] = 0x5C;
        report[2] = 0x01;
        return report;
    }

    /// <summary>Step 2 of Armoury Crate's brightness write: updates byte 15 to <paramref name="percent"/> while preserving all other bytes.</summary>
    public static byte[] EncodeBrightnessTailWrite(ReadOnlySpan<byte> before, int percent)
    {
        var report = EncodeDisplayStatusWrite(before);
        report[15] = ClampBrightness(percent);
        return report;
    }

    /// <summary>Step 3 of Armoury Crate's brightness write: updates bytes 5, 9, and 15 to <paramref name="percent"/> while preserving all other bytes.</summary>
    public static byte[] EncodeBrightnessAllWrite(ReadOnlySpan<byte> before, int percent)
    {
        byte b = ClampBrightness(percent);
        var report = EncodeDisplayStatusWrite(before);
        report[5] = b;
        report[9] = b;
        report[15] = b;
        return report;
    }

    /// <summary>Read-modify-write for rotation: sets bytes 3-4 as u16 LE (0, 90, 180, or 270) while preserving all other bytes.</summary>
    public static byte[] EncodeRotationWrite(ReadOnlySpan<byte> before, int rotationDegrees)
    {
        var report = EncodeDisplayStatusWrite(before);
        ushort degrees = IsValidRotation(rotationDegrees) ? (ushort)rotationDegrees : (ushort)0;
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(3, 2), degrees);
        return report;
    }

    /// <summary>True when a read-back 17-byte status matches what was written (bytes 3..16; byte 2 is 0x01 on write, 0x00 on read).</summary>
    public static bool StatusMatches(ReadOnlySpan<byte> written, ReadOnlySpan<byte> readBack) =>
        written.Length >= StatusLength
        && readBack.Length >= StatusLength
        && written.Slice(3, StatusLength - 3).SequenceEqual(readBack.Slice(3, StatusLength - 3));

    /// <summary>Reply to <c>EC D0</c>: <c>EC 50 00 01 31 &lt;mode&gt; &lt;arg1&gt; &lt;arg2&gt; ...</c>.</summary>
    public static bool TryParseDisplayMode(ReadOnlySpan<byte> report, out byte mode, out byte arg1, out byte arg2)
    {
        mode = arg1 = arg2 = 0;
        if (report.Length < 8 || report[0] != Id || report[1] != 0x50 || report[2] != 0x00 || report[4] != ModeHeaderByte)
        {
            return false;
        }
        mode = report[5];
        arg1 = report[6];
        arg2 = report[7];
        return true;
    }

    /// <summary>True when <paramref name="data"/> is a RIFF/AVI container (animated GIF transcode).</summary>
    public static bool IsAviPayload(ReadOnlySpan<byte> data) =>
        data.Length >= 12
        && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
        && data[8] == (byte)'A' && data[9] == (byte)'V' && data[10] == (byte)'I' && data[11] == (byte)' ';

    /// <summary>Slot 0x00 for animated MJPEG AVI, slot 0x01 for still JPEG.</summary>
    public static int SlotForPayload(ReadOnlySpan<byte> data) => IsAviPayload(data) ? SlotAnimation : SlotImage;

    /// <summary>Selects the stored media slot: <c>EC 72 01 00 01</c> for animated AVI (Capture 3), <c>EC 72 01 01 00</c> for still JPEG (Capture 1).</summary>
    public static byte[] EncodeSelectFile(int slot = SlotImage)
    {
        var report = Report(0x72);
        report[2] = 0x01;
        if (slot == SlotAnimation)
        {
            report[3] = SlotAnimation;
            report[4] = AnimationFileIndex;
        }
        else
        {
            report[3] = SlotImage;
        }
        return report;
    }

    /// <summary>
    /// Activates the stored custom media in <paramref name="slot"/>:
    /// - Still JPEG (<see cref="SlotImage"/>, Capture 1): clock, <c>EC 5D 00 01 11 01 00 00 00 05</c>, <c>EC 51 11 01</c>.
    /// - Animated AVI (<see cref="SlotAnimation"/>, Capture 3): clock, <c>EC 5D 00 01 14 01 01 00 00 01</c>, <c>EC 51 14 01 01</c>.
    /// </summary>
    public static byte[][] EncodePlayMedia(DateTime local, int slot)
    {
        var list = Report(0x5D);
        list[2] = 0x00;
        list[3] = 0x01;
        var mode = Report(0x51);
        if (slot == SlotAnimation)
        {
            list[4] = ModeDefault;
            list[5] = 0x01;
            list[6] = AnimationFileIndex;
            list[9] = 0x01;
            mode[2] = ModeDefault;
            mode[3] = 0x01;
            mode[4] = AnimationFileIndex;
        }
        else
        {
            list[4] = ModePlayImage;
            list[5] = SlotImage;
            list[9] = 0x05;
            mode[2] = ModePlayImage;
            mode[3] = SlotImage;
        }
        return new[] { RyujinMonitorProtocol.EncodeClock(local), list, mode };
    }

    /// <summary>Activates the stored custom JPEG image in slot 0x01.</summary>
    public static byte[][] EncodePlayImage(DateTime local) => EncodePlayMedia(local, SlotImage);

    /// <summary>Activates the built-in default animation: clock, display list (<c>EC 5D ... 14 ... 01</c>), and commit (<c>EC 51 14</c>).</summary>
    public static byte[][] EncodePlayDefault(DateTime local)
    {
        var list = Report(0x5D);
        list[2] = 0x00;
        list[3] = 0x01;
        list[4] = ModeDefault;
        list[9] = 0x01;
        var mode = Report(0x51);
        mode[2] = ModeDefault;
        return new[] { RyujinMonitorProtocol.EncodeClock(local), list, mode };
    }

    /// <summary>
    /// One <c>EC 5C</c> write of Armoury Crate's Standby Mode switch (capture 4): the status the cooler just reported,
    /// with bytes 5 and 9, byte 15, and byte 16 set where given and every other byte (rotation included) kept.
    /// </summary>
    public readonly record struct StandbyStatusEdit(byte? Bytes5And9, byte? Byte15, byte? Byte16);

    /// <summary>
    /// "Standby Mode off", sent after <c>EC 51 00</c>, each write behind an <c>EC DC</c> read.
    /// Bytes 5 and 9 stay as read until the last write sets them to 1 whatever they held before.
    /// </summary>
    public static readonly StandbyStatusEdit[] StandbyOffWrites =
    {
        new(null, null, null),
        new(null, null, 0x14),
        new(null, 0x01, 0x00),
        new(0x01, 0x01, 0x00),
    };

    /// <summary>"Standby Mode on" (capture 4), the write before the clock, list and mode commands.</summary>
    public static readonly StandbyStatusEdit StandbyOnFirstWrite = new(0x02, 0x01, 0x00);

    /// <summary>"Standby Mode on", the writes after the clock, list and mode commands, each behind an <c>EC DC</c> read.</summary>
    public static readonly StandbyStatusEdit[] StandbyOnLastWrites =
    {
        new(0x02, 0x01, 0x14),
        new(0x02, 0x01, 0x00),
        new(0x64, 0x64, 0x00),
    };

    public static byte[] EncodeStandbyStatusWrite(ReadOnlySpan<byte> before, StandbyStatusEdit edit)
    {
        var report = EncodeDisplayStatusWrite(before);
        if (edit.Bytes5And9 is { } level)
        {
            report[5] = level;
            report[9] = level;
        }
        if (edit.Byte15 is { } b15)
        {
            report[15] = b15;
        }
        if (edit.Byte16 is { } b16)
        {
            report[16] = b16;
        }
        return report;
    }

    /// <summary>"Standby Mode off" opens with <c>EC 51 00</c> (capture 4).</summary>
    public static byte[] EncodeStandbyOffMode() => Report(0x51);

    /// <summary>"Standby Mode on" (capture 4): clock, <c>EC 5D 00 01 14 01 00 00 00 01</c>, <c>EC 51 14 01</c>.</summary>
    public static byte[][] EncodeStandbyOnModes(DateTime local)
    {
        var list = Report(0x5D);
        list[3] = 0x01;
        list[4] = ModeDefault;
        list[5] = 0x01;
        list[9] = 0x01;
        var mode = Report(0x51);
        mode[2] = ModeDefault;
        mode[3] = 0x01;
        return new[] { RyujinMonitorProtocol.EncodeClock(local), list, mode };
    }

    /// <summary>4096-byte bulk chunks with the final chunk zero-padded to 4096 bytes, matching the capture.</summary>
    public static IEnumerable<byte[]> Chunks(byte[] file)
    {
        for (int at = 0; at < file.Length; at += ChunkBytes)
        {
            var chunk = new byte[ChunkBytes];
            Array.Copy(file, at, chunk, 0, Math.Min(ChunkBytes, file.Length - at));
            yield return chunk;
        }
    }

    private static byte ClampBrightness(int percent) =>
        (byte)Math.Clamp(percent, RyujinMonitorProtocol.MinBrightness, RyujinMonitorProtocol.MaxBrightness);

    private static byte[] Report(byte header)
    {
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        report[0] = Id;
        report[1] = header;
        return report;
    }
}
