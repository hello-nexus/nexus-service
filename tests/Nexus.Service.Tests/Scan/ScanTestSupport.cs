using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;

namespace Nexus.Service.Tests.Scan;

internal sealed class FakeScanPlatform : IScanPlatform
{
    public Func<FakeScanPlatform, ScanInventory> Build { get; set; } = _ => new ScanInventory();
    public Dictionary<string, ScanSignerInfo> Signers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> OwnPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Disabled { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CannotDisable { get; } = new(StringComparer.Ordinal);
    public ManualResetEventSlim? Gate { get; set; }
    public List<ScanUninstallPlan> Launched { get; } = new();
    public ScanLaunchResult LaunchResult { get; set; } = new(true, true, null);
    public List<string> Calls { get; } = new();
    public Func<ScanUninstallPlan, ScanLaunchResult>? LaunchFunc { get; set; }
    public int? UninstallerPid { get; set; }
    public int InstalledChecksBeforeGone { get; set; }
    public bool RestorePointCreated { get; set; } = true;
    public ScanLaunchResult StoreRemoveResult { get; set; } = new(true, false, null);
    public HashSet<int> RunningPids { get; } = new();
    public bool UninstallCompletes { get; set; } = true;
    private int _installedChecks;
    public int Collects;

    public bool Supported => true;

    public ScanInventory Collect(IReadOnlyList<ScanProcessSeed> processes, IReadOnlyCollection<string> trackedEntries, CancellationToken ct)
    {
        Interlocked.Increment(ref Collects);
        Gate?.Wait(ct);
        return Build(this);
    }

    public int FreshSignerReads;

    public ScanSignerInfo ReadSigner(string path) => Signers.TryGetValue(path, out var s) ? s : ScanSignerInfo.Unknown;

    public ScanSignerInfo ReadSignerFresh(string path)
    {
        Interlocked.Increment(ref FreshSignerReads);
        return ReadSigner(path);
    }

    public bool FileExists(string path) => Existing.Contains(path);

    public bool IsOwnExecutable(string path) => OwnPaths.Contains(path);

    public ScanStartupRecordEntry? CaptureEntry(ScanEntryRef entry)
    {
        Calls.Add("capture:" + entry.Id);
        return new ScanStartupRecordEntry { Kind = entry.Kind, Id = entry.Id, PreviousEnabled = true };
    }

    public Action<string>? OnDisable { get; set; }

    public bool DisableEntry(ScanEntryRef entry)
    {
        OnDisable?.Invoke(entry.Id);
        if (CannotDisable.Contains(entry.Id))
        {
            return false;
        }
        Calls.Add("disable:" + entry.Id);
        Disabled.Add(entry.Id);
        return true;
    }

    public bool AdminOnly { get; set; } = true;

    public bool IsAdminOnlyPath(string exePath) => AdminOnly;

    public List<ScanStopTarget> Stopped { get; } = new();

    public bool RestoreEntry(ScanStartupRecordEntry record) => Disabled.Remove(record.Id);

    public ScanLaunchResult LaunchUninstaller(ScanUninstallPlan plan, string publisher)
    {
        Launched.Add(plan);
        Calls.Add("uninstall:" + (plan.Quiet ? "quiet" : "interactive"));
        var result = LaunchFunc?.Invoke(plan) ?? LaunchResult;
        return result.Launched && UninstallerPid is { } pid ? result with { Pid = pid } : result;
    }

    public bool IsInstalled(ScanProgram program)
    {
        if (!UninstallCompletes)
        {
            return true;
        }
        return _installedChecks++ < InstalledChecksBeforeGone;
    }

    public IReadOnlyCollection<int> RunningOf(IReadOnlyList<int> pids) => pids.Where(RunningPids.Contains).ToList();

    public int Stop(IReadOnlyList<ScanStopTarget> targets, IReadOnlyList<string> services)
    {
        Calls.Add("stop");
        Stopped.AddRange(targets);
        foreach (var target in targets)
        {
            RunningPids.Remove(target.Pid);
        }
        return targets.Count + services.Count;
    }

    public ScanLaunchResult RemoveStoreApp(string packageFullName)
    {
        Calls.Add("remove-store:" + packageFullName);
        return StoreRemoveResult;
    }

    public (bool Created, string? Note) CreateRestorePoint(string description)
    {
        Calls.Add("restore-point");
        return (RestorePointCreated, RestorePointCreated ? null : "System Restore is off");
    }

    public bool IsEnabled(string id) => !Disabled.Contains(id);
}

internal sealed class FakeTransport : IScanExplainTransport
{
    public Func<IReadOnlyList<ScanExplainItem>, ScanExplainOutcome> Respond { get; set; } = _ => new ScanExplainOutcome(ScanExplainStatus.Unavailable, null);
    public List<List<ScanExplainItem>> Requests { get; } = new();
    public bool Active { get; set; } = true;

