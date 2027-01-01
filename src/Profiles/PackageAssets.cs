using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Deck;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Platform;

namespace Nexus.Service.Profiles;

/// <summary>Uploaded asset families a preset or profile package carries. LCD media is split by the library it lives in.</summary>
public enum PackageAssetKind
{
    PanelBg,
    LightingMedia,
    DeckImage,
    Slv3Lcd,
    CorsairLcd,
}

/// <summary>A validated asset entry path. <see cref="FileName"/> is <c>&lt;hash&gt;.&lt;ext&gt;</c> for deck images.</summary>
public readonly record struct PackageAssetPath(PackageAssetKind Kind, string Id, string FileName);

/// <summary>The asset layout, validation, writing and restore shared by preset and profile packages.</summary>
public static class PackageAssets
{
    public const long MaxAssetBytes = 32 * 1024 * 1024;

    public const string PanelBgPrefix = "assets/panel-bg/";
    public const string LightingMediaPrefix = "assets/lighting-media/";
    public const string DeckImagePrefix = "assets/deck-images/";
    public const string Slv3LcdPrefix = "assets/lcd-media/slv3/";
    public const string CorsairLcdPrefix = "assets/lcd-media/corsair/";

    private const string MetaFileName = "meta.json";
    private const string FirstFrameName = "frame-0000.jpg";

    private static readonly HashSet<string> AllowedPanelBgFiles = new(StringComparer.Ordinal)
    {
        MetaFileName,
        "thumb.jpg",
        "thumb.png",
    };

