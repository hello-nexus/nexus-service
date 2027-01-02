using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Xunit;

namespace Nexus.Service.Tests.Profiles;

public sealed class PresetPackageTests : IDisposable
{
    private readonly string _tempDir;

    public PresetPackageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"nexus-preset-pkg-tests-{Guid.NewGuid():n}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Fact]
    public void Panel_RoundTrip_BundlesAndRestoresBackgroundMediaAcrossDevices()
    {
        var bgLib = new PanelBgLibrary(Path.Combine(_tempDir, "panel-bg"));
        var sourceDevice = "dev_source";
        var targetDevice = "dev_target";

        // Seed a GIF background asset and a slideshow PNG asset on the source device.
        var gifDir = bgLib.GetItemDir(sourceDevice, "bg_gif_1");
        Directory.CreateDirectory(gifDir);
        File.WriteAllText(Path.Combine(gifDir, "meta.json"), """{"id":"bg_gif_1","type":"animated","alpha":true,"mediaExt":".gif"}""");
        File.WriteAllBytes(Path.Combine(gifDir, "thumb.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(Path.Combine(gifDir, "media.gif"), Encoding.ASCII.GetBytes("GIF89a-fake-gif-bytes"));

        var pngDir = bgLib.GetItemDir(sourceDevice, "bg_png_2");
        Directory.CreateDirectory(pngDir);
        File.WriteAllText(Path.Combine(pngDir, "meta.json"), """{"id":"bg_png_2","type":"static","alpha":true,"mediaExt":".png"}""");
        File.WriteAllBytes(Path.Combine(pngDir, "thumb.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(Path.Combine(pngDir, "media.png"), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);

        var preset = new PanelPreset
        {
            Id = "p1",
            Name = "Anime Y70",
            AccentColor = "#ff00aa",
            BackgroundMode = "media",
            BackgroundMediaId = "bg_gif_1",
            BackgroundMediaType = "animated",
            BackgroundMediaAlpha = true,
            BackgroundMediaOrder = ["bg_gif_1", "bg_png_2"],
            Apps = [new PresetAppBinding { Id = "app1", Name = "Game", ProcessName = "game.exe" }],
        };

        var zipBytes = PresetPackage.WritePanel(preset, sourceDevice, PanelSurfaces.Y70, bgLib);
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Panel, PanelSurfaces.Y70);

        Assert.True(read.Ok, read.Error);
        Assert.Equal("Anime Y70", read.Manifest!.Name);
        Assert.Equal(PanelSurfaces.Y70, read.Manifest.DeviceType);
        Assert.Equal("#ff00aa", read.Manifest.Panel!.AccentColor);
        Assert.Equal("bg_gif_1", read.Manifest.Panel.BackgroundMediaId);
        Assert.Null(read.Manifest.Panel.Apps);
        Assert.Equal(2, read.PanelBgAssets.Count);

        var restored = read.Manifest.Panel;
        PresetPackage.RestorePanelBgAssets(bgLib, targetDevice, read.PanelBgAssets, restored);

        var gifId = restored.BackgroundMediaId!;
        var pngId = restored.BackgroundMediaOrder![1];
        Assert.NotEqual("bg_gif_1", gifId);
        Assert.NotEqual("bg_png_2", pngId);
        Assert.Equal(gifId, restored.BackgroundMediaOrder[0]);
        Assert.Equal(
            "GIF89a-fake-gif-bytes",
            File.ReadAllText(Path.Combine(bgLib.GetItemDir(targetDevice, gifId), "media.gif")));
        Assert.Equal(gifId, bgLib.GetItem(targetDevice, gifId)!.Id);
        Assert.True(File.Exists(Path.Combine(bgLib.GetItemDir(targetDevice, pngId), "media.png")));

        // A second import reuses the identical files.
        var again = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Panel, PanelSurfaces.Y70);
        PresetPackage.RestorePanelBgAssets(bgLib, targetDevice, again.PanelBgAssets, again.Manifest!.Panel!);
        Assert.Equal(gifId, again.Manifest.Panel!.BackgroundMediaId);
        Assert.Equal(2, Directory.GetDirectories(bgLib.GetDeviceDir(targetDevice)).Length);
    }

    [Fact]
    public void Panel_LegacyKrakenSurface_MatchesCanonicalLcdRound()
    {
        var preset = new PanelPreset { Id = "p1", Name = "Round Look", AccentColor = "#00ff88" };
        var zipBytes = PresetPackage.WritePanel(preset, "kraken", PanelSurfaces.LegacyKraken, null);

        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Panel, PanelSurfaces.LcdRound);
        Assert.True(read.Ok, read.Error);
        Assert.Equal(PanelSurfaces.LcdRound, read.Manifest!.DeviceType);
    }

    [Fact]
    public void Panel_DeviceTypeMismatch_Refused()
    {
        var preset = new PanelPreset { Id = "p1", Name = "Y70 Look" };
        var zipBytes = PresetPackage.WritePanel(preset, "y70", PanelSurfaces.Y70, null);

        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Panel, PanelSurfaces.LcdRound);
        Assert.False(read.Ok);
        Assert.Equal(PresetPackageError.DeviceMismatch, read.ErrorCode);
    }

