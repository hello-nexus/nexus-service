using System;
using Nexus.Service.Diagnostics.Memory;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Mac;
using Nexus.Service.Sensors;

namespace Nexus.Service.Diagnostics;

/// <summary>Motherboard and BIOS identity for the support bundle, as the firmware reports it. Serial numbers, asset tags and UUIDs are never read.</summary>
public sealed class BoardFirmware
{
    internal const string NotAvailable = "not available";

    public string BoardMaker { get; set; } = NotAvailable;
    public string BoardModel { get; set; } = NotAvailable;
    public string BiosVendor { get; set; } = NotAvailable;
    public string BiosVersion { get; set; } = NotAvailable;
    public string BiosReleaseDate { get; set; } = NotAvailable;

    /// <summary>Reads memory the OS already holds: the SMBIOS table on Windows, the world-readable DMI files on Linux, sysctl and the device tree on macOS. None of them needs admin rights.</summary>
    public static BoardFirmware Read()
    {
        if (OperatingSystem.IsWindows())
        {
            return FromSmbios(MemoryInfoProvider.ReadRawTable());
        }
        if (OperatingSystem.IsLinux())
        {
            return FromDmi(SystemSpecsCollector.ReadDmi);
        }
        // Apple publishes no release date for its system firmware.
        return OperatingSystem.IsMacOS()
            ? Create("Apple", MacBoardFirmware.ModelIdentifier(), "Apple", MacBoardFirmware.SystemFirmwareVersion(), null)
            : new BoardFirmware();
    }

    internal static BoardFirmware FromSmbios(byte[]? rawTable)
    {
        var board = SmbiosParser.ParseBaseboard(rawTable);
        var bios = SmbiosParser.ParseBios(rawTable);
        return Create(board?.Manufacturer, board?.Product, bios?.Vendor, bios?.Version, bios?.ReleaseDate);
    }

    internal static BoardFirmware FromDmi(Func<string, string?> read) =>
        Create(read("board_vendor"), read("board_name"), read("bios_vendor"), read("bios_version"), read("bios_date"));

    private static BoardFirmware Create(string? maker, string? model, string? vendor, string? version, string? date) => new()
    {
        BoardMaker = OrNotAvailable(maker),
        BoardModel = OrNotAvailable(model),
        BiosVendor = OrNotAvailable(vendor),
        BiosVersion = OrNotAvailable(version),
        BiosReleaseDate = OrNotAvailable(date),
    };

    private static string OrNotAvailable(string? value) => string.IsNullOrWhiteSpace(value) ? NotAvailable : value.Trim();

    internal string Describe() =>
        $"board maker: {BoardMaker} | board model: {BoardModel} | bios vendor: {BiosVendor} | bios version: {BiosVersion} | bios date: {BiosReleaseDate}";

    /// <summary>Stores the BIOS version and returns the log line when it differs from the last start; null on the first start, when it is the same, or when it cannot be read.</summary>
    internal string? RecordVersionChange(IConfigStore store)
    {
        if (BiosVersion == NotAvailable)
        {
            return null;
        }
        string? previous = null;
        var changed = store.TryUpdate(s =>
        {
            previous = s.LastBiosVersion;
            if (previous == BiosVersion)
            {
                return false;
            }
            s.LastBiosVersion = BiosVersion;
            return true;
        });
        return changed && previous is not null ? $"bios version changed since the last start: {previous} -> {BiosVersion}" : null;
    }
}
