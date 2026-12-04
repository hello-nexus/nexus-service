using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Service.Widgets;

/// <summary>
/// The one definition of what an app folder serves, shared by the hot-reload content hash and by receipts: every
/// .js/.mjs/.json (the code route) and every image or asset-container file (the asset route) anywhere under the
/// folder, minus node_modules, source maps, the receipt itself and OS junk.
/// </summary>
public static class AppServedFiles
{
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase) { ".js", ".mjs", ".json" };

    private static readonly HashSet<string> AssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".ico", ".svg", ".nxpack", ".key",
    };

    private static readonly HashSet<string> Junk = new(StringComparer.OrdinalIgnoreCase) { ".DS_Store", "Thumbs.db", "desktop.ini" };

    /// <summary>Files at or below this size are hashed by content; larger ones by size and write time.</summary>
    public const long ContentHashMaxBytes = 1024 * 1024;

    public static bool IsServed(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        if (string.IsNullOrEmpty(name) || Junk.Contains(name) || name.StartsWith("._", StringComparison.Ordinal)) return false;
        if (name.Equals(AppReceipts.FileName, StringComparison.Ordinal)) return false;
        var ext = Path.GetExtension(name);
        return CodeExtensions.Contains(ext) || AssetExtensions.Contains(ext);
    }

    /// <summary>Relative, slash-separated paths of every served file, sorted ordinally.</summary>
    public static List<string> List(string dir)
    {
        var root = Path.GetFullPath(dir);
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(current))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (IsServed(rel) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) found.Add(rel);
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>Hash for hot reload: changes whenever anything the routes can serve changes. Null when a file cannot be read.</summary>
    public static string? ContentHash(string dir)
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var root = Path.GetFullPath(dir);
            foreach (var rel in List(root))
            {
                var info = new FileInfo(Path.Combine(root, rel));
                sha.AppendData(Encoding.UTF8.GetBytes($"{rel}|{info.Length}\n"));
                if (info.Length <= ContentHashMaxBytes) sha.AppendData(File.ReadAllBytes(info.FullName));
                else sha.AppendData(Encoding.UTF8.GetBytes($"{info.LastWriteTimeUtc.Ticks}\n"));
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..32];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
