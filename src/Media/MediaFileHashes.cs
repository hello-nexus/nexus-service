using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace Nexus.Service.Media;

/// <summary>SHA-256 per path, recomputed only when size or write time changes, so polling never rehashes.</summary>
public static class MediaFileHashes
{
    private static readonly ConcurrentDictionary<string, (long Size, DateTime WrittenUtc, string Sha256)> Cache = new();

    public static (string Sha256, long Size) Get(string path)
    {
        var info = new FileInfo(path);
        var size = info.Length;
        var written = info.LastWriteTimeUtc;
        if (Cache.TryGetValue(path, out var hit) && hit.Size == size && hit.WrittenUtc == written)
        {
            return (hit.Sha256, size);
        }

        string sha256;
        using (var stream = File.OpenRead(path))
        {
            sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        Cache[path] = (size, written, sha256);
        return (sha256, size);
    }
}
