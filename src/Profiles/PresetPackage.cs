using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Deck;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Profiles;

public static class PresetPackageKind
{
    public const string Panel = "panel";
    public const string Dashboard = "dashboard";
    public const string Lighting = "lighting";
    public const string Cooling = "cooling";
    public const string LogitechSpeaker = "logitech-speaker";
}

public static class PresetPackageError
{
    public const string InvalidFile = "preset_invalid_file";
    public const string UnsupportedVersion = "preset_unsupported_version";
    public const string WrongType = "preset_wrong_type";
    public const string DeviceMismatch = "preset_device_mismatch";
    public const string CapReached = "preset_cap_reached";
}

/// <summary>
/// <c>preset.json</c> inside a <c>.nexus-preset</c> ZIP archive.
/// Reuses the exact persistence models from <see cref="PersistenceJsonContext"/>
/// that whole-profile export/import serializes, so there is only one preset
/// serialization format across Nexus.
/// </summary>
public sealed class PresetPackageManifest
{
    public int Format { get; set; } = PresetPackage.CurrentFormat;
    public string Kind { get; set; } = "";
    /// <summary>Canonical <see cref="PanelSurfaces"/> value for panel presets (e.g. y70, q60, lcd-round).</summary>
    public string? DeviceType { get; set; }
    public string Name { get; set; } = "";

    public PanelPreset? Panel { get; set; }
    public DashboardPreset? Dashboard { get; set; }
    public LayoutPreset? Lighting { get; set; }
    public CoolingPreset? Cooling { get; set; }
    public List<CurveDocument>? CoolingCurves { get; set; }
    public LogitechEqPreset? SpeakerEq { get; set; }

    /// <summary>Deck presets shown by the layout's deck widgets; panel and dashboard kinds only.</summary>
    public List<DeckPreset>? DeckPresets { get; set; }
    public List<PresetPackageDeckBinding>? DeckBindings { get; set; }
    /// <summary>Every bundled file, keyed by the id the preset references it by.</summary>
    public List<PresetPackageAsset>? Assets { get; set; }
}

/// <summary>Which of <see cref="PresetPackageManifest.DeckPresets"/> one deck widget shows.</summary>
public sealed class PresetPackageDeckBinding
{
    public string WidgetId { get; set; } = "";
    public string PresetId { get; set; } = "";
    public string Mode { get; set; } = "custom";
    public bool? ShowPageNumbers { get; set; }
}

public sealed class PresetPackageAsset
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "";
}

public sealed class PresetPackageReadResult
{
    public bool Ok => ErrorCode is null;
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public PresetPackageManifest? Manifest { get; init; }

    /// <summary>assetId -> (fileName -> bytes) for panel background media bundled in the archive.</summary>
    public IReadOnlyDictionary<string, Dictionary<string, byte[]>> PanelBgAssets { get; init; } =
        new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

    /// <summary>mediaId -> (fileName -> bytes) for lighting effect media bundled in the archive.</summary>
    public IReadOnlyDictionary<string, Dictionary<string, byte[]>> LightingMediaAssets { get; init; } =
        new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

    /// <summary>Deck key and page icon images, keyed by their content hash id.</summary>
    public IReadOnlyDictionary<string, (byte[] Bytes, string Ext)> DeckImages { get; init; } =
        new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);

    public static PresetPackageReadResult Fail(string code, string error) => new()
    {
        ErrorCode = code,
        Error = error,
    };
}

/// <summary>
/// Unified reader/writer for <c>.nexus-preset</c> ZIP archives (panel, dashboard,
/// lighting, cooling, Logitech speaker EQ). Follows the same bounded-read ZIP
/// pattern as <see cref="ProfileArchivePackage"/> and <see cref="Deck.DeckPresetPackage"/>.
/// </summary>
public static class PresetPackage
{
    public const int CurrentFormat = 1;
    public const long MaxPackageBytes = 64 * 1024 * 1024;
    public const long MaxAssetBytes = PackageAssets.MaxAssetBytes;
    public const int MaxEntries = 512;

    private const string PresetJsonName = "preset.json";
    // Room left under MaxPackageBytes for the manifest's asset list.
    private const long AssetListReserveBytes = 128 * 1024;

