using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Wire framing for the ASUS ROG STRIX LC III LCD (0B05:1B4F) over HID report 0xEC and WinUSB bulk pipe 0x02,
/// decoded from an Armoury Crate image-upload capture. Shared commands (disk refresh/read, file begin/end,
/// size declaration, firmware query, display status read, async EE events) reuse <see cref="RyujinWhiteProtocol"/>.
/// </summary>
internal static class StrixLc3Protocol
{
    private const byte Id = RyujinCoolingProtocol.ReportId;

    public const int Width = 480;
    public const int Height = 480;
    public const byte BulkWritePipe = 0x02;
    public const byte BulkReadPipe = 0x82;
    public const int ChunkBytes = 4096;
    public const int MaxFileBytes = 0xFFFFFF;

    public const byte ModeHeaderByte = 0x31;
    public const byte ModePlayImage = 0x11;
    public const byte ModeDefault = 0x14;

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

    /// <summary>Selects the stored custom-image file (<c>EC 72 01 01</c>).</summary>
    public static byte[] EncodeSelectFile()
    {
        var report = Report(0x72);
        report[2] = 0x01;
        report[3] = 0x01;
        return report;
    }

    /// <summary>Activates the stored custom JPEG image: clock, display list (<c>EC 5D ... 11 01 ... 05</c>), and commit (<c>EC 51 11 01</c>).</summary>
    public static byte[][] EncodePlayImage(DateTime local)
    {
        var list = Report(0x5D);
        list[2] = 0x00;
        list[3] = 0x01;
        list[4] = ModePlayImage;
        list[5] = 0x01;
        list[9] = 0x05;
        var mode = Report(0x51);
        mode[2] = ModePlayImage;
        mode[3] = 0x01;
        return new[] { RyujinMonitorProtocol.EncodeClock(local), list, mode };
    }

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

    private static byte[] Report(byte header)
    {
        var report = new byte[RyujinCoolingProtocol.ReportLength];
        report[0] = Id;
        report[1] = header;
        return report;
    }
}
