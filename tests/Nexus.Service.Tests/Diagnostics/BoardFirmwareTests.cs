using System.Text;
using System.Text.Json;
using Nexus.Service.Diagnostics;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Diagnostics;

public sealed class BoardFirmwareTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-test-" + Guid.NewGuid().ToString("N")[..8]);

    public BoardFirmwareTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] Smbios(params byte[][] structures)
    {
        var body = structures.SelectMany(s => s).Concat(new byte[] { 127, 4, 0, 0, 0, 0 }).ToArray();
        var table = new byte[8 + body.Length];
        BitConverter.GetBytes((uint)body.Length).CopyTo(table, 4);
        body.CopyTo(table, 8);
        return table;
    }

    private static byte[] Structure(byte type, byte[] fields, params string[] strings)
    {
        var bytes = new List<byte> { type, (byte)(4 + fields.Length), 0, 0 };
        bytes.AddRange(fields);
        foreach (var s in strings)
        {
            bytes.AddRange(Encoding.ASCII.GetBytes(s));
            bytes.Add(0);
        }
        bytes.Add(0);
        return bytes.ToArray();
    }

    // Type 0: vendor, version, start segment (2 bytes), release date, ROM size.
    private static byte[] Bios(string vendor, string version, string date) =>
        Structure(0, new byte[] { 1, 2, 0x00, 0xF0, 3, 0xFF }, vendor, version, date);

    [Fact]
    public void Smbios_GivesBoardAndBiosWithoutIdentifiers()
    {
        var table = Smbios(
            Bios("American Megatrends International, LLC.", "F31", "09/24/2024"),
            Structure(1, new byte[] { 1, 2, 0, 3 }, "SysVendor", "SysProduct", "SYS-SERIAL"),
            Structure(2, new byte[] { 1, 2, 3, 4, 5 }, "Gigabyte Technology Co., Ltd.", "B650M C V3-Y1", "x.x", "BOARD-SERIAL", "ASSET-TAG"));

        var firmware = BoardFirmware.FromSmbios(table);

        Assert.Equal(
            "board maker: Gigabyte Technology Co., Ltd. | board model: B650M C V3-Y1 | bios vendor: American Megatrends International, LLC. | bios version: F31 | bios date: 09/24/2024",
            firmware.Describe());
        var json = JsonSerializer.Serialize(new SupportInfo { Firmware = firmware }, AppJsonContext.Default.SupportInfo);
        Assert.Contains("\"biosVersion\": \"F31\"", json.Replace("\":\"", "\": \""));
        Assert.DoesNotContain("SERIAL", json);
        Assert.DoesNotContain("ASSET", json);
    }

    [Fact]
    public void MissingValues_AreNamedAsNotAvailable()
    {
        Assert.Equal(
            "board maker: not available | board model: not available | bios vendor: not available | bios version: not available | bios date: not available",
            BoardFirmware.FromSmbios(null).Describe());

        // A blank string and a structure too short to hold the date.
        var partial = BoardFirmware.FromSmbios(Smbios(Structure(0, new byte[] { 1, 2 }, " ", "F31")));
        Assert.Equal("not available", partial.BiosVendor);
        Assert.Equal("F31", partial.BiosVersion);
        Assert.Equal("not available", partial.BiosReleaseDate);

        // Text a board maker left unset.
        Assert.Equal("not available", BoardFirmware.FromDmi(_ => "To be filled by O.E.M.").BoardModel);
    }

    [Fact]
    public void Dmi_ReadsOnlyTheFiveWorldReadableFiles()
    {
        var asked = new List<string>();
        var firmware = BoardFirmware.FromDmi(file =>
        {
            asked.Add(file);
            return file == "bios_date" ? null : file + "-value";
        });

        Assert.Equal(new[] { "board_vendor", "board_name", "bios_vendor", "bios_version", "bios_date" }, asked);
        Assert.Equal("bios_version-value", firmware.BiosVersion);
        Assert.Equal("not available", firmware.BiosReleaseDate);
    }

    [Fact]
    public void VersionChange_IsReportedOnceAndOnlyAgainstAKnownVersion()
    {
        using var store = new Nexus.Service.Persistence.JsonConfigStore(Path.Combine(_dir, "settings.json"));
        var f31 = new BoardFirmware { BiosVersion = "F31" };
        var f33 = new BoardFirmware { BiosVersion = "F33" };
        var writes = 0;
        store.Load();
        store.OnChanged += () => writes++;

        Assert.Null(f31.RecordVersionChange(store));
        Assert.Null(f31.RecordVersionChange(store));
        Assert.Equal(1, writes);
        Assert.Null(new BoardFirmware().RecordVersionChange(store));
        Assert.Equal("bios version changed since it was last recorded: F31 -> F33", f33.RecordVersionChange(store));
        Assert.Null(f33.RecordVersionChange(store));
        Assert.Equal("F33", store.Load().LastBiosVersion);
        Assert.Equal(2, writes);
    }

    [Fact]
    public void ThisMachine_ReadsWithoutThrowing()
    {
        var firmware = BoardFirmware.Read();

        if (OperatingSystem.IsMacOS())
        {
            Assert.NotEqual("not available", firmware.BoardModel);
            Assert.Equal("not available", firmware.BiosReleaseDate);
        }
    }
}
