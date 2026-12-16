using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>Pure rules that fold a scan, AI answers and user marks into the persisted findings file.</summary>
public static class ScanMerge
{
    public const int MaxChanges = 1000;
    public const int GoneRetentionDays = 90;
    public const int PendingUninstallDays = 7;

    public static readonly HashSet<string> Categories = new(StringComparer.Ordinal)
    {
        "essential", "driver-hardware", "game-launcher", "useful", "optional", "bloat", "suspicious", "unknown",
    };

    public static readonly HashSet<string> GamingImpacts = new(StringComparer.Ordinal) { "none", "low", "medium", "high" };
    public static readonly HashSet<string> SafeValues = new(StringComparer.Ordinal) { "yes", "no", "maybe" };
    public static readonly HashSet<string> MarkValues = new(StringComparer.Ordinal) { "known", "ignored" };

    public static bool IsFlagged(ScanItem item, bool marked)
    {
        if (marked || item.Status != "present" || item.LocalClass == ScanLocalClass.Nexus)
        {
            return false;
        }
        if (item.LocalClass == ScanLocalClass.Yours)
        {
            return item.MissingFile;
        }
        return item.Ai?.Category is "bloat" or "suspicious"
            || item.Orphan
            || item.MissingFile
            || (item.SignState == ScanSignStates.Unsigned && item.RunsAsSystem);
    }

    public static bool NeedsExplanation(ScanItem item) =>
        item.Status == "present" && item.Ai is null && item.LocalClass is null;

    public static void ApplyScan(ScanFindingsFile file, IReadOnlyList<ScanItem> scanned, long now, bool userHiveAvailable = true)
    {
        var baseline = file.LastScanUtcMs == 0;
        MigrateSoftLandingKeys(file, scanned);
        var byKey = new Dictionary<string, ScanItem>(StringComparer.Ordinal);
        foreach (var existing in file.Items)
        {
            byKey[existing.Key] = existing;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fresh in scanned)
        {
            if (!seen.Add(fresh.Key))
            {
                continue;
            }
            if (byKey.TryGetValue(fresh.Key, out var current))
            {
                var returned = current.Status == "gone";
                Carry(current, fresh);
                current.Status = "present";
                current.LastSeenUtcMs = now;
                if (returned)
                {
                    AddChange(file, now, current, ScanChangeTypes.Appeared, "returned");
                }
            }
            else
            {
                fresh.Status = "present";
                fresh.FirstSeenUtcMs = now;
                fresh.LastSeenUtcMs = now;
                file.Items.Add(fresh);
                byKey[fresh.Key] = fresh;
                if (!baseline)
                {
                    AddChange(file, now, fresh, ScanChangeTypes.Appeared, null);
                }
            }
        }

        foreach (var item in file.Items)
        {
            if (item.Status != "present" || seen.Contains(item.Key))
            {
                continue;
            }
            // With nobody signed in the user's hive is unreadable: its items are unknown, not gone.
            if (!userHiveAvailable && item.UserScoped)
            {
                continue;
            }
            item.Status = "gone";
            item.StartupEnabled = false;
            item.MemMb = 0;
            var pending = file.PendingUninstalls.FirstOrDefault(p => p.Key == item.Key);
            if (pending is not null)
            {
                file.PendingUninstalls.Remove(pending);
                AddChange(file, now, item, ScanChangeTypes.Uninstalled, null);
            }
            else
            {
                AddChange(file, now, item, ScanChangeTypes.Gone, null);
            }
        }

        var cutoff = now - (long)TimeSpan.FromDays(GoneRetentionDays).TotalMilliseconds;
        file.Items.RemoveAll(i => i.Status == "gone" && i.LastSeenUtcMs < cutoff);
        var pendingCutoff = now - (long)TimeSpan.FromDays(PendingUninstallDays).TotalMilliseconds;
        file.PendingUninstalls.RemoveAll(p => p.RequestedUtcMs < pendingCutoff);
        var live = file.Items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        file.Startup.RemoveAll(r => !live.Contains(r.Key));
        file.LastScanUtcMs = now;
        if (baseline)
        {
            file.BaselineUtcMs = now;
        }
    }

