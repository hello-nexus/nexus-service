using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Service.Platform;

namespace Nexus.Service.Persistence;

/// <summary>
/// Writer and reader for files that must survive a stop at any point: app saves, profile files and the profile list.
/// A write keeps the current file, when it checks out, as the last good copy at "&lt;path&gt;.bak" by a hard link (a full copy
/// where links fail), then swaps the new version in from "&lt;path&gt;.tmp" with one rename, so no file is written in place. The file starts with a <c>nexusChecksum</c> member over the rest,
/// which older builds read as an unknown member. A read that finds the file missing, cut off or failing its checksum
/// finishes an interrupted swap from the temp file or falls back to the last good copy, keeping the damaged file aside.
/// </summary>
public static partial class SafeJsonFile
{
    private const string CheckName = "nexusChecksum";
    private static readonly byte[] CheckPrefix = Encoding.UTF8.GetBytes("{\"" + CheckName + "\":\"");
    private const int HashChars = 64;
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    public enum Source { Current, Temp, LastGood }

    public static string LastGoodPathFor(string path) => AtomicJsonFile.BackupPathFor(path);

    /// <summary>Writes <paramref name="json"/> (a JSON object) to <paramref name="path"/>. The temp file gets the security of the file it replaces, or the restricted default when there is none. <paramref name="missingMeansDeleted"/> as in <see cref="ReadBytes(string, string?, out Source, string?, Func{byte[], bool}?, bool)"/>.</summary>
    public static void Write(string path, string json, bool missingMeansDeleted = true)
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
            current = Array.Empty<byte>();
        }
        if (current is null && missingMeansDeleted)
        {
            try
            {
                // A last good copy with no file is a deleted file's; left, it would stand behind this new one.
                DeleteLastGood(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log(path, $"is gone, and its last good copy could not be removed ({ex.GetType().Name})");
            }
        }
        if (current is { Length: > 0 } && IsComplete(current, out _))
        {
            KeepLastGood(path, current);
        }
        PrepareStaging(path, AtomicJsonFile.TempPathFor(path));
        AtomicJsonFile.Write(path, file, renameOver: true);
    }

    /// <summary>Makes the current file the last good copy. A hard link writes no data and shares the file's security, attributes and times; a full flushed copy where links fail. Best effort: where neither can replace the last good copy, the older one stays and the save goes on.</summary>
    private static void KeepLastGood(string path, byte[] current)
    {
        var lastGood = LastGoodPathFor(path);
        var staging = AtomicJsonFile.TempPathFor(lastGood);
        try
        {
            // A staging file left by a stop can be a link to the current file, which writing or securing it would change.
            File.Delete(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NotKept(path, $"{Path.GetFileName(staging)} could not be removed ({ex.GetType().Name}: {ex.Message})");
            return;
        }
        StepDone?.Invoke(path, "cleared");
        string? linkFailed = null;
        try
        {
            HardLinkStep(Path.GetFullPath(path), Path.GetFullPath(staging));
        }
        catch (Exception ex)
        {
            linkFailed = $"{ex.GetType().Name}: {ex.Message}";
        }
        if (linkFailed is null)
        {
            StepDone?.Invoke(path, "linked");
            try
            {
                AtomicJsonFile.RenameLinkOver(staging, lastGood);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The last good copy is held: a copy would retry against the same handle, so this save keeps the older one.
                RemoveStaging(staging);
                NotKept(path, $"{ex.GetType().Name}: {ex.Message}");
                return;
            }
            // rename(2) of a name onto another name of the same file does nothing, as after a stop at "kept".
            RemoveStaging(staging);
            NotKeptLogged.TryRemove(path, out _);
            StepDone?.Invoke(path, "kept");
            return;
        }
        if (LinkFallbackLogged.TryAdd(path, 0))
        {
            ServiceLog.Warn($"[safe-file] {path} could not keep its last good copy by a hard link ({linkFailed}); it is copied instead");
        }
        try
        {
            PrepareStaging(path, staging);
            AtomicJsonFile.Write(lastGood, current, renameOver: true);
            NotKeptLogged.TryRemove(path, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemoveStaging(staging);
            NotKept(path, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RemoveStaging(string staging)
    {
        try
        {
            File.Delete(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next save removes it before anything writes there.
        }
    }

    // Cleared when a refresh lands, so a later hold is logged again.
    private static readonly ConcurrentDictionary<string, byte> NotKeptLogged = new(StringComparer.Ordinal);

    /// <summary>True while a failed refresh of <paramref name="path"/>'s last good copy is logged and no refresh has landed since; tests only.</summary>
    internal static bool HasLoggedNotKept(string path) => NotKeptLogged.ContainsKey(path);

    private static void NotKept(string path, string why)
    {
        if (NotKeptLogged.TryAdd(path, 0))
        {
            ServiceLog.Warn($"[safe-file] {path} could not refresh its last good copy ({why}); the older copy stays and the save goes on");
        }
    }

    /// <summary>Links an existing file under a second name. Tests swap in a failing step.</summary>
    internal static Action<string, string> HardLinkStep = HardLink;

    /// <summary>Called with the path after each step of keeping the last good copy; tests stop a write there.</summary>
    internal static Action<string, string>? StepDone;

    private static readonly ConcurrentDictionary<string, byte> LinkFallbackLogged = new(StringComparer.Ordinal);

    /// <summary>True once a write of <paramref name="path"/> fell back to a copy this run; tests only.</summary>
    internal static bool HasLoggedLinkFallback(string path) => LinkFallbackLogged.ContainsKey(path);

    private static void HardLink(string existing, string link)
    {
        if (OperatingSystem.IsWindows() ? CreateHardLinkW(link, existing, IntPtr.Zero) : UnixLink(existing, link) == 0)
        {
            return;
        }
        var error = Marshal.GetLastPInvokeError();
        throw new IOException($"{Marshal.GetPInvokeErrorMessage(error)} ({error})");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnixLink(string existing, string link);

    /// <summary>
    /// The file's content without the checksum member. A missing file comes back from a complete temp file (an interrupted
    /// swap). With none, where <paramref name="missingMeansDeleted"/> (older builds delete the file with a bare delete) it
    /// was deleted and its last good copy and temp file are removed; otherwise it comes back from its last good copy. A
    /// file that does not parse falls back to a complete, newer temp file or to the last good copy, keeps the damaged file
    /// aside and lists the problem; with no good copy its bytes come back as they are, so the caller's own handling applies.
    /// A file that parses but fails its checksum was edited and is accepted, unless <paramref name="isDocument"/> refuses
    /// it. Null when there is no file. Throws when the file, or the temp file standing in for a missing one, cannot be opened.
    /// </summary>
    public static byte[]? ReadBytes(string path, string? keepAs, out Source source, string? appId = null, Func<byte[], bool>? isDocument = null, bool missingMeansDeleted = true)
    {
        source = Source.Current;
        if (Directory.Exists(path))
        {
            // Not a file, as File.Exists reads it; nothing is restored over it.
            return null;
        }
        var raw = ReadIfExists(path);
        var tmp = AtomicJsonFile.TempPathFor(path);
        if (raw is null)
        {
            switch (ReadTemp(tmp, out _, out var tmpContent))
            {
                case TempState.Complete:
                    AtomicJsonFile.RenameWrittenOver(tmp, path);
                    source = Source.Temp;
                    Log(path, "was missing; finished the interrupted write from its temp file");
                    return tmpContent;
                case TempState.Unopenable:
                    // It may hold the only copy: reported like a file that cannot be opened, so nothing is written over it.
                    throw new IOException($"The temp file of {Path.GetFileName(path)} could not be opened; it is left for the next read.");
                default:
                    if (missingMeansDeleted)
                    {
                        RemoveLeftovers(path);
                        return null;
                    }
                    var missingLastGood = LastGoodPathFor(path);
                    if (!ReadComplete(missingLastGood, out var lastGoodRaw, out var lastGoodContent))
                    {
                        return null;
                    }
                    PrepareStaging(missingLastGood, tmp);
                    AtomicJsonFile.Write(path, lastGoodRaw!, renameOver: true);
                    source = Source.LastGood;
                    Log(path, "was missing; restored its last good copy");
                    return lastGoodContent;
            }
        }
        // A checksum mismatch on a document its caller cannot use is damage, not an edit.
        if (IsComplete(raw, out var content, out var edited) && !(edited && isDocument is not null && !isDocument(content)))
        {
            if (edited)
            {
                Log(path, "does not match its checksum but reads in full; kept as edited, and the next save stamps it again");
            }
            else
            {
                ForgetLogged(path);
            }
            return content;
        }

        var lastGood = LastGoodPathFor(path);
        var fromTemp = ReadComplete(tmp, out var newerRaw, out var newerContent)
            && File.GetLastWriteTimeUtc(tmp) >= File.GetLastWriteTimeUtc(path);
        var fromLastGood = !fromTemp && ReadComplete(lastGood, out newerRaw, out newerContent);
        if (!fromTemp && !fromLastGood)
        {
            return raw;
        }
        var kept = LoadProblems.KeepCopy(keepAs ?? path, raw);
        if (kept is null)
        {
            return raw;
        }
        if (fromTemp)
        {
            AtomicJsonFile.RenameWrittenOver(tmp, path);
        }
        else
        {
            PrepareStaging(lastGood, tmp);
            AtomicJsonFile.Write(path, newerRaw!, renameOver: true);
        }
        source = fromTemp ? Source.Temp : Source.LastGood;
        Log(path, fromTemp ? "was damaged; finished the interrupted write from its temp file" : "was damaged; restored its last good copy");
        if (fromLastGood)
        {
            LoadProblems.ReportKept(path, Encoding.UTF8.GetString(raw), [], kept, appId, restored: true);
        }
        return newerContent;
    }

    public static byte[]? ReadBytes(string path, string? keepAs = null) => ReadBytes(path, keepAs, out _);

    /// <summary><see cref="ReadBytes(string, string?, out Source, string?, Func{byte[], bool}?, bool)"/> as text, honoring a byte order mark.</summary>
    public static string? ReadText(string path, string? keepAs, out Source source, bool missingMeansDeleted = true)
    {
        var bytes = ReadBytes(path, keepAs, out source, missingMeansDeleted: missingMeansDeleted);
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

    /// <summary>True when a read finds the file: it exists, or a complete temp file of an interrupted swap stands in for it.</summary>
    public static bool Exists(string path) =>
        File.Exists(path) || (!Directory.Exists(path) && ReadTemp(AtomicJsonFile.TempPathFor(path), out _, out _) is TempState.Complete or TempState.Unopenable);

    private enum TempState { Missing, Partial, Complete, Unopenable }

    private static TempState ReadTemp(string tmp, out byte[]? raw, out byte[]? content)
    {
        content = null;
        try
        {
            raw = ReadIfExists(tmp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            raw = null;
            Log(tmp, $"could not be opened ({ex.GetType().Name}) and was left for the next read");
            return TempState.Unopenable;
        }
        if (raw is null)
        {
            return TempState.Missing;
        }
        if (IsComplete(raw, out var whole))
        {
            content = whole;
            return TempState.Complete;
        }
        return TempState.Partial;
    }

    /// <summary>True when something is logged for <paramref name="path"/> and not yet forgotten by a clean read; tests only.</summary>
    internal static bool HasLogged(string path) => Logged.ContainsKey(path);

    /// <summary>Removes the last good copy, so a damaged file can no longer fall back to what it held before.</summary>
    public static void DeleteLastGood(string path)
    {
        var lastGood = LastGoodPathFor(path);
        File.Delete(lastGood);
        File.Delete(AtomicJsonFile.TempPathFor(lastGood));
    }

    private static void RemoveLeftovers(string path)
    {
        try
        {
            Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(path, $"is gone, and its last good copy or temp file could not be removed ({ex.GetType().Name})");
        }
    }

    /// <summary>True when <paramref name="raw"/> is one JSON object, with or without a byte order mark.</summary>
    internal static bool IsComplete(byte[] raw, out byte[] content) => IsComplete(raw, out content, out _);

    /// <summary>
    /// True when <paramref name="raw"/> is one JSON object, with or without a byte order mark; <paramref name="content"/>
    /// is it without the mark and the checksum member. <paramref name="edited"/> is set when it carries a checksum that
    /// does not match: it parses, so it was changed outside Nexus rather than cut off.
    /// </summary>
    internal static bool IsComplete(byte[] raw, out byte[] content, out bool edited)
    {
        edited = false;
        if (raw.AsSpan().StartsWith(Utf8Bom))
        {
            raw = raw[Utf8Bom.Length..];
        }
        content = raw;
        if (raw.AsSpan().StartsWith(CheckPrefix) && raw.Length > CheckPrefix.Length + HashChars
            && raw[CheckPrefix.Length + HashChars] == (byte)'"')
        {
            var after = CheckPrefix.Length + HashChars + 1;
            if (after < raw.Length && raw[after] == (byte)',')
            {
                after++;
            }
            var stamped = new byte[1 + raw.Length - after];
            stamped[0] = (byte)'{';
            raw.AsSpan(after).CopyTo(stamped.AsSpan(1));
            var expected = Encoding.ASCII.GetString(raw, CheckPrefix.Length, HashChars);
            if (string.Equals(expected, Convert.ToHexStringLower(SHA256.HashData(stamped)), StringComparison.Ordinal))
            {
                content = stamped;
                return true;
            }
            edited = true;
        }
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                edited = false;
                return false;
            }
        }
        catch (JsonException)
        {
            edited = false;
            return false;
        }
        if (ContainsCheck(raw))
        {
            // Edited, or written by this build and rewritten by an older one that carried the member along as unknown.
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
        if (CopySecurityStep is { } copySecurity && File.Exists(like))
        {
            try
            {
                copySecurity(like, staging);
                return;
            }
            catch (Exception ex)
            {
                // The restricted default below overwrites whatever part of the copy landed, so the file is never looser.
                Log(staging, $"could not take the security of {Path.GetFileName(like)} ({ex.GetType().Name}: {ex.Message}); given the restricted default");
            }
        }
        NexusDataPaths.CreateRestricted(staging);
    }

    /// <summary>Copies the replaced file's security onto the staging file; null where files carry none to copy. Tests swap in a failing step.</summary>
    internal static Action<string, string>? CopySecurityStep = OperatingSystem.IsWindows() ? CopySecurity : null;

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

    // path -> what was logged for it: once per fact, forgotten when the file reads clean again.
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> Logged = new(StringComparer.Ordinal);

    private static void Log(string path, string what)
    {
        if (Logged.GetOrAdd(path, static _ => new(StringComparer.Ordinal)).TryAdd(what, 0))
        {
            ServiceLog.Warn($"[safe-file] {path} {what}");
        }
    }

    private static void ForgetLogged(string path)
    {
        Logged.TryRemove(path, out _);
        Logged.TryRemove(AtomicJsonFile.TempPathFor(path), out _);
        Logged.TryRemove(LastGoodPathFor(path), out _);
    }
}
