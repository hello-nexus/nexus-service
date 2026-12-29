using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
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
    public const long MaxAssetBytes = 32 * 1024 * 1024;
    public const int MaxEntries = 512;

    private const string PresetJsonName = "preset.json";
    private const string PanelBgPrefix = "assets/panel-bg/";
    private const string LightingMediaPrefix = "assets/lighting-media/";

    private static readonly HashSet<string> AllowedPanelBgFiles = new(StringComparer.Ordinal)
    {
        "meta.json",
        "thumb.jpg",
        "thumb.png",
    };

    private static readonly HashSet<string> AllowedPanelBgMediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".mp4", ".webm", ".mov", ".m4v",
    };

    private static readonly HashSet<string> AllowedLightingMediaFiles = new(StringComparer.Ordinal)
    {
        "meta.json",
        "thumb.jpg",
        "frames.bin",
    };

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

    public static byte[] WritePanel(PanelPreset preset, string deviceId, string? surface, PanelBgLibrary? bgLibrary)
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

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteManifest(zip, manifest);

            if (bgLibrary is not null && PanelBgLibrary.IsValidId(deviceId))
            {
                foreach (var assetId in CollectPanelBgAssetIds(copy))
                {
                    var itemDir = bgLibrary.GetItemDir(deviceId, assetId);
                    if (!Directory.Exists(itemDir))
                    {
                        continue;
                    }
                    foreach (var filePath in Directory.EnumerateFiles(itemDir))
                    {
                        var fileName = Path.GetFileName(filePath);
                        if (!IsAllowedPanelBgFileName(fileName))
                        {
                            continue;
                        }
                        var bytes = File.ReadAllBytes(filePath);
                        using var entry = zip.CreateEntry($"{PanelBgPrefix}{assetId}/{fileName}").Open();
                        entry.Write(bytes);
                    }
                }
            }
        }
        return ms.ToArray();
    }

    public static byte[] WriteDashboard(DashboardPreset preset)
    {
        var copy = CloneViaPersistence(preset, PersistenceJsonContext.Default.DashboardPreset);
        var manifest = new PresetPackageManifest
        {
            Format = CurrentFormat,
            Kind = PresetPackageKind.Dashboard,
            Name = copy.Name,
            Dashboard = copy,
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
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
            WriteManifest(zip, manifest);

            var mediaId = copy.Look?.LastMediaId;
            if (mediaLibrary is not null && !string.IsNullOrWhiteSpace(mediaId) && MediaLibrary.IsValidId(mediaId))
            {
                var itemDir = mediaLibrary.GetItemDir(mediaId);
                if (Directory.Exists(itemDir))
                {
                    foreach (var fileName in AllowedLightingMediaFiles)
                    {
                        var filePath = Path.Combine(itemDir, fileName);
                        if (!File.Exists(filePath))
                        {
                            continue;
                        }
                        var bytes = File.ReadAllBytes(filePath);
                        using var entry = zip.CreateEntry($"{LightingMediaPrefix}{mediaId}/{fileName}").Open();
                        entry.Write(bytes);
                    }
                }
            }
        }
        return ms.ToArray();
    }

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
            presetBytes = ReadBounded(s, MaxPackageBytes - totalBytesRead);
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

        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == PresetJsonName || entry.FullName.EndsWith('/'))
            {
                continue;
            }

            if (entry.FullName.StartsWith(PanelBgPrefix, StringComparison.Ordinal))
            {
                var rel = entry.FullName[PanelBgPrefix.Length..];
                var slash = rel.IndexOf('/');
                if (slash <= 0 || rel.IndexOf('/', slash + 1) >= 0)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, $"invalid asset path {entry.FullName}");
                }
                var assetId = rel[..slash];
                var fileName = rel[(slash + 1)..];
                if (!PanelBgLibrary.IsValidId(assetId) || !IsAllowedPanelBgFileName(fileName))
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, $"invalid panel media asset {entry.FullName}");
                }
                var remaining = Math.Min(MaxAssetBytes, MaxPackageBytes - totalBytesRead);
                using var stream = entry.Open();
                var bytes = ReadBounded(stream, remaining);
                totalBytesRead += bytes.Length;

                if (!panelBgAssets.TryGetValue(assetId, out var files))
                {
                    files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    panelBgAssets[assetId] = files;
                }
                files[fileName] = bytes;
            }
            else if (entry.FullName.StartsWith(LightingMediaPrefix, StringComparison.Ordinal))
            {
                var rel = entry.FullName[LightingMediaPrefix.Length..];
                var slash = rel.IndexOf('/');
                if (slash <= 0 || rel.IndexOf('/', slash + 1) >= 0)
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, $"invalid asset path {entry.FullName}");
                }
                var mediaId = rel[..slash];
                var fileName = rel[(slash + 1)..];
                if (!MediaLibrary.IsValidId(mediaId) || !AllowedLightingMediaFiles.Contains(fileName))
                {
                    return PresetPackageReadResult.Fail(PresetPackageError.InvalidFile, $"invalid lighting media asset {entry.FullName}");
                }
                var remaining = Math.Min(MaxAssetBytes, MaxPackageBytes - totalBytesRead);
                using var stream = entry.Open();
                var bytes = ReadBounded(stream, remaining);
                totalBytesRead += bytes.Length;

                if (!lightingMediaAssets.TryGetValue(mediaId, out var files))
                {
                    files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    lightingMediaAssets[mediaId] = files;
                }
                files[fileName] = bytes;
            }
        }

        return new PresetPackageReadResult
        {
            Manifest = manifest,
            PanelBgAssets = panelBgAssets,
            LightingMediaAssets = lightingMediaAssets,
        };
    }

    public static void RestorePanelBgAssets(
        PanelBgLibrary bgLibrary,
        string targetDeviceId,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> assets)
    {
        if (!PanelBgLibrary.IsValidId(targetDeviceId) || assets.Count == 0)
        {
            return;
        }

        foreach (var (assetId, files) in assets)
        {
            if (!PanelBgLibrary.IsValidId(assetId))
            {
                continue;
            }
            if (!files.ContainsKey("meta.json"))
            {
                continue;
            }
            var itemDir = bgLibrary.GetItemDir(targetDeviceId, assetId);
            if (File.Exists(Path.Combine(itemDir, "meta.json")))
            {
                continue;
            }
            Directory.CreateDirectory(itemDir);
            foreach (var (fileName, bytes) in files)
            {
                if (fileName == "meta.json" || !IsAllowedPanelBgFileName(fileName))
                {
                    continue;
                }
                File.WriteAllBytes(Path.Combine(itemDir, fileName), bytes);
            }
            File.WriteAllBytes(Path.Combine(itemDir, "meta.json"), files["meta.json"]);
        }
    }

    public static bool RestoreLightingMediaAssets(
        MediaLibrary mediaLibrary,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> assets)
    {
        var added = false;
        foreach (var (mediaId, files) in assets)
        {
            if (!MediaLibrary.IsValidId(mediaId))
            {
                continue;
            }
            if (!files.ContainsKey("meta.json") || !files.ContainsKey("thumb.jpg") || !files.ContainsKey("frames.bin"))
            {
                continue;
            }
            var itemDir = mediaLibrary.GetItemDir(mediaId);
            if (File.Exists(Path.Combine(itemDir, "meta.json")))
            {
                continue;
            }
            Directory.CreateDirectory(itemDir);
            foreach (var (fileName, bytes) in files)
            {
                if (fileName == "meta.json" || !AllowedLightingMediaFiles.Contains(fileName))
                {
                    continue;
                }
                File.WriteAllBytes(Path.Combine(itemDir, fileName), bytes);
            }
            File.WriteAllBytes(Path.Combine(itemDir, "meta.json"), files["meta.json"]);
            added = true;
        }
        return added;
    }

    private static IEnumerable<string> CollectPanelBgAssetIds(PanelPreset preset)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(preset.BackgroundMediaId)
            && PanelBgLibrary.IsValidId(preset.BackgroundMediaId)
            && seen.Add(preset.BackgroundMediaId))
        {
            yield return preset.BackgroundMediaId;
        }
        if (preset.BackgroundMediaOrder is not null)
        {
            foreach (var id in preset.BackgroundMediaOrder)
            {
                if (!string.IsNullOrWhiteSpace(id) && PanelBgLibrary.IsValidId(id) && seen.Add(id))
                {
                    yield return id;
                }
            }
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

    private static bool IsAllowedPanelBgFileName(string fileName)
    {
        if (AllowedPanelBgFiles.Contains(fileName))
        {
            return true;
        }
        if (fileName.StartsWith("media.", StringComparison.Ordinal))
        {
            var ext = fileName["media".Length..];
            return AllowedPanelBgMediaExts.Contains(ext);
        }
        return false;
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

    private static byte[] ReadBounded(Stream source, long limit)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - total + 1))) > 0)
        {
            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("entry exceeds its allowed size");
            }
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
