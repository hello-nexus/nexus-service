using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models;
using Nexus.Service.Platform;

namespace Nexus.Service.Scan;

/// <summary>Runs scans single-flight off the request path, keeps the findings current and performs the two confirmed actions.</summary>
public readonly record struct ScanCheckSummary(int Items, int New, int Recommended);

public sealed partial class ScanService
{
    /// <summary>The api accepts this many items per request and splits them into chunks it asks the model about at once, so one request is faster than several in a row.</summary>
    public const int ExplainBatchSize = 300;
    public const int MaxExplainPerScan = 400;
    public const int NewWindowDays = 7;
    private const int MaxFirstScanAttempts = 3;

    private readonly IScanPlatform _platform;
    private readonly Func<IReadOnlyList<ScanProcessSeed>> _processes;
    private readonly IScanUsageSource _usage;
    private readonly ScanFindingsStore _store;
    private readonly IScanExplainTransport? _ai;
    private readonly IScanFactsSource? _facts;
    private readonly Func<long> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();

    private int _firstScanAttempts;
    private bool _notEntitled;
    private Dictionary<string, string> _explainIssues = new(StringComparer.Ordinal);
    private Task? _run;
    private CancellationTokenSource? _cts;
    private string? _scanId;
    private string? _phase;
    private long _startedMs;
    private long _lastDurationMs;
    private string? _lastResult;
    private string? _lastError;

