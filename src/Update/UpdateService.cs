using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Localization;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Update;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;
#if WINDOWS
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;
#endif

namespace Nexus.Service.Update;

/// <summary>
/// Singleton update engine. Implements IHostedService so it polls on a
/// background timer. Holds mutable status and progress DTOs the routes read.
///
/// Key invariants:
/// - Never blocks startup. All polling + installs are fire-and-forget or
///   background tasks. Every poll failure is swallowed into lastCheckError.
/// - One install at a time (gate via Interlocked + CancellationTokenSource).
/// - UpdateMode "notify": detect only; no background download.
/// - UpdateMode "download": stage a download+verify; installer not launched
///   until the user triggers POST /update/start.
/// - UpdateMode "always": stage a download+verify on detection; apply on the
///   next restart via ApplyPendingOnStartup (never launches mid-session).
/// </summary>
public sealed class UpdateService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(4);

    private readonly IUpdateSource _source;
    private readonly UpdateDownloader _downloader;
    private readonly IConfigStore _store;
    private readonly FirmwareFlasher _flasher;
    private readonly MultiplexHub _hub;
#if WINDOWS
    private readonly HelperRegistry _helperRegistry;
#endif

    // Status DTO - read by routes, written only by this service.
    // CanAutoInstall is known before the first check, which can be late or held off.
    private volatile UpdateStatusResponse _status = new() { CurrentVersion = BuildInfo.Version, CanAutoInstall = CanApplyUpdates };
    // Progress DTO - read by routes during an active install.
    private volatile UpdateProgressResponse _progress = new();

    // Set when ApplyPendingOnStartup confirms the version advanced. Returned by
    // GET /update/status for 60 seconds, then cleared. Not cleared on read, so
    // concurrent readers (the sidebar poll and the what's-new auto-opener) all
    // see it; clearing on first read let the sidebar consume it and the
    // auto-opener miss the post-update what's-new view.
    // Accessed only via Volatile.Read/Write + Interlocked; no `volatile` keyword
    // because passing a volatile field by ref to Interlocked is CS0420.
    private string _justUpdatedTo = "";
    private long _justUpdatedToSetAtTicks;
    private const long JustUpdatedToTimeoutTicks = 60L * TimeSpan.TicksPerSecond;

#if WINDOWS
    // Set when this start resolves an install attempt (advanced or failed): any
    // "Updating Nexus" splash still on screen belongs to it and must go.
    private int _dismissUpdaterSplash;
#endif

    // Gate: 0 = idle, 1 = in progress.
    private int _installing;

    /// <summary>True while an install or background stage holds the install gate.</summary>
    public bool IsInstalling => Volatile.Read(ref _installing) != 0;

    /// <summary>Raised when an update transitions into the installing state so active Assist sessions terminate immediately.</summary>
    public event Action? UpdateInstalling;

    /// <summary>Takes the install gate for a service restart: false when an install or stage already holds it, and no install can start while it is held.</summary>
    public bool TryHoldInstallGate() => Interlocked.CompareExchange(ref _installing, 1, 0) == 0;

    /// <summary>Gives back a gate taken by <see cref="TryHoldInstallGate"/> when the restart did not go ahead.</summary>
    public void ReleaseInstallGate() => Interlocked.Exchange(ref _installing, 0);
    private CancellationTokenSource? _installCts;

    // A background auto-stage (download/always) holds _installing while it
    // downloads. A user trigger arriving in that window sets this so the stage
    // launches the installer when it finishes, instead of being rejected.
    private volatile bool _launchAfterStage;
    private volatile bool _launchAfterStageReopen;

    // True while the install gate is held by a background auto-stage (never by a
    // user-triggered install), so a channel switch may cancel it.
    private volatile bool _installIsBackground;
    // Serializes "Update now" adopting a background stage against a channel switch cancelling it.
    private readonly object _adoptLock = new();

    private sealed record ChannelPreview(string Channel, UpdateManifest Manifest, DateTime FetchedUtc);
    private static readonly TimeSpan PreviewMaxAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SwitchCancelWait = TimeSpan.FromSeconds(10);
    // Last non-empty GET /update/channel-target result, reused by the switch POST.
    private volatile ChannelPreview? _preview;

    private volatile UpdateManifest? _latestManifest;
    // Summary of the files that failed the install-manifest check when no automatic repair is
    // left; null while the install verifies (or has no manifest). Surfaced on GET /update/status.
    private volatile string? _installDamage;
#if WINDOWS
    // A damage state was cleared this run: helpers must be told to drop the tray item.
    private volatile bool _installDamageCleared;
#endif
    private volatile bool _updateReady;

    // Set once a check succeeds. Gates the cold-boot short-retry so a transient
    // boot-time failure (DNS not up, a refused request) isn't stranded until the
    // next PollInterval.
    private volatile bool _hadSuccessfulCheck;
    // UTC ticks of the next automatic check after a rate-limit refusal; 0 when none. In memory only.
    private long _retryAtTicks;
    private volatile string? _stagedInstallerPath;
    // Version the staged installer is for. A newer manifest supersedes it, so the
    // auto-stage guard re-stages instead of leaving the queued install on the old
    // version.
    private volatile string? _stagedVersion;

    // Last (updateAvailable, updateReady) pushed over the WS. The status-changed
    // broadcast fires only on the rising edge of either, keeping the 4h poll off
    // the wire when the state is unchanged.
    private bool _broadcastUpdateAvailable;
    private bool _broadcastUpdateReady;
    private readonly object _broadcastLock = new();

    public UpdateService(
        IUpdateSource source,
        UpdateDownloader downloader,
        IConfigStore store,
        FirmwareFlasher flasher,
        MultiplexHub hub
#if WINDOWS
        , HelperRegistry helperRegistry
#endif
        )
    {
        _source = source;
        _downloader = downloader;
        _store = store;
        _flasher = flasher;
        _hub = hub;
#if WINDOWS
        _helperRegistry = helperRegistry;
#endif
    }

    /// <summary>Current status snapshot for GET /update/status.</summary>
    public UpdateStatusResponse Status
    {
        get
        {
            var snap = _status;
            var damage = _installDamage;
            var justUpdated = Volatile.Read(ref _justUpdatedTo);
            if (justUpdated == "")
            {
                return damage is null ? snap : SnapWithJustUpdatedTo(snap, "", damage);
            }

            var elapsed = DateTime.UtcNow.Ticks - Volatile.Read(ref _justUpdatedToSetAtTicks);
            if (elapsed < JustUpdatedToTimeoutTicks)
            {
                return SnapWithJustUpdatedTo(snap, justUpdated, damage);
            }

            // Window elapsed: clear so later reads skip the timeout check. Guard
            // against clobbering a newer value set between the read and here.
            Interlocked.CompareExchange(ref _justUpdatedTo, "", justUpdated);
            return damage is null ? snap : SnapWithJustUpdatedTo(snap, "", damage);
        }
    }

    private static UpdateStatusResponse SnapWithJustUpdatedTo(UpdateStatusResponse snap, string justUpdated, string? installDamage)
    {
        return new UpdateStatusResponse
        {
            CurrentVersion = snap.CurrentVersion,
            LatestVersion = snap.LatestVersion,
            UpdateAvailable = snap.UpdateAvailable,
            Channel = snap.Channel,
            UpdateMode = snap.UpdateMode,
            ReleaseNotes = snap.ReleaseNotes,
            LastCheckedUnix = snap.LastCheckedUnix,
            LastCheckError = snap.LastCheckError,
            State = snap.State,
            UpdateReady = snap.UpdateReady,
            JustUpdatedTo = justUpdated,
            PublishedAtUnix = snap.PublishedAtUnix,
            DownloadUrl = snap.DownloadUrl,
            CanAutoInstall = snap.CanAutoInstall,
            CanStage = snap.CanStage,
            InstallDamaged = installDamage is not null,
            InstallDamageDetail = installDamage ?? "",
        };
    }

    /// <summary>Current progress snapshot for GET /update/progress.</summary>
    public UpdateProgressResponse Progress => _progress;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
#if WINDOWS
        // Clean any stale OTA installer tasks from a prior interrupted install.
        try { UpdateInstaller.CleanOrphanedTasks(); } catch { }
