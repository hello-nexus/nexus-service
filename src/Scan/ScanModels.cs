using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nexus.Service.Models;

namespace Nexus.Service.Scan;

public static class ScanKinds
{
    public const string App = "app";
    public const string Service = "service";
    public const string Task = "task";
    public const string Startup = "startup";
    public const string Process = "process";
    public const string StoreApp = "store-app";
}

public static class ScanSourceKinds
{
    public const string Program = "program";
    public const string StoreApp = "store-app";
    public const string Run = "run";
    public const string StartupFolder = "startup-folder";
    public const string Task = "task";
    public const string Service = "service";
}

public static class ScanChangeTypes
{
    public const string Appeared = "appeared";
    public const string Gone = "gone";
    public const string StartupDisabled = "startup-disabled";
    public const string StartupEnabled = "startup-enabled";
    public const string Uninstalled = "uninstalled";
    public const string Marked = "marked";
    public const string Unmarked = "unmarked";
    public const string Explained = "explained";
    public const string Cleaned = "cleaned";
}

public static class ScanLocalClass
{
    public const string Nexus = "nexus";
    public const string Yours = "yours";
}

/// <summary>Stable result codes the web translates; the English message beside each is only a fallback.</summary>
public static class ScanCodes
{
    public const string RestorePointFailed = "restore-point-failed";
    public const string RefusedProtected = "refused-protected";
    public const string NotFound = "not-found";
    public const string UninstallerRunning = "uninstaller-running";
    public const string UninstallerRefused = "uninstaller-refused";
    public const string UninstallerNotFinished = "uninstaller-not-finished";
    public const string NothingStopped = "nothing-stopped";
    public const string StartupPartial = "startup-partial";
    public const string StorePackageInvalid = "store-package-invalid";
    public const string StoreRemoveFailed = "store-remove-failed";
    public const string AlreadyQueued = "already-queued";
    public const string CleanupRunning = "cleanup-running";
    public const string ScanRunning = "scan-running";
    public const string Unsupported = "unsupported";
    public const string Invalid = "invalid-request";
    public const string StoreUnavailable = "store-unavailable";
    public const string Unexpected = "unexpected";
}

/// <summary>Where an item stands with its explanation, so the web can tell "still being looked up" from "will not be looked up".</summary>
public static class ScanExplainStates
{
    /// <summary>The item has an AI answer.</summary>
    public const string Explained = "explained";
    /// <summary>No answer yet and one will be asked for again by itself; ExplainReason says whether it is just queued or the last try did not return it.</summary>
    public const string Pending = "pending";
    /// <summary>Never sent by design: Nexus's own items and the user's own scripts and tasks.</summary>
    public const string Local = "local";
    /// <summary>No lookup will happen: the account or build gets no explanations, the item has nothing to send, or it is gone.</summary>
    public const string Unavailable = "unavailable";
}

public static class ScanExplainReasons
{
    /// <summary>pending: waiting for the next scan or check; nothing has gone wrong.</summary>
    public const string Queued = "queued";
    /// <summary>pending: the last request failed or timed out.</summary>
    public const string Failed = "failed";
    /// <summary>pending: the service answered but held this item back (a daily limit, another scan in flight, nothing usable from the model).</summary>
    public const string Deferred = "deferred";
    /// <summary>pending: the answer for this item was invalid and was dropped.</summary>
    public const string Rejected = "rejected";
    /// <summary>local: Nexus's own item.</summary>
    public const string Nexus = "nexus";
    /// <summary>local: a script or task the user wrote.</summary>
    public const string Yours = "yours";
    /// <summary>unavailable: no Wingman Pro on this account, or an unofficial build.</summary>
    public const string NotEntitled = "not-entitled";
    /// <summary>unavailable: nothing is left to send once private text is removed.</summary>
    public const string Unsendable = "unsendable";
    /// <summary>unavailable: the item is no longer on the PC.</summary>
    public const string Gone = "gone";
}

public static class ScanSignStates
{
    public const string Signed = "signed";
    public const string Unsigned = "unsigned";
    public const string Unknown = "unknown";
}