    public Task<bool> IsActiveAsync(CancellationToken ct) => Task.FromResult(Active);

    public Task<ScanExplainOutcome> ExplainAsync(IReadOnlyList<ScanExplainItem> items, CancellationToken ct)
    {
        Requests.Add(new List<ScanExplainItem>(items));
        return Task.FromResult(Respond(items));
    }

    /// <summary>Answers every item whose key is not in <paramref name="pendingKeys"/>.</summary>
    public static ScanExplainOutcome Answer(IReadOnlyList<ScanExplainItem> items, ISet<string>? pendingKeys = null)
    {
        var response = new ScanExplainResponse();
        foreach (var item in items)
        {
            var key = ScanKey.ForRequest(item.Kind, item.Name, item.Publisher, item.Signer, item.Exe);
            if (pendingKeys?.Contains(key) == true)
            {
                response.Pending.Add(key);
                continue;
            }
            response.Results.Add(new ScanExplainResult
            {
                Key = key, What = "does a thing", Category = "optional", GamingImpact = "low", SafeToRemove = "maybe", Note = "ok", Source = "ai",
            });
        }
        return new ScanExplainOutcome(ScanExplainStatus.Ok, response);
    }
}

internal sealed class FixedFacts : IScanFactsSource
{
    public ScanFacts Facts { get; set; } = ScanFacts.Empty;

    public ScanFacts Read(long nowUtcMs) => Facts;
}

internal sealed class FixedUsage : IScanUsageSource
{
    public ScanUsage Usage { get; set; } = ScanUsage.Empty;

    public ScanUsage Read(long nowUtcMs) => Usage;
}

internal static class ScanFixtures
{
    public const string Windows = @"C:\Windows";
    public const string Profile = @"C:\Users\alice";