#endif

        // Align UpdateChannel with the running build when the version changed.
        SyncChannelToVersion();

        // Apply or diagnose a staged install marker from a prior run.
        ApplyPendingOnStartup(stoppingToken);
#if WINDOWS
        DismissUpdaterSplashOnHelperConnect();
        AnnounceInstallDamageOnHelperConnect();
#endif

        // ApplyPendingOnStartup no longer self-stops; fall through to the poll
        // loop, which the installer's net stop cancels when an install proceeds.
        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        // Housekeeping above still runs unconditionally: a machine rebuilt without
        // a credential must still apply or clear a marker an official build staged.
        // Only the poll loop is ours.
        if (!Common.ClientCredential.IsOfficial)
        {
            return;
        }

        // Beat once at startup, then every PollInterval. PeriodicTimer drops
        // drift if a check runs long.
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            await PollGatedAsync(stoppingToken).ConfigureAwait(false);

            if (!_hadSuccessfulCheck
                && Interlocked.Read(ref _retryAtTicks) == 0
                && !await RetryUntilFirstCheckAsync(stoppingToken).ConfigureAwait(false))
            {
                return;
            }

            // A rate-limit refusal sets the retry time: poll again then, not at the next 4h tick.
            while (Interlocked.Read(ref _retryAtTicks) is var ticks and > 0)
            {
                var wait = new DateTimeOffset(ticks, TimeSpan.Zero) - DateTimeOffset.UtcNow;
                try
                {
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                // A manual check may have set a later time while we waited; wait for that one instead.
                if (Interlocked.CompareExchange(ref _retryAtTicks, 0, ticks) != ticks)
                {
                    continue;
                }

                await PollGatedAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The startup check can fail on a cold boot (DNS not up yet) or be refused
    /// (rate limit, outage). Retry on a short capped backoff until a check
    /// succeeds, so a transient failure isn't stranded until the next
    /// PollInterval. Returns false if cancelled.
    /// </summary>
    private async Task<bool> RetryUntilFirstCheckAsync(CancellationToken ct)
    {
        // Cold-boot DNS comes up within seconds; cap the fast-retry window (~10
        // min of 15s->120s backoff) so a box that is genuinely offline falls
        // back to the normal 4h cadence instead of polling (and logging) forever.
        const int maxAttempts = 8;
        var delaySeconds = 15;
        for (var attempt = 0; attempt < maxAttempts && !_hadSuccessfulCheck && Interlocked.Read(ref _retryAtTicks) == 0 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            try
            {
                await PollGatedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[update] poll iteration failed: {ex.GetType().Name}: {ex.Message}");
            }

            delaySeconds = Math.Min(delaySeconds * 2, 120);
        }
        return !ct.IsCancellationRequested;
    }

    /// <summary>
    /// Derives the correct UpdateChannel from the running build's version when
    /// the version has changed since the last run. A prerelease build sets "beta";
    /// a stable build sets "production". No-ops when the version is unchanged,
    /// preserving a manual channel choice across restarts of the same build.
    /// </summary>
    private void SyncChannelToVersion()
    {
        var s = _store.Load();
        var (channel, changed) = ResolveChannelForBuild(
            s.Update.LastRunVersion,
            BuildInfo.Version,
            s.Update.UpdateChannel);

        if (!changed)
        {
            return;
        }

        _store.Update(settings =>
        {
            settings.Update.UpdateChannel = channel;
            settings.Update.LastRunVersion = BuildInfo.Version;
        });
    }

    /// <summary>
    /// Whether a detected newer release should be surfaced to the dashboard.
    /// Asset selection already filters by OS, so any resolved manifest carries
    /// a download link installable on this platform; the offer itself is not
    /// gated by whether the service can apply it (see <see cref="ShouldAutoStage"/>).
    /// </summary>
    internal static bool CanOfferUpdate(bool isNewer) => isNewer;

    /// <summary>
    /// Whether a background auto-stage (download+verify, mode "download" or
    /// "always") should start. An install that cannot apply updates (see
    /// <see cref="CanApplyUpdates"/>) never background-downloads; it only
    /// offers the manual DownloadUrl. Staging also needs the asset's hash from
    /// SHA256SUMS, so a release without one is not downloaded only to be discarded.
    /// </summary>
    internal static bool ShouldAutoStage(bool offerUpdate, string mode, bool alreadyStaged, bool canApply, bool hashPublished) =>
        offerUpdate && (mode is "download" or "always") && !alreadyStaged && canApply && hashPublished;

    /// <summary>Whether this install hands updates to an installer itself (Windows
    /// Inno Setup, Linux install.sh, macOS bundle swap) rather than linking the download.</summary>
    private static bool CanApplyUpdates => OperatingSystem.IsWindows() || UnixUpdateApplier.CanAutoInstall;

    /// <summary>
    /// Pure channel-derivation logic: given the persisted last-run version, the
    /// current build version, and the current channel, returns the channel that
    /// should be active and whether the settings need to be written.
    /// </summary>
    internal static (string channel, bool changed) ResolveChannelForBuild(
        string lastRunVersion,
        string buildVersion,
        string currentChannel)
    {
        if (string.Equals(lastRunVersion, buildVersion, StringComparison.Ordinal))
        {
            return (currentChannel, false);
        }

        var channel = VersionCompare.IsPrerelease(buildVersion) ? "beta" : "production";
        return (channel, true);
    }

    /// <summary>
    /// Applies or diagnoses a staged install marker on startup.
    /// Success (version advanced): sets JustUpdatedTo and deletes the marker. Dashboard reopen
    /// is handled by the helper reading the flag file written before the installer was launched.
    /// Pending + always mode: re-verifies and launches the staged installer, then stops the service.
    /// Pending + other modes: no-op (notify/download wait for an explicit user trigger).
    /// Attempted but version did not advance: boot-loop guard; clears marker and sets failed state.
    /// </summary>
    private void ApplyPendingOnStartup(CancellationToken ct)
    {
        var s = _store.Load();

        // Lock the staging dir before trusting anything in it: a non-admin can
        // otherwise pre-create it under user-writable %ProgramData% and plant a
        // marker/installer the SYSTEM apply path would run.
        try { UpdateDownloader.EnsureSecureStagingDir(); } catch { }

        // A damage state recorded by an earlier run stands until a verified-good check clears it.
        _installDamage = InstallDamageStore.Default.Read();

        var marker = StagedInstallMarkerStore.Read();
        // Every start gets one integrity pass. The marker paths that install or retry verify on
        // their own below; the rest (no marker, a dev build, a staged update still waiting) would
        // otherwise never re-check, and a damage state could not clear after a manual reinstall.
        if (!MarkerPathVerifiesInstall(marker, BuildInfo.Version))
        {
            RoutineIntegrityCheck();
        }
        if (marker is null)
        {
            return;
        }

        // A dev build outranks every release, so a staged marker would read as "installed" and
        // open the What's New modal for an update that never ran. Drop it without announcing.
        if (DropsMarkerSilently(marker, BuildInfo.Version))
        {
            TryDeleteStagedFile(marker.InstallerPath);
            StagedInstallMarkerStore.Delete();
            UnixUpdateApplier.DeleteExtractedPayload();
            return;
        }

        // Install succeeded: at or beyond the marker's target, or exactly it for a channel switch.
        if (InstallSucceeded(marker, BuildInfo.Version))
        {
            // The new exe is running, but an install killed mid-copy can still have left
            // other files old or missing. Full hash check before calling it done.
            if (!VerifyInstalledPayload(marker, s, ct, versionAdvanced: true))
            {
                return;
            }

            // Ticks written before the string so any reader that observes the
            // non-empty string sees the already-committed ticks value.
            Volatile.Write(ref _justUpdatedToSetAtTicks, DateTime.UtcNow.Ticks);
            Volatile.Write(ref _justUpdatedTo, BuildInfo.Version);
            StagedInstallMarkerStore.Delete();
            UnixUpdateApplier.DeleteExtractedPayload();
#if WINDOWS
            Volatile.Write(ref _dismissUpdaterSplash, 1);
#endif
            return;
        }

        // Marker names a version newer than what is running.
        if (marker.State == StagedInstallMarkerStore.StatePending && !marker.ExactVersion)
        {
            // Staged before a manual install moved this machine to the other track:
            // applying it would undo that move.
            if (VersionCompare.IsPrerelease(marker.Version) != VersionCompare.IsPrerelease(BuildInfo.Version))
            {
                Console.Error.WriteLine($"[update] dropping staged {marker.Version}: it belongs to the other track than {BuildInfo.Version}");
                TryDeleteStagedFile(marker.InstallerPath);
                StagedInstallMarkerStore.Delete();
                return;
            }

            if (s.Update.UpdateMode == "always")
            {
                // Downloaded and verified but not yet launched. Apply it now, unless the OS is going
                // down: the marker stays pending and the next normal start applies it.
                if (DeferForOsShutdown($"install of {marker.Version}"))
                {
                    return;
                }
                ApplyPendingInstall(marker, s, ct);
            }
            // notify/download: staged installer waits for POST /update/start.
            return;
        }

        // State is "attempted" (or any unrecognized value): the installer was
        // launched but the version did not advance. Retry it (capped) when the
        // payload is mixed or cannot be checked, else the boot-loop guard below.
        if (!VerifyInstalledPayload(marker, s, ct, versionAdvanced: false))
        {
            return;
        }

        Console.Error.WriteLine($"[update] staged install of {marker.Version} did not advance version; treating as failed");
        StagedInstallMarkerStore.Delete();
#if WINDOWS
        Volatile.Write(ref _dismissUpdaterSplash, 1);
#endif

        _status = new UpdateStatusResponse
        {
            CurrentVersion = BuildInfo.Version,
            LatestVersion = marker.Version,
            // A failed channel switch may name an older build; it is not an update.
            UpdateAvailable = !marker.ExactVersion,
            Channel = string.IsNullOrEmpty(s.Update.UpdateChannel) ? "production" : s.Update.UpdateChannel,
            UpdateMode = s.Update.UpdateMode,
            ReleaseNotes = "",
            LastCheckedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            LastCheckError = $"Install of {marker.Version} did not complete.",
            State = "failed",
            UpdateReady = false,
            CanAutoInstall = CanApplyUpdates,
            // Keeps the badge gated on a staged install until the next poll.
            CanStage = true,
        };
    }

    private const string IntegrityLog = "[install-integrity]";

    /// <summary>
    /// True (and logged) when the OS is shutting down, so no installer may be launched. A service can
    /// be started again mid-shutdown; the installer then copies files and fails on the write-protected
    /// volume and registry, and Inno's rollback finishes a half-done job.
    /// </summary>
    /// <summary>Reports a user-triggered install that was held back by an OS shutdown. The marker is left pending, never attempted.</summary>
    private void DeferredByShutdown(string version)
    {
        SetProgressFailed("The system is shutting down; the update will install on the next start.", version);
        UpdateStatusState("ready");
#if WINDOWS
        try { TrayCommands.CloseUpdaterWindowAsync(_helperRegistry).ObserveFaults(); } catch { }
#endif
    }

    private static bool DeferForOsShutdown(string what)
    {
        if (!OsShutdownGuard.IsShuttingDown(UpdateDownloader.StagingDir, out var reason))
        {
            return false;
        }
        Console.Error.WriteLine($"[update] deferring {what} to the next normal start: {reason}");
        return true;
    }

    private static string InstallDir => AppContext.BaseDirectory;

    /// <summary>
    /// After a verified install, deletes what interrupted or held-file installs left in the install
    /// dir (each killed copy can leave a temp file the size of Nexus.exe). The installer sweeps
    /// too, but only when the next install runs.
    /// </summary>
    private static void SweepInstallerLeftovers()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            var n = InstallManifest.SweepInstallerLeftovers(InstallDir);
            if (n > 0)
            {
                ServiceLog.Info($"{IntegrityLog} removed {n} installer leftover file(s)");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{IntegrityLog} leftover sweep failed: {ex.Message}");
        }
    }

    /// <summary>Records the failure state durably: it lasts until a verified-good check clears it.</summary>
    private void SetInstallDamage(string summary)
    {
        _installDamage = summary;
#if WINDOWS
        _installDamageCleared = false;
#endif
        InstallDamageStore.Default.Write(summary);
    }

    private void ClearInstallDamage()
    {
        if (_installDamage is null)
        {
            return;
        }
        ServiceLog.Info($"{IntegrityLog} install verified; clearing damage state");
        _installDamage = null;
#if WINDOWS
        _installDamageCleared = true;
#endif
        InstallDamageStore.Default.Clear();
    }

    /// <summary>
    /// Start with no pending marker. Normally existence + size of the web bundle and root
    /// binaries. While a damage state is recorded, a full hash pass over every entry: only a
    /// verified-good result clears it. Never reinstalls (no staged installer is trusted here). A
    /// manifest left by a different build (a direct publish over an install) is skipped.
    /// </summary>
    private void RoutineIntegrityCheck()
    {
        var wasDamaged = _installDamage is not null;
        var v = InstallIntegrityPolicy.Evaluate(
            InstallDir,
            wasDamaged ? InstallVerifier.Scope.Full : InstallVerifier.Scope.Routine,
            hash: wasDamaged,
            requireManifest: false,
            expectedVersion: BuildInfo.Version);
        switch (v.Status)
        {
            case InstallVerificationStatus.NoManifest:
                ServiceLog.Info($"{IntegrityLog} no install manifest; skipping check");
                break;
            case InstallVerificationStatus.StaleManifest:
                ServiceLog.Info($"{IntegrityLog} {v.Problems[0]}; skipping check");
                break;
            case InstallVerificationStatus.Ok:
                ServiceLog.Info($"{IntegrityLog} routine check ok ({v.FilesChecked} files)");
                ClearInstallDamage();
                SweepInstallerLeftovers();
                break;
            default:
                Console.Error.WriteLine($"{IntegrityLog} routine check FAILED: {v.Summary}");
                SetInstallDamage(v.Summary);
                break;
        }
    }

    /// <summary>
    /// Verifies the installed payload against the manifest after an install and decides what
    /// follows. Returns true when startup should continue with its existing handling (verified, or
    /// nothing to verify against and nothing to retry). Returns false when this method took over:
    /// it relaunched the staged installer, or recorded a failure.
    ///
    /// Telling "the install broke" from "there was never a manifest": this code only runs in builds
    /// that ship one. After a finished install (<paramref name="versionAdvanced"/>) the running build
    /// is the new, manifest-shipping one, so a missing or truncated manifest means the copy never
    /// finished (it is written last), and it is a failure on Windows. When the version did not
    /// advance the running build is the old one; a missing manifest there is just an install that
    /// predates them, so it keeps the original boot-loop-guard behavior with no automatic reinstall,
    /// and only an existing manifest that fails (a mixed file set) triggers a retry.
    /// </summary>
    private bool VerifyInstalledPayload(StagedInstallMarker marker, NexusSettings s, CancellationToken ct, bool versionAdvanced)
    {
        var onWindows = OperatingSystem.IsWindows();
        var v = InstallIntegrityPolicy.Evaluate(InstallDir, InstallVerifier.Scope.Full, hash: true,
            requireManifest: onWindows && versionAdvanced);
        var attempts = InstallAttemptStore.Default;

        if (v.Status != InstallVerificationStatus.Failed)
        {
            if (v.Status == InstallVerificationStatus.Ok)
            {
                // Name the build the manifest describes: when the version did not advance that is
                // the old install, not the staged one.
                ServiceLog.Info($"{IntegrityLog} {v.ManifestVersion}: verified {v.FilesChecked} files");
                ClearInstallDamage();
                SweepInstallerLeftovers();
            }
            else if (versionAdvanced)
            {
                ServiceLog.Info($"{IntegrityLog} {marker.Version}: no install manifest; skipping check");
            }
            if (versionAdvanced)
            {
                attempts.Clear();
            }
            return true;
        }

        Console.Error.WriteLine($"{IntegrityLog} {marker.Version}: install incomplete: {v.Summary}");

        var installerAvailable = CanApplyUpdates && File.Exists(marker.InstallerPath);
        var downgrade = InstallIntegrityPolicy.WouldDowngrade(marker, BuildInfo.Version);
        var count = attempts.Get(marker.Version);
        if (InstallIntegrityPolicy.Decide(v, count, installerAvailable, downgrade) == InstallDecision.Retry)
        {
            // Deferring spends no attempt, keeps the marker and records no damage: the next normal
            // start verifies again and retries then.
            if (DeferForOsShutdown($"reinstall of {marker.Version}"))
            {
                return false;
            }
            if (!attempts.TryIncrement(marker.Version, out var attempt))
            {
                // Without a durable count the cap cannot hold across a reboot: count it as spent.
                Console.Error.WriteLine($"{IntegrityLog} {marker.Version}: attempt counter not persisted; not retrying");
            }
            else
            {
                Console.Error.WriteLine($"{IntegrityLog} {marker.Version}: automatic reinstall attempt {attempt} of {InstallIntegrityPolicy.MaxAttempts}");
                var outcome = ApplyPendingInstall(marker, s, ct);
                if (outcome == OtaLaunchResult.Launched)
                {
                    return false;
                }
                if (outcome == OtaLaunchResult.Deferred)
                {
                    // Nothing ran: the attempt is not spent, the marker is as it was, no damage is recorded.
                    attempts.Refund(marker.Version);
                    return false;
                }
                Console.Error.WriteLine($"{IntegrityLog} {marker.Version}: reinstall attempt {attempt} could not be launched");
            }
        }
        else if (downgrade)
        {
            Console.Error.WriteLine($"{IntegrityLog} {marker.Version}: staged installer is older than running {BuildInfo.Version}; not reinstalling");
        }
        else
        {
            Console.Error.WriteLine(installerAvailable
                ? $"{IntegrityLog} {marker.Version}: {count} automatic attempts spent; giving up"
                : $"{IntegrityLog} {marker.Version}: no staged installer to retry; giving up");
        }

        // No reinstall is running. Drop the marker so the next start does not loop, and record the
        // failure durably. The attempt counter stays: it keeps a later start from trying again.
        StagedInstallMarkerStore.Delete();
        SetInstallDamage(v.Summary);
#if WINDOWS
        Volatile.Write(ref _dismissUpdaterSplash, 1);
#endif
        return false;
    }

#if WINDOWS
    /// <summary>
    /// The new service closes the splash once the install resolves; the helper's
    /// startup check skips a fresh splash. Every helper that connects within the
    /// splash's own timeout gets one close, plus those already connected.
    /// </summary>
    private void DismissUpdaterSplashOnHelperConnect()
    {
        if (Volatile.Read(ref _dismissUpdaterSplash) == 0) return;

        var sentTo = new System.Collections.Concurrent.ConcurrentDictionary<HelperConnection, byte>();
        void Send(HelperConnection conn)
        {
            if (Volatile.Read(ref _dismissUpdaterSplash) == 0 || !sentTo.TryAdd(conn, 0)) return;
            try { TrayCommands.CloseUpdaterWindowAsync(conn).ObserveFaults(); } catch { }
        }

        _helperRegistry.Connected += Send;
        foreach (var conn in _helperRegistry.GetAll()) Send(conn);
        _ = Task.Delay(TimeSpan.FromMilliseconds(UpdaterSplashWindow.TimeoutMs)).ContinueWith(
            _ => _helperRegistry.Connected -= Send, TaskScheduler.Default);
    }

    /// <summary>
    /// Tells every helper (now and as each connects) to show the tray reinstall item, and raises
    /// one toast per service run. The dashboard cannot load from a broken wwwroot, so the tray is
    /// the reachable surface.
    /// </summary>
    private void AnnounceInstallDamageOnHelperConnect()
    {
        // Active=false only when a damage state was just cleared; a helper that outlived a service
        // restart may still show the tray item.
        if (_installDamage is null && !_installDamageCleared) return;

        var active = _installDamage is not null;
        var toasted = 0;
        void Send(HelperConnection conn)
        {
            try { TrayCommands.InstallProblemAsync(conn, active).ObserveFaults(); } catch { }
            if (active && Interlocked.Exchange(ref toasted, 1) == 0)
            {
                try
                {
                    TrayCommands.NoticeAsync(
                        _helperRegistry,
                        ServiceText.Get("reinstall.title"),
                        ServiceText.Get("reinstall.text"),
                        folderPath: null,
                        urgent: true,
                        severity: "act").ObserveFaults();
                }
                catch { }
            }
        }

        _helperRegistry.Connected += Send;
        foreach (var conn in _helperRegistry.GetAll()) Send(conn);
    }
#endif

    private OtaLaunchResult ApplyPendingInstall(StagedInstallMarker marker, NexusSettings s, CancellationToken ct)
    {
        if (!CanApplyUpdates)
        {
            Console.Error.WriteLine($"[update] pending install of {marker.Version} skipped: this install cannot apply updates");
            StagedInstallMarkerStore.Delete();
            return OtaLaunchResult.Failed;
        }

        try
        {
            var channel = string.IsNullOrEmpty(s.Update.UpdateChannel) ? "production" : s.Update.UpdateChannel;
            Console.Error.WriteLine($"[update] applying pending install of {marker.Version} on startup");

            if (!File.Exists(marker.InstallerPath))
            {
                Console.Error.WriteLine($"[update] pending installer not found at {marker.InstallerPath}; skipping auto-apply");
                StagedInstallMarkerStore.Delete();
                return OtaLaunchResult.Failed;
            }

            // The marker.Sha256 was sourced from SHA256SUMS (required for the auto-stage
            // path); re-verify hash + publisher signature before launching.
            UpdateIntegrity.VerifyAsync(
                marker.InstallerPath,
                marker.Sha256,
                ct,
                version: marker.Version,
                assetName: marker.AssetName,
                signature: marker.Signature,
                allowOfflineRevocation: true).GetAwaiter().GetResult();

            var priorStatus = _status;
            var reopenDashboard = marker.ReopenDashboard || s.Update.UpdateMode == "always";

            // Flip to "attempted" before launching so a crash here is not retried.
            StagedInstallMarkerStore.Write(new StagedInstallMarker
            {
                Version = marker.Version,
                InstallerPath = marker.InstallerPath,
                Sha256 = marker.Sha256,
                AssetName = marker.AssetName,
                Signature = marker.Signature,
                State = StagedInstallMarkerStore.StateAttempted,
                ReopenDashboard = reopenDashboard,
                ExactVersion = marker.ExactVersion,
            });

#if WINDOWS
            if (reopenDashboard)
            {
                DashboardReopenFlag.Write();
            }
#endif

            _status = new UpdateStatusResponse
            {
                CurrentVersion = BuildInfo.Version,
                LatestVersion = marker.Version,
                UpdateAvailable = true,
                Channel = channel,
                UpdateMode = s.Update.UpdateMode,
                ReleaseNotes = "",
                LastCheckedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                LastCheckError = "",
                State = "installing",
                UpdateReady = false,
                CanAutoInstall = true,
                CanStage = true,
            };

#if WINDOWS
            var launched = UpdateInstaller.LaunchViaSchtasks(marker.InstallerPath, marker.Version);
            if (launched == OtaLaunchResult.Deferred)
            {
                // A shutdown landed after the outer check: put the marker and status back as they were.
                StagedInstallMarkerStore.Write(marker);
                _status = priorStatus;
                Console.Error.WriteLine($"[update] launch of {marker.Version} deferred to the next normal start: OS shutting down");
                return OtaLaunchResult.Deferred;
            }
            if (launched != OtaLaunchResult.Launched)
            {
                throw new InvalidOperationException("schtasks /Run did not succeed.");
            }
#else
            UnixUpdateApplier.Apply(marker.InstallerPath, marker.Version);
#endif

            // Don't self-stop: the installer's `net stop` owns the stop. If the
            // installer can't proceed, the service keeps running the old version
            // instead of being left dead.
            return OtaLaunchResult.Launched;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[update] startup apply failed: {ex.GetType().Name}: {ex.Message}");
            StagedInstallMarkerStore.Delete();

            var channel = string.IsNullOrEmpty(s.Update.UpdateChannel) ? "production" : s.Update.UpdateChannel;
            _status = new UpdateStatusResponse
            {
                CurrentVersion = BuildInfo.Version,
                LatestVersion = marker.Version,
                UpdateAvailable = true,
                Channel = channel,
                UpdateMode = s.Update.UpdateMode,
                ReleaseNotes = "",
                LastCheckedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                LastCheckError = $"Auto-apply failed: {ex.GetType().Name}: {ex.Message}",
                State = "failed",
                UpdateReady = false,
                CanAutoInstall = true,
                CanStage = true,
            };
            return OtaLaunchResult.Failed;
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Triggers an immediate check (called by POST /update/check). Always returns
    /// a status snapshot; network errors are surfaced in lastCheckError.
    /// </summary>
    public async Task<UpdateStatusResponse> CheckNowAsync(CancellationToken ct)
    {
        // POST /update/check reaches this without passing ExecuteAsync.
        if (!Common.ClientCredential.IsOfficial)
        {
            return _status;
        }

        await PollAsync(ct).ConfigureAwait(false);
        return _status;
    }

    /// <summary>
    /// Starts a download-verify-install sequence. Returns false with a reason
    /// string when blocked (mid-flash, already installing, not newer, no hash).
    ///
    /// When a staged installer is already ready, skips the download and goes
    /// straight to re-verify + launch.
    /// </summary>
    public (bool started, string reason) StartUpdate(string? requiredVersion, bool reopenAfter = false)
    {
        if (!Common.ClientCredential.IsOfficial)
        {
            return (false, "Updates are managed outside this build.");
        }

        if (_flasher.IsFlashing)
        {
            return (false, "A firmware update is in progress.");
        }

        if (_latestManifest is null)
        {
            return (false, "No update manifest available. Run a check first.");
        }

        if (!string.IsNullOrEmpty(requiredVersion) &&
            !string.Equals(requiredVersion, _latestManifest.Version, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Version mismatch: manifest is {_latestManifest.Version}, requested {requiredVersion}.");
        }

        if (!VersionCompare.IsNewer(_latestManifest.Version, BuildInfo.Version))
        {
            return (false, $"{_latestManifest.Version} is not newer than the running {BuildInfo.Version}.");
        }

        if (string.IsNullOrEmpty(_latestManifest.Sha256))
        {
            return (false, "Cannot install: no SHA-256 hash available for the update.");
        }

        if (!HasRequiredSignature(_latestManifest))
        {
            return (false, "Cannot install: release signature is missing.");
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            // A background auto-stage holds the lock and nothing is staged yet:
            // adopt it so this trigger launches once staging finishes, rather
            // than rejecting the user mid-download. A click in the sub-ms window
            // where staging is flipping _updateReady true is acked but not
            // launched; status reverts to "ready" and the user re-triggers.
            lock (_adoptLock)
            {
                // Only a background stage is adopted: a channel switch holding the gate
                // installs another version, and one cancelling this stage owns it now.
                if (_installIsBackground && !_updateReady && _progress.Active && !IsCancelRequested(_installCts))
                {
                    _launchAfterStageReopen = reopenAfter;
                    _launchAfterStage = true;
                    return (true, "");
                }
            }
            return (false, "An install is already in progress.");
        }

        var cts = new CancellationTokenSource();
        _installCts = cts;

        // If we already have a staged installer, use the fast path.
        if (_updateReady && _stagedInstallerPath is not null)
        {
            _ = Task.Run(() => RunLaunchStagedAsync(_latestManifest, _stagedInstallerPath, reopenAfter, cts.Token));
        }
        else
        {
            _ = Task.Run(() => RunInstallAsync(_latestManifest, launchAfterVerify: true, reopenAfter, cts.Token));
        }

        return (true, "");
    }

    internal static bool IsValidChannel(string? channel) => channel is "beta" or "production";

    private static bool IsCancelRequested(CancellationTokenSource? cts) => cts?.IsCancellationRequested ?? false;

    /// <summary>
    /// Whether the build now running completes the install a marker recorded. A
    /// channel switch may target an older version, so it needs the exact version;
    /// a normal update succeeds at or beyond its target.
    /// </summary>
    /// <summary>True when startup handling of this marker runs its own full verification (a finished or attempted install), so the routine pass would be redundant.</summary>
    internal static bool MarkerPathVerifiesInstall(StagedInstallMarker? marker, string buildVersion) =>
        marker is not null
        && !DropsMarkerSilently(marker, buildVersion)
        && (InstallSucceeded(marker, buildVersion)
            || marker.State != StagedInstallMarkerStore.StatePending
            || marker.ExactVersion);

    /// <summary>True on a dev-stamped build when the marker names a version other than the running one.</summary>
    internal static bool DropsMarkerSilently(StagedInstallMarker marker, string buildVersion) =>
        buildVersion.Contains("-dev", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(marker.Version, buildVersion, StringComparison.OrdinalIgnoreCase);

    internal static bool InstallSucceeded(StagedInstallMarker marker, string buildVersion) =>
        marker.ExactVersion
            ? string.Equals(marker.Version, buildVersion, StringComparison.OrdinalIgnoreCase)
              || (VersionCompare.TryParseSemver(marker.Version, out _) && VersionCompare.TryParseSemver(buildVersion, out _)
                  && !VersionCompare.IsNewer(marker.Version, buildVersion) && !VersionCompare.IsNewer(buildVersion, marker.Version))
            : !VersionCompare.IsNewer(marker.Version, buildVersion);

    /// <summary>"none" for no target or the same version, "upgrade" when newer, else "downgrade".</summary>
    internal static string ComputeDirection(string targetVersion, string runningVersion)
    {
        if (string.IsNullOrEmpty(targetVersion)
            || string.Equals(targetVersion, runningVersion, StringComparison.OrdinalIgnoreCase))
        {
            return "none";
        }
        return VersionCompare.IsNewer(targetVersion, runningVersion) ? "upgrade" : "downgrade";
    }

    private static bool HasRequiredSignature(UpdateManifest? manifest)
    {
        if (manifest is null) return false;
#if LINUX
        return !string.IsNullOrWhiteSpace(manifest.Signature);
#else
        return true;
#endif
    }

    private static bool CanStageManifest(UpdateManifest? manifest) =>
        manifest?.Sha256IsFromSumsFile == true && HasRequiredSignature(manifest);

    /// <summary>First reason a channel switch to <paramref name="target"/> is refused, or null.</summary>
    internal static string? CheckSwitchTarget(
        string? channel, string? requestedVersion, UpdateManifest? target, string runningVersion, bool canApply)
    {
        if (!IsValidChannel(channel))
        {
            return "Invalid channel.";
        }
        if (!canApply)
        {
            return "This install cannot apply updates itself.";
        }
        if (target is null)
        {
            return "No release is available on that channel.";
        }
        if (!string.Equals(requestedVersion, target.Version, StringComparison.OrdinalIgnoreCase))
        {
            return $"Version mismatch: latest is {target.Version}, requested {requestedVersion}.";
        }
        if (string.Equals(target.Version, runningVersion, StringComparison.OrdinalIgnoreCase))
        {
            return $"{target.Version} is already running.";
        }
        if (string.IsNullOrEmpty(target.Sha256))
        {
            return "Cannot install: no SHA-256 hash available for the release.";
        }
        if (!HasRequiredSignature(target))
        {
            return "Cannot install: release signature is missing.";
        }
        return null;
    }

    private async Task<UpdateManifest?> FetchChannelTargetAsync(string channel, CancellationToken ct)
    {
        var manifest = await _source.GetLatestAsync(channel, ct).ConfigureAwait(false);
        if (manifest is not null)
        {
            _preview = new ChannelPreview(channel, manifest, DateTime.UtcNow);
        }
        return manifest;
    }

    /// <summary>
    /// GET /update/channel-target: the latest release on <paramref name="channel"/> and how it
    /// compares to the running build. Changes no update state; only caches the manifest for
    /// <see cref="SwitchChannelAsync"/>. A failed fetch is reported in <c>Error</c>, not thrown.
    /// </summary>
    public async Task<ChannelTargetResponse> GetChannelTargetAsync(string channel, CancellationToken ct)
    {
        var response = new ChannelTargetResponse { Channel = channel, CurrentVersion = BuildInfo.Version };
        if (!Common.ClientCredential.IsOfficial)
        {
            response.Error = "Updates are managed outside this build.";
            return response;
        }

        try
        {
            var manifest = await FetchChannelTargetAsync(channel, ct).ConfigureAwait(false);
            if (manifest is null)
            {
                return response;
            }

            response.Version = manifest.Version;
            response.Direction = ComputeDirection(manifest.Version, BuildInfo.Version);
            response.CanAutoInstall = CanApplyUpdates && !string.IsNullOrEmpty(manifest.Sha256) && HasRequiredSignature(manifest);
            response.DownloadUrl = manifest.AssetUrl;
            response.ReleaseNotes = manifest.Notes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[update] channel target fetch failed: {ex.GetType().Name}: {ex.Message}");
            response.Error = $"{ex.GetType().Name}: {ex.Message}";
        }
        return response;
    }

    /// <summary>
    /// POST /update/switch-channel: installs the latest release of <paramref name="channel"/>
    /// whatever the version direction. The channel setting is not written here; the new build
    /// derives it from its own version on first run, so a failed switch changes nothing.
    /// </summary>
    public async Task<(bool started, string reason)> SwitchChannelAsync(string? channel, string? version, CancellationToken ct)
    {
        if (!Common.ClientCredential.IsOfficial)
        {
            return (false, "Updates are managed outside this build.");
        }

        if (_flasher.IsFlashing)
        {
            return (false, "A firmware update is in progress.");
        }

        if (!IsValidChannel(channel))
        {
            return (false, "Invalid channel.");
        }

        var preview = _preview;
        UpdateManifest? target;
        if (preview is not null
            && preview.Channel == channel
            && string.Equals(preview.Manifest.Version, version, StringComparison.OrdinalIgnoreCase)
            && DateTime.UtcNow - preview.FetchedUtc < PreviewMaxAge)
        {
            target = preview.Manifest;
        }
        else
        {
            try
            {
                target = await FetchChannelTargetAsync(channel!, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, $"Could not check the release: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var refusal = CheckSwitchTarget(channel, version, target, BuildInfo.Version, CanApplyUpdates);
        if (refusal is not null)
        {
            return (false, refusal);
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            lock (_adoptLock)
            {
                if (!_installIsBackground || _launchAfterStage)
                {
                    return (false, "An install is already in progress.");
                }
                try { _installCts?.Cancel(); } catch (ObjectDisposedException) { }
            }
            var deadline = DateTime.UtcNow + SwitchCancelWait;
            while (Volatile.Read(ref _installing) != 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }

            if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
            {
                return (false, "An install is already in progress.");
            }
        }

        try
        {
            DiscardStagedUpdate();
            var cts = new CancellationTokenSource();
            _installCts = cts;
            var manifest = target!;
            // Replaces the cancelled stage's "Install cancelled." before the client's first progress poll.
            SetProgress("downloading", 0, $"Downloading {manifest.Version}...", manifest.Version);
            _ = Task.Run(() => RunInstallAsync(manifest, launchAfterVerify: true, reopenAfter: true, cts.Token, exactVersion: true));
        }
        catch
        {
            Interlocked.Exchange(ref _installing, 0);
            throw;
        }
        return (true, "");
    }

    /// <summary>Drops the staged installer and its marker; the staged build belongs to the track being left.</summary>
    private void DiscardStagedUpdate()
    {
        if (_stagedInstallerPath is { } staged)
        {
            TryDeleteStagedFile(staged);
        }
        _updateReady = false;
        _stagedInstallerPath = null;
        _stagedVersion = null;
        StagedInstallMarkerStore.Delete();
        UpdateStatusUpdateReady(false);
        UpdateStatusState("idle");
        lock (_broadcastLock)
        {
            _broadcastUpdateReady = false;
        }
        PanelTopics.BroadcastUpdate(_hub);
    }

    // --- Internal ---

    private async Task PollGatedAsync(CancellationToken ct)
    {
        try
        {
            if (!Nexus.Service.FocusModes.FocusNetworkGate.IsHeld)
                await PollAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[update] poll iteration failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var s = _store.Load();
        var channel = string.IsNullOrEmpty(s.Update.UpdateChannel)
            ? "production"
            : s.Update.UpdateChannel;

        SetStatusChecking(channel, s);

        try
        {
            var manifest = await _source.GetLatestAsync(channel, ct).ConfigureAwait(false);
            _hadSuccessfulCheck = true;
            Interlocked.Exchange(ref _retryAtTicks, 0);

            _latestManifest = manifest;

            var snapshot = _store.Load();
            var isNewer = manifest is not null && VersionCompare.IsNewer(manifest.Version, BuildInfo.Version);
            var offerUpdate = CanOfferUpdate(isNewer);

            var mode = snapshot.Update.UpdateMode;
            _status = new UpdateStatusResponse
            {
                CurrentVersion = BuildInfo.Version,
                LatestVersion = manifest?.Version ?? BuildInfo.Version,
                UpdateAvailable = offerUpdate,
                Channel = channel,
                UpdateMode = mode,
                ReleaseNotes = manifest?.Notes ?? "",
                LastCheckedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                LastCheckError = "",
                State = _installing == 1 ? GetInstallStateString() : (_updateReady ? "ready" : "idle"),
                UpdateReady = _updateReady,
                PublishedAtUnix = manifest?.PublishedAt?.ToUnixTimeSeconds() ?? 0,
                DownloadUrl = manifest?.AssetUrl ?? "",
                CanAutoInstall = CanApplyUpdates,
                CanStage = CanStageManifest(manifest),
            };

            // "download" stages a download+verify but does not install.
            // "always" downloads, verifies, and installs automatically.
            // "notify" only detects; no background download.
            // Both "download" and "always" auto-stage (download+verify) but never
            // launch mid-session. "always" applies on the next restart via
            // ApplyPendingOnStartup; "download" waits for POST /update/start.
            // Re-stage when the latest version differs from what's already
            // staged: a release published while an update was queued supersedes
            // it, so the staged installer + marker must follow the new version.
            var alreadyStaged = _updateReady
                && string.Equals(_stagedVersion, manifest?.Version, StringComparison.OrdinalIgnoreCase);
            var autoStage = manifest is not null
                && ShouldAutoStage(offerUpdate, mode, alreadyStaged, CanApplyUpdates, CanStageManifest(manifest));
            // A newer release supersedes the staged one even when it cannot be
            // staged itself: "Update now" would check the old file against its hash.
            var superseded = _updateReady && !alreadyStaged && offerUpdate;
            if ((autoStage || superseded) && Interlocked.CompareExchange(ref _installing, 1, 0) == 0)
            {
                if (_updateReady)
                {
                    // A previous version is staged but superseded: drop the ready
                    // state + its marker now (a download below prunes its file;
                    // without one, delete it here). Status reverts to "available"
                    // until the new version finishes staging - never "ready" with no file.
                    if (!autoStage && _stagedInstallerPath is { } stale)
                    {
                        TryDeleteStagedFile(stale);
                    }
                    _updateReady = false;
                    _stagedInstallerPath = null;
                    _stagedVersion = null;
                    StagedInstallMarkerStore.Delete();
                    UpdateStatusUpdateReady(false);
                }
                if (autoStage && manifest is not null)
                {
                    var cts = new CancellationTokenSource();
                    _installCts = cts;
                    _installIsBackground = true;
                    _ = Task.Run(() => RunInstallAsync(manifest, launchAfterVerify: false, reopenAfter: false, cts.Token));
                    Console.Error.WriteLine($"[update] auto-staging download for {manifest.Version} (mode={mode})");
                }
                else
                {
                    Interlocked.Exchange(ref _installing, 0);
                }
            }

            // Push on the availability rising edge so the sidebar banner appears
            // immediately in notify mode; download/always also fire here, then
            // again from RunInstallAsync once the staged installer is ready.
            NotifyStatusChanged();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var snapshot = _store.Load();
            _status = new UpdateStatusResponse
            {
                CurrentVersion = BuildInfo.Version,
                LatestVersion = _latestManifest?.Version ?? BuildInfo.Version,
                UpdateAvailable = CanOfferUpdate(
                    _latestManifest is not null && VersionCompare.IsNewer(_latestManifest.Version, BuildInfo.Version)),
                Channel = channel,
                UpdateMode = snapshot.Update.UpdateMode,
                ReleaseNotes = _latestManifest?.Notes ?? "",
                LastCheckedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                LastCheckError = $"{ex.GetType().Name}: {ex.Message}",
                State = _installing == 1 ? GetInstallStateString() : (_updateReady ? "ready" : "idle"),
                UpdateReady = _updateReady,
                PublishedAtUnix = _latestManifest?.PublishedAt?.ToUnixTimeSeconds() ?? 0,
                DownloadUrl = _latestManifest?.AssetUrl ?? "",
                CanAutoInstall = CanApplyUpdates,
                CanStage = CanStageManifest(_latestManifest),
            };
            if (ex is RateLimitedException limited)
            {
                Interlocked.Exchange(ref _retryAtTicks, limited.Until.UtcTicks);
                ServiceLog.Warn($"[update] release API rate limited until {limited.Until.ToUniversalTime():u}");
            }
            else
            {
                Console.Error.WriteLine($"[update] check failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void SetStatusChecking(string channel, NexusSettings s)
    {
        _status = new UpdateStatusResponse
        {
            CurrentVersion = BuildInfo.Version,
            LatestVersion = _latestManifest?.Version ?? BuildInfo.Version,
            UpdateAvailable = CanOfferUpdate(
                _latestManifest is not null && VersionCompare.IsNewer(_latestManifest.Version, BuildInfo.Version)),
            Channel = channel,
            UpdateMode = s.Update.UpdateMode,
            ReleaseNotes = _latestManifest?.Notes ?? "",
            LastCheckedUnix = _status.LastCheckedUnix,
            LastCheckError = "",
            State = "checking",
            UpdateReady = _updateReady,
            PublishedAtUnix = _latestManifest?.PublishedAt?.ToUnixTimeSeconds() ?? 0,
            DownloadUrl = _latestManifest?.AssetUrl ?? "",
            CanAutoInstall = CanApplyUpdates,
            CanStage = CanStageManifest(_latestManifest),
        };
    }

    private string GetInstallStateString()
    {
        return _progress.Phase switch
        {
            "downloading" => "downloading",
            "verifying"   => "verifying",
            "launching"   => "installing",
            "installing"  => "installing",
            "failed"      => "failed",
            _             => "idle",
        };
    }

    /// <summary>
    /// Re-verify the staged installer and launch it. Called when the user
    /// triggers POST /update/start and a staged installer is already ready.
    /// </summary>
    private async Task RunLaunchStagedAsync(UpdateManifest manifest, string installerPath, bool reopenAfter, CancellationToken ct)
    {
        // Set when the fall-through below hands the gate to RunInstallAsync, whose finally releases it.
        var handedOff = false;
        try
        {
            SetProgress("verifying", 99, "Verifying staged installer...", manifest.Version);

            if (!File.Exists(installerPath))
            {
                // Staged file is gone; fall through to a full re-download.
                _updateReady = false;
                _stagedInstallerPath = null;
                _stagedVersion = null;
                handedOff = true;
                await RunInstallAsync(manifest, launchAfterVerify: true, reopenAfter, ct).ConfigureAwait(false);
                return;
            }

            await UpdateIntegrity.VerifyAsync(
                installerPath,
                manifest.Sha256!,
                ct,
                version: manifest.Version,
                assetName: manifest.AssetName,
                signature: manifest.Signature).ConfigureAwait(false);

#if WINDOWS
            if (DeferForOsShutdown($"install of {manifest.Version}"))
            {
                DeferredByShutdown(manifest.Version);
                return;
            }
            StagedInstallMarkerStore.Write(new StagedInstallMarker
            {
                Version = manifest.Version,
                InstallerPath = installerPath,
                Sha256 = manifest.Sha256 ?? "",
                AssetName = manifest.AssetName,
                Signature = manifest.Signature,
                State = StagedInstallMarkerStore.StateAttempted,
                ReopenDashboard = reopenAfter,
            });

            if (reopenAfter)
            {
                DashboardReopenFlag.Write();
            }

            try
            {
                // A new install owns the splash from here: stop the post-install dismissal.
                Volatile.Write(ref _dismissUpdaterSplash, 0);
                await TrayCommands.ShowUpdaterWindowAsync(
                    _helperRegistry,
                    fromVersion: BuildInfo.Version,
                    toVersion: manifest.Version).ConfigureAwait(false);
            }
            catch { /* non-critical; installer proceeds regardless */ }

            var launched = UpdateInstaller.LaunchViaSchtasks(installerPath, manifest.Version);
            if (launched == OtaLaunchResult.Deferred)
            {
                // A shutdown landed between the check and the launch: leave the install pending, not attempted.
                StagedInstallMarkerStore.Write(StagedInstallMarkerStore.AsPending(StagedInstallMarkerStore.Read() ?? new StagedInstallMarker
                {
                    Version = manifest.Version,
                    InstallerPath = installerPath,
                    Sha256 = manifest.Sha256 ?? "",
                }));
                DeferredByShutdown(manifest.Version);
                return;
            }
            if (launched != OtaLaunchResult.Launched)
            {
                throw new InvalidOperationException("schtasks /Run did not succeed.");
            }

            // Installer is running detached now; only here signal the UI to expect
            // a restart. A failed launch above never reaches "launching", so the UI
            // shows "failed" rather than waiting to reconnect to a service that
            // never stopped. The installer's `net stop` does the actual stop.
            SetProgress("launching", 100, "Launching installer...", manifest.Version);
            UpdateStatusState("installing");
            SetProgress("installing", 100, "Installing...", manifest.Version);
#else
            LaunchUnixInstall(manifest, installerPath);
#endif
        }
        catch (OperationCanceledException)
        {
            SetProgressFailed("Install cancelled.", manifest.Version);
#if WINDOWS
            try { TrayCommands.CloseUpdaterWindowAsync(_helperRegistry).ObserveFaults(); } catch { }
#endif
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[update] staged launch failed: {ex.GetType().Name}: {ex.Message}");
            SetProgressFailed($"{ex.GetType().Name}: {ex.Message}", manifest.Version);
            UpdateStatusState("failed");
#if WINDOWS
            try { TrayCommands.CloseUpdaterWindowAsync(_helperRegistry).ObserveFaults(); } catch { }
#endif
        }
        finally
        {
            if (!handedOff)
            {
                // Release the gate last, as in RunInstallAsync.
                _launchAfterStage = false;
                _launchAfterStageReopen = false;
                _installCts?.Dispose();
                _installCts = null;
                Interlocked.Exchange(ref _installing, 0);
            }
        }
    }

    /// <summary>
    /// Download and verify the installer. When <paramref name="launchAfterVerify"/>
    /// is true, also write the marker and launch via schtasks (the installer's
    /// net stop stops the service).
    /// When false, set <c>_updateReady</c> and send the tray notification.
    /// </summary>
    private async Task RunInstallAsync(UpdateManifest manifest, bool launchAfterVerify, bool reopenAfter, CancellationToken ct, bool exactVersion = false)
    {
        try
        {
            // Phase: downloading
            SetProgress("downloading", 0, $"Downloading {manifest.Version}...", manifest.Version);

            string? installerPath = null;
            var totalSize = manifest.AssetSize > 0 ? manifest.AssetSize : 1;
            var progress = new Progress<long>(bytesReceived =>
            {
                var pct = Math.Min(99, (double)bytesReceived / totalSize * 100.0);
                SetProgress("downloading", pct, $"Downloading {manifest.Version}...", manifest.Version);
            });

            installerPath = await _downloader.DownloadAsync(manifest, progress, ct).ConfigureAwait(false);

            // Phase: verifying
            SetProgress("verifying", 99, "Verifying installer...", manifest.Version);
            try
            {
                await UpdateIntegrity.VerifyAsync(
                    installerPath,
                    manifest.Sha256!,
                    ct,
                    version: manifest.Version,
                    assetName: manifest.AssetName,
                    signature: manifest.Signature).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteStagedFile(installerPath);
                throw;
            }

            var adopted = _launchAfterStage;
            if (!launchAfterVerify && !adopted)
            {
                if (!manifest.Sha256IsFromSumsFile)
                {
                    // SHA256SUMS not published for this release. Auto-stage requires the
                    // author-published hash; the asset digest is corruption-only, not authenticity.
                    Console.Error.WriteLine($"[update] skipping auto-stage of {manifest.Version}: SHA256SUMS not available");
                    TryDeleteStagedFile(installerPath);
                    // A stale active "verifying" would open the update modal on a
                    // progress bar that never moves.
                    _progress = new UpdateProgressResponse { Version = manifest.Version };
                    return;
                }

                // Stage only: signal ready, write pending marker, send tray notification.
                _stagedInstallerPath = installerPath;
                _stagedVersion = manifest.Version;
                _updateReady = true;
                StagedInstallMarkerStore.Write(new StagedInstallMarker
                {
                    Version = manifest.Version,
                    InstallerPath = installerPath,
                    Sha256 = manifest.Sha256 ?? "",
                    AssetName = manifest.AssetName,
                    Signature = manifest.Signature,
                    State = StagedInstallMarkerStore.StatePending,
                });
                UpdateStatusState("ready");
                UpdateStatusUpdateReady(true);
                // Auto-stage left _progress at an active "verifying"; clear it so
                // a modal opened before a user-triggered install shows the notes
                // view rather than a stale, stuck progress bar.
                _progress = new UpdateProgressResponse { Version = manifest.Version };

#if WINDOWS
                try
                {
                    await TrayCommands.UpdateReadyAsync(_helperRegistry, manifest.Version).ConfigureAwait(false);
                }
                catch { /* notification is non-critical */ }
#endif
                // Staging finished: push so a download/always dashboard surfaces
                // the banner now, alongside the tray "update ready" notification.
                NotifyStatusChanged();
                Console.Error.WriteLine($"[update] download staged for {manifest.Version}; awaiting user trigger");
                return;
            }

            // A user trigger adopted this background stage: honor its reopen intent.
            if (adopted)
            {
                reopenAfter = reopenAfter || _launchAfterStageReopen;
            }

#if WINDOWS
            if (DeferForOsShutdown($"install of {manifest.Version}"))
            {
                DeferredByShutdown(manifest.Version);
                return;
            }
            StagedInstallMarkerStore.Write(new StagedInstallMarker
            {
                Version = manifest.Version,
                InstallerPath = installerPath,
                Sha256 = manifest.Sha256 ?? "",
                AssetName = manifest.AssetName,
                Signature = manifest.Signature,
                State = StagedInstallMarkerStore.StateAttempted,
                ReopenDashboard = reopenAfter,
                ExactVersion = exactVersion,
            });

            if (reopenAfter)
            {
                DashboardReopenFlag.Write();
            }

            try
            {
                // A new install owns the splash from here: stop the post-install dismissal.
                Volatile.Write(ref _dismissUpdaterSplash, 0);
                await TrayCommands.ShowUpdaterWindowAsync(
                    _helperRegistry,
                    fromVersion: BuildInfo.Version,
                    toVersion: manifest.Version).ConfigureAwait(false);
            }
            catch { /* non-critical; installer proceeds regardless */ }

            var launched = UpdateInstaller.LaunchViaSchtasks(installerPath, manifest.Version);
            if (launched == OtaLaunchResult.Deferred)
            {
                // A shutdown landed between the check and the launch: leave the install pending, not attempted.
                StagedInstallMarkerStore.Write(StagedInstallMarkerStore.AsPending(StagedInstallMarkerStore.Read() ?? new StagedInstallMarker
                {
                    Version = manifest.Version,
                    InstallerPath = installerPath,
                    Sha256 = manifest.Sha256 ?? "",
                }));
                DeferredByShutdown(manifest.Version);
                return;
            }
            if (launched != OtaLaunchResult.Launched)
            {
                throw new InvalidOperationException("schtasks /Run did not succeed.");
            }

            // Installer running detached. Only now signal the UI to expect a
            // restart; a failed launch above goes to "failed" instead. The
            // installer's `net stop` does the actual stop - we don't self-stop, so
            // an installer that can't proceed leaves the old version running.
            SetProgress("launching", 100, "Launching installer...", manifest.Version);
            UpdateStatusState("installing");
            SetProgress("installing", 100, "Installing...", manifest.Version);
#else
            LaunchUnixInstall(manifest, installerPath, exactVersion);
#endif
        }
        catch (OperationCanceledException)
        {
            SetProgressFailed("Install cancelled.", manifest.Version);
#if WINDOWS
            try { TrayCommands.CloseUpdaterWindowAsync(_helperRegistry).ObserveFaults(); } catch { }
#endif
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[update] install failed: {ex.GetType().Name}: {ex.Message}");
            SetProgressFailed($"{ex.GetType().Name}: {ex.Message}", manifest.Version);
            UpdateStatusState("failed");
#if WINDOWS
            try { TrayCommands.CloseUpdaterWindowAsync(_helperRegistry).ObserveFaults(); } catch { }
#endif
        }
        finally
        {
            // Release the gate last: a channel switch waiting on it installs its own
            // _installCts the moment it drops.
            _installIsBackground = false;
            _launchAfterStage = false;
            _launchAfterStageReopen = false;
            _installCts?.Dispose();
            _installCts = null;
            Interlocked.Exchange(ref _installing, 0);
        }
    }

#if !WINDOWS
    private void LaunchUnixInstall(UpdateManifest manifest, string installerPath, bool exactVersion = false)
    {
        StagedInstallMarkerStore.Write(new StagedInstallMarker
        {
            Version = manifest.Version,
            InstallerPath = installerPath,
            Sha256 = manifest.Sha256 ?? "",
            AssetName = manifest.AssetName,
            Signature = manifest.Signature,
            State = StagedInstallMarkerStore.StateAttempted,
            ExactVersion = exactVersion,
        });
        try
        {
            UnixUpdateApplier.Apply(installerPath, manifest.Version);
        }
        catch
        {
            // Nothing was launched, so the next boot has no install to judge.
            StagedInstallMarkerStore.Delete();
            throw;
        }
        SetProgress("launching", 100, "Launching installer...", manifest.Version);
        UpdateStatusState("installing");
        SetProgress("installing", 100, "Installing...", manifest.Version);
    }
#endif

    private static void TryDeleteStagedFile(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private void SetProgress(string phase, double percent, string message, string version)
    {
        _progress = new UpdateProgressResponse
        {
            Active = true,
            Phase = phase,
            Percent = percent,
            Message = message,
            Version = version,
            Success = false,
            Error = "",
        };
    }

    private void SetProgressFailed(string error, string version)
    {
        _progress = new UpdateProgressResponse
        {
            Active = false,
            Phase = "failed",
            Percent = 0,
            Message = error,
            Version = version,
            Success = false,
            Error = error,
        };
    }

    private void UpdateStatusState(string state)
    {
        _status = new UpdateStatusResponse
        {
            CurrentVersion = _status.CurrentVersion,
            LatestVersion = _status.LatestVersion,
            UpdateAvailable = _status.UpdateAvailable,
            Channel = _status.Channel,
            UpdateMode = _status.UpdateMode,
            ReleaseNotes = _status.ReleaseNotes,
            LastCheckedUnix = _status.LastCheckedUnix,
            LastCheckError = _status.LastCheckError,
            State = state,
            UpdateReady = _updateReady,
            PublishedAtUnix = _status.PublishedAtUnix,
            DownloadUrl = _status.DownloadUrl,
            CanAutoInstall = _status.CanAutoInstall,
            CanStage = _status.CanStage,
        };
        if (string.Equals(state, "installing", StringComparison.Ordinal))
        {
            try { UpdateInstalling?.Invoke(); }
            catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Push an update-status-changed frame on the rising edge of updateAvailable
    /// or updateReady so subscribed dashboards refetch GET /update/status and
    /// surface the banner on detection. Both signals falling re-arms the rise.
    /// </summary>
    private void NotifyStatusChanged()
    {
        var snap = _status;
        bool fire;
        lock (_broadcastLock)
        {
            fire = (snap.UpdateAvailable && !_broadcastUpdateAvailable)
                || (snap.UpdateReady && !_broadcastUpdateReady);
            _broadcastUpdateAvailable = snap.UpdateAvailable;
            _broadcastUpdateReady = snap.UpdateReady;
        }
        if (fire)
        {
            PanelTopics.BroadcastUpdate(_hub);
        }
    }

    private void UpdateStatusUpdateReady(bool ready)
    {
        _status = new UpdateStatusResponse
        {
            CurrentVersion = _status.CurrentVersion,
            LatestVersion = _status.LatestVersion,
            UpdateAvailable = _status.UpdateAvailable,
            Channel = _status.Channel,
            UpdateMode = _status.UpdateMode,
            ReleaseNotes = _status.ReleaseNotes,
            LastCheckedUnix = _status.LastCheckedUnix,
            LastCheckError = _status.LastCheckError,
            State = _status.State,
            UpdateReady = ready,
            PublishedAtUnix = _status.PublishedAtUnix,
            DownloadUrl = _status.DownloadUrl,
            CanAutoInstall = _status.CanAutoInstall,
            CanStage = _status.CanStage,
        };
    }
}