    private const string TaskSourcePrefix = "Scheduled task: ";

    /// <summary>Soft Landing tasks used to be keyed by their GUID-suffixed name. A stored item moves to its new key only when the scan no longer produces its old key (a live item is never a source), it is not already a Windows-owned item, every source is a task, and its task paths all map to one Windows-owned target key. The store keeps no action command or author, so those two parts of the shape are checked at scan time only. Several old items for one new key fold into one: present beats gone, first-seen is the earliest, the seen time is the earliest non-zero one, the mark with the latest time wins (ties keep the earlier key), and explanation, startup undo records and history move over. Does nothing once no old keys remain.</summary>
    private static void MigrateSoftLandingKeys(ScanFindingsFile file, IReadOnlyList<ScanItem> scanned)
    {
        var fresh = scanned.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var byTarget = new SortedDictionary<string, List<ScanItem>>(StringComparer.Ordinal);
        foreach (var old in file.Items.Where(i => !i.Key.StartsWith("wintask:", StringComparison.Ordinal) && !fresh.Contains(i.Key)))
        {
            var targets = old.Sources
                .Select(s => s.Kind == ScanSourceKinds.Task && s.Detail.StartsWith(TaskSourcePrefix, StringComparison.Ordinal)
                    ? ScanGrouper.WindowsTaskKeyForPath(s.Detail[TaskSourcePrefix.Length..])
                    : null)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (targets.Count != 1 || targets[0] is not { } newKey || !fresh.Contains(newKey))
            {
                continue;
            }
            if (!byTarget.TryGetValue(newKey, out var list))
            {
                byTarget[newKey] = list = new List<ScanItem>();
            }
            list.Add(old);
        }

        foreach (var (newKey, olds) in byTarget)
        {
            var ordered = olds
                .OrderByDescending(i => i.Status == "present")
                .ThenByDescending(i => i.LastSeenUtcMs)
                .ThenBy(i => i.Key, StringComparer.Ordinal)
                .ToList();
            var into = file.Items.FirstOrDefault(i => i.Key == newKey);
            var sources = ordered.Select(i => i.Key).ToList();
            if (into is null)
            {
                into = ordered[0];
                ordered.RemoveAt(0);
                into.Key = newKey;
            }
            foreach (var old in ordered)
            {
                FoldItem(into, old);
                file.Items.Remove(old);
            }
            foreach (var oldKey in sources.OrderBy(k => k, StringComparer.Ordinal))
            {
                MoveRecords(file, oldKey, newKey);
            }
        }
    }

    private static void FoldItem(ScanItem into, ScanItem old)
    {
        if (old.Status == "present" && into.Status != "present")
        {
            into.Status = "present";
        }
        into.LastSeenUtcMs = Math.Max(into.LastSeenUtcMs, old.LastSeenUtcMs);
        into.FirstSeenUtcMs = Math.Min(into.FirstSeenUtcMs, old.FirstSeenUtcMs);
        into.SeenUtcMs = (into.SeenUtcMs, old.SeenUtcMs) switch
        {
            (> 0, > 0) => Math.Min(into.SeenUtcMs!.Value, old.SeenUtcMs!.Value),
            (> 0, _) => into.SeenUtcMs,
            (_, > 0) => old.SeenUtcMs,
            _ => into.SeenUtcMs ?? old.SeenUtcMs,
        };
        into.Ai ??= old.Ai;
    }

