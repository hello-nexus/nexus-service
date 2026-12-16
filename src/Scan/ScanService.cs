using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models;
using Nexus.Service.Platform;

namespace Nexus.Service.Scan;

public readonly record struct ScanCheckSummary(int Items, int New, int Recommended);

/// <summary>Runs scans single-flight off the request path, keeps the findings current and performs the two confirmed actions.</summary>
public sealed partial class ScanService
{
    /// <summary>The api accepts this many items per request and splits them into chunks it asks the model about at once, so one request is faster than several in a row.</summary>
    public const int ExplainBatchSize = 300;
    public const int MaxExplainPerScan = 400;
    public const int NewWindowDays = 7;
    private const int MaxFirstScanAttempts = 3;
    private static readonly TimeSpan EntitlementFresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExplainRetryDelay = TimeSpan.FromSeconds(30);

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
    private bool? _entitled;
    private long _entitlementCheckedMs;
    private int _entitlementRefreshing;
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

    /// <summary>When the last full check finished; files from before it was tracked fall back to the last scan.</summary>
    public long LastCheckUtcMs => _store.Read(f => f.LastCheckUtcMs != 0 ? f.LastCheckUtcMs : f.LastScanUtcMs);

    public bool FirstScanCompleted => _store.Read(f => f.FirstScan.CompletedUtcMs) != 0;

    public int UnexplainedCount => _store.Read(f => f.Items.Count(ScanMerge.NeedsExplanation));

    /// <summary>Unanswered items a new lookup can still help: not unsendable and past their backoff.</summary>
    public int RetryableCount
    {
        get
        {
            var now = _now();
            return _store.Read(f => f.Items.Count(i => ScanMerge.IsRetryable(i, now)));
        }
    }

    /// <summary>True for an official build whose signed-in account has Wingman Pro; the same gate that decides whether a scan asks for explanations. Remembers the answer for the findings to read.</summary>
    public async Task<bool> IsEntitledAsync(CancellationToken ct)
    {
        if (_ai is null)
        {
            return false;
        }
        var entitled = await _ai.IsActiveAsync(ct).ConfigureAwait(false);
        SetEntitled(entitled);
        return entitled;
    }

    private void SetEntitled(bool entitled)
    {
        lock (_gate)
        {
            _entitled = entitled;
            _entitlementCheckedMs = _now();
        }
    }

