using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Service.Platform;

namespace Nexus.Service.Persistence;

/// <summary>
/// Writer and reader for files that must survive a stop at any point: app saves, profile files and the profile list.
/// A write keeps the current file, when it checks out, as the last good copy at "&lt;path&gt;.bak", then swaps the new
/// version in from "&lt;path&gt;.tmp" with one rename. The file starts with a <c>nexusChecksum</c> member over the rest,
/// which older builds read as an unknown member. A read that finds the file missing, cut off or failing its checksum
/// finishes an interrupted swap from the temp file or falls back to the last good copy, keeping the damaged file aside.
/// </summary>
public static class SafeJsonFile
{
    private const string CheckName = "nexusChecksum";
    private static readonly byte[] CheckPrefix = Encoding.UTF8.GetBytes("{\"" + CheckName + "\":\"");
    private const int HashChars = 64;

    public enum Source { Current, Temp, LastGood }

    public static string LastGoodPathFor(string path) => AtomicJsonFile.BackupPathFor(path);

    /// <summary>Writes <paramref name="json"/> (a JSON object) to <paramref name="path"/>. The temp file and the last good copy get the security of the file they replace, or the restricted default when there is none.</summary>
    public static void Write(string path, string json)
    {
        var content = Encoding.UTF8.GetBytes(json);
        if (Array.IndexOf(content, (byte)'{') != 0 || ContainsCheck(content))
        {
            content = Encoding.UTF8.GetBytes(WithoutCheck(json));
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        var rest = content.AsSpan(1);
        var closesAt = rest.IndexOfAnyExcept(" \t\r\n"u8);
        var file = new byte[CheckPrefix.Length + HashChars + 1 + (closesAt >= 0 && rest[closesAt] == (byte)'}' ? 0 : 1) + rest.Length];
        var at = 0;
        CheckPrefix.CopyTo(file, at);
        at += CheckPrefix.Length;
        at += Encoding.ASCII.GetBytes(hash, file.AsSpan(at));
        file[at++] = (byte)'"';
        if (file.Length - at > rest.Length)
        {
            file[at++] = (byte)',';
        }
        rest.CopyTo(file.AsSpan(at));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        byte[]? current;
        try
        {
            current = ReadIfExists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held by another process: the swap still runs, and the last good copy stays the previous one.
            current = null;
        }
        if (current is not null && IsComplete(current, out _))
        {
            var lastGood = LastGoodPathFor(path);
            PrepareStaging(path, AtomicJsonFile.TempPathFor(lastGood));
            AtomicJsonFile.Write(lastGood, current, renameOver: true);
        }
        PrepareStaging(path, AtomicJsonFile.TempPathFor(path));
        AtomicJsonFile.Write(path, file, renameOver: true);
    }

    /// <summary>
    /// The file's content without the checksum member, after finishing an interrupted swap or falling back to the last
    /// good copy when the file is missing, cut off or fails its checksum. Damaged bytes come back as they are when no
    /// good copy exists, so the caller's own handling of an unreadable file applies; null when there is no file at all.
    /// Throws when the file exists but cannot be opened.
    /// </summary>
    public static byte[]? ReadBytes(string path, string? keepAs, out Source source)
    {
        source = Source.Current;
        if (Directory.Exists(path))
        {
            // Not a file, as File.Exists reads it; nothing is restored over it.
            return null;
        }
        var raw = ReadIfExists(path);
        if (raw is not null && IsComplete(raw, out var content))
        {
            return content;
        }

        var tmp = AtomicJsonFile.TempPathFor(path);
        var lastGood = LastGoodPathFor(path);
        var fromTemp = ReadComplete(tmp, out var tmpRaw, out var tmpContent);
        var fromLastGood = ReadComplete(lastGood, out var lastGoodRaw, out var lastGoodContent);
        // A temp file older than what it would replace is left over from an earlier failed write.
        if (fromTemp && ((fromLastGood && File.GetLastWriteTimeUtc(lastGood) > File.GetLastWriteTimeUtc(tmp))
            || (raw is not null && File.GetLastWriteTimeUtc(path) > File.GetLastWriteTimeUtc(tmp))))
        {
            fromTemp = false;
        }
        if (!fromTemp && !fromLastGood)
        {
            return raw;
        }
        if (raw is not null && LoadProblems.KeepCopy(keepAs ?? path, raw) is null)
        {
            return raw;
        }

        if (fromTemp)
        {
            AtomicJsonFile.Write(path, tmpRaw!, renameOver: true);
            source = Source.Temp;
            Log(path, $"{(raw is null ? "was missing" : "was damaged")}; finished the interrupted write from its temp file");
            return tmpContent;
        }
        PrepareStaging(lastGood, tmp);
        AtomicJsonFile.Write(path, lastGoodRaw!, renameOver: true);
        source = Source.LastGood;
        Log(path, $"{(raw is null ? "was missing" : "was damaged")}; restored its last good copy");
        return lastGoodContent;
    }

    public static byte[]? ReadBytes(string path, string? keepAs = null) => ReadBytes(path, keepAs, out _);

    /// <summary><see cref="ReadBytes(string, string?, out Source)"/> as text, honoring a byte order mark.</summary>
    public static string? ReadText(string path, string? keepAs, out Source source)
    {
        var bytes = ReadBytes(path, keepAs, out source);
        if (bytes is null)
        {
            return null;
        }
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static string? ReadText(string path) => ReadText(path, null, out _);

    /// <summary>Deletes the file with its last good copy and any temp file, the copy first, so no leftover can bring the file back.</summary>
    public static void Delete(string path)
    {
        var lastGood = LastGoodPathFor(path);
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path))))
        {
            return;
        }
        foreach (var file in new[] { lastGood, AtomicJsonFile.TempPathFor(lastGood), AtomicJsonFile.TempPathFor(path), path })
        {
            File.Delete(file);
        }
    }

    /// <summary>True when <paramref name="raw"/> is whole: its checksum matches, or, written without one, it is one JSON object.</summary>
    internal static bool IsComplete(byte[] raw, out byte[] content)
    {
        content = raw;
        if (raw.AsSpan().StartsWith(CheckPrefix) && raw.Length > CheckPrefix.Length + HashChars
            && raw[CheckPrefix.Length + HashChars] == (byte)'"')
        {
            var after = CheckPrefix.Length + HashChars + 1;
            if (after < raw.Length && raw[after] == (byte)',')
            {
                after++;
            }
            content = new byte[1 + raw.Length - after];
            content[0] = (byte)'{';
            raw.AsSpan(after).CopyTo(content.AsSpan(1));
            var expected = Encoding.ASCII.GetString(raw, CheckPrefix.Length, HashChars);
            return string.Equals(expected, Convert.ToHexStringLower(SHA256.HashData(content)), StringComparison.Ordinal);
        }
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        if (ContainsCheck(raw))
        {
            // Written by this build, then rewritten by an older one that carried the member along as unknown.
            content = Encoding.UTF8.GetBytes(WithoutCheck(Encoding.UTF8.GetString(raw)));
        }
        return true;
    }

    private static bool ContainsCheck(byte[] bytes) => bytes.AsSpan().IndexOf("\"nexusChecksum\""u8) >= 0;

    private static string WithoutCheck(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A safe file holds one JSON object.", nameof(json));
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                if (member.Name != CheckName)
                {
                    member.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool ReadComplete(string path, out byte[]? raw, out byte[]? content)
    {
        content = null;
        try
        {
            raw = ReadIfExists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            raw = null;
        }
        if (raw is not null && IsComplete(raw, out var whole))
        {
            content = whole;
            return true;
        }
        if (raw is not null)
        {
            Log(path, "is not complete and was left as it is");
        }
        return false;
    }

    private static byte[]? ReadIfExists(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Gives <paramref name="staging"/> the security of <paramref name="like"/> before content lands in it, as ReplaceFile keeps the replaced file's; the restricted default when there is no such file.</summary>
    private static void PrepareStaging(string like, string staging)
    {
        if (OperatingSystem.IsWindows() && File.Exists(like))
        {
            CopySecurity(like, staging);
            return;
        }
        NexusDataPaths.CreateRestricted(staging);
    }

    [SupportedOSPlatform("windows")]
    private static void CopySecurity(string from, string to)
    {
        if (!File.Exists(to))
        {
            using var _ = File.Create(to);
        }
        var target = new FileInfo(to);
        var descriptor = new FileInfo(from).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
        // A FileSecurity read from disk persists nothing; one loaded from a descriptor marks the loaded sections for writing.
        var copy = new FileSecurity();
        try
        {
            copy.SetSecurityDescriptorBinaryForm(descriptor, AccessControlSections.Owner | AccessControlSections.Access);
            target.SetAccessControl(copy);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            // Another owner takes SeRestorePrivilege; the access list alone still carries who may read the file.
            copy = new FileSecurity();
            copy.SetSecurityDescriptorBinaryForm(descriptor, AccessControlSections.Access);
            target.SetAccessControl(copy);
            Log(to, $"kept the access list of {Path.GetFileName(from)} but not its owner ({ex.GetType().Name})");
        }
    }

    private static readonly ConcurrentDictionary<string, byte> Logged = new(StringComparer.Ordinal);

    private static void Log(string path, string what)
    {
        if (Logged.TryAdd(path + "\n" + what, 0))
        {
            ServiceLog.Warn($"[safe-file] {path} {what}");
        }
    }
}