    private static void MoveRecords(ScanFindingsFile file, string oldKey, string newKey)
    {
        foreach (var record in file.Startup.Where(r => r.Key == oldKey).ToList())
        {
            var home = file.Startup.FirstOrDefault(r => r.Key == newKey);
            if (home is null)
            {
                record.Key = newKey;
                continue;
            }
            home.Entries.AddRange(record.Entries.Where(e => !home.Entries.Any(h => h.Kind == e.Kind && h.Id == e.Id)));
            file.Startup.Remove(record);
        }
        foreach (var mark in file.Marks.Where(m => m.Key == oldKey).ToList())
        {
            var home = file.Marks.FirstOrDefault(m => m.Key == newKey);
            if (home is null)
            {
                mark.Key = newKey;
            }
            else if (mark.MarkedUtcMs > home.MarkedUtcMs)
            {
                file.Marks.Remove(home);
                mark.Key = newKey;
            }
            else
            {
                file.Marks.Remove(mark);
            }
        }
        foreach (var change in file.Changes.Where(c => c.Key == oldKey))
        {
            change.Key = newKey;
        }
        foreach (var pending in file.PendingUninstalls.Where(p => p.Key == oldKey).ToList())
        {
            if (file.PendingUninstalls.Any(p => p.Key == newKey))
            {
                file.PendingUninstalls.Remove(pending);
            }
            else
            {
                pending.Key = newKey;
            }
        }
    }

    /// <summary>Stores valid answers for items still waiting; returns how many were taken. Invalid rows and unknown keys are ignored so the item stays unexplained and is retried.</summary>
    public static int ApplyAi(ScanFindingsFile file, IEnumerable<ScanExplainResult> results, long now)
    {
        var taken = 0;
        foreach (var r in results)
        {
            var item = file.Items.FirstOrDefault(i => i.Key == r.Key);
            if (item is null || item.Ai is not null || item.LocalClass is not null || !IsValid(r))
            {
                continue;
            }
            item.ExplainIssue = null;
            item.ExplainAttempts = 0;
            item.ExplainRetryAfterUtcMs = 0;
            item.Ai = new ScanAi
            {
                What = Trim(r.What, 120),
                Category = r.Category,
                GamingImpact = r.GamingImpact,
                SafeToRemove = r.SafeToRemove,
                Note = Trim(r.Note, 160),
                ExplainedUtcMs = now,
            };
            taken++;
            if (item.FirstSeenUtcMs > file.BaselineUtcMs)
            {
                AddChange(file, now, item, ScanChangeTypes.Explained, null);
            }
        }
        return taken;
    }

    public const int RetryBackoffHours = 6;
    public const int MaxBackoffDays = 7;

    /// <summary>Items a later lookup can still help: not unsendable, and past their backoff.</summary>
    public static bool IsRetryable(ScanItem item, long now) =>
        NeedsExplanation(item) && item.ExplainIssue != ScanExplainReasons.Unsendable && item.ExplainRetryAfterUtcMs <= now;

    /// <summary>Records why an item went unanswered. A held-back or rejected answer counts against the item and delays the next try (6 h, doubling, at most a week); a failed request does not.</summary>
    public static void NoteIssue(ScanItem item, string reason, long now)
    {
        item.ExplainIssue = reason;
        if (reason is ScanExplainReasons.Deferred or ScanExplainReasons.Rejected)
        {
            item.ExplainAttempts++;
            var hours = Math.Min(RetryBackoffHours * Math.Pow(2, Math.Min(item.ExplainAttempts - 1, 10)), MaxBackoffDays * 24);
            item.ExplainRetryAfterUtcMs = now + (long)TimeSpan.FromHours(hours).TotalMilliseconds;
        }
        else if (reason == ScanExplainReasons.Unsendable)
        {
            item.ExplainRetryAfterUtcMs = 0;
        }
    }

    public static bool IsValid(ScanExplainResult r) =>
        !string.IsNullOrWhiteSpace(r.What)
        && Categories.Contains(r.Category)
        && GamingImpacts.Contains(r.GamingImpact)
        && SafeValues.Contains(r.SafeToRemove);

    public static bool SetMark(ScanFindingsFile file, string key, string mark, string? note, long now)
    {
        if (!MarkValues.Contains(mark))
        {
            return false;
        }
        var item = file.Items.FirstOrDefault(i => i.Key == key);
        var name = item?.Name ?? file.Marks.FirstOrDefault(m => m.Key == key)?.Name;
        if (name is null)
        {
            return false;
        }
        file.Marks.RemoveAll(m => m.Key == key);
        file.Marks.Add(new ScanMarkEntry { Key = key, Name = name, Mark = mark, Note = string.IsNullOrWhiteSpace(note) ? null : Trim(note, 280), MarkedUtcMs = now });
        file.Changes.Add(new ScanChange { TUtcMs = now, Key = key, Name = name, Type = ScanChangeTypes.Marked, Detail = mark });
        Trim(file);
        return true;
    }