    public static ScanInventory Sample() => new()
    {
        UserName = "alice",
        MachineName = "ALICE-PC",
        UserProfile = Profile,
        WindowsDir = Windows,
        Programs =
        {
            new ScanProgram("NZXT CAM 4.76.9", "NZXT, Inc.", @"C:\Program Files\NZXT CAM", @"""C:\Program Files\NZXT CAM\unins000.exe""", null, false)
            {
                QuietUninstallString = @"""C:\Program Files\NZXT CAM\unins000.exe"" /VERYSILENT",
                DiskMb = 498,
                FromMachine = true,
            },
            new ScanProgram("Spotify", "Spotify AB", @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.0.0.0_x64__zpdnekdrzrea0", null, null, true)
            {
                PackageFullName = "SpotifyAB.SpotifyMusic_1.0.0.0_x64__zpdnekdrzrea0",
                DiskMb = 300,
            },
            new ScanProgram("Microsoft Edge", "Microsoft Corporation", @"C:\Program Files (x86)\Microsoft\Edge", @"""C:\Program Files (x86)\Microsoft\Edge\setup.exe""", null, false) { FromMachine = true },
            new ScanProgram("Nexus version 3.1.14", "Nexus", @"C:\Program Files\Nexus", @"""C:\Program Files\Nexus\uninstall.exe""", null, false) { FromMachine = true },
        },
        Runs =
        {
            new ScanRunEntry("run-machine", "Qos", @"""C:\Program Files\Qos\Qos.exe""", true),
            new ScanRunEntry("run-user", "mytool", @"C:\Users\alice\tools\mytool.bat", true),
            new ScanRunEntry("run-user", "Nexus", @"""C:\Program Files\Nexus\Nexus.exe""", true),
            new ScanRunEntry("run-machine", "Gone", @"""C:\Program Files\Gone\gone.exe""", true),
        },
        Tasks =
        {
            new ScanTaskEntry(@"\Vendor\NZXT Update", "NZXT, Inc.", @"""C:\Program Files\NZXT CAM\update.exe""", "", true, true),
            new ScanTaskEntry(@"\MyScript", @"ALICE-PC\alice", "powershell.exe", @"-File C:\Users\alice\scripts\clean.ps1", true, false),
        },
        Services =
        {
            new ScanServiceEntry("CAMService", "NZXT CAM Service", @"""C:\Program Files\NZXT CAM\service.exe""", true, true),
            new ScanServiceEntry("NexusService", "Nexus", @"""C:\Program Files\Nexus\Nexus.exe""", true, true),
            new ScanServiceEntry("WinThing", "Windows Thing", @"C:\Windows\System32\thing.exe", true, true),
        },
        Processes =
        {
            new ScanProcessEntry(10, 4, "service", @"C:\Program Files\NZXT CAM\service.exe", 40, 111),
            new ScanProcessEntry(11, 10, "portable", @"D:\Tools\portable.exe", 12, 222),
        },
    };

    public static FakeScanPlatform SamplePlatform()
    {
        var p = new FakeScanPlatform
        {
            Build = fake =>
            {
                var inv = Sample();
                for (var i = 0; i < inv.Services.Count; i++)
                {
                    inv.Services[i] = inv.Services[i] with { Enabled = fake.IsEnabled(inv.Services[i].Name) };
                }
                for (var i = 0; i < inv.Tasks.Count; i++)
                {
                    inv.Tasks[i] = inv.Tasks[i] with { Enabled = fake.IsEnabled(inv.Tasks[i].FullPath) };
                }
                for (var i = 0; i < inv.Runs.Count; i++)
                {
                    inv.Runs[i] = inv.Runs[i] with { Enabled = fake.IsEnabled(inv.Runs[i].Id) };
                }
                return inv;
            },
        };
        p.Signers[@"C:\Program Files\NZXT CAM\service.exe"] = new ScanSignerInfo(ScanSignStates.Signed, "NZXT, Inc.");
        p.Signers[@"C:\Program Files\NZXT CAM\update.exe"] = new ScanSignerInfo(ScanSignStates.Signed, "NZXT, Inc.");
        p.Signers[@"C:\Program Files\Qos\Qos.exe"] = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        p.Signers[@"C:\Program Files\Nexus\Nexus.exe"] = new ScanSignerInfo(ScanSignStates.Signed, "Nexus");
        p.Signers[@"C:\Users\alice\tools\mytool.bat"] = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        p.Signers[@"C:\Users\alice\scripts\clean.ps1"] = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        p.Signers[@"D:\Tools\portable.exe"] = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        p.Existing.Add(@"C:\Program Files\NZXT CAM\service.exe");
        p.Existing.Add(@"C:\Program Files\NZXT CAM\update.exe");
        p.Existing.Add(@"C:\Program Files\Qos\Qos.exe");
        p.Existing.Add(@"C:\Program Files\Nexus\Nexus.exe");
        p.Existing.Add(@"C:\Users\alice\tools\mytool.bat");
        p.Existing.Add(@"C:\Users\alice\scripts\clean.ps1");
        p.OwnPaths.Add(@"C:\Program Files\Nexus\Nexus.exe");
        return p;
    }

    public static ScanService NewService(
        IScanPlatform platform, ScanFindingsStore store, IScanExplainTransport? ai = null, Func<long>? now = null, IScanUsageSource? usage = null,
        IScanFactsSource? facts = null) =>
        new(platform, () => Array.Empty<ScanProcessSeed>(), usage ?? new FixedUsage(), store, ai, now, facts, (_, _) => Task.CompletedTask);
}
