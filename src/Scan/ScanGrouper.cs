using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>One product's worth of inventory: the item as scanned, plus the entries the actions need.</summary>
public sealed class ScanGroup
{
    public ScanGroup(ScanItem item)
    {
        Item = item;
    }

    public ScanItem Item { get; }
    public List<ScanEntryRef> Entries { get; } = new();
    public List<ScanProgram> Programs { get; } = new();
    public HashSet<string> ProcessNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ScanProcessEntry> Processes { get; } = new();
    public List<ScanStopTarget> StopTargets { get; } = new();
    public string? UserProfile { get; set; }
    public bool IsNexus { get; set; }
    public bool IsMicrosoft { get; set; }
    public bool Protected => IsNexus || IsMicrosoft;
}

/// <summary>Ties programs, startup entries, tasks, services and processes to one item per product.</summary>
public static partial class ScanGrouper
{
    public const int MaxGroups = 2500;

    private sealed class Builder
    {
        public string Key = "";
        public string Name = "";
        public string Publisher = "";
        public bool Unowned;
        public string? ItemKey;
        public readonly List<ScanProgram> Programs = new();
        public readonly List<(ScanEntryRef Ref, ScanSource Source, string? Target, bool UserAuthored, bool Startup, string Label)> Entries = new();
        public readonly List<string> Paths = new();
        public readonly HashSet<string> Registered = new(StringComparer.OrdinalIgnoreCase);
        public bool MicrosoftEntry;
        public bool LaunchProtected;
        public readonly List<ScanProcessEntry> Processes = new();
        public bool SystemContext;
        public string? ServiceName;
        public string? DisplayLabel;
    }

    public static List<ScanGroup> Group(ScanInventory inv, IScanPlatform platform, ScanTimings? timings = null, bool freshSigners = false)
    {
        var builders = new Dictionary<string, Builder>(StringComparer.Ordinal);
        var locations = new Dictionary<string, string>(StringComparer.Ordinal);
        var windir = inv.WindowsDir;

        foreach (var program in inv.Programs)
        {
            var key = ScanKey.ForProgram(program.Publisher, program.Name);
            if (!builders.TryGetValue(key, out var b))
            {
                b = new Builder { Key = key, Name = program.Name.Trim(), Publisher = program.Publisher.Trim() };
                builders[key] = b;
            }
            b.Programs.Add(program);
            foreach (var path in new[] { program.InstallLocation, ScanPaths.Directory(ScanPaths.SplitCommand(program.UninstallString).Target), ScanPaths.Directory(ScanPaths.SplitCommand(program.IconPath).Target) })
            {
                var fk = ScanPaths.FolderKey(Expand(path, inv));
                if (fk.Length > 0 && fk != "#windows")
                {
                    locations.TryAdd(fk, key);
                }
            }
            var icon = ScanPaths.SplitCommand(Expand(program.IconPath, inv)).Target;
            if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && ScanPaths.IsRooted(icon) && !ScanPaths.IsUnder(icon, windir))
            {
                b.Paths.Add(icon);
                b.Registered.Add(icon);
            }
        }

        Builder? Owner(string? target, string fallbackName, string? fallbackExe)
        {
            if (!string.IsNullOrEmpty(target) && ScanPaths.IsRooted(target))
            {
                var fk = ScanPaths.FolderKey(ScanPaths.Directory(target));
                if (fk == "#windows")
                {
                    return null;
                }
                if (locations.TryGetValue(fk, out var mapped))
                {
                    return builders[mapped];
                }
                var fuzzy = FuzzyOwner(fk, builders);
                if (fuzzy is not null)
                {
                    return fuzzy;
                }
            }
            else if (ByName(fallbackName, builders) is { } named)
            {
                return named;
            }
            if (builders.Count >= MaxGroups)
            {
                return null;
            }
            var exe = !string.IsNullOrEmpty(target) ? ScanPaths.FileName(target) : (fallbackExe ?? fallbackName);
            var pre = "u:" + ScanKey.ExeBase(exe);
            if (!builders.TryGetValue(pre, out var u))
            {
                u = new Builder { Key = pre, Unowned = true };
                builders[pre] = u;
            }
            return u;
        }