    // The findings are read without waiting on the network: a stale answer starts a refresh and the next read sees it.
    private void RefreshEntitlementSoon()
    {
        if (_ai is null)
        {
            return;
        }
        lock (_gate)
        {
            if (_now() - _entitlementCheckedMs < (long)EntitlementFresh.TotalMilliseconds && _entitled is not null)
            {
                return;
            }
        }
        if (Interlocked.Exchange(ref _entitlementRefreshing, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await IsEntitledAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Net.Http.HttpRequestException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _entitlementRefreshing, 0);
            }
        });
    }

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
    /// <param name="retry">A quiet retry of unanswered items: it does not count as the full check the daily timer follows.</param>
    public ScanRunResponse Start(bool background = false, bool retry = false) => StartRun(background, retry).Response;

    /// <summary>Starts a scan and hands back its own task, whose result is ok, cancelled or failed; null when none was started.</summary>
    public (ScanRunResponse Response, Task<string>? Run) StartRun(bool background, bool retry)
    {
        lock (_gate)
        {
            if (!Supported)
            {
                return (new ScanRunResponse(), null);
            }
            if (_run is { IsCompleted: false })
            {
                return (new ScanRunResponse { ScanId = _scanId ?? "", Started = false }, null);
            }
            lock (_jobsGate)
            {
                if (_jobs.Any(j => !j.Done))
                {
                    return (new ScanRunResponse { Started = false }, null);
                }
            }
            var id = Guid.NewGuid().ToString("N");
            var cts = new CancellationTokenSource();
            _scanId = id;
            _cts = cts;
            _startedMs = _now();
            _phase = "inventory";
            var run = Task.Run(() => RunAsync(cts, background, retry));
            _run = run;
            return (new ScanRunResponse { ScanId = id, Started = true }, run);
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

    /// <summary>Longest key a scan item can have: a Windows task path is capped well below this.</summary>
    public const int SeenKeyMaxLength = 512;
    public const int SeenKeysMax = 500;

    /// <summary>Stamps the named present items as seen once; unknown keys are ignored. Returns false, changing nothing, when the list is missing, too long, or holds a null or over-long key.</summary>
    public bool MarkSeen(IReadOnlyList<string?>? keys)
    {
        if (keys is null || keys.Count > SeenKeysMax || keys.Any(k => k is null || k.Length > SeenKeyMaxLength))
        {
            return false;
        }
        var wanted = keys.Select(k => k!).ToHashSet(StringComparer.Ordinal);
        var now = _now();
        bool Pending(ScanItem i) => i.Status == "present" && wanted.Contains(i.Key) && i.SeenUtcMs is null or 0;
        if (_store.Read(f => f.Items.Any(Pending)))
        {
            _store.Update(f =>
            {
                foreach (var item in f.Items.Where(Pending))
                {
                    item.SeenUtcMs = now;
                }
            });
        }
        return true;
    }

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

    private ExplainContext ExplainView()
    {
        RefreshEntitlementSoon();
        lock (_gate)
        {
            return new ExplainContext(_ai is null || _entitled == false);
        }
    }

    /// <summary>Whether this account gets explanations at all, from the latest entitlement answer.</summary>
    private sealed record ExplainContext(bool NotEntitled);

    private static void ApplyExplainState(ScanItem item, ExplainContext explain)
    {
        (item.ExplainState, item.ExplainReason) = item.Ai is not null ? (ScanExplainStates.Explained, null)
            : item.Status != "present" ? (ScanExplainStates.Unavailable, ScanExplainReasons.Gone)
            : item.LocalClass is { } local ? (ScanExplainStates.Local, local)
            : explain.NotEntitled ? (ScanExplainStates.Unavailable, ScanExplainReasons.NotEntitled)
            : item.ExplainIssue is { } issue
                ? (issue == ScanExplainReasons.Unsendable ? ScanExplainStates.Unavailable : ScanExplainStates.Pending, issue)
                : (ScanExplainStates.Pending, ScanExplainReasons.Queued);
        // Bookkeeping for the next lookup stays in the file.
        item.ExplainIssue = null;
        item.ExplainAttempts = 0;
        item.ExplainRetryAfterUtcMs = 0;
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
        item.Unseen = item.IsNew && item.Status == "present" && item.Flagged && mark is null && stored.SeenUtcMs is null or 0;
        item.SeenUtcMs = null;
        return item;
    }

    private async Task<ScanGroup?> FindGroupAsync(string key, CancellationToken ct)
    {
        var tracked = _store.Read(f => f.Startup.SelectMany(r => r.Entries.Select(e => e.Id)).ToList());
        var inventory = await Task.Factory.StartNew(
            () => _platform.Collect(_processes(), tracked, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        // An action decides on what is on disk now, so signers are read fresh instead of from what scans remembered.
        return ScanGrouper.Group(inventory, _platform, freshSigners: true).FirstOrDefault(g => g.Item.Key == key);
    }

    private async Task<string> RunAsync(CancellationTokenSource cts, bool background, bool retry)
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
            if (!retry)
            {
                var checkedAt = _now();
                _store.Update(f => f.LastCheckUtcMs = checkedAt);
            }
            Finish("ok", null, started, timings);
            return "ok";
        }
        catch (OperationCanceledException)
        {
            Finish("cancelled", null, started, timings);
            return "cancelled";
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[scan] failed: {ex.GetType().Name}: {ex.Message}");
            Finish("failed", ex.GetType().Name, started, timings);
            return "failed";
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
        var active = await _ai.IsActiveAsync(ct).ConfigureAwait(false);
        SetEntitled(active);
        if (!active)
        {
            return false;
        }
        var tokens = new List<string> { inventory.UserName, inventory.MachineName };
        if (!string.IsNullOrEmpty(inventory.UserProfile))
        {
            tokens.Add(ScanPaths.FileName(inventory.UserProfile));
        }
        var (batch, eligible) = _store.Read(f =>
        {
            // Every scan asks for every unanswered item (the backoff only decides when a quiet retry may start one); unsendable ones are looked at again in case their text changed.
            var waiting = f.Items.Where(ScanMerge.NeedsExplanation).Take(MaxExplainPerScan).ToList();
            return (ScanPrivacy.Build(waiting, tokens), waiting.Select(i => i.Key).ToList());
        });
        var sendable = batch.KeyMap.Values.Concat(batch.Twins.Values.SelectMany(t => t)).ToHashSet(StringComparer.Ordinal);
        var unsendable = eligible.Where(k => !sendable.Contains(k)).ToList();
        if (unsendable.Count > 0)
        {
            var at = _now();
            _store.Update(f =>
            {
                foreach (var item in f.Items.Where(i => unsendable.Contains(i.Key)))
                {
                    ScanMerge.NoteIssue(item, ScanExplainReasons.Unsendable, at);
                }
            });
        }
        for (var offset = 0; offset < batch.Items.Count; offset += ExplainBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = batch.Items.Skip(offset).Take(ExplainBatchSize).ToList();
            var outcome = await AskAsync(chunk, timings, ct).ConfigureAwait(false);
            if (outcome.Status == ScanExplainStatus.Unavailable)
            {
                SetEntitled(false);
                return false;
            }
            if (outcome.Status != ScanExplainStatus.Ok || outcome.Response is null)
            {
                timings.Count("explainFailed", 1);
                var failedAt = _now();
                var failedKeys = batch.Items.Skip(offset).SelectMany(i => ItemKeysOf(batch, i)).ToList();
                _store.Update(f =>
                {
                    foreach (var item in f.Items.Where(i => i.Ai is null && failedKeys.Contains(i.Key)))
                    {
                        ScanMerge.NoteIssue(item, ScanExplainReasons.Failed, failedAt);
                    }
                });
                return false;
            }
            timings.Count("answered", outcome.Response.Results.Count);
            timings.Count("pending", outcome.Response.Pending.Count);
            var mapped = new List<ScanExplainResult>();
            var invalid = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in outcome.Response.Results)
            {
                if (!batch.KeyMap.TryGetValue(result.Key, out var itemKey))
                {
                    continue;
                }
                var keys = new List<string> { itemKey };
                if (batch.Twins.TryGetValue(result.Key, out var twins))
                {
                    keys.AddRange(twins);
                }
                foreach (var key in keys)
                {
                    if (!ScanMerge.IsValid(result))
                    {
                        invalid.Add(key);
                        continue;
                    }
                    mapped.Add(new ScanExplainResult
                    {
                        Key = key, What = result.What, Category = result.Category, GamingImpact = result.GamingImpact,
                        SafeToRemove = result.SafeToRemove, Note = result.Note, Source = result.Source,
                    });
                }
            }
            var now = _now();
            var chunkKeys = chunk.SelectMany(i => ItemKeysOf(batch, i)).ToList();
            _store.Update(f =>
            {
                ScanMerge.ApplyAi(f, mapped, now);
                foreach (var item in f.Items.Where(i => i.Ai is null && chunkKeys.Contains(i.Key)))
                {
                    ScanMerge.NoteIssue(item, invalid.Contains(item.Key) ? ScanExplainReasons.Rejected : ScanExplainReasons.Deferred, now);
                }
            });
        }
        return true;
    }

    /// <summary>One request, asked again once after a pause when it failed: the api keeps what it answered before the connection dropped and serves it back without a new model call.</summary>
    private async Task<ScanExplainOutcome> AskAsync(List<ScanExplainItem> chunk, ScanTimings timings, CancellationToken ct)
    {
        ScanExplainOutcome outcome = new(ScanExplainStatus.Failed, null);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                await _delay(ExplainRetryDelay, ct).ConfigureAwait(false);
            }
            var requestStart = Stopwatch.GetTimestamp();
            outcome = await _ai!.ExplainAsync(chunk, ct).ConfigureAwait(false);
            timings.Add("explain", Stopwatch.GetTimestamp() - requestStart);
            timings.Count("sent", chunk.Count);
            if (outcome.Status != ScanExplainStatus.Failed)
            {
                break;
            }
        }
        return outcome;
    }

    private static string RequestKey(ScanExplainItem item) => ScanKey.ForRequest(item.Kind, item.Name, item.Publisher, item.Signer, item.Exe);

    private static IEnumerable<string> ItemKeysOf(ScanExplainBatch batch, ScanExplainItem item)
    {
        var requestKey = RequestKey(item);
        if (batch.KeyMap.TryGetValue(requestKey, out var itemKey))
        {
            yield return itemKey;
        }
        if (batch.Twins.TryGetValue(requestKey, out var twins))
        {
            foreach (var twin in twins)
            {
                yield return twin;
            }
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