public sealed class ScanSource
{
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class ScanAi
{
    public string What { get; set; } = "";
    public string Category { get; set; } = "";
    public string GamingImpact { get; set; } = "";
    public string SafeToRemove { get; set; } = "";
    public string Note { get; set; } = "";
    public long ExplainedUtcMs { get; set; }
}

public sealed class ScanMark
{
    public string Mark { get; set; } = "";
    public string? Note { get; set; }
    public long MarkedUtcMs { get; set; }
}

public sealed class ScanItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public List<string> Kinds { get; set; } = new();
    public List<ScanSource> Sources { get; set; } = new();
    public string? Signer { get; set; }
    public bool Signed { get; set; }
    /// <summary>signed, unsigned or unknown: a file that could not be read is not reported as unsigned.</summary>
    public string SignState { get; set; } = ScanSignStates.Unknown;
    public bool RunsAsSystem { get; set; }
    public bool Orphan { get; set; }
    public bool MissingFile { get; set; }
    public string? Parent { get; set; }
    public double MemMb { get; set; }
    public double? MemMb7d { get; set; }
    public double CpuPct7d { get; set; }
    public double? InGameCpuPct { get; set; }
    public double? InGameMemMb { get; set; }
    public bool StartupEnabled { get; set; }
    public double? DiskMb { get; set; }
    public long? LastUsedUtcMs { get; set; }
    public int UsedDays30 { get; set; }
    public ScanHardwareLink? HardwareLink { get; set; }
    public bool NexusReplaces { get; set; }
    public bool NeededByGames { get; set; }
    public bool IsMicrosoft { get; set; }
    public bool IsDriver { get; set; }
    /// <summary>Antivirus, EDR, firewall, VPN or backup software, or an item with a protected service: never changed at machine level.</summary>
    public bool IsSecurity { get; set; }
    /// <summary>Some of its sources live in the signed-in user's registry hive, so it cannot be judged gone without that hive.</summary>
    public bool UserScoped { get; set; }
    /// <summary>The kinds of its startup entries (run-user, run-machine, task, service and so on).</summary>
    public List<string> StartupEntryKinds { get; set; } = new();
    /// <summary>What the scan found the item has; the can* flags below add the policy on top at read time.</summary>
    public bool HasStartupEntries { get; set; }
    public bool HasUninstaller { get; set; }
    public bool HasStoreApp { get; set; }
    public bool HasRunning { get; set; }
    public bool CanDisableStartup { get; set; }
    public bool CanStop { get; set; }
    public bool CanUninstall { get; set; }
    public bool CanRemoveStoreApp { get; set; }
    public ScanRecommendation? Recommended { get; set; }
    public long FirstSeenUtcMs { get; set; }
    public long LastSeenUtcMs { get; set; }
    public string Status { get; set; } = "present";
    public bool IsNew { get; set; }
    /// <summary>Set on every read; null in the stored file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unseen { get; set; }
    /// <summary>When the user's page first showed this item; stored, never sent over HTTP (cleared on read).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SeenUtcMs { get; set; }
    public string? LocalClass { get; set; }
    /// <summary>The leaf name of the primary executable; part of the identity of an item with no installed program.</summary>
    public string? ExeName { get; set; }
    /// <summary>The kind the explain request carries and the key rule follows.</summary>
    public string PrimaryKind { get; set; } = ScanKinds.Process;
    public ScanAi? Ai { get; set; }
    /// <summary>explained, pending, local or unavailable; set on every read. Stored items leave it null, so it is never written to the findings file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExplainState { get; set; }
    /// <summary>Why, for pending, local and unavailable; null when explained.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExplainReason { get; set; }
    /// <summary>Stored only: why the last lookup did not give this item an answer (a ScanExplainReasons pending or unsendable value). Cleared on every read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExplainIssue { get; set; }
    /// <summary>Stored only: how many lookups were held back or rejected for this item; drives the backoff. Cleared on every read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ExplainAttempts { get; set; }
    /// <summary>Stored only: a quiet retry of unanswered items does not start for this item before this time. Cleared on every read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ExplainRetryAfterUtcMs { get; set; }
    public ScanMark? Mark { get; set; }
    public bool Flagged { get; set; }

    public ScanItem Copy() => (ScanItem)MemberwiseClone();
}

public sealed class ScanHardwareLink
{
    public string Vendor { get; set; } = "";
    public bool Present { get; set; }
    public long? LastSeenUtcMs { get; set; }
}