        foreach (var run in inv.Runs)
        {
            var command = Expand(run.Command, inv);
            var target = ScanPaths.EffectiveTarget(command);
            if (target is not null && ScanPaths.IsUnder(target, windir))
            {
                continue;
            }
            if (run.Kind.StartsWith("startup-folder", StringComparison.Ordinal) && target is not null && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !ScanPaths.IsScript(target))
            {
                target = null;
            }
            var b = Owner(target, run.Id, null);
            if (b is null)
            {
                continue;
            }
            var user = run.Kind.EndsWith("user", StringComparison.Ordinal);
            var authored = user && target is not null && (ScanPaths.IsScript(target) || IsUserPath(target, inv));
            var sourceKind = run.Kind.StartsWith("startup-folder", StringComparison.Ordinal) ? ScanSourceKinds.StartupFolder : ScanSourceKinds.Run;
            var scope = user ? "current user" : run.Kind.EndsWith("32", StringComparison.Ordinal) ? "32-bit" : "all users";
            var detail = sourceKind == ScanSourceKinds.Run ? $"Run key ({scope}): {run.Id}" : $"Startup folder ({scope}): {run.Id}";
            b.Entries.Add((new ScanEntryRef(run.Kind, run.Id, run.Enabled), new ScanSource { Kind = sourceKind, Detail = detail, Enabled = run.Enabled }, target, authored, true, run.Id));
            if (target is not null)
            {
                b.Paths.Add(target);
                b.Registered.Add(target);
            }
        }

