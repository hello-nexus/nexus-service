using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>One DPI stage: the DPI and the color of the DPI indicator dots while the stage is active.</summary>
public readonly record struct DpiStage(int Dpi, byte R, byte G, byte B)
{
    public string ColorHex => $"#{R:x2}{G:x2}{B:x2}";

    /// <summary>Parses <c>#rrggbb</c>, case-insensitive.</summary>
    public static bool TryParseColor(string? text, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (text is not { Length: 7 } || text[0] != '#')
        {
            return false;
        }
        return byte.TryParse(text.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out r)
            && byte.TryParse(text.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out g)
            && byte.TryParse(text.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out b);
    }
}

/// <summary>Host DPI state of one mouse as the daemon reports it.</summary>
/// <param name="Needed">The mouse reports no stages of its own, so the host keeps them.</param>
/// <param name="Active">Nexus stages are set and the daemon is stepping them.</param>
public sealed record OpenRgbDpiInfo(bool Needed, bool Active, int MaxStages, int MinDpi, int MaxDpi, int StepDpi, int CurrentStage,
    IReadOnlyList<DpiStage> HostStages, IReadOnlyList<DpiStage> Defaults, IReadOnlyList<DpiStage> OwnStages);

public enum OpenRgbDpiOutcome
{
    Ok,
    /// <summary>The daemon ACKed the packet as unsupported: an upstream build, or a controller without host DPI.</summary>
    Unsupported,
    /// <summary>The daemon rejected the stage list (count or DPI outside the mouse's limits, or a mouse with stages of its own).</summary>
    InvalidData,
    /// <summary>The daemon does not know this controller id.</summary>
    UnknownController,
    /// <summary>No answer, a refusal other than the above, or an unreadable reply.</summary>
    Failed,
}

public readonly record struct OpenRgbDpiInfoResult(OpenRgbDpiOutcome Outcome, OpenRgbDpiInfo? Info);

/// <summary>The Nexus DPI packets of the bundled OpenRGB daemon, addressed by controller address.</summary>
public interface IOpenRgbDpiTransport
{
    /// <summary>Changes whenever a new daemon connection comes up; stages pushed to the old daemon are gone.</summary>
    int ConnectionGeneration { get; }

    Task<OpenRgbDpiInfoResult> GetDpiInfoAsync(int address, CancellationToken ct = default);

    /// <summary>Replaces the host stages; an empty list clears them.</summary>
    Task<OpenRgbDpiOutcome> SetDpiStagesAsync(int address, IReadOnlyList<DpiStage> stages, CancellationToken ct = default);
}

/// <summary>Stands in when the RGB controller has no DPI packets.</summary>
public sealed class NoOpenRgbDpiTransport : IOpenRgbDpiTransport
{
    public int ConnectionGeneration => 0;

    public Task<OpenRgbDpiInfoResult> GetDpiInfoAsync(int address, CancellationToken ct = default) =>
        Task.FromResult(new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Unsupported, null));

    public Task<OpenRgbDpiOutcome> SetDpiStagesAsync(int address, IReadOnlyList<DpiStage> stages, CancellationToken ct = default) =>
        Task.FromResult(OpenRgbDpiOutcome.Unsupported);
}

/// <summary>
/// Bodies of the Nexus DPI packets, little endian. The daemon side lives in the headless OpenRGB fork
/// (<c>CorsairPeripheralV2Dpi.h</c>); change both together.
/// SET_STAGES: u8 version (1), u8 count, count x { u32 dpi, u8 r, u8 g, u8 b, u8 0 }.
/// GET_INFO reply: u8 version, u8 flags (bit 0 needed, bit 1 active), u8 max stages, u8 host stage count,
/// u32 min, u32 max, u32 step, i32 current stage, u8 own count, u8 default count, u16 0, then the host,
/// default and own entries of 8 bytes each in that order.
/// </summary>
public static class NexusDpiProtocol
{
    public const byte Version = 1;
    public const int EntrySize = 8;
    public const int InfoHeaderSize = 24;

    public static byte[] BuildSetStagesBody(IReadOnlyList<DpiStage> stages)
    {
        var body = new byte[2 + stages.Count * EntrySize];
        body[0] = Version;
        body[1] = (byte)stages.Count;
        for (var i = 0; i < stages.Count; i++)
        {
            var at = 2 + i * EntrySize;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(at, 4), (uint)stages[i].Dpi);
            body[at + 4] = stages[i].R;
            body[at + 5] = stages[i].G;
            body[at + 6] = stages[i].B;
        }
        return body;
    }

    public static bool TryParseInfo(ReadOnlySpan<byte> body, out OpenRgbDpiInfo info)
    {
        info = null!;
        if (body.Length < InfoHeaderSize || body[0] != Version)
        {
            return false;
        }
        int hostCount = body[3], ownCount = body[20], defaultCount = body[21];
        if (body.Length != InfoHeaderSize + (hostCount + defaultCount + ownCount) * EntrySize)
        {
            return false;
        }
        var at = InfoHeaderSize;
        var host = ReadEntries(body, ref at, hostCount);
        var defaults = ReadEntries(body, ref at, defaultCount);
        var own = ReadEntries(body, ref at, ownCount);
        info = new OpenRgbDpiInfo(
            Needed: (body[1] & 0x01) != 0,
            Active: (body[1] & 0x02) != 0,
            MaxStages: body[2],
            MinDpi: (int)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4)),
            MaxDpi: (int)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8, 4)),
            StepDpi: (int)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(12, 4)),
            CurrentStage: BinaryPrimitives.ReadInt32LittleEndian(body.Slice(16, 4)),
            host, defaults, own);
        return true;
    }

    private static DpiStage[] ReadEntries(ReadOnlySpan<byte> body, ref int at, int count)
    {
        var list = new DpiStage[count];
        for (var i = 0; i < count; i++, at += EntrySize)
        {
            list[i] = new DpiStage((int)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4)), body[at + 4], body[at + 5], body[at + 6]);
        }
        return list;
    }
}
