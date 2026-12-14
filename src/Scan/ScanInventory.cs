using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.Scan;

public sealed record ScanProgram(
    string Name, string Publisher, string? InstallLocation, string? UninstallString, string? IconPath, bool IsStoreApp)
{
    public string? QuietUninstallString { get; init; }
    /// <summary>Read from the machine-wide hive, which only an administrator writes.</summary>
    public bool FromMachine { get; init; }
    public string? RegistryKeyName { get; init; }
    public bool WindowsInstaller { get; init; }
    public double? DiskMb { get; init; }
    public string? PackageFullName { get; init; }
}

/// <summary>Kind is run-machine, run-machine32, run-user, startup-folder-machine or startup-folder-user; Id is the registry value or file name.</summary>
public sealed record ScanRunEntry(string Kind, string Id, string Command, bool Enabled);

public sealed record ScanTaskEntry(
    string FullPath, string Author, string Command, string Arguments, bool Enabled, bool RunsAsSystem);

public sealed record ScanServiceEntry(string Name, string DisplayName, string ImagePath, bool Enabled, bool RunsAsSystem, bool LaunchProtected = false);

public sealed record ScanProcessSeed(int Pid, string Name, double MemoryMb);

public sealed record ScanProcessEntry(int Pid, int ParentPid, string Name, string? Path, double MemoryMb, long StartTicks = 0, bool InUserSession = true);

/// <summary>A process the item may stop: the exact image and start time it had when scanned.</summary>
public sealed record ScanStopTarget(int Pid, string Path, long StartTicks);

public sealed class ScanInventory
{
    public List<ScanProgram> Programs { get; init; } = new();
    public List<ScanRunEntry> Runs { get; init; } = new();
    public List<ScanTaskEntry> Tasks { get; init; } = new();
    public List<ScanServiceEntry> Services { get; init; } = new();
    public List<ScanProcessEntry> Processes { get; init; } = new();
    public string UserName { get; init; } = "";
    public string MachineName { get; init; } = "";
    public string? UserProfile { get; init; }
    /// <summary>False when no user is signed in, so per-user registry sources could not be read.</summary>
    public bool UserHiveAvailable { get; init; } = true;
    public string WindowsDir { get; init; } = @"C:\Windows";
    /// <summary>How long each source took to read; the platform fills it in and the scan logs it.</summary>
    public ScanTimings Timings { get; } = new();
}

/// <summary>signed, unsigned or unknown (the file is missing or could not be read).</summary>
public sealed record ScanSignerInfo(string State, string? Signer)
{
    public static readonly ScanSignerInfo Unknown = new(ScanSignStates.Unknown, null);
}

/// <summary>A startup entry of one item: its kind and id as the platform acts on them.</summary>
public sealed record ScanEntryRef(string Kind, string Id, bool Enabled);

/// <summary>FromMachine is true only when the registration came from the machine-wide hive; AdminOnlyTarget is true when the exe sits in an administrator-only folder.</summary>
public sealed record ScanUninstallPlan(string Exe, string Arguments, bool AdminOnlyTarget, bool Quiet = false, bool FromMachine = false);

public sealed record ScanLaunchResult(bool Launched, bool Elevated, string? Reason, int? Pid = null);

/// <summary>The operating-system side of a scan: reads and the few writes. Everything else is pure and shared.</summary>
public interface IScanPlatform
{
    bool Supported { get; }

    ScanInventory Collect(IReadOnlyList<ScanProcessSeed> processes, IReadOnlyCollection<string> trackedEntries, CancellationToken ct);

    ScanSignerInfo ReadSigner(string path);

    /// <summary>The signer read from the file now, never from what an earlier scan learned; what an action decides on.</summary>
    ScanSignerInfo ReadSignerFresh(string path) => ReadSigner(path);

    bool FileExists(string path);

    bool IsOwnExecutable(string path);

    /// <summary>What the entry holds now, read before anything changes so the undo record exists first.</summary>
    ScanStartupRecordEntry? CaptureEntry(ScanEntryRef entry);

    /// <summary>Turns one enabled entry off; true only when a re-read confirms it is off.</summary>
    bool DisableEntry(ScanEntryRef entry);

    bool RestoreEntry(ScanStartupRecordEntry record);

    ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher);


    /// <summary>Whether a registered program or Store package is still installed.</summary>
    bool IsInstalled(ScanProgram program);

    /// <summary>The subset of <paramref name="pids"/> still running.</summary>
    IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids);

    /// <summary>Whether the folder chain and file of an administrator-run target can only be written by administrators.</summary>
    bool IsAdminOnlyPath(string exePath);

    /// <summary>Ends the targets that still match their recorded image and start time and sit in the signed-in user's session, and stops the services; returns how many were ended.</summary>
    int Stop(IReadOnlyList<ScanStopTarget> targets, IReadOnlyList<string> services);

    /// <summary>Removes one Store package for the signed-in user only and waits for the outcome.</summary>
    ScanLaunchResult RemoveStoreApp(string packageFullName);

    /// <summary>Creates a System Restore point; Created is false with a note when System Restore is off or refused.</summary>
    (bool Created, string? Note) CreateRestorePoint(string description);
}

public sealed class UnsupportedScanPlatform : IScanPlatform
{
    public bool Supported => false;

    public ScanInventory Collect(IReadOnlyList<ScanProcessSeed> processes, IReadOnlyCollection<string> trackedEntries, CancellationToken ct) => new();

    public ScanSignerInfo ReadSigner(string path) => ScanSignerInfo.Unknown;

    public bool FileExists(string path) => false;

    public bool IsOwnExecutable(string path) => false;

    public ScanStartupRecordEntry? CaptureEntry(ScanEntryRef entry) => null;

    public bool DisableEntry(ScanEntryRef entry) => false;

    public bool IsAdminOnlyPath(string exePath) => false;

    public bool RestoreEntry(ScanStartupRecordEntry record) => false;

    public ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher) => new(false, false, "unsupported");

    public bool IsInstalled(ScanProgram program) => false;

    public IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids) => System.Array.Empty<int>();

    public int Stop(IReadOnlyList<ScanStopTarget> targets, IReadOnlyList<string> services) => 0;

    public ScanLaunchResult RemoveStoreApp(string packageFullName) => new(false, false, "unsupported");

    public (bool Created, string? Note) CreateRestorePoint(string description) => (false, "unsupported");
}