        foreach (var task in inv.Tasks)
        {
            var target = task.Command.StartsWith("comhandler:", StringComparison.OrdinalIgnoreCase)
                ? null
                : ScanPaths.EffectiveTarget(Expand(task.Command, inv), Expand(task.Arguments, inv));
            var windowsTask = WindowsTaskKey(task) is not null;
            var inMicrosoftFolder = windowsTask || task.FullPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);
            if (target is not null && ScanPaths.IsUnder(target, windir) && !inMicrosoftFolder)
            {
                continue;
            }
            var name = ScanPaths.FileName(task.FullPath.Replace('\\', '/'));
            Builder? b;
            if (inMicrosoftFolder)
            {
                // Windows' own tasks are never folded into a third-party product. Soft Landing tasks also get their own item key.
                var pre = "mstask:" + task.FullPath;
                if (!builders.TryGetValue(pre, out b))
                {
                    b = new Builder { Key = pre, Unowned = true, ItemKey = WindowsTaskKey(task) };
                    builders[pre] = b;
                }
                if (windowsTask)
                {
                    name = StripInstanceGuid(name);
                }
            }
            else
            {
                b = Owner(target, name, name);
            }
            if (b is null)
            {
                continue;
            }
            var byUser = task.Author.StartsWith(inv.MachineName + "\\", StringComparison.OrdinalIgnoreCase)
                || (inv.UserName.Length > 0 && task.Author.Equals(inv.UserName, StringComparison.OrdinalIgnoreCase))
                || (task.Author.Length == 0 && target is not null && ScanPaths.IsScript(target));
            var authored = byUser || (target is not null && IsUserPath(target, inv));
            b.Entries.Add((new ScanEntryRef("task", task.FullPath, task.Enabled), new ScanSource { Kind = ScanSourceKinds.Task, Detail = "Scheduled task: " + task.FullPath, Enabled = task.Enabled }, target, authored, true, name));
            b.SystemContext |= task.RunsAsSystem;
            b.MicrosoftEntry |= inMicrosoftFolder;
            if (target is not null && !inMicrosoftFolder)
            {
                b.Paths.Add(target);
                b.Registered.Add(target);
            }
        }

        foreach (var svc in inv.Services)
        {
            var target = ScanPaths.ServiceExe(Expand(svc.ImagePath, inv), windir);
            if (ScanPaths.IsUnder(target, windir))
            {
                continue;
            }
            var b = Owner(target, svc.DisplayName, svc.Name);
            if (b is null)
            {
                continue;
            }
            b.Entries.Add((new ScanEntryRef("service", svc.Name, svc.Enabled), new ScanSource { Kind = ScanSourceKinds.Service, Detail = "Service: " + svc.Name, Enabled = svc.Enabled }, target, false, true, svc.DisplayName));
            b.SystemContext |= svc.RunsAsSystem;
            b.LaunchProtected |= svc.LaunchProtected;
            b.Registered.Add(target);
            b.ServiceName ??= svc.Name;
            if (b.Unowned)
            {
                b.DisplayLabel ??= svc.DisplayName;
            }
            b.Paths.Add(target);
        }

        foreach (var proc in inv.Processes)
        {
            if (string.IsNullOrEmpty(proc.Path) || ScanPaths.IsUnder(proc.Path, windir))
            {
                continue;
            }
            var b = Owner(proc.Path, proc.Name, proc.Name);
            if (b is null)
            {
                continue;
            }
            b.Processes.Add(proc);
            b.Paths.Add(proc.Path);
        }

        var names = inv.Processes.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Name);
        var groups = new List<ScanGroup>(builders.Count);
        foreach (var b in builders.Values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            groups.Add(Finish(b, inv, platform, names, timings, freshSigners));
        }
        var merged = new Dictionary<string, ScanGroup>(StringComparer.Ordinal);
        foreach (var g in groups)
        {
            if (merged.TryGetValue(g.Item.Key, out var existing))
            {
                if (existing.Item.IsMicrosoft == g.Item.IsMicrosoft)
                {
                    MergeInto(existing, g);
                    continue;
                }
                // A third-party item that shares a key with a Windows task must not inherit its status or hide its orphan flag.
                var windows = existing.Item.IsMicrosoft ? existing : g;
                var other = existing.Item.IsMicrosoft ? g : existing;
                merged.Remove(existing.Item.Key);
                windows.Item.Key = "mstask:" + windows.Entries[0].Id.ToLowerInvariant();
                merged[windows.Item.Key] = windows;
                merged[other.Item.Key] = other;
            }
            else
            {
                merged[g.Item.Key] = g;
            }
        }
        return merged.Values.ToList();
    }

    /// <summary>The item key of a Soft Landing task Windows registered for a user, or null for anything else. The shape is a user SID folder, a COM handler action with no exe, and no author; the SID stays in the key so each user's copy is its own item.</summary>
    internal static string? WindowsTaskKey(ScanTaskEntry task)
    {
        var parts = task.FullPath.Split('\\');
        if (parts.Length != 4 || parts[0].Length != 0 || !parts[1].Equals("SoftLanding", StringComparison.OrdinalIgnoreCase)
            || !UserSid().IsMatch(parts[2]) || parts[3].Length == 0
            || !task.Command.StartsWith("comhandler:", StringComparison.OrdinalIgnoreCase) || task.Author.Trim().Length != 0)
        {
            return null;
        }
        return ("wintask:\\softlanding\\" + parts[2] + "\\" + StripInstanceGuid(parts[3])).ToLowerInvariant();
    }

    /// <summary>The item key a stored Soft Landing task path maps to, for carrying old items over; null when the path does not have the shape.</summary>
    internal static string? WindowsTaskKeyForPath(string fullPath) =>
        WindowsTaskKey(new ScanTaskEntry(fullPath, "", "comhandler:", "", true, false));

    [System.Text.RegularExpressions.GeneratedRegex(@"^S-1-5(-[0-9]+)+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex UserSid();

    /// <summary>Windows recreates some tasks under a fresh GUID suffix; dropping it keeps one identity across the rebuilds.</summary>
    internal static string StripInstanceGuid(string name)
    {
        var m = InstanceGuid().Match(name);
        return m.Success && m.Index > 0 ? name[..m.Index] : name;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[-_ ]?\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex InstanceGuid();

    internal static void MergeInto(ScanGroup into, ScanGroup other)
    {
        into.Entries.AddRange(other.Entries);
        into.Programs.AddRange(other.Programs);
        into.Item.Sources.AddRange(other.Item.Sources);
        into.Item.MemMb += other.Item.MemMb;
        into.Item.StartupEnabled |= other.Item.StartupEnabled;
        into.Item.HasStartupEntries |= other.Item.HasStartupEntries;
        into.Item.HasUninstaller |= other.Item.HasUninstaller;
        into.Item.HasStoreApp |= other.Item.HasStoreApp;
        into.Item.HasRunning |= other.Item.HasRunning;
        into.Item.IsDriver |= other.Item.IsDriver;
        into.Item.IsMicrosoft |= other.Item.IsMicrosoft;
        into.Item.IsSecurity |= other.Item.IsSecurity;
        into.Item.UserScoped |= other.Item.UserScoped;
        into.Item.RunsAsSystem |= other.Item.RunsAsSystem;
        into.Item.MissingFile |= other.Item.MissingFile;
        into.Item.StartupEntryKinds = into.Item.StartupEntryKinds.Union(other.Item.StartupEntryKinds).ToList();
        into.Item.LocalClass = MostProtective(into.Item.LocalClass, other.Item.LocalClass);
        into.IsNexus |= other.IsNexus;
        into.IsMicrosoft |= other.IsMicrosoft;
        into.Processes.AddRange(other.Processes);
        into.StopTargets.AddRange(other.StopTargets);
        foreach (var n in other.ProcessNames)
        {
            into.ProcessNames.Add(n);
        }
    }

    private static string? MostProtective(string? a, string? b) =>
        a == ScanLocalClass.Nexus || b == ScanLocalClass.Nexus ? ScanLocalClass.Nexus
        : a == ScanLocalClass.Yours || b == ScanLocalClass.Yours ? ScanLocalClass.Yours
        : null;

    private static ScanGroup Finish(Builder b, ScanInventory inv, IScanPlatform platform, Dictionary<int, string> names, ScanTimings? timings, bool freshSigners)
    {
        var windir = inv.WindowsDir;
        var paths = b.Paths.Where(p => ScanPaths.IsRooted(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
        var signer = ScanSignerInfo.Unknown;
        var sawUnsigned = false;
        foreach (var path in paths)
        {
            var readStart = timings is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            var info = freshSigners ? platform.ReadSignerFresh(path) : platform.ReadSigner(path);
            timings?.Add("signer", System.Diagnostics.Stopwatch.GetTimestamp() - readStart);
            if (info.State == ScanSignStates.Signed)
            {
                signer = info;
                sawUnsigned = false;
                break;
            }
            sawUnsigned |= info.State == ScanSignStates.Unsigned;
        }
        if (signer.State != ScanSignStates.Signed && sawUnsigned)
        {
            signer = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        }

        var primaryPath = paths.FirstOrDefault();
        var exeName = primaryPath is not null ? ScanPaths.FileName(primaryPath) : (b.Entries.FirstOrDefault().Label ?? b.Name);
        var hasProgram = b.Programs.Count > 0;
        var name = hasProgram ? b.Name : (b.DisplayLabel ?? b.Entries.FirstOrDefault().Label ?? Strip(exeName));
        var publisher = hasProgram ? b.Publisher : (signer.Signer ?? "");
        var key = hasProgram ? b.Key : b.ItemKey ?? ScanKey.ForUnowned(signer.Signer, exeName, name);
        var startupEntries = b.Entries.Where(e => e.Startup).ToList();

        var microsoft = b.MicrosoftEntry
            || ScanKey.NormalizePublisher(publisher).Contains("microsoft", StringComparison.Ordinal)
            || ScanKey.NormalizePublisher(signer.Signer).Contains("microsoft", StringComparison.Ordinal)
            || paths.Any(p => ScanPaths.IsUnder(p, windir));
        var nexus = paths.Any(platform.IsOwnExecutable)
            || string.Equals(b.ServiceName, "NexusService", StringComparison.OrdinalIgnoreCase)
            || (hasProgram && ScanKey.NormalizePublisher(publisher) is "nexus" or "hello nexus" && ScanKey.NormalizeProduct(name).StartsWith("nexus", StringComparison.Ordinal));
        var yours = !hasProgram && !nexus && !microsoft && b.Entries.Count > 0
            && b.Entries.All(e => e.UserAuthored) && signer.State != ScanSignStates.Signed;

        var item = new ScanItem
        {
            Key = key,
            Name = name,
            Publisher = publisher,
            Signer = signer.Signer,
            Signed = signer.State == ScanSignStates.Signed,
            SignState = signer.State,
            RunsAsSystem = b.SystemContext,
            ExeName = exeName,
            LocalClass = nexus ? ScanLocalClass.Nexus : yours ? ScanLocalClass.Yours : null,
            StartupEnabled = startupEntries.Any(e => e.Ref.Enabled),
            MemMb = Math.Round(b.Processes.Sum(p => p.MemoryMb), 1),
        };
        if (b.Programs.Any(p => !p.IsStoreApp))
        {
            item.Kinds.Add(ScanKinds.App);
            item.PrimaryKind = ScanKinds.App;
            item.Sources.Add(new ScanSource { Kind = ScanSourceKinds.Program, Detail = "Installed program" });
        }
        if (b.Programs.Any(p => p.IsStoreApp))
        {
            item.Kinds.Add(ScanKinds.StoreApp);
            item.Sources.Add(new ScanSource { Kind = ScanSourceKinds.StoreApp, Detail = "Microsoft Store app" });
            if (item.Kinds.Count == 1)
            {
                item.PrimaryKind = ScanKinds.StoreApp;
            }
        }
        AddKind(item, b.Entries.Any(e => e.Ref.Kind == "service"), ScanKinds.Service);
        AddKind(item, b.Entries.Any(e => e.Ref.Kind == "task"), ScanKinds.Task);
        AddKind(item, b.Entries.Any(e => e.Ref.Kind.StartsWith("run", StringComparison.Ordinal) || e.Ref.Kind.StartsWith("startup-folder", StringComparison.Ordinal)), ScanKinds.Startup);
        AddKind(item, b.Processes.Count > 0, ScanKinds.Process);
        if (!hasProgram)
        {
            item.PrimaryKind = item.Kinds.Count > 0 ? item.Kinds[0] : ScanKinds.Process;
        }
        foreach (var e in b.Entries)
        {
            item.Sources.Add(e.Source);
        }

        item.MissingFile = b.Entries.Any(e => e.Target is { } t && ScanPaths.IsRooted(t) && !t.Contains('%', StringComparison.Ordinal) && !platform.FileExists(t));
        item.Orphan = !hasProgram && startupEntries.Count > 0 && !microsoft && !nexus && !yours;
        item.IsMicrosoft = microsoft;
        item.IsSecurity = b.LaunchProtected || ScanSecurityVendors.IsSecurityVendor(
            publisher, signer.Signer, name, b.Entries.Where(e => e.Ref.Kind == "service").SelectMany(e => new[] { e.Ref.Id, e.Label }).ToArray());
        item.IsDriver = b.Programs.Any(IsDriverProgram)
            || (b.Entries.Any(e => e.Ref.Kind == "service") && ScanSecurityVendors.IsDriverVendor(publisher, signer.Signer));
        item.StartupEntryKinds = startupEntries.Select(e => e.Ref.Kind).Distinct(StringComparer.Ordinal).ToList();
        item.UserScoped = b.Entries.Any(e => e.Ref.Kind is "run-user" or "startup-folder-user") || b.Programs.Any(p => !p.IsStoreApp && !p.FromMachine);
        item.HasStartupEntries = startupEntries.Count > 0;
        item.HasUninstaller = b.Programs.Any(p => !p.IsStoreApp && (!string.IsNullOrWhiteSpace(p.UninstallString) || !string.IsNullOrWhiteSpace(p.QuietUninstallString)));
        item.HasStoreApp = b.Programs.Any(p => p.IsStoreApp && !string.IsNullOrEmpty(p.PackageFullName));
        var stopTargets = StopTargetsOf(b, inv);
        item.HasRunning = stopTargets.Count > 0 || b.Entries.Any(e => e.Ref.Kind == "service");
        var disk = b.Programs.Where(p => p.DiskMb is > 0).Select(p => p.DiskMb!.Value).ToList();
        item.DiskMb = disk.Count > 0 ? Math.Round(disk.Max(), 1) : null;

        var first = b.Processes.OrderBy(p => p.Pid).FirstOrDefault(p => p.ParentPid > 0);
        if (first is not null && names.TryGetValue(first.ParentPid, out var parent))
        {
            item.Parent = parent;
        }

        var group = new ScanGroup(item) { IsNexus = nexus, IsMicrosoft = microsoft };
        group.Processes.AddRange(b.Processes);
        group.StopTargets.AddRange(stopTargets);
        group.UserProfile = inv.UserProfile;
        group.Entries.AddRange(b.Entries.Select(e => e.Ref));
        group.Programs.AddRange(b.Programs);
        foreach (var p in b.Processes)
        {
            group.ProcessNames.Add(p.Name);
        }
        return group;
    }

    private static bool IsDriverProgram(ScanProgram p) =>
        p.Name.Contains("driver", StringComparison.OrdinalIgnoreCase)
        || new[] { p.UninstallString, p.QuietUninstallString, p.InstallLocation, p.IconPath }.Any(v =>
            v is not null && (v.Contains("DriverStore", StringComparison.OrdinalIgnoreCase) || v.Contains("DrvInst", StringComparison.OrdinalIgnoreCase)
                || v.Contains("DIFxApp", StringComparison.OrdinalIgnoreCase) || v.Contains("pnputil", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Only processes whose exact image is one the product registered, or that sit beside one, in the user's session; a folder with no registered exe claims nothing.</summary>
    private static List<ScanStopTarget> StopTargetsOf(Builder b, ScanInventory inv)
    {
        var registeredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var exe in b.Registered)
        {
            var dir = ScanPaths.Directory(exe);
            if (!ScanPaths.IsGenericFolder(dir))
            {
                registeredDirs.Add(dir);
            }
        }
        var targets = new List<ScanStopTarget>();
        foreach (var p in b.Processes)
        {
            if (p.Path is null || !p.InUserSession || p.StartTicks == 0 || p.Pid == Environment.ProcessId)
            {
                continue;
            }
            if (b.Registered.Contains(p.Path) || registeredDirs.Contains(ScanPaths.Directory(p.Path)))
            {
                targets.Add(new ScanStopTarget(p.Pid, p.Path, p.StartTicks));
            }
        }
        return targets;
    }

    private static void AddKind(ScanItem item, bool present, string kind)
    {
        if (present && !item.Kinds.Contains(kind))
        {
            item.Kinds.Add(kind);
        }
    }

    private static string Strip(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;

    private static bool IsUserPath(string path, ScanInventory inv) =>
        !string.IsNullOrEmpty(inv.UserProfile) && ScanPaths.IsUnder(path, inv.UserProfile);

    private static Builder? FuzzyOwner(string folderKey, Dictionary<string, Builder> builders)
    {
        var k = folderKey.Replace(" ", "", StringComparison.Ordinal);
        if (k.Length <= 3)
        {
            return null;
        }
        foreach (var b in builders.Values.Where(x => !x.Unowned).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var pub = ScanKey.NormalizePublisher(b.Publisher).Replace(" ", "", StringComparison.Ordinal);
            var product = ScanKey.NormalizeProduct(b.Name).Replace(" ", "", StringComparison.Ordinal);
            if (pub.StartsWith(k, StringComparison.Ordinal) || (pub.Length >= 4 && k.StartsWith(pub, StringComparison.Ordinal)) || product.StartsWith(k, StringComparison.Ordinal))
            {
                return b;
            }
        }
        return null;
    }

    private static Builder? ByName(string name, Dictionary<string, Builder> builders)
    {
        var dot = name.LastIndexOf('.');
        var bare = dot > 0 && name.Length - dot <= 5 ? name[..dot] : name;
        var n = ScanKey.NormalizeProduct(bare).Replace(" ", "", StringComparison.Ordinal);
        if (n.Length < 4)
        {
            return null;
        }
        Builder? best = null;
        var bestLen = 0;
        foreach (var b in builders.Values.Where(x => !x.Unowned))
        {
            var product = ScanKey.NormalizeProduct(b.Name).Replace(" ", "", StringComparison.Ordinal);
            if (product.Length >= 4 && n.StartsWith(product, StringComparison.Ordinal) && product.Length > bestLen)
            {
                best = b;
                bestLen = product.Length;
            }
        }
        return best;
    }

    private static string? Expand(string? value, ScanInventory inv)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }
        var text = value;
        if (!string.IsNullOrEmpty(inv.UserProfile))
        {
            var profile = inv.UserProfile.TrimEnd('\\');
            text = text.Replace("%USERPROFILE%", profile, StringComparison.OrdinalIgnoreCase)
                .Replace("%APPDATA%", profile + @"\AppData\Roaming", StringComparison.OrdinalIgnoreCase)
                .Replace("%LOCALAPPDATA%", profile + @"\AppData\Local", StringComparison.OrdinalIgnoreCase);
        }
        return Environment.ExpandEnvironmentVariables(text);
    }
}