    /// <summary>
    /// Deduplicates <paramref name="baseName"/> against <paramref name="existingNames"/>
    /// (trimmed, case-insensitive) by appending " (2)", " (3)", etc., clamping the base
    /// when needed to stay within <paramref name="maxLength"/>. Never returns blank.
    /// </summary>
    public static string DedupeName(
        string? baseName,
        IEnumerable<string> existingNames,
        string fallback = "Imported",
        int maxLength = 40)
    {
        var taken = new HashSet<string>(
            existingNames.Select(n => (n ?? "").Trim()),
            StringComparer.OrdinalIgnoreCase);

        var trimmed = (baseName ?? "").Trim();
        if (trimmed.Length == 0)
        {
            trimmed = fallback;
        }
        if (trimmed.Length > maxLength)
        {
            trimmed = trimmed[..maxLength].TrimEnd();
            if (trimmed.Length == 0)
            {
                trimmed = fallback;
            }
        }
        if (!taken.Contains(trimmed))
        {
            return trimmed;
        }

        for (var n = 2; n < 10_000; n++)
        {
            var suffix = $" ({n})";
            var maxBase = Math.Max(1, maxLength - suffix.Length);
            var stem = trimmed.Length > maxBase ? trimmed[..maxBase].TrimEnd() : trimmed;
            if (stem.Length == 0)
            {
                stem = fallback[..Math.Min(fallback.Length, maxBase)];
            }
            var candidate = stem + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return Guid.NewGuid().ToString("n")[..Math.Min(8, maxLength)];
    }

    public static string SafeExportFileName(string? name, string fallback = "preset")
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? "").Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary>Reads a preset package upload up to <see cref="MaxPackageBytes"/>; returns null when the body exceeds the limit.</summary>
    public static async System.Threading.Tasks.Task<MemoryStream?> ReadRequestBodyAsync(Microsoft.AspNetCore.Http.HttpContext ctx)
    {
        var bodySize = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (bodySize is { IsReadOnly: false })
        {
            bodySize.MaxRequestBodySize = MaxPackageBytes;
        }
        var ms = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                total += read;
                if (total > MaxPackageBytes)
                {
                    ms.Dispose();
                    return null;
                }
                ms.Write(buffer, 0, read);
            }
            ms.Position = 0;
            return ms;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ms.Dispose();
            return null;
        }
    }

    public static byte[] WritePanel(
        PanelPreset preset,
        string deviceId,
        string? surface,
        PanelBgLibrary? bgLibrary,
        StreamDeckSettings? decks = null,
        DeckImageStore? images = null)
    {
        var canonicalSurface = PanelSurfaces.Canonical(surface) ?? "";
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.PanelPreset);
        copy.Apps = null;

        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.Panel,
            DeviceType = canonicalSurface,
            Name = copy.Name,
            Panel = copy,
        };
        var layouts = new[] { copy.Layout, copy.PortraitLayout };
        PresetDeckBundle.Collect(manifest, decks, layouts);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var assets = Assets(zip, manifest);

            if (bgLibrary is not null && PanelBgLibrary.IsValidId(deviceId))
            {
                foreach (var assetId in PackageAssets.PanelBgIds(copy))
                {
                    assets.TryAddItem(PackageAssetKind.PanelBg, assetId, bgLibrary.GetItemDir(deviceId, assetId), PackageAssets.IsAllowedPanelBgFileName);
                }
            }

            WriteDeckImages(assets, manifest, layouts, images);
            WriteManifest(zip, manifest);
        }
        return ms.ToArray();
    }

    public static byte[] WriteDashboard(DashboardPreset preset, StreamDeckSettings? decks = null, DeckImageStore? images = null)
    {
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.DashboardPreset);
        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.Dashboard,
            Name = copy.Name,
            Dashboard = copy,
        };
        var layouts = new[] { copy.Layout };
        PresetDeckBundle.Collect(manifest, decks, layouts);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteDeckImages(Assets(zip, manifest), manifest, layouts, images);
            WriteManifest(zip, manifest);
        }
        return ms.ToArray();
    }

    public static byte[] WriteLighting(LayoutPreset preset, MediaLibrary? mediaLibrary)
    {
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.LayoutPreset);
        copy.Apps = null;

        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.Lighting,
            Name = copy.Name,
            Lighting = copy,
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mediaId = copy.Look?.LastMediaId;
            if (mediaLibrary is not null && !string.IsNullOrWhiteSpace(mediaId) && MediaLibrary.IsValidId(mediaId))
            {
                Assets(zip, manifest).TryAddItem(PackageAssetKind.LightingMedia, mediaId, mediaLibrary.GetItemDir(mediaId), PackageAssets.AllowedLightingMediaFiles.Contains);
            }
            WriteManifest(zip, manifest);
        }
        return ms.ToArray();
    }

    private static void WriteDeckImages(
        PackageAssetWriter assets,
        PresetPackageManifest manifest,
        IReadOnlyList<PanelLayoutDto?> layouts,
        DeckImageStore? images)
    {
        if (images is null)
        {
            return;
        }
        foreach (var id in PresetDeckBundle.ImageIds(manifest, layouts))
        {
            assets.TryAddDeckImage(id, images);
        }
    }

    private static PackageAssetWriter Assets(ZipArchive zip, PresetPackageManifest manifest) => new(
        zip,
        MaxPackageBytes - AssetListReserveBytes
            - JsonSerializer.SerializeToUtf8Bytes(manifest, PersistenceJsonContext.Default.PresetPackageManifest).Length,
        MaxEntries - 1,
        "preset",
        (id, path) => (manifest.Assets ??= new()).Add(new PresetPackageAsset { Id = id, Path = path, ContentType = ContentTypeFor(path) }));

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".json" => "application/json",
        _ => "application/octet-stream",
    };

    public static byte[] WriteCooling(CoolingPreset preset, IReadOnlyList<CurveDocument> allCurves)
    {
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.CoolingPreset);
        var referencedCurves = CollectReferencedCurves(copy, allCurves);

        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.Cooling,
            Name = copy.Name,
            Cooling = copy,
            CoolingCurves = referencedCurves.Count > 0 ? referencedCurves : null,
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteManifest(zip, manifest);
        }
        return ms.ToArray();
    }

    public static byte[] WriteSpeakerEq(LogitechEqPreset preset)
    {
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.LogitechEqPreset);
        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.LogitechSpeaker,
            Name = copy.Name,
            SpeakerEq = copy,
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteManifest(zip, manifest);
        }
        return ms.ToArray();
    }

    public static PresetPackageReadResult Read(Stream zipStream, string expectedKind, string? expectedDeviceType = null)
    {
        try
        {
            return ReadCore(zipStream, expectedKind, expectedDeviceType);
        }
        catch (InvalidDataException)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "not a valid preset archive");
        }
        catch (NotSupportedException)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "not a valid preset archive");
        }
    }

    private static PresetPackageReadResult ReadCore(Stream zipStream, string expectedKind, string? expectedDeviceType)
    {
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxEntries)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "archive has too many entries");
        }

        long totalBytesRead = 0;

        var presetEntry = zip.GetEntry(PresetJsonName);
        if (presetEntry is null)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "archive is missing preset.json");
        }

        byte[] presetBytes;
        using (var s = presetEntry.Open())
        {
            presetBytes = PackageAssets.ReadBounded(s, MaxPackageBytes - totalBytesRead);
            totalBytesRead += presetBytes.Length;
        }

        PresetPackageManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(presetBytes, PersistenceJsonContext.Default.PresetPackageManifest);
        }
        catch (JsonException)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is not valid JSON");
        }

        if (manifest is null)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is not valid JSON");
        }

        if (manifest.Format != CurrentFormat)
        {
            return PresetPackageReadResult.Fail(PresetPackageError.UnsupportedVersion, $"unsupported preset format version {manifest.Format}");
        }

        if (!string.Equals(manifest.Kind, expectedKind, StringComparison.Ordinal))
        {
            return PresetPackageReadResult.Fail(PresetPackageError.WrongType, $"expected {expectedKind} preset, got '{manifest.Kind}'");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing name");
        }

        switch (expectedKind)
        {
            case PresetPackageKind.Panel:
                if (manifest.Panel is null)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing panel data");
                }
                var actualSurface = PanelSurfaces.Canonical(manifest.DeviceType);
                var targetSurface = PanelSurfaces.Canonical(expectedDeviceType);
                if (string.IsNullOrWhiteSpace(actualSurface)
                    || (!string.IsNullOrWhiteSpace(targetSurface) && !string.Equals(actualSurface, targetSurface, StringComparison.Ordinal)))
                {
                    return PresetPackageReadResult.Fail(
                        PresetPackageError.DeviceMismatch,
                        $"preset deviceType '{manifest.DeviceType}' does not match target '{expectedDeviceType}'");
                }
                break;

            case PresetPackageKind.Dashboard:
                if (manifest.Dashboard is null)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing dashboard data");
                }
                break;

            case PresetPackageKind.Lighting:
                if (manifest.Lighting is null)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing lighting data");
                }
                manifest.Lighting.Layouts ??= new();
                break;

            case PresetPackageKind.Cooling:
                if (manifest.Cooling is null)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing cooling data");
                }
                manifest.Cooling.FanCurveAssignments ??= new();
                manifest.Cooling.ManualSpeeds ??= new();
                manifest.Cooling.FanOffsets ??= new();
                break;

            case PresetPackageKind.LogitechSpeaker:
                if (manifest.SpeakerEq is null || manifest.SpeakerEq.Bands is null || manifest.SpeakerEq.Bands.Count == 0
                    || manifest.SpeakerEq.Bands.Any(b => !float.IsFinite(b)))
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, "preset.json is missing valid speaker EQ data");
                }
                break;

            default:
                return PresetPackageReadResult.Fail(PresetPackageError.WrongType, $"unsupported preset kind '{expectedKind}'");
        }

        var panelBgAssets = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        var lightingMediaAssets = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

        var deckImages = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);

        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == PresetJsonName || entry.FullName.EndsWith('/'))
            {
                continue;
            }
            if (!PackageAssets.TryParsePath(entry.FullName, includeLcd: false, out var path, out var pathError))
            {
                if (pathError is not null)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, pathError);
                }
                continue;
            }
            var bytes = PackageAssets.ReadAsset(entry, path, MaxPackageBytes - totalBytesRead);
            if (bytes is null)
            {
                return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, $"invalid deck image asset {entry.FullName}");
            }
            totalBytesRead += bytes.Length;

            if (path.Kind == PackageAssetKind.DeckImage)
            {
                deckImages[path.Id] = (bytes, Path.GetExtension(path.FileName));
                continue;
            }
            var target = path.Kind == PackageAssetKind.PanelBg ? panelBgAssets : lightingMediaAssets;
            if (!target.TryGetValue(path.Id, out var files))
            {
                files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                target[path.Id] = files;
            }
            files[path.FileName] = bytes;
        }

        return new PresetPackageReadResult
        {
            Manifest = manifest,
            PanelBgAssets = panelBgAssets,
            LightingMediaAssets = lightingMediaAssets,
            DeckImages = deckImages,
        };
    }

    /// <summary>Restores bundled backgrounds, then points <paramref name="preset"/> at the ids they landed under.</summary>
    public static void RestorePanelBgAssets(
        PanelBgLibrary bgLibrary,
        string targetDeviceId,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> assets,
        PanelPreset preset)
    {
        if (!PanelBgLibrary.IsValidId(targetDeviceId) || assets.Count == 0)
        {
            return;
        }

        var restored = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (assetId, files) in assets)
        {
            if (PackageAssets.RestorePanelBg(bgLibrary, targetDeviceId, assetId, files) is { } landed)
            {
                restored[assetId] = landed;
            }
        }
        PackageAssets.Remap(preset, restored);
    }

    /// <summary>Restores bundled media, then points <paramref name="preset"/> at the ids it landed under. True when an item was added.</summary>
    public static bool RestoreLightingMediaAssets(
        MediaLibrary mediaLibrary,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> assets,
        LayoutPreset preset)
    {
        var added = false;
        foreach (var (mediaId, files) in assets)
        {
            if (PackageAssets.RestoreLightingMedia(mediaLibrary, mediaId, files, out var itemAdded) is not { } landed)
            {
                continue;
            }
            added |= itemAdded;
            if (preset.Look is { } look && look.LastMediaId == mediaId)
            {
                look.LastMediaId = landed;
            }
        }
        return added;
    }

    public static void RestoreDeckImages(DeckImageStore images, IReadOnlyDictionary<string, (byte[] Bytes, string Ext)> assets)
    {
        foreach (var (id, asset) in assets)
        {
            PackageAssets.RestoreDeckImage(images, id, asset.Bytes, asset.Ext);
        }
    }

    private static List<CurveDocument> CollectReferencedCurves(CoolingPreset preset, IReadOnlyList<CurveDocument> allCurves)
    {
        var byId = new Dictionary<string, CurveDocument>(StringComparer.Ordinal);
        foreach (var c in allCurves)
        {
            if (!string.IsNullOrEmpty(c.Id))
            {
                byId[c.Id] = c;
            }
        }

        var result = new List<CurveDocument>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        if (preset.FanCurveAssignments is not null)
        {
            foreach (var curveId in preset.FanCurveAssignments.Values)
            {
                if (!string.IsNullOrWhiteSpace(curveId) && visited.Add(curveId))
                {
                    queue.Enqueue(curveId);
                }
            }
        }

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!byId.TryGetValue(id, out var doc))
            {
                continue;
            }
            result.Add(CloneViaPersistence(doc, PersistenceJsonContext.Default.CurveDocument));
            if (doc.Mixed?.CurveIds is not null)
            {
                foreach (var childId in doc.Mixed.CurveIds)
                {
                    if (!string.IsNullOrWhiteSpace(childId) && visited.Add(childId))
                    {
                        queue.Enqueue(childId);
                    }
                }
            }
        }

        return result;
    }

    private static void WriteManifest(ZipArchive zip, PresetPackageManifest manifest)
    {
        using var stream = zip.CreateEntry(PresetJsonName).Open();
        JsonSerializer.Serialize(stream, manifest, PersistenceJsonContext.Default.PresetPackageManifest);
    }

    private static T CloneViaPersistence<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return JsonSerializer.Deserialize(bytes, typeInfo)!;
    }
}