public sealed class ScanRecommendation
{
    public string Action { get; set; } = "";
    public List<string> Reasons { get; set; } = new();
}

public static class ScanActions
{
    public const string DisableStartup = "disable-startup";
    public const string Stop = "stop";
    public const string Uninstall = "uninstall";
    public const string RemoveStoreApp = "remove-store-app";

    public static bool IsValid(string? action) => action is DisableStartup or Stop or Uninstall or RemoveStoreApp;
}

public sealed class ScanChange
{
    public long TUtcMs { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Detail { get; set; }
    public string? Action { get; set; }
    public double? FreedMemMb { get; set; }
    public double? FreedDiskMb { get; set; }
}

public sealed class ScanMarkEntry
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mark { get; set; } = "";
    public string? Note { get; set; }
    public long MarkedUtcMs { get; set; }
}

/// <summary>What was changed on one startup entry and what it held before, so the change reverses exactly.</summary>
public sealed class ScanStartupRecordEntry
{
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string? PreviousApproved { get; set; }
    public int? PreviousStart { get; set; }
    public bool? PreviousDelayed { get; set; }
    public bool? PreviousEnabled { get; set; }
    public long ChangedUtcMs { get; set; }
}

public sealed class ScanStartupRecord
{
    public string Key { get; set; } = "";
    public List<ScanStartupRecordEntry> Entries { get; set; } = new();
}

public sealed class ScanPendingUninstall
{
    public string Key { get; set; } = "";
    public long RequestedUtcMs { get; set; }
}

/// <summary>The one persisted findings file, updated in place by every scan.</summary>
public sealed class ScanFindingsFile
{
    public int Version { get; set; } = 1;
    public List<string> PrivateTokens { get; set; } = new();
    public long LastScanUtcMs { get; set; }
    /// <summary>When the last full check finished (a manual scan or the daily one, not a quiet retry of unanswered items); 0 in files from before it existed.</summary>
    public long LastCheckUtcMs { get; set; }
    public long BaselineUtcMs { get; set; }
    public List<ScanItem> Items { get; set; } = new();
    public List<ScanMarkEntry> Marks { get; set; } = new();
    public List<ScanChange> Changes { get; set; } = new();
    public List<ScanStartupRecord> Startup { get; set; } = new();
    public List<ScanPendingUninstall> PendingUninstalls { get; set; } = new();
    public ScanFirstScan FirstScan { get; set; } = new();
    public ScanReclaimed Reclaimed { get; set; } = new();
}

public sealed class ScanFirstScan
{
    public long CompletedUtcMs { get; set; }
    public bool Reviewed { get; set; }
}

/// <summary>Totals of measured cleanup results only.</summary>
public sealed class ScanReclaimed
{
    public double MemMb { get; set; }
    public double DiskMb { get; set; }
    public int StartupItems { get; set; }
    public long SinceUtcMs { get; set; }
}

public sealed class ScanFindingsResponse
{
    public long LastScanUtcMs { get; set; }
    public bool Supported { get; set; }
    public List<ScanItem> Items { get; set; } = new();
    public List<ScanChange> Changes { get; set; } = new();
    public ScanFirstScan FirstScan { get; set; } = new();
    public ScanReclaimed Reclaimed { get; set; } = new();
    /// <summary>The cleanup job still running, or null.</summary>
    public string? ActiveCleanupJobId { get; set; }
}

public sealed class ScanStatusResponse
{
    public bool Supported { get; set; }
    public bool Running { get; set; }
    /// <summary>0 to 1 while a scan runs, by phase; absent when idle.</summary>
    public double? Progress { get; set; }
    /// <summary>idle or running.</summary>
    public string State { get; set; } = "idle";
    public string? ScanId { get; set; }
    public string? Phase { get; set; }
    public long StartedUtcMs { get; set; }
    public long LastScanUtcMs { get; set; }
    public long LastScanDurationMs { get; set; }
    /// <summary>ok, cancelled or failed; null before the first scan of this run of the service.</summary>
    public string? LastResult { get; set; }
    public string? LastError { get; set; }
    /// <summary>Items still waiting for an explanation after the last scan.</summary>
    public int UnexplainedCount { get; set; }
    public bool AiAvailable { get; set; }
}

