using System;
using System.IO;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Rendering;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Lian Li HydroShift II LCD-S (1CBE:A034) and LCD-C (1CBE:A021) over their USB link: the
/// Universal Screen's DES-encrypted 512-byte commands plus the AIO opcodes, from L-Connect
/// 3's lcd207 WinUsbH2S / WinUsbH2, which differ only in the pump table. Every command is
/// answered by a 512-byte reply whose first byte echoes it.
/// </summary>
public static class HydroShift2Protocol
{
    public const int VendorId = 0x1CBE;
    public const int ProductIdSquare = 0xA034;
    public const int ProductIdCircle = 0xA021;
    public const int Width = 480;
    public const int Height = 480;

    public const byte CommandGetVersion = 0x0A;
    public const byte CommandBrightness = 0x0E;
    public const byte CommandFrameRate = 0x0F;
    public const byte CommandSetClock = 0x33;
    public const byte CommandStopClock = 0x34;
    public const byte CommandPushJpeg = 0x65;
    public const byte CommandPushPng = 0x66;
    public const byte CommandStopPlay = 0x7B;
    public const byte CommandGetParams = 0xFA;
    public const byte CommandSyncPumpFan = 0xFB;
    public const byte CommandPushRgb = 0xFC;

    /// <summary>Byte 1 of every reply L-Connect gets, on every command type in the vendor capture: the vendor's acknowledgement.</summary>
    public const byte ReplyStatusOk = 0xC8;

    public const int RingLedCount = 24;

    /// <summary>LEDs L-Connect sends per radiator fan slot, after the ring's in the same upload.</summary>
    public const int FanLedCount = 24;

    /// <summary>
    /// LEDs in one upload: the ring alone while no fan is known, otherwise the ring and every fan
    /// slot, the width L-Connect sends, with slots that hold no fan left dark.
    /// </summary>
    public static int UploadLedCount(int highestSlot) => highestSlot < 0 ? RingLedCount : RingLedCount + (FanLedCount * FanSlots);

    /// <summary>Length of one ring clock tick, the unit of a ring animation's frame interval.</summary>
    public const double RingTickMs = 0.625;

    /// <summary>Frames of a still colour, as L-Connect sends every still.</summary>
    public const int StillFrames = 30;

    /// <summary>Per-frame interval of a still colour, in <see cref="RingTickMs"/> ticks, as L-Connect sends it.</summary>
    public const byte StillIntervalTicks = 100;
    public const int FanSlots = 3;
    public const int PumpMinRpm = 1600;
    public const int PumpMaxRpm = 3200;
    public const int PumpMaxRpmCircle = 2500;

    /// <summary>
    /// L-Connect's own pump/fan values. SyncPumpFan always sets both halves, so these fill
    /// the half Nexus is not driving, and go out once when Nexus lets go: the firmware held
    /// the last target it was sent after Nexus stopped resending (measured at full speed).
    /// </summary>
    public const int DefaultPumpRpm = 2080;
    public const byte DefaultFanByte = 80;

    /// <summary>Lowest pump duty that holds steady: at 0% the pump never settled, swinging between its minimum and maximum speed (measured).</summary>
    public const int PumpDutyFloor = 25;

    /// <summary>SetClock mode that syncs the clock without showing the firmware clock face.</summary>
    private const byte ClockSyncOnly = 2;

    /// <summary>SetClock mode L-Connect's Offline Mode toggle sends: the firmware shows the date and time while the PC is off.</summary>
    public const byte ClockOfflineOn = 1;

    /// <summary>SetClock mode that turns Offline Mode off.</summary>
    public const byte ClockOfflineOff = 0;

    /// <summary>Builds one command; <paramref name="timestampMs"/> must strictly increase within a session.</summary>
    public static byte[] EncodeCommand(byte command, ReadOnlySpan<byte> parameters, uint timestampMs) =>
        UniversalScreen88Protocol.EncodeCommand(command, parameters, timestampMs);

    /// <summary>Header carrying the payload length big-endian at params[0..4], then the payload, as one transfer.</summary>
    public static byte[] EncodeImage(byte command, ReadOnlySpan<byte> image, uint timestampMs)
    {
        Span<byte> length = stackalloc byte[4];
        WriteBigEndian(length, image.Length);
        var header = EncodeCommand(command, length, timestampMs);
        var packet = new byte[header.Length + image.Length];
        header.CopyTo(packet, 0);
        image.CopyTo(packet.AsSpan(header.Length));
        return packet;
    }

