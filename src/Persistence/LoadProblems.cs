using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Platform;

namespace Nexus.Service.Persistence;

/// <summary>One persisted file this build could not read in full. An empty <see cref="Sections"/> means the whole file was unreadable; otherwise those top-level sections were reset to defaults. <see cref="KeptPath"/> is the copy of the original.</summary>
public sealed class LoadProblem
{
    public string Id { get; set; } = "";
    public string File { get; set; } = "";
    public List<string> Sections { get; set; } = [];
    public string? KeptPath { get; set; }
    public long At { get; set; }

    /// <summary>Set when the file is an app's save; the app was moved aside and started over.</summary>
    public string? AppId { get; set; }

    /// <summary>Set when the file did not read and its last good copy was put back, so nothing started over.</summary>
    public bool Restored { get; set; }

    /// <summary>The installed app's manifest name, filled when the list is served; null when the app is not installed.</summary>
    public string? AppName { get; set; }

    /// <summary>Full path of the file, so two data folders never share a problem. Not on the wire.</summary>
    internal string Path { get; set; } = "";
}

public sealed class LoadProblemsResponse : Nexus.Service.Models.ApiResponse
{
    public List<LoadProblem> Problems { get; set; } = [];
}

/// <summary>Revision frame for the "system/load-problems" topic; subscribers refetch GET /system/load-problems.</summary>
public sealed class LoadProblemsChangedFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Keeps the original of any settings, profile or profile-list file that failed to load, as a stamped copy that is never
/// overwritten (the newest few are kept), writes the warning line a support bundle shows, and records a problem the
/// dashboard lists until the user dismisses it.
/// </summary>
public static class LoadProblems
{
    /// <summary>Copies of one file kept at a time.</summary>
    internal const int KeepCopies = 5;

    private static readonly object Gate = new();
    private static readonly List<LoadProblem> Current = [];
    // path -> hash of the content last reported and the sections it was reported with, so a file read again every
    // flush is reported once, and the file this build wrote back (with its unread sections kept) is not mistaken for
    // a new failure. The sections are part of the key: the same text reported again as an unreadable whole is a new fact.
    private static readonly Dictionary<string, (string Content, string Sections)> Seen = new(StringComparer.Ordinal);

    /// <summary>Raised after the list changed; the dashboard refetches.</summary>
    public static event Action? Changed;

    public static List<LoadProblem> Snapshot()
    {
        lock (Gate)
        {
            return Current.ToList();
        }
    }

    public static void Dismiss(string? id = null)
    {
        lock (Gate)
        {
            if (Current.RemoveAll(p => id is null || p.Id == id) == 0)
            {
                return;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Forgets everything; tests only.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Current.Clear();
            Seen.Clear();
        }
    }

    /// <summary>Records that this build wrote <paramref name="content"/> to <paramref name="path"/>, so reading it back is not reported again.</summary>
    internal static void NoteWritten(string path, string content)
    {
        lock (Gate)
        {
            if (Seen.TryGetValue(path, out var known))
            {
                Seen[path] = (Hash(content), known.Sections);
            }
        }
    }

    /// <summary>Keeps <paramref name="path"/>'s current content aside (at <paramref name="keepAs"/> when given), logs, and lists the problem. Empty <paramref name="sections"/> means the whole file was unreadable. Returns the copy's path, or null when this content was already reported or the copy failed.</summary>
    internal static string? Report(string path, string content, IReadOnlyList<string> sections, string? keepAs = null, byte[]? raw = null)
    {
        var seen = (Hash(content), string.Join(",", sections));
        lock (Gate)
        {
            if (Seen.TryGetValue(path, out var known) && known == seen)
            {
                return null;
            }
            Seen[path] = seen;
        }

        var kept = raw is null ? KeepCopy(keepAs ?? path, content) : KeepCopy(keepAs ?? path, raw);
        List(path, sections, kept);
        return kept;
    }

    /// <summary>For a caller that keeps its own copy: lists the problem once per content and copy, so a copy named later is listed again even after a dismiss. Null <paramref name="kept"/> means the file itself was left in place.</summary>
    internal static void ReportKept(string path, string content, IReadOnlyList<string> sections, string? kept, string? appId = null, bool restored = false)
    {
        var seen = (Hash(content), string.Join(",", sections) + "\n" + kept + (restored ? "\nrestored" : ""));
        lock (Gate)
        {
            if (Seen.TryGetValue(path, out var known) && known == seen)
            {
                return;
            }
            Seen[path] = seen;
        }
        List(path, sections, kept, appId, restored, leftInPlace: kept is null);
    }

    private static void List(string path, IReadOnlyList<string> sections, string? kept, string? appId = null, bool restored = false, bool leftInPlace = false)
    {
        var file = Path.GetFileName(path);
        var what = sections.Count == 0 ? "the whole file" : "section(s) " + string.Join(", ", sections);
        var original = kept is not null ? $"the original is kept at {kept}"
            : leftInPlace ? $"the file was left where it is, at {path}"
            : "no copy of the original could be made";
        ServiceLog.Warn($"[persistence] {file} could not be read in full ({what}){(restored ? "; its last good copy was restored" : "")}; {original}");

        lock (Gate)
        {
            Current.RemoveAll(p => p.Path == path);
            Current.Add(new LoadProblem
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                File = file,
                Path = path,
                Sections = sections.ToList(),
                KeptPath = kept,
                At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                AppId = appId,
                Restored = restored,
            });
        }
        Changed?.Invoke();
    }

    internal static string? KeepCopy(string path, string content, DateTime? utcNow = null) =>
        KeepCopy(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content), utcNow);

    /// <summary>Writes <paramref name="content"/> to <c>&lt;path&gt;.corrupt-&lt;stamp&gt;</c>, flushed to disk, without replacing anything, then drops the oldest beyond <see cref="KeepCopies"/>. Null when no whole copy could be made.</summary>
    internal static string? KeepCopy(string path, byte[] content, DateTime? utcNow = null)
    {
        string? created = null;
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            // A restart that finds the same unreadable file again points at the copy it already has.
            if (NewestCopy(path) is { } newest && File.ReadAllBytes(newest).AsSpan().SequenceEqual(content))
            {
                return newest;
            }
            var stamp = (utcNow ?? DateTime.UtcNow).ToString("yyyyMMdd-HHmmss");
            var target = path + ".corrupt-" + stamp;
            for (var n = 2; File.Exists(target); n++)
            {
                target = path + ".corrupt-" + stamp + "-" + n;
            }
            // Flushed, so a caller that removes the original next never leaves only an empty copy after a power loss.
            using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = target;
                fs.Write(content);
                fs.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                AtomicJsonFile.FsyncDirectoryUnix(dir);
            }
            Prune(path);
            return target;
        }
        catch (Exception ex)
        {
            if (created is not null)
            {
                try { File.Delete(created); } catch { /* a partial copy that cannot go is pruned with the others */ }
            }
            ServiceLog.Warn($"[persistence] could not keep a copy of {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The kept copies of <paramref name="path"/>, oldest first. The stamp sorts by time, and a same-second repeat carries a numeric suffix that sorts after its original.</summary>
    internal static List<string> Copies(string path) =>
        Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt-*")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    private static string? NewestCopy(string path) => Copies(path).LastOrDefault();

    private static void Prune(string path)
    {
        var copies = Copies(path);
        foreach (var old in copies.Take(Math.Max(0, copies.Count - KeepCopies)))
        {
            try { File.Delete(old); } catch { /* an old copy that cannot go stays until the next failure */ }
        }
    }

    private static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
}