public sealed class ScanRunResponse
{
    public string ScanId { get; set; } = "";
    public bool Started { get; set; }
}

public sealed class ScanMarkBody
{
    public string? Mark { get; set; }
    public string? Note { get; set; }
}

public sealed class ScanSeenBody
{
    public List<string?>? Keys { get; set; }
}

public sealed class ScanMarksResponse
{
    public List<ScanMarkEntry> Marks { get; set; } = new();
}

public sealed class ScanStartupBody
{
    public bool Enabled { get; set; }
}

public sealed class ScanStartupResponse : ApiResponse
{
    public string? Code { get; set; }
    public bool StartupEnabled { get; set; }
    public int Changed { get; set; }
    /// <summary>Entries that still start with Windows after the change: the action is only reported as done when this is empty.</summary>
    public List<ScanSource> Remaining { get; set; } = new();
}

public sealed class ScanUninstallResponse : ApiResponse
{
    public string? Code { get; set; }
    public bool Launched { get; set; }
    public bool Elevated { get; set; }
}

public sealed class ScanCleanupAction
{
    public string Key { get; set; } = "";
    public string Action { get; set; } = "";
}

public sealed class ScanCleanupBody
{
    public List<ScanCleanupAction>? Actions { get; set; }
    /// <summary>Run uninstall and remove actions even though Windows could not create a restore point.</summary>
    public bool ContinueWithoutRestorePoint { get; set; }
}

public sealed class ScanCleanupStartResponse : ApiResponse
{
    public string? Code { get; set; }
    public string JobId { get; set; } = "";
}

public sealed class ScanCleanupActionStatus
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Action { get; set; } = "";
    /// <summary>queued, running, done, failed or needs-user.</summary>
    public string Status { get; set; } = "queued";
    public string? Message { get; set; }
    public string? Code { get; set; }
    public double? FreedMemMb { get; set; }
    public double? FreedDiskMb { get; set; }
}

public sealed class ScanRestorePointStatus
{
    public bool Created { get; set; }
    public string? Note { get; set; }
}

public sealed class ScanCleanupJobResponse : ApiResponse
{
    public string JobId { get; set; } = "";
    /// <summary>running or done.</summary>
    public string State { get; set; } = "running";
    public List<ScanCleanupActionStatus> Actions { get; set; } = new();
    public ScanRestorePointStatus? RestorePoint { get; set; }
}

public sealed class ScanExplainItem
{
    public string Name { get; set; } = "";
    public string? Publisher { get; set; }
    public string? Signer { get; set; }
    public string? Exe { get; set; }
    public string Kind { get; set; } = ScanKinds.App;
}

public sealed class ScanExplainRequest
{
    public List<ScanExplainItem> Items { get; set; } = new();
}

public sealed class ScanExplainResult
{
    public string Key { get; set; } = "";
    public string What { get; set; } = "";
    public string Category { get; set; } = "";
    public string GamingImpact { get; set; } = "";
    public string SafeToRemove { get; set; } = "";
    public string Note { get; set; } = "";
    public string? Source { get; set; }
}

public sealed class ScanExplainResponse
{
    public List<ScanExplainResult> Results { get; set; } = new();
    public List<string> Pending { get; set; } = new();
}

public sealed class McpScanItem
{
    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Flagged { get; set; }
    public string? What { get; set; }
    public string? Category { get; set; }
    public string? GamingImpact { get; set; }
    public string? SafeToRemove { get; set; }
    public string? Note { get; set; }
    public double MemMb { get; set; }
    public double CpuPct7d { get; set; }
    public double? InGameCpuPct { get; set; }
    public bool StartsWithWindows { get; set; }
    public bool RunsAsSystem { get; set; }
    public bool Unsigned { get; set; }
    public bool Orphan { get; set; }
    public bool MissingFile { get; set; }
    public string? UserMark { get; set; }
    public string? LocalClass { get; set; }
}

public sealed class McpScanFindingsResult
{
    public bool Supported { get; set; }
    public long LastScanUtcMs { get; set; }
    public int Total { get; set; }
    public int Flagged { get; set; }
    public string? Message { get; set; }
    public List<McpScanItem> Items { get; set; } = new();
}