    public static byte[] EncodeSetClock(DateTime now, uint timestampMs, byte mode = ClockSyncOnly) => EncodeCommand(CommandSetClock, new byte[]
    {
        (byte)(now.Year >> 8), (byte)now.Year, (byte)now.Month, (byte)now.Day,
        (byte)now.Hour, (byte)now.Minute, (byte)now.Second, mode,
    }, timestampMs);

    /// <summary>The TinyUZ stream of an upload, shaped by <see cref="HydroShift2Switches.Current"/>.</summary>
    internal static byte[] Compress(ReadOnlySpan<byte> frames, out TinyUz.Stats stats) => Compress(frames, HydroShift2Switches.Current, out stats);

    internal static byte[] Compress(ReadOnlySpan<byte> frames, HydroShift2Switches switches, out TinyUz.Stats stats) =>
        switches.TuzLConnect
            ? TinyUz.Compress(frames, TinyUz.PlainLengthMaxDistance, true, out stats)
            : TinyUz.Compress(frames, TinyUz.DictSize, false, out stats);

    /// <summary>
    /// An animation the firmware loops: TinyUZ-compressed RGB for every LED of every frame, then
    /// frame count (u16 BE), per-frame interval in 0.625 ms ticks and LED count. The length rides
    /// params[4..8], not params[0..4]. One frame is the ring's LEDs, then each fan slot's in slot
    /// order: the ring and the fans are the same upload, never separate commands.
    /// </summary>
    public static byte[] EncodeRing(ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, uint timestampMs, int ledCount = RingLedCount) =>
        EncodeRing(frames, frameCount, intervalTicks, timestampMs, out int _, ledCount);

    /// <inheritdoc cref="EncodeRing(ReadOnlySpan{byte}, int, byte, uint, int)"/>
    /// <param name="compressedBytes">Length of the compressed colour data inside the payload.</param>
    public static byte[] EncodeRing(ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, uint timestampMs, out int compressedBytes, int ledCount = RingLedCount)
    {
        var packet = EncodeRing(frames, frameCount, intervalTicks, timestampMs, out RingUpload upload, HydroShift2Switches.Current, ledCount);
        compressedBytes = upload.Compressed.Length;
        return packet;
    }

    /// <summary>What an encoded upload carried, to match a bad one seen on the glass to its bytes in a log.</summary>
    /// <param name="Compressed">The TinyUZ stream, without the frame count, interval and LED count trailer.</param>
    /// <param name="Stats">What the stream declares and uses.</param>
    /// <param name="RawHash">Short hash of the uncompressed frames.</param>
    /// <param name="CompressedHash">Short hash of <paramref name="Compressed"/>.</param>
    internal readonly record struct RingUpload(byte[] Compressed, TinyUz.Stats Stats, string RawHash, string CompressedHash);