    public static bool RemoveMark(ScanFindingsFile file, string key, long now)
    {
        var mark = file.Marks.FirstOrDefault(m => m.Key == key);
        if (mark is null)
        {
            return false;
        }
        file.Marks.Remove(mark);
        file.Changes.Add(new ScanChange { TUtcMs = now, Key = key, Name = mark.Name, Type = ScanChangeTypes.Unmarked });
        Trim(file);
        return true;
    }

    public static void AddChange(ScanFindingsFile file, long now, ScanItem item, string type, string? detail)
    {
        file.Changes.Add(new ScanChange { TUtcMs = now, Key = item.Key, Name = item.Name, Type = type, Detail = detail });
        Trim(file);
    }

    /// <summary>Logs one measured cleanup result and adds it to the reclaimed totals.</summary>
    public static void AddCleaned(ScanFindingsFile file, long now, ScanItem item, string action, double? freedMemMb, double? freedDiskMb, int startupItems)
    {
        file.Changes.Add(new ScanChange
        {
            TUtcMs = now, Key = item.Key, Name = item.Name, Type = ScanChangeTypes.Cleaned, Action = action, FreedMemMb = freedMemMb, FreedDiskMb = freedDiskMb,
        });
        if (file.Reclaimed.SinceUtcMs == 0)
        {
            file.Reclaimed.SinceUtcMs = now;
        }
        file.Reclaimed.MemMb = Math.Round(file.Reclaimed.MemMb + (freedMemMb ?? 0), 1);
        file.Reclaimed.DiskMb = Math.Round(file.Reclaimed.DiskMb + (freedDiskMb ?? 0), 1);
        file.Reclaimed.StartupItems += startupItems;
        Trim(file);
    }

    private static void Trim(ScanFindingsFile file)
    {
        if (file.Changes.Count > MaxChanges)
        {
            file.Changes.RemoveRange(0, file.Changes.Count - MaxChanges);
        }
    }

    // The scan-derived fields are replaced; identity, first-seen time and the AI answer are kept.
    private static void Carry(ScanItem into, ScanItem from)
    {
        into.Name = from.Name;
        into.Publisher = from.Publisher;
        into.Kinds = from.Kinds;
        into.Sources = from.Sources;
        into.Signer = from.Signer;
        into.Signed = from.Signed;
        into.SignState = from.SignState;
        into.RunsAsSystem = from.RunsAsSystem;
        into.Orphan = from.Orphan;
        into.MissingFile = from.MissingFile;
        into.Parent = from.Parent;
        into.MemMb = from.MemMb;
        into.MemMb7d = from.MemMb7d;
        into.CpuPct7d = from.CpuPct7d;
        into.InGameCpuPct = from.InGameCpuPct;
        into.InGameMemMb = from.InGameMemMb;
        into.StartupEnabled = from.StartupEnabled;
        into.DiskMb = from.DiskMb;
        into.LastUsedUtcMs = from.LastUsedUtcMs;
        into.UsedDays30 = from.UsedDays30;
        into.HardwareLink = from.HardwareLink;
        into.NexusReplaces = from.NexusReplaces;
        into.NeededByGames = from.NeededByGames;
        into.IsMicrosoft = from.IsMicrosoft;
        into.IsDriver = from.IsDriver;
        into.IsSecurity = from.IsSecurity;
        into.UserScoped = from.UserScoped;
        into.StartupEntryKinds = from.StartupEntryKinds;
        into.HasStartupEntries = from.HasStartupEntries;
        into.HasUninstaller = from.HasUninstaller;
        into.HasStoreApp = from.HasStoreApp;
        into.HasRunning = from.HasRunning;
        into.LocalClass = from.LocalClass;
        into.ExeName = from.ExeName;
        into.PrimaryKind = from.PrimaryKind;
    }

    private static string Trim(string? value, int max)
    {
        var text = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length <= max ? text : text[..max];
    }
}
