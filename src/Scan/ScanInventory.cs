using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.Scan;

public sealed record ScanProgram(
    string Name, string Publisher, string? InstallLocation, string? UninstallString, string? IconPath, bool IsStoreApp)
{
    public string? QuietUninstallString { get; init; }
    public double? DiskMb { get; init; }
    public string? PackageFullName { get; init; }
}

/// <summary>Kind is run-machine, run-machine32, run-user, startup-folder-machine or startup-folder-user; Id is the registry value or file name.</summary>
public sealed record ScanRunEntry(string Kind, string Id, string Command, bool Enabled);

public sealed record ScanTaskEntry(
    string FullPath, string Author, string Command, string Arguments, bool Enabled, bool RunsAsSystem);

public sealed record ScanServiceEntry(string Name, string DisplayName, string ImagePath, bool Enabled, bool RunsAsSystem);

public sealed record ScanProcessSeed(int Pid, string Name, double MemoryMb);

public sealed record ScanProcessEntry(int Pid, int ParentPid, string Name, string? Path, double MemoryMb);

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
    public string WindowsDir { get; init; } = @"C:\Windows";
}

/// <summary>signed, unsigned or unknown (the file is missing or could not be read).</summary>
public sealed record ScanSignerInfo(string State, string? Signer)
{
    public static readonly ScanSignerInfo Unknown = new(ScanSignStates.Unknown, null);
}

/// <summary>A startup entry of one item: its kind and id as the platform acts on them.</summary>
public sealed record ScanEntryRef(string Kind, string Id, bool Enabled);

public sealed record ScanUninstallPlan(string Exe, string Arguments, bool ProtectedLocation, bool Quiet = false);

public sealed record ScanLaunchResult(bool Launched, bool Elevated, string? Reason);

/// <summary>The operating-system side of a scan: reads and the few writes. Everything else is pure and shared.</summary>
public interface IScanPlatform
{
    bool Supported { get; }

    ScanInventory Collect(IReadOnlyList<ScanProcessSeed> processes, IReadOnlyCollection<string> trackedEntries, CancellationToken ct);

    ScanSignerInfo ReadSigner(string path);

    bool FileExists(string path);

    bool IsOwnExecutable(string path);

    /// <summary>Turns one enabled entry off and returns what it held before; null when it could not be turned off.</summary>
    ScanStartupRecordEntry? DisableEntry(ScanEntryRef entry);

    bool RestoreEntry(ScanStartupRecordEntry record);

    ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher);

    /// <summary>Whether a registered program or Store package is still installed.</summary>
    bool IsInstalled(ScanProgram program);

    /// <summary>The subset of <paramref name="pids"/> still running.</summary>
    IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids);

    /// <summary>Ends the processes and stops the services; returns how many of each were ended.</summary>
    int Stop(IReadOnlyList<int> pids, IReadOnlyList<string> services);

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

    public ScanStartupRecordEntry? DisableEntry(ScanEntryRef entry) => null;

    public bool RestoreEntry(ScanStartupRecordEntry record) => false;

    public ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher) => new(false, false, "unsupported");

    public bool IsInstalled(ScanProgram program) => false;

    public IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids) => System.Array.Empty<int>();

    public int Stop(IReadOnlyList<int> pids, IReadOnlyList<string> services) => 0;

    public ScanLaunchResult RemoveStoreApp(string packageFullName) => new(false, false, "unsupported");

    public (bool Created, string? Note) CreateRestorePoint(string description) => (false, "unsupported");
}