    [Fact]
    public void Dashboard_RoundTrip_PreservesLayout()
    {
        var preset = new DashboardPreset
        {
            Id = "d1",
            Name = "Work Desk",
            Layout = new PanelLayoutDto { LayoutSchemaVersion = 2, Surface = PanelSurfaces.Desktop },
        };

        var zipBytes = PresetPackage.WriteDashboard(preset);
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Dashboard);

        Assert.True(read.Ok, read.Error);
        Assert.Equal("Work Desk", read.Manifest!.Name);
        Assert.NotNull(read.Manifest.Dashboard?.Layout);
        Assert.Equal(2, read.Manifest.Dashboard!.Layout!.LayoutSchemaVersion);
    }

    [Fact]
    public void Lighting_RoundTrip_BundlesAndRestoresEffectMedia()
    {
        var sourceLib = new MediaLibrary(Path.Combine(_tempDir, "media-src"));
        var targetLib = new MediaLibrary(Path.Combine(_tempDir, "media-dst"));

        var mediaDir = sourceLib.GetItemDir("clip_42");
        Directory.CreateDirectory(mediaDir);
        File.WriteAllText(Path.Combine(mediaDir, "meta.json"), """{"id":"clip_42","name":"Lava","width":16,"height":16,"frameCount":1,"fps":30}""");
        File.WriteAllBytes(Path.Combine(mediaDir, "thumb.jpg"), [0xFF, 0xD8, 0xFF]);
        File.WriteAllBytes(Path.Combine(mediaDir, "frames.bin"), new byte[16 * 16 * 3]);

        var preset = new LayoutPreset
        {
            Id = "l1",
            Name = "Lava RGB",
            Look = new LightingPresetLook { Sync = "media", LastMediaId = "clip_42", GlobalBrightness = 0.8f },
            Apps = [new PresetAppBinding { Id = "a", Name = "App", ProcessName = "app.exe" }],
        };

        var zipBytes = PresetPackage.WriteLighting(preset, sourceLib);
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Lighting);

        Assert.True(read.Ok, read.Error);
        Assert.Equal("Lava RGB", read.Manifest!.Name);
        Assert.Equal("clip_42", read.Manifest.Lighting!.Look!.LastMediaId);
        Assert.Null(read.Manifest.Lighting.Apps);
        Assert.Single(read.LightingMediaAssets);

        // A different item already holds the old id in the target library.
        var taken = targetLib.GetItemDir("clip_42");
        Directory.CreateDirectory(taken);
        File.WriteAllText(Path.Combine(taken, "meta.json"), """{"id":"clip_42","name":"Other"}""");
        File.WriteAllBytes(Path.Combine(taken, "frames.bin"), [9, 9, 9]);

        var restored = read.Manifest.Lighting;
        Assert.True(PresetPackage.RestoreLightingMediaAssets(targetLib, read.LightingMediaAssets, restored));
        var newId = restored.Look!.LastMediaId;
        Assert.NotEqual("clip_42", newId);
        Assert.Equal(16 * 16 * 3, new FileInfo(targetLib.GetFramesBinPath(newId)).Length);
        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(targetLib.GetFramesBinPath("clip_42")));

        var again = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Lighting);
        Assert.False(PresetPackage.RestoreLightingMediaAssets(targetLib, again.LightingMediaAssets, again.Manifest!.Lighting!));
        Assert.Equal(newId, again.Manifest.Lighting!.Look!.LastMediaId);
    }

    [Fact]
    public void Cooling_RoundTrip_BundlesTransitiveCurves()
    {
        var childCurve = new CurveDocument { Id = "c_cpu", Name = "CPU Graph", Type = "Graph" };
        var mixedCurve = new CurveDocument
        {
            Id = "c_mix",
            Name = "Max Mix",
            Type = "Mixed",
            Mixed = new MixedCurveData { CurveIds = ["c_cpu"], Fn = "max" },
        };
        var unusedCurve = new CurveDocument { Id = "c_unused", Name = "Unused", Type = "Flat" };

        var preset = new CoolingPreset
        {
            Id = "cool1",
            Name = "Quiet Gaming",
            Mode = "custom",
            GlobalSpeedModifier = 0.9,
            FanCurveAssignments = new Dictionary<string, string> { ["fan1"] = "c_mix" },
            ManualSpeeds = new Dictionary<string, int> { ["pump1"] = 75 },
        };

        var zipBytes = PresetPackage.WriteCooling(preset, [childCurve, mixedCurve, unusedCurve]);
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Cooling);

        Assert.True(read.Ok, read.Error);
        Assert.Equal("Quiet Gaming", read.Manifest!.Name);
        Assert.Equal(0.9, read.Manifest.Cooling!.GlobalSpeedModifier);
        Assert.Equal("c_mix", read.Manifest.Cooling.FanCurveAssignments["fan1"]);
        Assert.NotNull(read.Manifest.CoolingCurves);
        var ids = read.Manifest.CoolingCurves!.Select(c => c.Id).OrderBy(x => x).ToList();
        Assert.Equal(["c_cpu", "c_mix"], ids);
    }

    [Fact]
    public void SpeakerEq_RoundTrip_PreservesBands()
    {
        var preset = new LogitechEqPreset
        {
            Name = "Bass Boost",
            Bands = [4, 3, 2, 0, -1, 0, 1, 2, 3, 4],
        };

        var zipBytes = PresetPackage.WriteSpeakerEq(preset);
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.LogitechSpeaker);

        Assert.True(read.Ok, read.Error);
        Assert.Equal("Bass Boost", read.Manifest!.Name);
        Assert.Equal(preset.Bands, read.Manifest.SpeakerEq!.Bands);
    }

    [Fact]
    public void Read_WrongKind_Refused()
    {
        var zipBytes = PresetPackage.WriteDashboard(new DashboardPreset { Id = "d1", Name = "Desk" });
        var read = PresetPackage.Read(new MemoryStream(zipBytes), PresetPackageKind.Cooling);

        Assert.False(read.Ok);
        Assert.Equal(PresetPackageError.WrongType, read.ErrorCode);
    }

    [Fact]
    public void Read_UnsupportedVersion_Refused()
    {
        var zip = BuildZip(("preset.json", Encoding.UTF8.GetBytes("""{"format":99,"kind":"dashboard","name":"Future","dashboard":{"id":"1","name":"Future"}}""")));
        var read = PresetPackage.Read(new MemoryStream(zip), PresetPackageKind.Dashboard);

        Assert.False(read.Ok);
        Assert.Equal(PresetPackageError.UnsupportedVersion, read.ErrorCode);
    }

    [Fact]
    public void Read_MalformedAndCorruptArchives_Refused()
    {
        var corrupt = PresetPackage.Read(new MemoryStream([1, 2, 3, 4]), PresetPackageKind.Dashboard);
        Assert.False(corrupt.Ok);
        Assert.Equal(PresetPackageError.InvalidFile, corrupt.ErrorCode);

        var emptyZip = BuildZip();
        var missingManifest = PresetPackage.Read(new MemoryStream(emptyZip), PresetPackageKind.Dashboard);
        Assert.False(missingManifest.Ok);
        Assert.Equal(PresetPackageError.InvalidFile, missingManifest.ErrorCode);

        var badJson = BuildZip(("preset.json", Encoding.UTF8.GetBytes("{not json")));
        var invalidJson = PresetPackage.Read(new MemoryStream(badJson), PresetPackageKind.Dashboard);
        Assert.False(invalidJson.Ok);
        Assert.Equal(PresetPackageError.InvalidFile, invalidJson.ErrorCode);
    }

    [Fact]
    public void Read_AssetPathTraversal_Refused()
    {
        var validJson = Encoding.UTF8.GetBytes("""{"format":1,"kind":"panel","deviceType":"y70","name":"Evil","panel":{"id":"1","name":"Evil"}}""");
        var zip = BuildZip(
            ("preset.json", validJson),
            ("assets/panel-bg/../escape/meta.json", Encoding.UTF8.GetBytes("{}")));

        var read = PresetPackage.Read(new MemoryStream(zip), PresetPackageKind.Panel, PanelSurfaces.Y70);
        Assert.False(read.Ok);
        Assert.Equal(PresetPackageError.InvalidFile, read.ErrorCode);
    }

    [Fact]
    public void Read_NullCollectionFieldsInLightingAndCooling_CoalescedToEmpty()
    {
        var lightingZip = BuildZip(("preset.json", Encoding.UTF8.GetBytes(
            """{"format":1,"kind":"lighting","name":"NullMaps","lighting":{"id":"1","name":"NullMaps","layouts":null}}""")));
        var lightingRead = PresetPackage.Read(new MemoryStream(lightingZip), PresetPackageKind.Lighting);
        Assert.True(lightingRead.Ok, lightingRead.Error);
        Assert.NotNull(lightingRead.Manifest!.Lighting!.Layouts);

        var coolingZip = BuildZip(("preset.json", Encoding.UTF8.GetBytes(
            """{"format":1,"kind":"cooling","name":"NullMaps","cooling":{"id":"1","name":"NullMaps","fanCurveAssignments":null,"manualSpeeds":null,"fanOffsets":null}}""")));
        var coolingRead = PresetPackage.Read(new MemoryStream(coolingZip), PresetPackageKind.Cooling);
        Assert.True(coolingRead.Ok, coolingRead.Error);
        Assert.NotNull(coolingRead.Manifest!.Cooling!.FanCurveAssignments);
        Assert.NotNull(coolingRead.Manifest.Cooling.ManualSpeeds);
        Assert.NotNull(coolingRead.Manifest.Cooling.FanOffsets);
    }

    [Fact]
    public void DedupeName_RenamesOnCaseInsensitiveClashAndRespectsMaxLength()
    {
        Assert.Equal("Gaming", PresetPackage.DedupeName("Gaming", ["Work", "Chill"], maxLength: 20));
        Assert.Equal("gaming (2)", PresetPackage.DedupeName("gaming", ["Gaming"], maxLength: 20));
        Assert.Equal("Gaming (3)", PresetPackage.DedupeName("Gaming", ["Gaming", "Gaming (2)"], maxLength: 20));
        Assert.Equal("Imported", PresetPackage.DedupeName("   ", ["Gaming"], maxLength: 20));

        var longName = "VeryLongPresetName20";
        var deduped = PresetPackage.DedupeName(longName, [longName], maxLength: 20);
        Assert.True(deduped.Length <= 20);
        Assert.EndsWith(" (2)", deduped);
    }

    private static byte[] BuildZip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }
        }
        return ms.ToArray();
    }
}
