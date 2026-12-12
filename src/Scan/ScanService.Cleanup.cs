using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Scan;

public sealed partial class ScanService
{
    public const int MaxCleanupActions = 100;
    private const int MaxKeptJobs = 10;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuietUninstallTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InteractiveUninstallTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan UninstallerWindow = TimeSpan.FromMinutes(15);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _uninstallerPids = new(StringComparer.Ordinal);
    private readonly object _jobsGate = new();
    private readonly List<CleanupJob> _jobs = new();

    private sealed class CleanupJob
    {
        public string Id { get; init; } = "";
        public List<ScanCleanupActionStatus> Actions { get; init; } = new();
        public bool Done { get; set; }
        public ScanRestorePointStatus? RestorePoint { get; set; }
        public Task? Run { get; set; }
    }

    /// <summary>The running (or last) cleanup, for callers that wait on it.</summary>
    public Task? CurrentCleanup
    {
        get
        {
            lock (_jobsGate)
            {
                return _jobs.LastOrDefault()?.Run;
            }
        }
    }

    public ScanCleanupStartResponse StartCleanup(ScanCleanupBody? body)
    {
        if (!Supported)
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "not supported on this platform", Code = ScanCodes.Unsupported };
        }
        var requested = body?.Actions;
        if (requested is null || requested.Count == 0 || requested.Count > MaxCleanupActions)
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "actions must hold 1 to " + MaxCleanupActions + " entries", Code = ScanCodes.Invalid };
        }
        if (requested.Any(a => string.IsNullOrWhiteSpace(a.Key) || !ScanActions.IsValid(a.Action)))
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "every action needs a key and a known action", Code = ScanCodes.Invalid };
        }
        if (requested.GroupBy(a => (a.Key, a.Action)).Any(g => g.Count() > 1))
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "an action was listed twice", Code = ScanCodes.Invalid };
        }
        if (_store.Unavailable)
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "the saved findings could not be read or set aside", Code = ScanCodes.StoreUnavailable };
        }
        if (IsRunning())
        {
            return new ScanCleanupStartResponse { Error = true, Msg = "a scan is running", Code = ScanCodes.ScanRunning };
        }
        var names = _store.Read(f => f.Items.ToDictionary(i => i.Key, i => i.Name, StringComparer.Ordinal));
        lock (_jobsGate)
        {
            var active = _jobs.FirstOrDefault(j => !j.Done);
            if (active is not null)
            {
                var overlap = requested.Any(a => active.Actions.Any(x => x.Key == a.Key && x.Status is "queued" or "running" or "needs-user"));
                return new ScanCleanupStartResponse
                {
                    Error = true,
                    Msg = overlap ? "an item is already part of a running cleanup" : "a cleanup is already running",
                    Code = overlap ? ScanCodes.AlreadyQueued : ScanCodes.CleanupRunning,
                    JobId = active.Id,
                };
            }
            var uninstalling = requested.FirstOrDefault(a => UninstallerRunning(a.Key));
            if (uninstalling is not null)
            {
                return new ScanCleanupStartResponse { Error = true, Msg = "that item's uninstaller is still running", Code = ScanCodes.UninstallerRunning };
            }
            var job = new CleanupJob { Id = Guid.NewGuid().ToString("N") };
            foreach (var a in requested)
            {
                job.Actions.Add(new ScanCleanupActionStatus
                {
                    Key = a.Key, Action = a.Action, Name = names.TryGetValue(a.Key, out var n) ? n : "", Status = "queued",
                });
            }
            _jobs.Add(job);
            while (_jobs.Count > MaxKeptJobs)
            {
                _jobs.RemoveAt(0);
            }
            job.Run = Task.Run(() => RunCleanupAsync(job, body!.ContinueWithoutRestorePoint));
            return new ScanCleanupStartResponse { Error = false, Msg = "Ok", JobId = job.Id };
        }
    }

    /// <summary>The job in progress, if any, so a page that was closed can pick it up again.</summary>
    public string? ActiveCleanupJobId()
    {
        lock (_jobsGate)
        {
            return _jobs.FirstOrDefault(j => !j.Done)?.Id;
        }
    }

    /// <summary>
    /// True while an uninstaller this service started for the key may still be open: in a cleanup job, or its tracked process
    /// is alive. When no process could be tracked, a recent launch counts for a while instead.
    /// </summary>
    internal bool UninstallerRunning(string key)
    {
        lock (_jobsGate)
        {
            if (_jobs.Any(j => !j.Done && j.Actions.Any(a => a.Key == key && a.Action is ScanActions.Uninstall or ScanActions.RemoveStoreApp && a.Status is "queued" or "running" or "needs-user")))
            {
                return true;
            }
        }
        if (_uninstallerPids.TryGetValue(key, out var pid))
        {
            if (_platform.RunningOf(new[] { pid }).Count > 0)
            {
                return true;
            }
            _uninstallerPids.TryRemove(key, out _);
            ClearPendingUninstall(key);
            return false;
        }
        var cutoff = _now() - (long)UninstallerWindow.TotalMilliseconds;
        return _store.Read(f => f.PendingUninstalls.Any(p => p.Key == key && p.RequestedUtcMs > cutoff));
    }

    public ScanCleanupJobResponse? GetCleanup(string jobId)
    {
        lock (_jobsGate)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            return job is null
                ? null
                : new ScanCleanupJobResponse
                {
                    JobId = job.Id,
                    State = job.Done ? "done" : "running",
                    RestorePoint = job.RestorePoint,
                    Actions = job.Actions.Select(a => new ScanCleanupActionStatus
                    {
                        Key = a.Key, Name = a.Name, Action = a.Action, Status = a.Status, Message = a.Message, Code = a.Code, FreedMemMb = a.FreedMemMb, FreedDiskMb = a.FreedDiskMb,
                    }).ToList(),
                };
        }
    }

    private void SetStatus(CleanupJob job, ScanCleanupActionStatus action, string status, string? message = null, double? mem = null, double? disk = null, string? code = null)
    {
        lock (_jobsGate)
        {
            action.Status = status;
            action.Message = message;
            action.FreedMemMb = mem;
            action.FreedDiskMb = disk;
            action.Code = code;
        }
    }

    private async Task RunCleanupAsync(CleanupJob job, bool continueWithoutRestorePoint)
    {
        try
        {
            var removalsAllowed = true;
            if (job.Actions.Any(a => a.Action is ScanActions.Uninstall or ScanActions.RemoveStoreApp))
            {
                var (created, note) = await Task.Run(() => _platform.CreateRestorePoint("Nexus Scan cleanup")).ConfigureAwait(false);
                lock (_jobsGate)
                {
                    job.RestorePoint = new ScanRestorePointStatus { Created = created, Note = note };
                }
                removalsAllowed = created || continueWithoutRestorePoint;
            }
            foreach (var action in job.Actions.ToList())
            {
                if (!removalsAllowed && action.Action is ScanActions.Uninstall or ScanActions.RemoveStoreApp)
                {
                    SetStatus(job, action, "needs-user", "Windows could not create a restore point first. Retry with continue without restore point to remove it anyway.", code: ScanCodes.RestorePointFailed);
                    continue;
                }
                SetStatus(job, action, "running");
                try
                {
                    await RunActionAsync(job, action).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ServiceLog.Warn($"[scan] cleanup action {action.Action} failed: {ex.GetType().Name}");
                    SetStatus(job, action, "failed", "unexpected error", code: ScanCodes.Unexpected);
                }
            }
        }
        finally
        {
            lock (_jobsGate)
            {
                job.Done = true;
            }
        }
    }

    private async Task RunActionAsync(CleanupJob job, ScanCleanupActionStatus action)
    {
        var item = ProjectOne(action.Key);
        if (item is null || item.Status != "present")
        {
            SetStatus(job, action, "failed", "not in the current findings", code: ScanCodes.NotFound);
            return;
        }
        var allowed = action.Action switch
        {
            ScanActions.DisableStartup => item.CanDisableStartup,
            ScanActions.Stop => item.CanStop,
            ScanActions.Uninstall => item.CanUninstall,
            ScanActions.RemoveStoreApp => item.CanRemoveStoreApp,
            _ => false,
        };
        if (!allowed)
        {
            SetStatus(job, action, "failed", "not allowed for this item", code: ScanCodes.RefusedProtected);
            return;
        }
        var group = await FindGroupAsync(action.Key, CancellationToken.None).ConfigureAwait(false);
        if (group is null || group.IsNexus)
        {
            SetStatus(job, action, "failed", group is null ? "no longer present" : "refusing to change a Nexus item", code: group is null ? ScanCodes.NotFound : ScanCodes.RefusedProtected);
            return;
        }

        var before = group.Processes.Where(p => p.Pid != Environment.ProcessId).ToList();
        switch (action.Action)
        {
            case ScanActions.DisableStartup:
                await DisableStartupStepAsync(job, action, item).ConfigureAwait(false);
                break;
            case ScanActions.Stop:
                StopStep(job, action, item, group);
                break;
            case ScanActions.Uninstall:
                await UninstallStepAsync(job, action, item, group, before).ConfigureAwait(false);
                break;
            default:
                await RemoveStoreStepAsync(job, action, item, group, before).ConfigureAwait(false);
                break;
        }
    }

    private async Task DisableStartupStepAsync(CleanupJob job, ScanCleanupActionStatus action, ScanItem item)
    {
        var result = await SetStartupAsync(action.Key, false, CancellationToken.None).ConfigureAwait(false);
        if (result.Error)
        {
            SetStatus(job, action, "failed", result.Msg, code: result.Code ?? ScanCodes.RefusedProtected);
            return;
        }
        RecordCleaned(item, ScanActions.DisableStartup, null, null, result.Changed);
        SetStatus(job, action, "done", result.Remaining.Count > 0 ? $"{result.Remaining.Count} entries still start with Windows" : null, code: result.Remaining.Count > 0 ? ScanCodes.StartupPartial : null);
    }

    private void StopStep(CleanupJob job, ScanCleanupActionStatus action, ScanItem item, ScanGroup group)
    {
        var services = group.Entries.Where(e => e.Kind == "service").Select(e => e.Id).ToList();
        var ended = _platform.Stop(group.StopTargets, services);
        var pids = group.StopTargets.Select(t => t.Pid).ToList();
        var still = _platform.RunningOf(pids);
        var freed = group.Processes.Where(p => pids.Contains(p.Pid) && !still.Contains(p.Pid)).Sum(p => p.MemoryMb);
        if (ended == 0 && freed == 0)
        {
            SetStatus(job, action, "failed", "nothing could be stopped", code: ScanCodes.NothingStopped);
            return;
        }
        RecordCleaned(item, ScanActions.Stop, Math.Round(freed, 1), null, 0);
        SetStatus(job, action, "done", still.Count > 0 ? $"{still.Count} processes are still running" : null, Math.Round(freed, 1));
    }

    private async Task UninstallStepAsync(CleanupJob job, ScanCleanupActionStatus action, ScanItem item, ScanGroup group, List<ScanProcessEntry> before)
    {
        var launch = await LaunchUninstallerAsync(group, preferQuiet: true, action.Key, CancellationToken.None).ConfigureAwait(false);
        if (launch.Launched is null || launch.Program is null)
        {
            SetStatus(job, action, "failed", launch.Reason ?? "the uninstaller was refused", code: ScanCodes.UninstallerRefused);
            return;
        }
        SetStatus(job, action, launch.Quiet ? "running" : "needs-user", launch.Quiet ? null : "finish the uninstaller window that opened");
        var timeout = launch.Quiet ? QuietUninstallTimeout : InteractiveUninstallTimeout;
        if (!await WaitUntilGoneAsync(launch.Program, timeout).ConfigureAwait(false))
        {
            ClearPendingUninstall(action.Key);
            SetStatus(job, action, "failed", launch.Quiet ? "the uninstaller did not finish" : "the uninstaller was not completed", code: ScanCodes.UninstallerNotFinished);
            return;
        }
        FinishRemoval(job, action, item, before, ScanActions.Uninstall);
    }

    private async Task RemoveStoreStepAsync(CleanupJob job, ScanCleanupActionStatus action, ScanItem item, ScanGroup group, List<ScanProcessEntry> before)
    {
        var program = group.Programs.FirstOrDefault(p => p.IsStoreApp && !string.IsNullOrEmpty(p.PackageFullName));
        if (program?.PackageFullName is not { } fullName || !ScanStorePackage.IsValidFullName(fullName))
        {
            SetStatus(job, action, "failed", "no removable Store package", code: ScanCodes.StorePackageInvalid);
            return;
        }
        var result = await Task.Run(() => _platform.RemoveStoreApp(fullName)).ConfigureAwait(false);
        if (!result.Launched)
        {
            SetStatus(job, action, "failed", result.Reason ?? "the package could not be removed", code: ScanCodes.StoreRemoveFailed);
            return;
        }
        if (!await WaitUntilGoneAsync(program, QuietUninstallTimeout).ConfigureAwait(false))
        {
            SetStatus(job, action, "failed", "the package is still installed", code: ScanCodes.StoreRemoveFailed);
            return;
        }
        FinishRemoval(job, action, item, before, ScanActions.RemoveStoreApp);
    }

    private void FinishRemoval(CleanupJob job, ScanCleanupActionStatus action, ScanItem item, List<ScanProcessEntry> before, string kind)
    {
        var still = _platform.RunningOf(before.Select(p => p.Pid).ToList());
        var mem = Math.Round(before.Where(p => !still.Contains(p.Pid)).Sum(p => p.MemoryMb), 1);
        var disk = item.DiskMb;
        RecordCleaned(item, kind, mem > 0 ? mem : null, disk, 0);
        SetStatus(job, action, "done", null, mem > 0 ? mem : null, disk);
    }

    private async Task<bool> WaitUntilGoneAsync(ScanProgram program, TimeSpan timeout)
    {
        var polls = (int)Math.Max(1, timeout.TotalSeconds / PollInterval.TotalSeconds);
        for (var i = 0; i < polls; i++)
        {
            if (!_platform.IsInstalled(program))
            {
                return true;
            }
            await _delay(PollInterval, CancellationToken.None).ConfigureAwait(false);
        }
        return !_platform.IsInstalled(program);
    }

    private void RecordCleaned(ScanItem item, string action, double? mem, double? disk, int startupItems)
    {
        var now = _now();
        _store.Update(f => ScanMerge.AddCleaned(f, now, item, action, mem, disk, startupItems));
    }
}