    private static readonly HashSet<string> AllowedPanelBgMediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".mp4", ".webm", ".mov", ".m4v",
    };

    public static readonly IReadOnlySet<string> AllowedLightingMediaFiles = new HashSet<string>(StringComparer.Ordinal)
    {
        MetaFileName,
        "thumb.jpg",
        "frames.bin",
    };

    public static bool IsAllowedPanelBgFileName(string fileName)
    {
        if (AllowedPanelBgFiles.Contains(fileName))
        {
            return true;
        }
        return fileName.StartsWith("media.", StringComparison.Ordinal)
            && AllowedPanelBgMediaExts.Contains(fileName["media".Length..]);
    }

    /// <summary><c>meta.json</c> or <c>frame-NNNN.jpg</c>, numbered the way the LCD libraries read them.</summary>
    public static bool IsAllowedLcdFileName(string fileName)
    {
        if (fileName == MetaFileName)
        {
            return true;
        }
        const string prefix = "frame-";
        const string suffix = ".jpg";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(suffix, StringComparison.Ordinal)
            || fileName.Length < prefix.Length + 4 + suffix.Length)
        {
            return false;
        }
        var digits = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        foreach (var ch in digits)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }
        return true;
    }

    public static string PathFor(PackageAssetKind kind, string id, string fileName) => kind switch
    {
        PackageAssetKind.PanelBg => $"{PanelBgPrefix}{id}/{fileName}",
        PackageAssetKind.LightingMedia => $"{LightingMediaPrefix}{id}/{fileName}",
        PackageAssetKind.Slv3Lcd => $"{Slv3LcdPrefix}{id}/{fileName}",
        PackageAssetKind.CorsairLcd => $"{CorsairLcdPrefix}{id}/{fileName}",
        _ => $"{DeckImagePrefix}{fileName}",
    };

    /// <summary>False for an entry outside the asset folders. <paramref name="error"/> names one inside them that is not allowed.</summary>
    public static bool TryParsePath(string fullName, bool includeLcd, out PackageAssetPath path, out string? error)
    {
        path = default;
        error = null;

        if (fullName.StartsWith(DeckImagePrefix, StringComparison.Ordinal))
        {
            var fileName = fullName[DeckImagePrefix.Length..];
            var id = Path.GetFileNameWithoutExtension(fileName);
            if (!DeckImageStore.IsValidId(id) || fileName != id + Path.GetExtension(fileName))
            {
                error = $"invalid deck image asset {fullName}";
                return false;
            }
            path = new PackageAssetPath(PackageAssetKind.DeckImage, id, fileName);
            return true;
        }

        PackageAssetKind kind;
        string prefix;
        string label;
        if (fullName.StartsWith(PanelBgPrefix, StringComparison.Ordinal))
        {
            (kind, prefix, label) = (PackageAssetKind.PanelBg, PanelBgPrefix, "panel media");
        }
        else if (fullName.StartsWith(LightingMediaPrefix, StringComparison.Ordinal))
        {
            (kind, prefix, label) = (PackageAssetKind.LightingMedia, LightingMediaPrefix, "lighting media");
        }
        else if (includeLcd && fullName.StartsWith(Slv3LcdPrefix, StringComparison.Ordinal))
        {
            (kind, prefix, label) = (PackageAssetKind.Slv3Lcd, Slv3LcdPrefix, "LCD media");
        }
        else if (includeLcd && fullName.StartsWith(CorsairLcdPrefix, StringComparison.Ordinal))
        {
            (kind, prefix, label) = (PackageAssetKind.CorsairLcd, CorsairLcdPrefix, "LCD media");
        }
        else
        {
            return false;
        }

        var rel = fullName[prefix.Length..];
        var slash = rel.IndexOf('/');
        if (slash <= 0 || rel.IndexOf('/', slash + 1) >= 0)
        {
            error = $"invalid asset path {fullName}";
            return false;
        }
        var assetId = rel[..slash];
        var name = rel[(slash + 1)..];
        var allowed = kind switch
        {
            PackageAssetKind.PanelBg => IsAllowedPanelBgFileName(name),
            PackageAssetKind.LightingMedia => AllowedLightingMediaFiles.Contains(name),
            _ => IsAllowedLcdFileName(name),
        };
        if (!MediaLibrary.IsValidId(assetId) || !allowed)
        {
            error = $"invalid {label} asset {fullName}";
            return false;
        }
        path = new PackageAssetPath(kind, assetId, name);
        return true;
    }

    /// <summary>Reads one asset within its caps and <paramref name="remaining"/>; null when a deck image's content does not match its name. Throws <see cref="InvalidDataException"/> past a cap.</summary>
    public static byte[]? ReadAsset(ZipArchiveEntry entry, PackageAssetPath path, long remaining)
    {
        var cap = path.Kind == PackageAssetKind.DeckImage ? DeckImageStore.MaxAnimatedBytes : MaxAssetBytes;
        using var stream = entry.Open();
        var bytes = ReadBounded(stream, Math.Min(cap, remaining));
        if (path.Kind == PackageAssetKind.DeckImage
            && (Sha256Hex(bytes) != path.Id || DeckImageStore.SniffExtension(bytes) != Path.GetExtension(path.FileName)))
        {
            return null;
        }
        return bytes;
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes; a zip entry's declared length is unverified, so the bytes actually read are what is checked.</summary>
    public static byte[] ReadBounded(Stream source, long limit)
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

    /// <summary>The id the panel background landed under on <paramref name="deviceId"/>, or null when its files are unusable.</summary>
    public static string? RestorePanelBg(PanelBgLibrary library, string deviceId, string assetId, IReadOnlyDictionary<string, byte[]> files)
    {
        if (!MediaLibrary.IsValidId(deviceId) || !MediaLibrary.IsValidId(assetId) || !files.ContainsKey(MetaFileName))
        {
            return null;
        }
        var media = files.FirstOrDefault(f => f.Key.StartsWith("media.", StringComparison.Ordinal));
        if (media.Key is null)
        {
            return null;
        }
        var existing = FindIdentical(library.GetDeviceDir(deviceId), assetId, dir => SameFile(dir, media.Key, media.Value));
        if (existing is not null)
        {
            return existing;
        }
        var newId = Guid.NewGuid().ToString("n");
        return WriteItem(library.GetItemDir(deviceId, newId), newId, files, IsAllowedPanelBgFileName) ? newId : null;
    }

    /// <summary>The id the lighting media landed under, or null when its files are unusable.</summary>
    public static string? RestoreLightingMedia(MediaLibrary library, string mediaId, IReadOnlyDictionary<string, byte[]> files, out bool added)
    {
        added = false;
        if (!MediaLibrary.IsValidId(mediaId)
            || !files.TryGetValue(MetaFileName, out var meta)
            || !files.ContainsKey("thumb.jpg")
            || !files.TryGetValue("frames.bin", out var frames))
        {
            return null;
        }
        var shape = PlaybackShape(meta);
        var existing = FindIdentical(library.RootDir, mediaId, dir =>
            SameFile(dir, "frames.bin", frames) && (shape is null || PlaybackShape(File.ReadAllBytes(Path.Combine(dir, MetaFileName))) == shape));
        if (existing is not null)
        {
            return existing;
        }
        var newId = Guid.NewGuid().ToString("n");
        if (!WriteItem(library.GetItemDir(newId), newId, files, AllowedLightingMediaFiles.Contains))
        {
            return null;
        }
        added = true;
        return newId;
    }

    /// <summary>The id the LCD media landed under in the library rooted at <paramref name="rootDir"/>, or null when its files are unusable.</summary>
    public static string? RestoreLcdMedia(string rootDir, string mediaId, IReadOnlyDictionary<string, byte[]> files)
    {
        if (!MediaLibrary.IsValidId(mediaId) || !files.ContainsKey(MetaFileName) || !files.ContainsKey(FirstFrameName))
        {
            return null;
        }
        var delays = ParseMeta(files[MetaFileName])?["delays"]?.ToJsonString();
        var frames = files.Where(f => f.Key != MetaFileName).ToList();
        var existing = FindIdentical(rootDir, mediaId, dir =>
            Directory.EnumerateFiles(dir, "frame-*.jpg").Count() == frames.Count
            && ParseMeta(File.ReadAllBytes(Path.Combine(dir, MetaFileName)))?["delays"]?.ToJsonString() == delays
            && frames.All(f => SameFile(dir, f.Key, f.Value)));
        if (existing is not null)
        {
            return existing;
        }
        var newId = Guid.NewGuid().ToString("n");
        return WriteItem(Path.Combine(rootDir, newId), newId, files, IsAllowedLcdFileName) ? newId : null;
    }

    public static void RestoreDeckImage(DeckImageStore images, string id, byte[] bytes, string ext)
    {
        images.StoreValidated(id, ext, bytes);
        if (DeckImageStore.IsVideoExtension(ext))
        {
            _ = images.EnsurePosterAsync(id);
        }
    }

    public static void Remap(IPanelPersonalization look, IReadOnlyDictionary<string, string> ids)
    {
        if (look.BackgroundMediaId is { } current && ids.TryGetValue(current, out var mapped))
        {
            look.BackgroundMediaId = mapped;
        }
        look.BackgroundMediaOrder = look.BackgroundMediaOrder?.Select(id => id is not null && ids.TryGetValue(id, out var landed) ? landed : id!).ToList();
    }

    /// <summary>The valid background ids a look shows, each once.</summary>
    public static IEnumerable<string> PanelBgIds(IPanelPersonalization look) =>
        new[] { look.BackgroundMediaId }
            .Concat(look.BackgroundMediaOrder ?? [])
            .Where(MediaLibrary.IsValidId)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal);

    /// <summary>The item under <paramref name="rootDir"/> that <paramref name="same"/> accepts, preferring the one named <paramref name="preferredId"/>.</summary>
    private static string? FindIdentical(string rootDir, string preferredId, Func<string, bool> same)
    {
        if (!Directory.Exists(rootDir))
        {
            return null;
        }
        return Directory.EnumerateDirectories(rootDir)
            .OrderBy(dir => Path.GetFileName(dir) == preferredId ? 0 : 1)
            .Where(dir => MediaLibrary.IsValidId(Path.GetFileName(dir))
                && File.Exists(Path.Combine(dir, MetaFileName))
                && same(dir))
            .Select(Path.GetFileName)
            .FirstOrDefault();
    }

    private static bool SameFile(string dir, string fileName, byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(dir, fileName));
        return file.Exists && file.Length == bytes.Length && File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual(bytes);
    }

    private static string? PlaybackShape(byte[] meta) =>
        ParseMeta(meta) is { } node
            ? $"{node["width"]?.ToJsonString()}x{node["height"]?.ToJsonString()}@{node["fps"]?.ToJsonString()}"
            : null;

    private static JsonObject? ParseMeta(byte[] meta)
    {
        try
        {
            return JsonNode.Parse(meta) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes one library item under a new id, meta.json last so a partial item is never listed. False when meta.json is unreadable.</summary>
    private static bool WriteItem(string itemDir, string id, IReadOnlyDictionary<string, byte[]> files, Func<string, bool> allowed)
    {
        if (ParseMeta(files[MetaFileName]) is not { } meta)
        {
            return false;
        }
        meta["id"] = id;
        Directory.CreateDirectory(itemDir);
        foreach (var (fileName, bytes) in files)
        {
            if (fileName != MetaFileName && allowed(fileName))
            {
                File.WriteAllBytes(Path.Combine(itemDir, fileName), bytes);
            }
        }
        File.WriteAllText(Path.Combine(itemDir, MetaFileName), meta.ToJsonString());
        return true;
    }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>Adds asset files while the archive stays within the reader's limits; an asset that does not fit is left out whole.</summary>
public sealed class PackageAssetWriter
{
    private readonly ZipArchive _zip;
    private readonly string _logTag;
    private readonly Action<string, string>? _added;
    private long _remaining;
    private int _entries;

    /// <param name="added">Called with the asset id and entry path of every entry written.</param>
    public PackageAssetWriter(ZipArchive zip, long budget, int entryBudget, string logTag, Action<string, string>? added = null)
    {
        _zip = zip;
        _remaining = budget;
        _entries = entryBudget;
        _logTag = logTag;
        _added = added;
    }

    public void TryAdd(string id, IReadOnlyList<(string Path, string File)> files)
    {
        var sizes = files.Select(f => new FileInfo(f.File).Length).ToList();
        if (Fits(id, sizes))
        {
            foreach (var (path, file) in files)
            {
                Add(id, path, File.ReadAllBytes(file));
            }
        }
    }

    public void TryAdd(string id, string path, byte[] bytes)
    {
        if (Fits(id, [bytes.Length]))
        {
            Add(id, path, bytes);
        }
    }

    /// <summary>The library item in <paramref name="itemDir"/>, holding only the files <paramref name="allowed"/> accepts.</summary>
    public void TryAddItem(PackageAssetKind kind, string id, string itemDir, Func<string, bool> allowed)
    {
        if (!Directory.Exists(itemDir))
        {
            return;
        }
        TryAdd(id, Directory.EnumerateFiles(itemDir)
            .Where(f => allowed(Path.GetFileName(f)))
            .Order(StringComparer.Ordinal)
            .Select(f => (PackageAssets.PathFor(kind, id, Path.GetFileName(f)), f))
            .ToList());
    }

    public void TryAddDeckImage(string id, DeckImageStore images)
    {
        var loaded = images.TryLoad(id);
        if (loaded is null)
        {
            return;
        }
        var ext = DeckImageStore.SniffExtension(loaded.Value.Bytes);
        if (ext is not null)
        {
            TryAdd(id, PackageAssets.PathFor(PackageAssetKind.DeckImage, id, id + ext), loaded.Value.Bytes);
        }
    }

    private bool Fits(string id, IReadOnlyList<long> sizes)
    {
        if (sizes.Count <= _entries && sizes.All(s => s <= PackageAssets.MaxAssetBytes) && sizes.Sum() <= _remaining)
        {
            return true;
        }
        ServiceLog.Warn($"[{_logTag}] asset {id} left out of the export: it exceeds the package size limits");
        return false;
    }

    private void Add(string id, string path, byte[] bytes)
    {
        using (var entry = _zip.CreateEntry(path).Open())
        {
            entry.Write(bytes);
        }
        _remaining -= bytes.Length;
        _entries--;
        _added?.Invoke(id, path);
    }
}
