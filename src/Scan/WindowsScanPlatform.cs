#if WINDOWS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.Win32;
using Nexus.Service.Lifecycle;
using Nexus.Service.Platform.Windows;
using Nexus.Service.Update;

namespace Nexus.Service.Scan;

/// <summary>Reads the inventory from the registry, the Task Scheduler store and the process table, and makes the reversible startup changes.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsScanPlatform : IScanPlatform
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UserUninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MachineRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Machine32Run = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string UserRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string PackagesPath = @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";
    private const int MaxPrograms = 4000;
    private const int MaxStoreApps = 1500;
    private const int MaxTasks = 4000;
    private const int MaxProcesses = 1500;
    private const long MaxTaskFileBytes = 512 * 1024;
    private const int ServiceStartAuto = 2;
    private const int ServiceStartDemand = 3;

    private readonly Dictionary<string, ScanSignerInfo> _signers = new(StringComparer.OrdinalIgnoreCase);
    private List<string?>? _own;

    public bool Supported => true;

    public ScanInventory Collect(IReadOnlyList<ScanProcessSeed> processes, IReadOnlyCollection<string> trackedEntries, CancellationToken ct)
    {
        var previous = Thread.CurrentThread.Priority;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception ex) when (ex is ThreadStateException or InvalidOperationException)
        {
        }
        try
        {
            lock (_signers)
            {
                _signers.Clear();
            }
            var sid = ConsoleUserSid.Resolve(UserRun, quietIfHiveMissing: true);
            var profile = ConsoleUserSid.ResolveProfilePath();
            var inventory = new ScanInventory
            {
                UserName = profile is null ? "" : ScanPaths.FileName(profile),
                MachineName = Environment.MachineName,
                UserProfile = profile,
                WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            };
            var tracked = new HashSet<string>(trackedEntries, StringComparer.OrdinalIgnoreCase);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            ReadPrograms(inventory, machine, sid, ct);
            ReadStoreApps(inventory, machine, ct);
            ReadRunEntries(inventory, machine, sid, profile, ct);
            ReadTasks(inventory, tracked, ct);
            ReadServices(inventory, machine, tracked, ct);
            ReadProcesses(inventory, processes, ct);
            return inventory;
        }
        finally
        {
            try
            {
                Thread.CurrentThread.Priority = previous;
            }
            catch (Exception ex) when (ex is ThreadStateException or InvalidOperationException)
            {
            }
        }
    }

    public ScanSignerInfo ReadSigner(string path)
    {
        lock (_signers)
        {
            if (_signers.TryGetValue(path, out var cached))
            {
                return cached;
            }
        }
        var info = ReadSignerUncached(path);
        lock (_signers)
        {
            _signers[path] = info;
        }
        return info;
    }

    public bool FileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool IsOwnExecutable(string path)
    {
        try
        {
            _own ??= OwnNexusExe.Known();
            return OwnNexusExe.IsOwn(path, _own) || OwnNexusExe.HasOurPayload(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public ScanStartupRecordEntry? DisableEntry(ScanEntryRef entry)
    {
        try
        {
            switch (entry.Kind)
            {
                case "task":
                    return TaskSchedulerCom.SetEnabled(entry.Id, false) is true ? new ScanStartupRecordEntry { Kind = entry.Kind, Id = entry.Id, PreviousEnabled = true } : null;
                case "service":
                    return DisableService(entry);
                default:
                    return DisableApproved(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Platform.ServiceLog.Warn($"[scan] disable failed for {entry.Kind}: {ex.GetType().Name}");
            return null;
        }
    }

    public bool RestoreEntry(ScanStartupRecordEntry record)
    {
        try
        {
            switch (record.Kind)
            {
                case "task":
                    return TaskSchedulerCom.SetEnabled(record.Id, true) is not null;
                case "service":
                    return RestoreService(record);
                default:
                    return RestoreApproved(record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Platform.ServiceLog.Warn($"[scan] restore failed for {record.Kind}: {ex.GetType().Name}");
            return false;
        }
    }

    public ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher)
    {
        var signer = ScanUninstallRules.IsMsiexec(plan.Exe) ? ScanSignerInfo.Unknown : ReadSigner(plan.Exe);
        var chainValid = false;
        if (signer.State == ScanSignStates.Signed)
        {
            try
            {
                UpdateIntegrity.VerifyTrustChain(plan.Exe, revocation: false);
                chainValid = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                chainValid = false;
            }
        }
        var (allowed, elevated, reason) = ScanUninstallRules.Decide(plan, signer, chainValid, publisher);
        if (!allowed)
        {
            return new ScanLaunchResult(false, false, reason);
        }
        var command = $"\"{plan.Exe}\" {plan.Arguments}".Trim();
        var ran = UserHelperBootstrapper.RunInUserSession(command, "scan-uninstall", "NexusScanUninstall", elevated);
        return ran ? new ScanLaunchResult(true, elevated, null) : new ScanLaunchResult(false, false, "could not start the uninstaller in the user session");
    }

    private readonly HashSet<string> _removedPackages = new(StringComparer.OrdinalIgnoreCase);

    public bool IsInstalled(ScanProgram program)
    {
        if (program.IsStoreApp)
        {
            if (program.PackageFullName is not { } full)
            {
                return false;
            }
            lock (_removedPackages)
            {
                if (_removedPackages.Contains(full))
                {
                    return false;
                }
            }
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey($@"{PackagesPath}\{full}");
            return key is not null;
        }
        var sid = ConsoleUserSid.Resolve(UserRun, quietIfHiveMissing: true);
        var inventory = new ScanInventory();
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        ReadPrograms(inventory, hklm, sid, CancellationToken.None);
        return inventory.Programs.Any(p =>
            string.Equals(p.Name, program.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Publisher, program.Publisher, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids)
    {
        var running = new List<int>();
        foreach (var pid in pids)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (!process.HasExited)
                {
                    running.Add(pid);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        return running;
    }

    public int Stop(IReadOnlyList<int> pids, IReadOnlyList<string> services)
    {
        var ended = 0;
        foreach (var name in services)
        {
            if (WindowsServiceController.StopService(name) == ServiceStopResult.Stopped)
            {
                ended++;
            }
        }
        foreach (var pid in pids)
        {
            if (pid == Environment.ProcessId)
            {
                continue;
            }
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                process.Kill();
                if (process.WaitForExit(3000))
                {
                    ended++;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        return ended;
    }

    public ScanLaunchResult RemoveStoreApp(string packageFullName)
    {
        var profile = ConsoleUserSid.ResolveProfilePath();
        var exe = Environment.ProcessPath;
        if (!ScanStorePackage.IsValidFullName(packageFullName) || profile is null || exe is null)
        {
            return new ScanLaunchResult(false, false, "the package cannot be removed from here");
        }
        var resultFile = Path.Combine(profile, @"AppData\Local\Temp", "nexus-scan-" + Guid.NewGuid().ToString("N") + ".result");
        var command = $"\"{exe}\" {ScanAppxRemover.Flag} {packageFullName} \"{resultFile}\"";
        if (!UserHelperBootstrapper.RunInUserSession(command, "scan-appx", "NexusScanAppx"))
        {
            return new ScanLaunchResult(false, false, "could not start the remover in the user session");
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(resultFile))
            {
                string outcome;
                try
                {
                    outcome = File.ReadAllText(resultFile).Trim();
                    File.Delete(resultFile);
                }
                catch (IOException)
                {
                    Thread.Sleep(200);
                    continue;
                }
                if (outcome == "ok")
                {
                    lock (_removedPackages)
                    {
                        _removedPackages.Add(packageFullName);
                    }
                    return new ScanLaunchResult(true, false, null);
                }
                return new ScanLaunchResult(false, false, outcome.StartsWith("error:", StringComparison.Ordinal) ? outcome[6..] : "the package was not removed");
            }
            Thread.Sleep(500);
        }
        return new ScanLaunchResult(false, false, "the remover did not answer");
    }

    public (bool Created, string? Note) CreateRestorePoint(string description) => SystemRestore.Create(description);

    private static ScanSignerInfo ReadSignerUncached(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return ScanSignerInfo.Unknown;
            }
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
            }
            using var cert = AuthenticodeSigner.TryGetSignerCertificate(path);
            if (cert is null)
            {
                return new ScanSignerInfo(ScanSignStates.Unsigned, null);
            }
            var name = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            return new ScanSignerInfo(ScanSignStates.Signed, string.IsNullOrWhiteSpace(name) ? null : name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return ScanSignerInfo.Unknown;
        }
    }

    private static void ReadPrograms(ScanInventory inventory, RegistryKey machine, string? sid, CancellationToken ct)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = baseKey.OpenSubKey(UninstallPath);
            ReadUninstallRoot(inventory, root, ct);
        }
        if (sid is not null)
        {
            using var root = Registry.Users.OpenSubKey($@"{sid}\{UserUninstallPath}");
            ReadUninstallRoot(inventory, root, ct);
        }
    }

    private static void ReadUninstallRoot(ScanInventory inventory, RegistryKey? root, CancellationToken ct)
    {
        if (root is null)
        {
            return;
        }
        foreach (var name in root.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();
            if (inventory.Programs.Count >= MaxPrograms)
            {
                return;
            }
            using var key = root.OpenSubKey(name);
            if (key?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display))
            {
                continue;
            }
            if (key.GetValue("SystemComponent") is int system && system == 1)
            {
                continue;
            }
            if (key.GetValue("ParentKeyName") is not null)
            {
                continue;
            }
            if (key.GetValue("ReleaseType") is string release
                && release is "Update" or "Hotfix" or "Security Update" or "Update Rollup" or "Service Pack")
            {
                continue;
            }
            inventory.Programs.Add(new ScanProgram(
                display,
                key.GetValue("Publisher") as string ?? "",
                key.GetValue("InstallLocation") as string,
                key.GetValue("UninstallString") as string,
                key.GetValue("DisplayIcon") as string,
                IsStoreApp: false)
            {
                QuietUninstallString = key.GetValue("QuietUninstallString") as string,
                DiskMb = key.GetValue("EstimatedSize") is int kb && kb > 0 ? Math.Round(kb / 1024.0, 1) : null,
            });
        }
    }

    private static void ReadStoreApps(ScanInventory inventory, RegistryKey machine, CancellationToken ct)
    {
        using var root = machine.OpenSubKey(PackagesPath);
        if (root is null)
        {
            return;
        }
        var added = 0;
        foreach (var fullName in root.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();
            if (added >= MaxStoreApps)
            {
                return;
            }
            var parts = fullName.Split('_');
            if (parts.Length < 5 || parts[3].Length > 0 || parts[0].StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                || parts[0].StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) || parts[0].StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            using var key = root.OpenSubKey(fullName);
            if (key?.GetValue("Path") is not string path || string.IsNullOrWhiteSpace(path))
            {
                continue;
            }
            ScanAppxManifest.Parsed? manifest;
            try
            {
                using var stream = File.Open(Path.Combine(path, "AppxManifest.xml"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                manifest = ScanAppxManifest.Parse(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (manifest is null || manifest.Framework || manifest.PublisherSubject.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            inventory.Programs.Add(new ScanProgram(manifest.DisplayName, manifest.Publisher, path, null, null, IsStoreApp: true)
            {
                PackageFullName = fullName,
                DiskMb = DirectorySizeMb(path),
            });
            added++;
        }
    }

    private const int MaxSizedFiles = 4000;

    /// <summary>Folder size in MB, null when the folder holds more files than the cap or cannot be read.</summary>
    private static double? DirectorySizeMb(string path)
    {
        try
        {
            long total = 0;
            var count = 0;
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (++count > MaxSizedFiles)
                {
                    return null;
                }
                total += file.Length;
            }
            return Math.Round(total / 1048576.0, 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ReadRunEntries(ScanInventory inventory, RegistryKey machine, string? sid, string? profile, CancellationToken ct)
    {
        ReadRunKey(inventory, machine.OpenSubKey(MachineRun), machine.OpenSubKey(ApprovedRoot + "Run"), "run-machine");
        ReadRunKey(inventory, machine.OpenSubKey(Machine32Run), machine.OpenSubKey(ApprovedRoot + "Run32"), "run-machine32");
        if (sid is not null)
        {
            ReadRunKey(inventory, Registry.Users.OpenSubKey($@"{sid}\{UserRun}"), Registry.Users.OpenSubKey($@"{sid}\{ApprovedRoot}Run"), "run-user");
        }
        ct.ThrowIfCancellationRequested();
        var common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs\Startup");
        ReadStartupFolder(inventory, common, machine.OpenSubKey(ApprovedRoot + "StartupFolder"), "startup-folder-machine");
        if (profile is not null && sid is not null)
        {
            var user = Path.Combine(profile, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
            ReadStartupFolder(inventory, user, Registry.Users.OpenSubKey($@"{sid}\{ApprovedRoot}StartupFolder"), "startup-folder-user");
        }
    }

    private static void ReadRunKey(ScanInventory inventory, RegistryKey? run, RegistryKey? approved, string kind)
    {
        using (run)
        using (approved)
        {
            if (run is null)
            {
                return;
            }
            foreach (var name in run.GetValueNames())
            {
                if (name.Length == 0 || run.GetValueKind(name) is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
                {
                    continue;
                }
                if (run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command && !string.IsNullOrWhiteSpace(command))
                {
                    inventory.Runs.Add(new ScanRunEntry(kind, name, command, IsApproved(approved, name)));
                }
            }
        }
    }

    private static void ReadStartupFolder(ScanInventory inventory, string folder, RegistryKey? approved, string kind)
    {
        using (approved)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    return;
                }
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    if (!name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        inventory.Runs.Add(new ScanRunEntry(kind, name, "\"" + file + "\"", IsApproved(approved, name)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsApproved(RegistryKey? approved, string name) =>
        approved?.GetValue(name) is not byte[] record || record.Length == 0 || (record[0] & 1) == 0;

    private static void ReadTasks(ScanInventory inventory, HashSet<string> tracked, CancellationToken ct)
    {
        var root = Path.Combine(Environment.SystemDirectory, "Tasks");
        if (!Directory.Exists(root))
        {
            return;
        }
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0 && inventory.Tasks.Count < MaxTasks)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (!(dir == root && Path.GetFileName(sub).Equals("Microsoft", StringComparison.OrdinalIgnoreCase)))
                    {
                        pending.Push(sub);
                    }
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var info = new FileInfo(file);
                    if (info.Length > MaxTaskFileBytes)
                    {
                        continue;
                    }
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (ScanTaskXml.Parse(stream) is not { Command.Length: > 0 } parsed)
                    {
                        continue;
                    }
                    var full = "\\" + Path.GetRelativePath(root, file).Replace('/', '\\');
                    if (parsed.Enabled || tracked.Contains(full))
                    {
                        inventory.Tasks.Add(new ScanTaskEntry(full, parsed.Author, parsed.Command, parsed.Arguments, parsed.Enabled, parsed.RunsAsSystem));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void ReadServices(ScanInventory inventory, RegistryKey machine, HashSet<string> tracked, CancellationToken ct)
    {
        using var root = machine.OpenSubKey(ServicesPath);
        if (root is null)
        {
            return;
        }
        foreach (var name in root.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();
            using var key = root.OpenSubKey(name);
            if (key?.GetValue("Type") is not int type || (type & 0x30) == 0 || key.GetValue("Start") is not int start)
            {
                continue;
            }
            if (start != ServiceStartAuto && !tracked.Contains(name))
            {
                continue;
            }
            if (key.GetValue("ImagePath") is not string image || string.IsNullOrWhiteSpace(image))
            {
                continue;
            }
            var account = key.GetValue("ObjectName") as string;
            var system = string.IsNullOrEmpty(account) || account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
                || account.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase);
            var display = key.GetValue("DisplayName") as string;
            if (string.IsNullOrWhiteSpace(display) || display.StartsWith('@'))
            {
                display = name;
            }
            inventory.Services.Add(new ScanServiceEntry(name, display, image, start == ServiceStartAuto, system));
        }
    }

    private static void ReadProcesses(ScanInventory inventory, IReadOnlyList<ScanProcessSeed> seeds, CancellationToken ct)
    {
        var parents = ProcessParents.Read();
        foreach (var seed in seeds.Take(MaxProcesses))
        {
            ct.ThrowIfCancellationRequested();
            parents.TryGetValue(seed.Pid, out var parent);
            inventory.Processes.Add(new ScanProcessEntry(seed.Pid, parent, seed.Name, OwnNexusExe.ImagePath(seed.Pid), seed.MemoryMb));
        }
    }

    private static (RegistryKey? Root, string Path, bool OwnsRoot) ApprovedLocation(string kind)
    {
        switch (kind)
        {
            case "run-machine":
                return (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), ApprovedRoot + "Run", true);
            case "run-machine32":
                return (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), ApprovedRoot + "Run32", true);
            case "startup-folder-machine":
                return (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), ApprovedRoot + "StartupFolder", true);
            case "run-user":
            case "startup-folder-user":
                var sid = ConsoleUserSid.Resolve(UserRun, quietIfHiveMissing: true);
                var leaf = kind == "run-user" ? "Run" : "StartupFolder";
                return sid is null ? (null, "", false) : (Registry.Users, $@"{sid}\{ApprovedRoot}{leaf}", false);
            default:
                return (null, "", false);
        }
    }

    private static ScanStartupRecordEntry? DisableApproved(ScanEntryRef entry)
    {
        var (root, path, owns) = ApprovedLocation(entry.Kind);
        if (root is null)
        {
            return null;
        }
        try
        {
            using var approved = root.CreateSubKey(path, writable: true);
            if (approved is null)
            {
                return null;
            }
            var previous = approved.GetValue(entry.Id);
            approved.SetValue(entry.Id, DisabledRecord(), RegistryValueKind.Binary);
            if (approved.GetValue(entry.Id) is not byte[] now || now.Length == 0 || (now[0] & 1) == 0)
            {
                return null;
            }
            return new ScanStartupRecordEntry
            {
                Kind = entry.Kind,
                Id = entry.Id,
                PreviousApproved = previous is byte[] bytes ? Convert.ToBase64String(bytes) : null,
            };
        }
        finally
        {
            if (owns)
            {
                root.Dispose();
            }
        }
    }

    private static bool RestoreApproved(ScanStartupRecordEntry record)
    {
        var (root, path, owns) = ApprovedLocation(record.Kind);
        if (root is null)
        {
            return false;
        }
        try
        {
            using var approved = root.CreateSubKey(path, writable: true);
            if (approved is null)
            {
                return false;
            }
            if (record.PreviousApproved is null)
            {
                approved.DeleteValue(record.Id, throwOnMissingValue: false);
            }
            else
            {
                approved.SetValue(record.Id, Convert.FromBase64String(record.PreviousApproved), RegistryValueKind.Binary);
            }
            return true;
        }
        finally
        {
            if (owns)
            {
                root.Dispose();
            }
        }
    }

    // Task Manager's disabled record: an odd flag word followed by the time it was disabled.
    private static byte[] DisabledRecord()
    {
        var record = new byte[12];
        record[0] = 3;
        BitConverter.TryWriteBytes(record.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());
        return record;
    }

    private static ScanStartupRecordEntry? DisableService(ScanEntryRef entry)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey($@"{ServicesPath}\{entry.Id}");
        if (key?.GetValue("Start") is not int start || start != ServiceStartAuto)
        {
            return null;
        }
        var delayed = key.GetValue("DelayedAutostart") is int d && d == 1;
        if (!ServiceConfig.SetStart(entry.Id, ServiceStartDemand))
        {
            return null;
        }
        using var after = machine.OpenSubKey($@"{ServicesPath}\{entry.Id}");
        return after?.GetValue("Start") is int now && now == ServiceStartDemand
            ? new ScanStartupRecordEntry { Kind = entry.Kind, Id = entry.Id, PreviousStart = start, PreviousDelayed = delayed }
            : null;
    }

    private static bool RestoreService(ScanStartupRecordEntry record)
    {
        if (record.PreviousStart is not { } start || !ServiceConfig.SetStart(record.Id, start))
        {
            return false;
        }
        return record.PreviousDelayed is not true || ServiceConfig.SetDelayed(record.Id, true);
    }
}

[SupportedOSPlatform("windows")]
internal static class ServiceConfig
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint NoChange = 0xFFFFFFFF;
    private const uint DelayedAutoStartInfo = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedInfo
    {
        public int FDelayedAutostart;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr service, uint serviceType, uint startType, uint errorControl, string? binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? startName, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, ref DelayedInfo info);

    public static bool SetStart(string name, int startType) =>
        WithService(name, service => ChangeServiceConfigW(service, NoChange, (uint)startType, NoChange, null, null, IntPtr.Zero, null, null, null, null));

    public static bool SetDelayed(string name, bool delayed) =>
        WithService(name, service =>
        {
            var info = new DelayedInfo { FDelayedAutostart = delayed ? 1 : 0 };
            return ChangeServiceConfig2W(service, DelayedAutoStartInfo, ref info);
        });

    private static bool WithService(string name, Func<IntPtr, bool> action)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            var service = OpenServiceW(manager, name, ServiceChangeConfig);
            if (service == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                return action(service);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }
}

[SupportedOSPlatform("windows")]
internal static unsafe class ProcessParents
{
    private const uint SnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    public static Dictionary<int, int> Read()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return map;
        }
        try
        {
            var entry = default(ProcessEntry32);
            entry.Size = (uint)sizeof(ProcessEntry32);
            for (var ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
            {
                map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return map;
    }
}

[SupportedOSPlatform("windows")]
internal static unsafe class TaskSchedulerCom
{
    private static readonly Guid ClsidTaskScheduler = new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");
    private static readonly Guid IidTaskService = new("2FABA4C7-4DA9-4013-9697-20CC3FD40F85");
    private const int ClsctxInprocServer = 0x1;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    // ITaskService: GetFolder 7, Connect 10. ITaskFolder: GetTask 13. IRegisteredTask: get_Enabled 10, put_Enabled 11 (IDispatch occupies slots 3 to 6).
    private const int SlotGetFolder = 7;
    private const int SlotConnect = 10;
    private const int SlotGetTask = 13;
    private const int SlotGetEnabled = 10;
    private const int SlotPutEnabled = 11;

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct Variant
    {
        public ushort Vt;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr instance);

    /// <summary>Sets a task's Enabled flag and returns what it was before; null when the task could not be reached.</summary>
    public static bool? SetEnabled(string taskPath, bool enabled)
    {
        bool? previous = null;
        var thread = new Thread(() =>
        {
            try
            {
                previous = Run(taskPath, enabled);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                previous = null;
            }
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return thread.Join(CallTimeout) ? previous : null;
    }

    private static bool? Run(string taskPath, bool enabled)
    {
        _ = CoInitializeEx(IntPtr.Zero, 0x0);
        try
        {
            var clsid = ClsidTaskScheduler;
            var iid = IidTaskService;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var service) < 0 || service == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                var connect = (delegate* unmanaged[Stdcall]<IntPtr, Variant, Variant, Variant, Variant, int>)Slot(service, SlotConnect);
                if (connect(service, default, default, default, default) < 0)
                {
                    return null;
                }
                var folder = IntPtr.Zero;
                var root = Marshal.StringToBSTR("\\");
                try
                {
                    var getFolder = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Slot(service, SlotGetFolder);
                    if (getFolder(service, root, out folder) < 0 || folder == IntPtr.Zero)
                    {
                        return null;
                    }
                }
                finally
                {
                    Marshal.FreeBSTR(root);
                }
                try
                {
                    var task = IntPtr.Zero;
                    var name = Marshal.StringToBSTR(taskPath);
                    try
                    {
                        var getTask = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Slot(folder, SlotGetTask);
                        if (getTask(folder, name, out task) < 0 || task == IntPtr.Zero)
                        {
                            return null;
                        }
                    }
                    finally
                    {
                        Marshal.FreeBSTR(name);
                    }
                    try
                    {
                        var getEnabled = (delegate* unmanaged[Stdcall]<IntPtr, out short, int>)Slot(task, SlotGetEnabled);
                        if (getEnabled(task, out var current) < 0)
                        {
                            return null;
                        }
                        var putEnabled = (delegate* unmanaged[Stdcall]<IntPtr, short, int>)Slot(task, SlotPutEnabled);
                        if (putEnabled(task, (short)(enabled ? -1 : 0)) < 0)
                        {
                            return null;
                        }
                        if (getEnabled(task, out var after) < 0 || (after != 0) != enabled)
                        {
                            return null;
                        }
                        return current != 0;
                    }
                    finally
                    {
                        Release(task);
                    }
                }
                finally
                {
                    Release(folder);
                }
            }
            finally
            {
                Release(service);
            }
        }
        finally
        {
            CoUninitialize();
        }
    }

    private static IntPtr Slot(IntPtr instance, int index) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size);

    private static void Release(IntPtr instance)
    {
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(instance, 2);
        _ = release(instance);
    }
}

[SupportedOSPlatform("windows")]
internal static unsafe class SystemRestore
{
    private const uint BeginSystemChange = 100;
    private const uint EndSystemChange = 101;
    private const uint ApplicationUninstall = 1;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct RestorePointInfo
    {
        public uint EventType;
        public uint RestorePointType;
        public long SequenceNumber;
        public fixed char Description[256];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct StateMgrStatus
    {
        public uint Status;
        public long SequenceNumber;
    }

    [DllImport("srclient.dll", EntryPoint = "SRSetRestorePointW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetRestorePoint(ref RestorePointInfo info, out StateMgrStatus status);

    public static (bool Created, string? Note) Create(string description)
    {
        try
        {
            var info = default(RestorePointInfo);
            info.EventType = BeginSystemChange;
            info.RestorePointType = ApplicationUninstall;
            var text = description.Length > 255 ? description[..255] : description;
            for (var i = 0; i < text.Length; i++)
            {
                info.Description[i] = text[i];
            }
            if (!SetRestorePoint(ref info, out var status) || status.Status != 0)
            {
                return (false, "System Restore is off or refused the request");
            }
            var end = default(RestorePointInfo);
            end.EventType = EndSystemChange;
            end.RestorePointType = ApplicationUninstall;
            end.SequenceNumber = status.SequenceNumber;
            _ = SetRestorePoint(ref end, out _);
            return (true, status.SequenceNumber == 0 ? "Windows keeps one automatic restore point a day; the existing one stays" : null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (false, "System Restore is not available");
        }
    }
}

/// <summary>Runs in the signed-in user's session: removes one Store package for that user only and reports the outcome in a file.</summary>
[SupportedOSPlatform("windows")]
internal static class ScanAppxRemover
{
    public const string Flag = "--scan-remove-appx";

    public static int Run(string[] args)
    {
        if (args.Length < 3 || !ScanStorePackage.IsValidFullName(args[1])
            || !Path.GetFileName(args[2]).StartsWith("nexus-scan-", StringComparison.Ordinal) || !args[2].EndsWith(".result", StringComparison.Ordinal))
        {
            return 2;
        }
        string outcome;
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            var package = manager.FindPackageForUser(string.Empty, args[1]);
            if (package is null)
            {
                outcome = "error:not installed for this user";
            }
            else if (package.IsFramework || package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System
                || package.Id.Publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                outcome = "error:system package";
            }
            else
            {
                var result = manager.RemovePackageAsync(args[1], Windows.Management.Deployment.RemovalOptions.None).AsTask().GetAwaiter().GetResult();
                outcome = result.ExtendedErrorCode is { } error ? "error:removal failed (0x" + error.HResult.ToString("X8") + ")" : "ok";
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            outcome = "error:" + ex.GetType().Name;
        }
        try
        {
            File.WriteAllText(args[2], outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
        return outcome == "ok" ? 0 : 1;
    }
}
#endif