    public ScanService(
        IScanPlatform platform, Func<IReadOnlyList<ScanProcessSeed>> processes, IScanUsageSource usage,
        ScanFindingsStore store, IScanExplainTransport? ai, Func<long>? now = null,
        IScanFactsSource? facts = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _facts = facts;
        _delay = delay ?? Task.Delay;
        _platform = platform;
        _processes = processes;
        _usage = usage;
        _store = store;
        _ai = ai;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool Supported => _platform.Supported;

    public long LastScanUtcMs => _store.Read(f => f.LastScanUtcMs);

    public bool FirstScanCompleted => _store.Read(f => f.FirstScan.CompletedUtcMs) != 0;

    public int UnexplainedCount => _store.Read(f => f.Items.Count(ScanMerge.NeedsExplanation));

    /// <summary>True for an official build whose signed-in account has Wingman Pro; the same gate that decides whether a scan asks for explanations.</summary>
    public async Task<bool> IsEntitledAsync(CancellationToken ct) => _ai is not null && await _ai.IsActiveAsync(ct).ConfigureAwait(false);

    /// <summary>Counts for the Home line after a check: items on the PC now, those first seen after <paramref name="sinceUtcMs"/>, and those with a recommended action.</summary>
    public ScanCheckSummary Summarize(long sinceUtcMs)
    {
        var explain = ExplainView();
        return _store.Read(file =>
        {
            var marks = file.Marks.ToDictionary(m => m.Key, StringComparer.Ordinal);
            var now = _now();
            var present = file.Items.Where(i => i.Status == "present").ToList();
            return new ScanCheckSummary(
                present.Count,
                sinceUtcMs > 0 ? present.Count(i => i.FirstSeenUtcMs > sinceUtcMs) : 0,
                present.Count(i => Project(i, marks, file.BaselineUtcMs, now, explain).Recommended is not null));
        });
    }

    /// <summary>The running (or last) scan, for callers that wait on it.</summary>
    public Task? Current
    {
        get
        {
            lock (_gate)
            {
                return _run;
            }
        }
    }

    /// <param name="background">Runs the CPU work of the scan on a thread of below-normal priority, for scans nobody is waiting on.</param>
    public ScanRunResponse Start(bool background = false)
    {
        lock (_gate)
        {
            if (!Supported)
            {
                return new ScanRunResponse();
            }
            if (_run is { IsCompleted: false })
            {
                return new ScanRunResponse { ScanId = _scanId ?? "", Started = false };
            }
            lock (_jobsGate)
            {
                if (_jobs.Any(j => !j.Done))
                {
                    return new ScanRunResponse { Started = false };
                }
            }
            var id = Guid.NewGuid().ToString("N");
            var cts = new CancellationTokenSource();
            _scanId = id;
            _cts = cts;
            _startedMs = _now();
            _phase = "inventory";
            _run = Task.Run(() => RunAsync(cts, background));
            return new ScanRunResponse { ScanId = id, Started = true };
        }
    }

    /// <summary>Starts the first scan when none has completed and the account has Wingman Pro; true once there is nothing left to wait for.</summary>
    public async Task<bool> StartFirstScanIfDueAsync(CancellationToken ct)
    {
        if (_store.Read(f => f.FirstScan.CompletedUtcMs) != 0)
        {
            return true;
        }
        if (_ai is null || !await _ai.IsActiveAsync(ct).ConfigureAwait(false))
        {
            return false;
        }
        if (_firstScanAttempts >= MaxFirstScanAttempts)
        {
            return true;
        }
        if (Start().Started)
        {
            _firstScanAttempts++;
        }
        return false;
    }

    public bool Cancel()
    {
        lock (_gate)
        {
            if (_run is not { IsCompleted: false } || _cts is null)
            {
                return false;
            }
            _cts.Cancel();
            return true;
        }
    }

    public ScanStatusResponse Status()
    {
        var last = _store.Read(f => (f.LastScanUtcMs, f.Items.Count(ScanMerge.NeedsExplanation)));
        lock (_gate)
        {
            var running = _run is { IsCompleted: false };
            return new ScanStatusResponse
            {
                Supported = Supported,
                Running = running,
                Progress = running ? PhaseProgress(_phase) : null,
                State = running ? "running" : "idle",
                ScanId = _scanId,
                Phase = running ? _phase : null,
                StartedUtcMs = _startedMs,
                LastScanUtcMs = last.LastScanUtcMs,
                LastScanDurationMs = _lastDurationMs,
                LastResult = running ? null : _lastResult,
                LastError = running ? null : _lastError,
                UnexplainedCount = last.Item2,
                AiAvailable = _ai is not null,
            };
        }
    }

    private static double PhaseProgress(string? phase) => phase switch
    {
        "grouping" => 0.5,
        "explaining" => 0.75,
        _ => 0.1,
    };

    public ScanFindingsResponse Findings()
    {
        var explain = ExplainView();
        return _store.Read(file =>
        {
            var marks = file.Marks.ToDictionary(m => m.Key, StringComparer.Ordinal);
            var now = _now();
            var items = file.Items.Select(i => Project(i, marks, file.BaselineUtcMs, now, explain)).ToList();
            items.Sort((a, b) =>
            {
                var byFlag = b.Flagged.CompareTo(a.Flagged);
                if (byFlag != 0)
                {
                    return byFlag;
                }
                var byStatus = string.CompareOrdinal(a.Status, b.Status);
                return byStatus != 0 ? -byStatus : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return new ScanFindingsResponse
            {
                LastScanUtcMs = file.LastScanUtcMs,
                Supported = Supported,
                Items = items,
                Changes = file.Changes.OrderByDescending(c => c.TUtcMs).ToList(),
                ActiveCleanupJobId = ActiveCleanupJobId(),
                FirstScan = new ScanFirstScan { CompletedUtcMs = file.FirstScan.CompletedUtcMs, Reviewed = file.FirstScan.Reviewed },
                Reclaimed = new ScanReclaimed
                {
                    MemMb = file.Reclaimed.MemMb, DiskMb = file.Reclaimed.DiskMb, StartupItems = file.Reclaimed.StartupItems, SinceUtcMs = file.Reclaimed.SinceUtcMs,
                },
            };
        });
    }

    public bool MarkFirstScanReviewed() => _store.Update(f =>
    {
        if (f.FirstScan.CompletedUtcMs == 0)
        {
            return false;
        }
        f.FirstScan.Reviewed = true;
        return true;
    });

    private ScanItem? ProjectOne(string key)
    {
        var explain = ExplainView();
        return _store.Read(file =>
        {
            var stored = file.Items.FirstOrDefault(i => i.Key == key);
            var marks = file.Marks.ToDictionary(m => m.Key, StringComparer.Ordinal);
            return stored is null ? null : Project(stored, marks, file.BaselineUtcMs, _now(), explain);
        });
    }

    /// <summary>User, machine and profile names seen at the last scan, for scrubbing text that leaves the findings.</summary>
    public IReadOnlyList<string> PrivateTokens()
    {
        var tokens = _store.Read(f => f.PrivateTokens.ToList());
        tokens.Add(Environment.MachineName);
        tokens.Add(Environment.UserName);
        return tokens.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ScanMarksResponse Marks() => _store.Read(f => new ScanMarksResponse { Marks = f.Marks.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList() });

    public bool SetMark(string key, string? mark, string? note) =>
        mark is not null && _store.Update(f => ScanMerge.SetMark(f, key, mark, note, _now()));

    public bool RemoveMark(string key) => _store.Update(f => ScanMerge.RemoveMark(f, key, _now()));

    public async Task<ScanStartupResponse> SetStartupAsync(string key, bool enabled, CancellationToken ct)
    {
        if (!Supported)
        {
            return StartupFail("not supported on this platform", ScanCodes.Unsupported);
        }
        if (_store.Unavailable)
        {
            return StartupFail("the saved findings could not be read or set aside", ScanCodes.StoreUnavailable);
        }
        if (IsRunning())
        {
            return StartupFail("a scan is running", ScanCodes.ScanRunning);
        }
        var item = ProjectOne(key);
        if (item is null || item.Status != "present")
        {
            return StartupFail("item is not in the current findings", ScanCodes.NotFound);
        }
        if (!enabled && !item.CanDisableStartup)
        {
            return StartupFail("startup changes are not allowed for this item");
        }
        var group = await FindGroupAsync(key, ct).ConfigureAwait(false);
        if (group is null)
        {
            return StartupFail("item is no longer present", ScanCodes.NotFound);
        }
        if (group.IsNexus)
        {
            return StartupFail("refusing to change a Nexus item");
        }

        var changed = 0;
        if (!enabled)
        {
            var eligible = group.Entries.Where(e => e.Enabled && ScanPolicy.EntryAllowed(item, e.Kind)).ToList();
            if (eligible.Count == 0 && group.Entries.Any(e => e.Enabled))
            {
                return StartupFail("these startup items cannot be changed from here");
            }
            foreach (var entry in eligible)
            {
                // The undo record is saved before anything is changed, so a crash or a timeout leaves a way back.
                if (_platform.CaptureEntry(entry) is not { } record)
                {
                    continue;
                }
                record.ChangedUtcMs = _now();
                RememberStartupRecord(key, record);
                if (_platform.DisableEntry(entry))
                {
                    changed++;
                }
                else
                {
                    ForgetStartupRecord(key, record);
                }
            }
        }
        else
        {
            var records = _store.Read(f => f.Startup.FirstOrDefault(r => r.Key == key)?.Entries.ToList()) ?? new List<ScanStartupRecordEntry>();
            var restored = records.Where(_platform.RestoreEntry).ToList();
            changed = restored.Count;
            if (restored.Count > 0)
            {
                _store.Update(f =>
                {
                    var existing = f.Startup.FirstOrDefault(r => r.Key == key);
                    existing?.Entries.RemoveAll(e => restored.Any(r => r.Kind == e.Kind && r.Id == e.Id));
                    f.Startup.RemoveAll(r => r.Entries.Count == 0);
                });
            }
        }

        var after = await FindGroupAsync(key, ct).ConfigureAwait(false);
        var remaining = after is null || enabled
            ? new List<ScanSource>()
            : after.Item.Sources.Where(s => s.Kind is ScanSourceKinds.Run or ScanSourceKinds.StartupFolder or ScanSourceKinds.Task or ScanSourceKinds.Service && s.Enabled == !enabled).ToList();
        var startupEnabled = after?.Item.StartupEnabled ?? false;
        _store.Update(f =>
        {
            var stored = f.Items.FirstOrDefault(i => i.Key == key);
            if (stored is null)
            {
                return;
            }
            if (after is not null)
            {
                stored.Sources = after.Item.Sources;
                stored.StartupEnabled = startupEnabled;
            }
            if (changed > 0)
            {
                ScanMerge.AddChange(f, _now(), stored, enabled ? ScanChangeTypes.StartupEnabled : ScanChangeTypes.StartupDisabled, remaining.Count > 0 ? "partial" : null);
            }
        });

        if (changed == 0 && remaining.Count > 0)
        {
            return new ScanStartupResponse { Error = true, Msg = "could not change the startup entries", Code = ScanCodes.RefusedProtected, StartupEnabled = startupEnabled, Remaining = remaining };
        }
        return new ScanStartupResponse
        {
            Error = false,
            Msg = remaining.Count > 0 ? "partly changed" : "Ok",
            Code = remaining.Count > 0 ? ScanCodes.StartupPartial : null,
            StartupEnabled = startupEnabled,
            Changed = changed,
            Remaining = remaining,
        };
    }

    public async Task<ScanUninstallResponse> UninstallAsync(string key, CancellationToken ct)
    {
        if (!Supported)
        {
            return UninstallFail("not supported on this platform", ScanCodes.Unsupported);
        }
        if (_store.Unavailable)
        {
            return UninstallFail("the saved findings could not be read or set aside", ScanCodes.StoreUnavailable);
        }
        var item = ProjectOne(key);
        if (item is null || item.Status != "present")
        {
            return UninstallFail("item is not in the current findings", ScanCodes.NotFound);
        }
        if (!item.CanUninstall)
        {
            return UninstallFail("uninstall is not allowed for this item");
        }
        if (UninstallerRunning(key))
        {
            return UninstallFail("this item's uninstaller is still running", ScanCodes.UninstallerRunning);
        }
        var group = await FindGroupAsync(key, ct).ConfigureAwait(false);
        if (group is null)
        {
            return UninstallFail("item is no longer present", ScanCodes.NotFound);
        }
        if (group.Protected)
        {
            return UninstallFail("refusing to uninstall a Windows or Nexus item");
        }
        var launch = await LaunchUninstallerAsync(group, preferQuiet: false, key, ct).ConfigureAwait(false);
        return launch.Launched is not null
            ? new ScanUninstallResponse { Error = false, Msg = "Ok", Launched = true, Elevated = launch.Launched.Elevated }
            : UninstallFail(launch.Reason ?? "the uninstaller was refused", ScanCodes.UninstallerRefused);
    }

    /// <summary>Tries each program's quiet command (when asked) then its interactive one; the first the platform accepts runs and is recorded as a pending uninstall.</summary>
    private async Task<(ScanLaunchResult? Launched, bool Quiet, ScanProgram? Program, string? Reason)> LaunchUninstallerAsync(
        ScanGroup group, bool preferQuiet, string key, CancellationToken ct)
    {
        string? reason = "no uninstaller is registered for this item";
        foreach (var program in group.Programs.Where(p => !p.IsStoreApp))
        {
            foreach (var plan in UninstallPlans(program, preferQuiet, group.UserProfile))
            {
                var launch = await Task.Run(() => _platform.LaunchUninstaller(plan, program.Publisher), ct).ConfigureAwait(false);
                if (launch.Launched)
                {
                    _store.Update(f =>
                    {
                        f.PendingUninstalls.RemoveAll(p => p.Key == key);
                        f.PendingUninstalls.Add(new ScanPendingUninstall { Key = key, RequestedUtcMs = _now() });
                    });
                    if (launch.Pid is { } pid)
                    {
                        _uninstallerPids[key] = pid;
                    }
                    return (launch, plan.Quiet, program, null);
                }
                reason = launch.Reason;
            }
        }
        return (null, false, null, reason);
    }

    private static IEnumerable<ScanUninstallPlan> UninstallPlans(ScanProgram program, bool preferQuiet, string? profile)
    {
        if (preferQuiet && ScanUninstallRules.Compose(program, quiet: true, WindowsDir(), AdminRoots(), profile) is { } quiet)
        {
            yield return quiet;
        }
        if (ScanUninstallRules.Compose(program, quiet: false, WindowsDir(), AdminRoots(), profile) is { } interactive)
        {
            yield return interactive;
        }
    }

    private void ClearPendingUninstall(string key) => _store.Update(f => f.PendingUninstalls.RemoveAll(p => p.Key == key));

    private void RememberStartupRecord(string key, ScanStartupRecordEntry record) => _store.Update(f =>
    {
        var existing = f.Startup.FirstOrDefault(r => r.Key == key);
        if (existing is null)
        {
            existing = new ScanStartupRecord { Key = key };
            f.Startup.Add(existing);
        }
        if (!existing.Entries.Any(e => e.Kind == record.Kind && e.Id == record.Id))
        {
            existing.Entries.Add(record);
        }
    });

    private void ForgetStartupRecord(string key, ScanStartupRecordEntry record) => _store.Update(f =>
    {
        f.Startup.FirstOrDefault(r => r.Key == key)?.Entries.RemoveAll(e => e.Kind == record.Kind && e.Id == record.Id);
        f.Startup.RemoveAll(r => r.Entries.Count == 0);
    });

    private static ScanStartupResponse StartupFail(string msg, string code = ScanCodes.RefusedProtected) => new() { Error = true, Msg = msg, Code = code };

    private static ScanUninstallResponse UninstallFail(string msg, string code = ScanCodes.RefusedProtected) => new() { Error = true, Msg = msg, Code = code };

    private bool IsRunning()
    {
        lock (_gate)
        {
            return _run is { IsCompleted: false };
        }
    }

    private static string WindowsDir() => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    // ProgramData and user folders are deliberately absent: standard users can write there.
    private static List<string> AdminRoots() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
    }.Where(r => r.Length > 0).ToList();

    /// <summary>What the last explain attempt learned: whether this account gets explanations at all, and why single items did not get one.</summary>
    private sealed record ExplainContext(bool NotEntitled, IReadOnlyDictionary<string, string> Issues);

    private ExplainContext ExplainView()
    {
        lock (_gate)
        {
            return new ExplainContext(_ai is null || _notEntitled, _explainIssues);
        }
    }

    private static void ApplyExplainState(ScanItem item, ExplainContext explain)
    {
        (item.ExplainState, item.ExplainReason) = item.Ai is not null ? (ScanExplainStates.Explained, null)
            : item.Status != "present" ? (ScanExplainStates.Unavailable, ScanExplainReasons.Gone)
            : item.LocalClass is { } local ? (ScanExplainStates.Local, local)
            : explain.NotEntitled ? (ScanExplainStates.Unavailable, ScanExplainReasons.NotEntitled)
            : explain.Issues.TryGetValue(item.Key, out var issue)
                ? (issue == ScanExplainReasons.Unsendable ? ScanExplainStates.Unavailable : ScanExplainStates.Pending, issue)
                : (ScanExplainStates.Pending, ScanExplainReasons.Queued);
    }

    private static ScanItem Project(ScanItem stored, Dictionary<string, ScanMarkEntry> marks, long baselineMs, long now, ExplainContext explain)
    {
        var item = stored.Copy();
        ApplyExplainState(item, explain);
        if (marks.TryGetValue(item.Key, out var mark))
        {
            item.Mark = new ScanMark { Mark = mark.Mark, Note = mark.Note, MarkedUtcMs = mark.MarkedUtcMs };
        }
        item.Flagged = ScanMerge.IsFlagged(item, mark is not null);
        ScanPolicy.ApplyCapabilities(item, mark is not null);
        item.Recommended = ScanPolicy.Recommend(item, mark is not null, now);
        item.IsNew = item.FirstSeenUtcMs > baselineMs && now - item.FirstSeenUtcMs < (long)TimeSpan.FromDays(NewWindowDays).TotalMilliseconds;
        return item;
    }

    private async Task<ScanGroup?> FindGroupAsync(string key, CancellationToken ct)
    {
        var tracked = _store.Read(f => f.Startup.SelectMany(r => r.Entries.Select(e => e.Id)).ToList());
        var inventory = await Task.Factory.StartNew(
            () => _platform.Collect(_processes(), tracked, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        return ScanGrouper.Group(inventory, _platform).FirstOrDefault(g => g.Item.Key == key);
    }

    private async Task RunAsync(CancellationTokenSource cts, bool background)
    {
        var token = cts.Token;
        var started = _now();
        var timings = new ScanTimings();
        try
        {
            var tracked = _store.Read(f => f.Startup.SelectMany(r => r.Entries.Select(e => e.Id)).ToList());
            var seeds = _processes();
            var inventoryStart = Stopwatch.GetTimestamp();
            var inventory = await Task.Factory.StartNew(
                () => _platform.Collect(seeds, tracked, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            timings.Add("inventory", Stopwatch.GetTimestamp() - inventoryStart);
            timings.Merge("inv.", inventory.Timings);
            token.ThrowIfCancellationRequested();

            SetPhase("grouping");
            void Digest()
            {
                var groups = timings.Measure("group", () => ScanGrouper.Group(inventory, _platform, timings));
                var usage = timings.Measure("usage", () => _usage.Read(_now()));
                var facts = timings.Measure("facts", () => _facts?.Read(_now()) ?? ScanFacts.Empty);
                foreach (var g in groups)
                {
                    ApplyUsage(g, usage);
                    ScanPolicy.ApplyFacts(g.Item, NamesOf(g), facts);
                }
                token.ThrowIfCancellationRequested();

                var now = _now();
                var tokens = new List<string> { inventory.UserName, inventory.MachineName };
                if (!string.IsNullOrEmpty(inventory.UserProfile))
                {
                    tokens.Add(ScanPaths.FileName(inventory.UserProfile));
                }
                timings.Measure("persist", () => _store.Update(f =>
                {
                    ScanMerge.ApplyScan(f, groups.Select(g => g.Item).ToList(), now, inventory.UserHiveAvailable);
                    f.PrivateTokens = tokens.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }));
                timings.Count("items", groups.Count);
            }

            if (background)
            {
                await Task.Factory.StartNew(
                    () =>
                    {
                        TryLowerPriority();
                        Digest();
                    },
                    token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            }
            else
            {
                Digest();
            }

            SetPhase("explaining");
            if (await ExplainAsync(inventory, timings, token).ConfigureAwait(false))
            {
                var done = _now();
                _store.Update(f => f.FirstScan.CompletedUtcMs = f.FirstScan.CompletedUtcMs == 0 ? done : f.FirstScan.CompletedUtcMs);
            }
            Finish("ok", null, started, timings);
        }
        catch (OperationCanceledException)
        {
            Finish("cancelled", null, started, timings);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[scan] failed: {ex.GetType().Name}: {ex.Message}");
            Finish("failed", ex.GetType().Name, started, timings);
        }
        finally
        {
            cts.Dispose();
        }
    }

    /// <summary>True when the account is entitled and every request that was sent succeeded.</summary>
    private async Task<bool> ExplainAsync(ScanInventory inventory, ScanTimings timings, CancellationToken ct)
    {
        if (_ai is null)
        {
            return false;
        }
        if (!await _ai.IsActiveAsync(ct).ConfigureAwait(false))
        {
            SetEntitlement(notEntitled: true, new Dictionary<string, string>(StringComparer.Ordinal));
            return false;
        }
        var tokens = new List<string> { inventory.UserName, inventory.MachineName };
        if (!string.IsNullOrEmpty(inventory.UserProfile))
        {
            tokens.Add(ScanPaths.FileName(inventory.UserProfile));
        }
        var (batch, eligible) = _store.Read(f =>
        {
            var waiting = f.Items.Where(ScanMerge.NeedsExplanation).Take(MaxExplainPerScan).ToList();
            return (ScanPrivacy.Build(waiting, tokens), waiting.Select(i => i.Key).ToList());
        });
        var issues = new Dictionary<string, string>(StringComparer.Ordinal);
        var sendable = batch.KeyMap.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var key in eligible.Where(k => !sendable.Contains(k)))
        {
            issues[key] = ScanExplainReasons.Unsendable;
        }
        SetEntitlement(notEntitled: false, issues);
        try
        {
            for (var offset = 0; offset < batch.Items.Count; offset += ExplainBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = batch.Items.Skip(offset).Take(ExplainBatchSize).ToList();
                var requestStart = Stopwatch.GetTimestamp();
                var outcome = await _ai.ExplainAsync(chunk, ct).ConfigureAwait(false);
                timings.Add("explain", Stopwatch.GetTimestamp() - requestStart);
                timings.Count("sent", chunk.Count);
                if (outcome.Status == ScanExplainStatus.Unavailable)
                {
                    issues.Clear();
                    SetEntitlement(notEntitled: true, issues);
                    return false;
                }
                if (outcome.Status != ScanExplainStatus.Ok || outcome.Response is null)
                {
                    timings.Count("explainFailed", 1);
                    foreach (var item in batch.Items.Skip(offset))
                    {
                        NoteIssue(issues, batch, item, ScanExplainReasons.Failed);
                    }
                    return false;
                }
                timings.Count("answered", outcome.Response.Results.Count);
                timings.Count("pending", outcome.Response.Pending.Count);
                var mapped = new List<ScanExplainResult>();
                foreach (var result in outcome.Response.Results)
                {
                    if (batch.KeyMap.TryGetValue(result.Key, out var itemKey))
                    {
                        result.Key = itemKey;
                        mapped.Add(result);
                    }
                }
                var now = _now();
                _store.Update(f => ScanMerge.ApplyAi(f, mapped, now));
                var answered = mapped.Where(ScanMerge.IsValid).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                var invalid = mapped.Where(r => !ScanMerge.IsValid(r)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var item in chunk)
                {
                    var itemKey = batch.KeyMap[RequestKey(item)];
                    if (!answered.Contains(itemKey))
                    {
                        issues[itemKey] = invalid.Contains(itemKey) ? ScanExplainReasons.Rejected : ScanExplainReasons.Deferred;
                    }
                }
                PublishIssues(issues);
            }
            return true;
        }
        finally
        {
            PublishIssues(issues);
        }
    }

    private static string RequestKey(ScanExplainItem item) => ScanKey.ForRequest(item.Kind, item.Name, item.Publisher, item.Signer, item.Exe);

    private static void NoteIssue(Dictionary<string, string> issues, ScanExplainBatch batch, ScanExplainItem item, string reason)
    {
        if (batch.KeyMap.TryGetValue(RequestKey(item), out var itemKey))
        {
            issues[itemKey] = reason;
        }
    }

    private void SetEntitlement(bool notEntitled, Dictionary<string, string> issues)
    {
        lock (_gate)
        {
            _notEntitled = notEntitled;
            _explainIssues = new Dictionary<string, string>(issues, StringComparer.Ordinal);
        }
    }

    private void PublishIssues(Dictionary<string, string> issues)
    {
        lock (_gate)
        {
            _explainIssues = new Dictionary<string, string>(issues, StringComparer.Ordinal);
        }
    }

    internal static HashSet<string> NamesOf(ScanGroup group)
    {
        var names = new HashSet<string>(group.ProcessNames, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(group.Item.ExeName))
        {
            var exe = group.Item.ExeName;
            names.Add(exe);
            names.Add(exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe);
        }
        return names;
    }

    internal static void ApplyUsage(ScanGroup group, ScanUsage usage)
    {
        var names = NamesOf(group);
        var cpu = Sum(names, usage.CpuAvg7d);
        var mem = Sum(names, usage.MemAvg7d);
        var gameCpu = Sum(names, usage.InGameCpu);
        var gameMem = Sum(names, usage.InGameMem);
        group.Item.CpuPct7d = Math.Round(cpu ?? 0, 2);
        group.Item.MemMb7d = mem is null ? null : Math.Round(mem.Value, 1);
        group.Item.InGameCpuPct = gameCpu is null ? null : Math.Round(gameCpu.Value, 2);
        group.Item.InGameMemMb = gameMem is null ? null : Math.Round(gameMem.Value, 1);
    }

    private static double? Sum(HashSet<string> names, IReadOnlyDictionary<string, double> values)
    {
        double? total = null;
        foreach (var name in names)
        {
            if (values.TryGetValue(name, out var v))
            {
                total = (total ?? 0) + v;
            }
        }
        return total;
    }

    // The thread is dedicated to this work and dropped afterwards, so the priority needs no restoring.
    private static void TryLowerPriority()
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception ex) when (ex is ThreadStateException or InvalidOperationException)
        {
        }
    }

    private void SetPhase(string phase)
    {
        lock (_gate)
        {
            _phase = phase;
        }
    }

    private void Finish(string result, string? error, long started, ScanTimings timings)
    {
        var duration = Math.Max(0, _now() - started);
        lock (_gate)
        {
            _lastResult = result;
            _lastError = error;
            _lastDurationMs = duration;
            _phase = null;
        }
        ServiceLog.Info($"[scan] {result} in {duration} ms: {timings}");
    }
}
