using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

/// <summary>Provenance file stored inside an app folder by the service; absent or invalid means no provenance.</summary>
public sealed class AppReceipt
{
    public int V { get; set; } = 1;
    public string Kind { get; set; } = AppReceiptKinds.Store;
    public string AppId { get; set; } = "";
    public string Version { get; set; } = "";

    /// <summary>Hash of the app's manifest.json at write time; an edited manifest voids the receipt.</summary>
    public string ManifestSha256 { get; set; } = "";

    /// <summary>The store's signed release record (store kind only): artifact hash and signature over id, version and hash.</summary>
    public string? Sha256 { get; set; }
    public string? Signature { get; set; }

    /// <summary>Hash of every file in the app folder at write time; a missing or changed file voids the receipt.</summary>
    public List<AppReceiptFile> Files { get; set; } = new();

    /// <summary>"install" when the service downloaded and verified the artifact, "catalog" when the migration matched an existing folder to the catalog record.</summary>
    public string Basis { get; set; } = "install";

    public DateTimeOffset IssuedAt { get; set; }
}

public sealed class AppReceiptFile
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public static class AppReceiptKinds
{
    public const string Store = "store";
    public const string BundledCopy = "bundledCopy";
}

public static class AppReceipts
{
    public const string FileName = ".nexus-receipt.json";

    public static string ManifestHash(string dir)
    {
        var path = Path.Combine(dir, "manifest.json");
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    public static void Write(string dir, AppReceipt receipt)
    {
        var json = JsonSerializer.Serialize(receipt, PersistenceJsonContext.Default.AppReceipt);
        AtomicJsonFile.Write(Path.Combine(dir, FileName), json);
    }

    public static AppReceipt? Read(string dir)
    {
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.AppReceipt);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Hashes keyed by path, reused while a file's length and write time are unchanged.
    private static readonly ConcurrentDictionary<string, (long Length, long Ticks, string Hash)> HashCache = new(StringComparer.Ordinal);

    private const long CacheMinBytes = 1024 * 1024;

    private static string HashOf(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string FileHash(string path)
    {
        var info = new FileInfo(path);
        var key = info.FullName;
        // Small files are rehashed: an update can swap same-sized content inside one write-time tick.
        if (info.Length <= CacheMinBytes) return HashOf(path);
        if (HashCache.TryGetValue(key, out var hit) && hit.Length == info.Length && hit.Ticks == info.LastWriteTimeUtc.Ticks) return hit.Hash;
        var hash = HashOf(path);
        HashCache[key] = (info.Length, info.LastWriteTimeUtc.Ticks, hash);
        return hash;
    }

    /// <summary>Hashes every file under <paramref name="dir"/> except the receipt itself.</summary>
    public static List<AppReceiptFile> HashFiles(string dir)
    {
        var root = Path.GetFullPath(dir);
        var files = new List<AppReceiptFile>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel == FileName) continue;
            files.Add(new AppReceiptFile { Path = rel, Sha256 = FileHash(file) });
        }
        return files;
    }

    private static bool FilesMatch(string dir, AppReceipt receipt)
    {
        if (receipt.Files.Count == 0) return false;
        var root = Path.GetFullPath(dir);
        foreach (var f in receipt.Files)
        {
            if (f.Path.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(f.Path)) return false;
            var full = Path.Combine(root, f.Path);
            if (!File.Exists(full) || !string.Equals(FileHash(full), f.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>True when the bundled root holds an app with this id whose manifest names it.</summary>
    public static bool BundledHas(string? bundledRoot, string id)
    {
        if (string.IsNullOrEmpty(bundledRoot) || !AppIds.IsValid(id)) return false;
        try
        {
            var path = Path.Combine(bundledRoot, id, "manifest.json");
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("id", out var v) && v.GetString() == id;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The receipt's kind when it proves this folder's provenance, else null. Store receipts re-verify the signature
    /// against the pinned key; both kinds re-check the recorded file hashes, and a bundled copy needs a bundled source.
    /// </summary>
    public static string? Verify(string dir, AppManifest manifest, string publicKeySpki, Func<string, bool> bundledHas)
    {
        var receipt = Read(dir);
        if (receipt is null || receipt.V != 1) return null;
        if (!string.Equals(receipt.AppId, manifest.Id, StringComparison.Ordinal)
            || !string.Equals(receipt.Version, manifest.Version, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            if (!string.Equals(receipt.ManifestSha256, ManifestHash(dir), StringComparison.OrdinalIgnoreCase)) return null;
            if (!FilesMatch(dir, receipt)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return receipt.Kind switch
        {
            AppReceiptKinds.Store when !string.IsNullOrWhiteSpace(receipt.Sha256)
                && StoreSignature.Verify(receipt.AppId, receipt.Version, receipt.Sha256!, receipt.Signature, publicKeySpki)
                => AppReceiptKinds.Store,
            AppReceiptKinds.BundledCopy when bundledHas(receipt.AppId) => AppReceiptKinds.BundledCopy,
            _ => null,
        };
    }
}
