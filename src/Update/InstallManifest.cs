using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Service.Serialization;

namespace Nexus.Service.Update;

/// <summary>One shipped file: path relative to the install dir (forward slashes), byte size, lowercase hex SHA-256.</summary>
public sealed class InstallManifestEntry
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

/// <summary>
/// Build-time inventory of the installed payload, shipped as the last file the
/// installer copies. The installer build writes it with
/// <c>Nexus.exe --write-install-manifest &lt;publish dir&gt;</c> after signing, so the hashes
/// cover the final signed bytes.
/// </summary>
public sealed class InstallManifestFile
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = InstallManifest.CurrentSchema;
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("files")] public List<InstallManifestEntry> Files { get; set; } = new();
}

public static class InstallManifest
{
    public const string FileName = "nexus-install-manifest.json";
    public const int CurrentSchema = 1;

    /// <summary>
    /// Files that exist in the publish dir but are not installed as-is: the ARM64 payload
    /// directory and the per-architecture PawnIOLib.dll (the installer picks one by OS
    /// architecture), the runtime cache the service writes beside the exe (a publish straight
    /// into a live install dir would otherwise inventory it), what Inno itself writes into the
    /// install dir (the uninstaller and its data files, temp files), plus installer leftovers
    /// and macOS resource forks.
    /// </summary>
    public static bool IsExcluded(string relativePath)
    {
        var p = relativePath.Replace('\\', '/');
        var name = p[(p.LastIndexOf('/') + 1)..];
        return string.Equals(p, FileName, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("openrgb-arm64/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("cache/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "openrgb/PawnIOLib.dll", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("._", StringComparison.Ordinal)
            || (!p.Contains('/') && name.StartsWith("unins", StringComparison.OrdinalIgnoreCase))
            || IsInstallerLeftover(name);
    }

    /// <summary>
    /// A file an install leaves behind that no build ships: an Inno temp copy (is-*.tmp) from an
    /// install killed mid-copy, or a held file the installer renamed aside (*.nexus-stale, with
    /// an optional numbered fallback).
    /// </summary>
    public static bool IsInstallerLeftover(string fileName) =>
        (fileName.StartsWith("is-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        || fileName.Contains(".nexus-stale", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes installer leftovers under <paramref name="rootDir"/>. A file still held (a stale
    /// DLL another process has mapped) is skipped and goes on a later pass. Reparse points are
    /// not followed: this runs as SYSTEM, and a junction under the install dir would otherwise
    /// point the deletes elsewhere. Returns the number deleted.
    /// </summary>
    public static int SweepInstallerLeftovers(string rootDir)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        var deleted = 0;
        foreach (var path in Directory.EnumerateFiles(rootDir, "*", options))
        {
            if (!IsInstallerLeftover(System.IO.Path.GetFileName(path)))
            {
                continue;
            }
            try
            {
                File.Delete(path);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return deleted;
    }

    public static InstallManifestFile Generate(string rootDir, string version)
    {
        var root = System.IO.Path.GetFullPath(rootDir);
        var manifest = new InstallManifestFile { Version = version };
        foreach (var full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = System.IO.Path.GetRelativePath(root, full).Replace('\\', '/');
            if (IsExcluded(rel))
            {
                continue;
            }
            manifest.Files.Add(new InstallManifestEntry
            {
                Path = rel,
                Size = new FileInfo(full).Length,
                Sha256 = HashFile(full),
            });
        }
        manifest.Files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        return manifest;
    }

    /// <summary>Generates the manifest for <paramref name="rootDir"/> and writes it to the root as <see cref="FileName"/>. Returns the file count.</summary>
    public static int WriteTo(string rootDir, string version)
    {
        var manifest = Generate(rootDir, version);
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, AppJsonContext.Default.InstallManifestFile);
        File.WriteAllBytes(System.IO.Path.Combine(rootDir, FileName), json);
        return manifest.Files.Count;
    }

    public static InstallManifestFile? Parse(byte[] json)
    {
        // A manifest re-saved by an editor can carry a UTF-8 BOM, which the reader rejects.
        ReadOnlySpan<byte> span = json;
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            span = span[3..];
        }
        var manifest = JsonSerializer.Deserialize(span, AppJsonContext.Default.InstallManifestFile);
        return manifest is { Schema: CurrentSchema } ? manifest : null;
    }

    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