    private static string ShortHash(ReadOnlySpan<byte> data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))[..8];

    /// <inheritdoc cref="EncodeRing(ReadOnlySpan{byte}, int, byte, uint, int)"/>
    internal static byte[] EncodeRing(ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, uint timestampMs, out RingUpload upload, int ledCount = RingLedCount) =>
        EncodeRing(frames, frameCount, intervalTicks, timestampMs, out upload, HydroShift2Switches.Current, ledCount);

    /// <inheritdoc cref="EncodeRing(ReadOnlySpan{byte}, int, byte, uint, int)"/>
    /// <param name="switches">The switches this upload is shaped by, so a caller can log the same value it encoded with.</param>
    internal static byte[] EncodeRing(ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, uint timestampMs, out RingUpload upload, HydroShift2Switches switches, int ledCount = RingLedCount)
    {
        if (frameCount < 1 || frameCount > ushort.MaxValue || (ledCount != RingLedCount && ledCount != UploadLedCount(FanSlots - 1))
            || frames.Length != frameCount * ledCount * 3)
        {
            throw new ArgumentException($"expected {ledCount * 3} bytes per frame", nameof(frames));
        }
        var compressed = Compress(frames, switches, out var stats);
        upload = new RingUpload(compressed, stats, ShortHash(frames), ShortHash(compressed));
        var payload = new byte[compressed.Length + 4];
        compressed.CopyTo(payload, 0);
        payload[compressed.Length] = (byte)(frameCount >> 8);
        payload[compressed.Length + 1] = (byte)frameCount;
        payload[compressed.Length + 2] = Math.Max((byte)1, intervalTicks);
        payload[compressed.Length + 3] = (byte)ledCount;

        Span<byte> parameters = stackalloc byte[8];
        WriteBigEndian(parameters[4..], payload.Length);
        var header = EncodeCommand(CommandPushRgb, parameters, timestampMs);
        var packet = new byte[header.Length + payload.Length];
        header.CopyTo(packet, 0);
        payload.CopyTo(packet.AsSpan(header.Length));
        return packet;
    }

    /// <summary>
    /// Pump target and raw fan bytes (0-255). Layout FF 0F A2 00, pump timer u16 BE, three
    /// fan bytes, then CRC-16/CCITT of the first 12 bytes at [12..13].
    /// </summary>
    public static byte[] EncodeSyncPumpFan(int pumpRpm, ReadOnlySpan<byte> fans, uint timestampMs, bool round = false)
    {
        var block = new byte[16];
        block[0] = 0xFF;
        block[1] = 0x0F;
        block[2] = 0xA2;
        var timer = PumpTimer(pumpRpm, round);
        block[4] = (byte)(timer >> 8);
        block[5] = (byte)timer;
        for (int i = 0; i < FanSlots && i < fans.Length; i++)
        {
            block[6 + i] = fans[i];
        }
        var crc = Crc16Ccitt(block.AsSpan(0, 12));
        block[12] = (byte)(crc >> 8);
        block[13] = (byte)crc;
        return EncodeCommand(CommandSyncPumpFan, block, timestampMs);
    }

    /// <summary>The wireless records' dev_types for the square and round heads, whose pump timer tables the USB link shares.</summary>
    private const byte SquareHeadDevType = 11;
    private const byte CircleHeadDevType = 10;

    /// <summary>The pump's speed register for a target rpm.</summary>
    public static int PumpTimer(int rpm, bool round = false) =>
        Slv3Protocol.HydroShiftPumpTimer(rpm, round ? CircleHeadDevType : SquareHeadDevType);

    public static int PumpMaxRpmFor(bool round) => round ? PumpMaxRpmCircle : PumpMaxRpm;

    /// <summary>Pump duty percent mapped linearly onto the pump's rpm range.</summary>
    public static int PumpRpmForDuty(int dutyPercent, bool round = false) =>
        PumpMinRpm + ((PumpMaxRpmFor(round) - PumpMinRpm) * Math.Clamp(dutyPercent, 0, 100) / 100);

    private const int DrainTimeoutMs = 30;
    private const int DrainMaxReads = 16;

    /// <summary>
    /// Discards replies a previous session left queued on the IN pipe (Disconnect never reads
    /// StopPlay's reply), so a new session starts on an empty pipe. Never throws.
    /// </summary>
    public static void DrainStaleReplies(IBulkUsbPipe pipe, Span<byte> scratch)
    {
        try
        {
            for (int i = 0; i < DrainMaxReads; i++)
            {
                if (pipe.Read(scratch, DrainTimeoutMs) <= 0)
                {
                    return;
                }
            }
        }
        catch (Exception)
        {
            // A drain must never fail the open.
        }
    }

    /// <summary>Firmware string from a GetVersion reply (ASCII at [8..40]), or null.</summary>
    public static string? DecodeVersion(ReadOnlySpan<byte> reply) => UniversalScreen88Protocol.DecodeVersion(reply);

    /// <summary>
    /// GetParams reply: coolant °C at [13], fan rpm u16 BE at [14], [16], [18], pump rpm
    /// at [20], radio MAC at [22..28].
    /// </summary>
    public static HydroShift2Params? DecodeParams(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 28 || reply[0] != CommandGetParams)
        {
            return null;
        }
        return new HydroShift2Params(
            CoolantC: reply[13],
            FanRpm: new[] { ReadBigEndian16(reply, 14), ReadBigEndian16(reply, 16), ReadBigEndian16(reply, 18) },
            PumpRpm: ReadBigEndian16(reply, 20),
            Mac: Convert.ToHexString(reply.Slice(22, 6)));
    }

    /// <summary>CRC-16/CCITT: poly 0x1021, init 0, no reflection, no final XOR.</summary>
    public static ushort Crc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        return crc;
    }

    /// <summary>
    /// A fully transparent panel-sized PNG. Pushed once at connect, it replaces the overlay
    /// layer where the firmware draws its own coolant and pump readout over every JPEG.
    /// </summary>
    public static byte[] EmptyOverlayPng()
    {
        using var image = RenderKit.NewImage(Width, Height);
        return RenderKit.EncodePng(image);
    }

    private static void WriteBigEndian(Span<byte> target, int value)
    {
        target[0] = (byte)(value >> 24);
        target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8);
        target[3] = (byte)value;
    }

    private static int ReadBigEndian16(ReadOnlySpan<byte> data, int offset) => (data[offset] << 8) | data[offset + 1];
}

/// <summary>One GetParams reading. Fan rpm is per slot; 0 means nothing is plugged into it.</summary>
public sealed record HydroShift2Params(int CoolantC, int[] FanRpm, int PumpRpm, string Mac);
