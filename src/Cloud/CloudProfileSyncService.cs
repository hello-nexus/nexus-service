using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Cooling;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;

namespace Nexus.Service.Cloud;

/// <summary>Backs up profiles only on an explicit <see cref="TriggerNowAsync"/>; <see cref="_syncGate"/> serializes a pass against a library replace.</summary>
public sealed class CloudProfileSyncService : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PushDebounce = TimeSpan.FromSeconds(60);

    private readonly ICloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private readonly ProfileManager _profiles;
    private readonly IConfigStore _store;
    private readonly IFanControlProvider _fans;
    private readonly AppDataStore _appData;
    private readonly PcSetupStore? _pcSetup;
    private readonly Nexus.Service.Cooling.CoolingLayoutStore? _cooling;
    private readonly TimeProvider _clock;

    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _dirtySince = new();
    private readonly ConcurrentDictionary<string, CloudSyncConflictDto> _conflicts = new();
    private readonly HashSet<string> _overCapWarned = new();
    private volatile string _state = "idle";
    private volatile string _lastSyncAt = "";
    private volatile string? _syncedAccountId;

    public CloudProfileSyncService(ICloudApiClient api, CloudAccountService accounts, ProfileManager profiles, IConfigStore store, IFanControlProvider fans, AppDataStore appData, PcSetupStore? pcSetup = null, Nexus.Service.Cooling.CoolingLayoutStore? cooling = null)
        : this(api, accounts, profiles, store, fans, appData, TimeProvider.System, pcSetup, cooling)
    {
    }

    internal CloudProfileSyncService(ICloudApiClient api, CloudAccountService accounts, ProfileManager profiles, IConfigStore store, IFanControlProvider fans, AppDataStore appData, TimeProvider clock, PcSetupStore? pcSetup = null, Nexus.Service.Cooling.CoolingLayoutStore? cooling = null)
    {
        _pcSetup = pcSetup;
        _cooling = cooling;
        _api = api;
        _accounts = accounts;
        _profiles = profiles;
        _store = store;
        _fans = fans;
        _appData = appData;
        _clock = clock;
        _accounts.OnAccountLoggedOut += ClearLocalState;
        _accounts.OnAccountActivated += HandleActivation;
        // A swap that was cut short finishes here, now that the app-data store it needs exists.
        _profiles.StagedAppDataApplier = (profileId, bundle) => _appData.ReplaceProfile(profileId, bundle);
        _profiles.TryCompleteStagedSwap();
        // Adopted at construction so the library holds before any route is served.
        if (_accounts.ActiveAccountId is { } active)
        {
            CloudLibraryOwnership.AdoptIfUnowned(_store, active);
        }
        TryReconcileHold()?.Invoke();
    }

    public override void Dispose()
    {
        _accounts.OnAccountLoggedOut -= ClearLocalState;
        _accounts.OnAccountActivated -= HandleActivation;
        base.Dispose();
    }

    public CloudSyncStatusResponse GetStatus() => new()
    {
        State = _state,
        LastSyncAt = _lastSyncAt,
        // A conflict names a profile of the library; while it belongs to another account none of it is shown.
        Conflicts = PendingDecisionAccountId is null ? _conflicts.Values.ToList() : new List<CloudSyncConflictDto>(),
        Profiles = BuildProfileStatuses(),
        LibraryDecisionAccountId = PendingDecisionAccountId,
    };

    /// <summary>The signed-in account that still has to decide about a library belonging to another account; null when none does. Derived from the owner and the active account, so no path can leave it unset.</summary>
    internal string? PendingDecisionAccountId => CloudLibraryOwnership.PendingAccount(_store);

    /// <summary>Raised when the pending keep-or-replace question appears or is answered, so a connected dashboard refetches.</summary>
    public event Action? OnLibraryDecisionChanged;

    /// <summary>Open widgets re-read their app data, then subscribers refetch.</summary>
    private void RaiseLibraryDecisionChanged()
    {
        _appData.NotifyReset(_profiles.ActiveProfileId);
        OnLibraryDecisionChanged?.Invoke();
    }

    /// <summary>Local manifest entries for the active account joined with that account's per-profile ProfileSync records. A profile never synced yet reports the unsynced sentinel defaults. Empty when logged out.</summary>
    private List<CloudSyncProfileDto> BuildProfileStatuses()
    {
        if (_accounts.ActiveAccountId is not { } accountId || CloudLibraryOwnership.IsForeign(_store, accountId))
        {
            // Another account's profiles are never listed as this account's.
            return new List<CloudSyncProfileDto>();
        }

        var syncMap = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)?.ProfileSync;
        var localProfiles = _profiles.GetManifest().Profiles;
        var result = new List<CloudSyncProfileDto>(localProfiles.Count);
        foreach (var entry in localProfiles)
        {
            CloudProfileSyncRecord? record = null;
            syncMap?.TryGetValue(entry.Id, out record);
            result.Add(new CloudSyncProfileDto
            {
                ProfileId = entry.Id,
                Name = entry.Name,
                LastSyncedAt = record?.LastSyncedAt ?? "",
                Revision = record?.Revision ?? 0,
            });
        }
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>The user pressed "Back up now": push straight away, skipping the debounce. Completes when the pass does; <paramref name="profileId"/> null backs up every profile.</summary>
    public async Task<CloudActionResult> TriggerNowAsync(string? profileId)
    {
        if (_accounts.ActiveAccountId is not { } accountId)
        {
            return CloudActionResult.Ok();
        }
        if (CloudLibraryOwnership.SwapPending(_store))
        {
            return CloudActionResult.Fail("library_restore_pending", RestorePendingMessage, 409);
        }
        if (CloudLibraryOwnership.IsForeign(_store, accountId))
        {
            return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
        }
        await RunGuardedAsync(() =>
        {
            _pushFailure = null;
            return RunSyncPassAsync(accountId, CancellationToken.None, manual: true, profileId);
        }, CancellationToken.None).ConfigureAwait(false);
        return _pushFailure is { } failure
            ? CloudActionResult.Fail(failure.Code, failure.Message, failure.Status)
            : CloudActionResult.Ok();
    }

    private sealed record PushFailure(string Code, int Status, string Message);

    /// <summary>Error code of a push in the current manual pass that failed in a way the user must be told about; null otherwise.</summary>
    private volatile PushFailure? _pushFailure;

    public async Task<CloudActionResult> ResolveConflictAsync(string profileId, string choice, CancellationToken ct)
    {
        var accountId = _accounts.ActiveAccountId;
        if (accountId is null)
        {
            return CloudActionResult.Fail("no_session", "Not logged in.", 401);
        }
        if (!_conflicts.TryGetValue(profileId, out var conflict))
        {
            return CloudActionResult.Fail("not_found", "No conflict for this profile.", 404);
        }
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Checked inside the gate: an account switch can land while this waits for a running pass.
            if (_accounts.ActiveAccountId != accountId || CloudLibraryOwnership.IsForeign(_store, accountId))
            {
                return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
            }
            if (string.Equals(choice, "local", StringComparison.OrdinalIgnoreCase))
            {
                return await ResolveKeepLocalAsync(accountId, profileId, conflict, ct).ConfigureAwait(false);
            }
            if (string.Equals(choice, "cloud", StringComparison.OrdinalIgnoreCase))
            {
                if (!await PullAsync(accountId, profileId, ct).ConfigureAwait(false))
                {
                    return CloudActionResult.Fail("app_data_unreadable", "Some app data could not be read. Try again.", 503);
                }
                _conflicts.TryRemove(profileId, out _);
                _dirtySince.TryRemove(profileId, out _);
                return CloudActionResult.Ok();
            }
            return CloudActionResult.Fail("invalid_choice", "choice must be 'local' or 'cloud'.", 400);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>Narrows a whole-account profile listing to the rows this machine owns.</summary>
    private List<CloudProfileSummaryDto> OwnRows(List<CloudProfileSummaryDto>? rows)
    {
        if (rows is null)
        {
            return new List<CloudProfileSummaryDto>();
        }
        var own = OwnInstallId();
        return rows.Where(r => string.Equals(r.InstallId, own, StringComparison.Ordinal)).ToList();
    }

    /// <summary>This machine's id. Every row this service reads or writes is its own; another machine's rows are reachable only through the explicit import flow.</summary>
    private string OwnInstallId() => _accounts.ResolveStableInstallId();

    private async Task<CloudActionResult> ResolveKeepLocalAsync(string accountId, string profileId, CloudSyncConflictDto conflict, CancellationToken ct)
    {
        var localExport = _profiles.ExportProfileForSync(profileId);
        if (localExport is null)
        {
            return CloudActionResult.Fail("not_found", "Local profile not found.", 404);
        }
        Dictionary<string, Dictionary<string, JsonElement>> appData;
        try
        {
            appData = _appData.ReadProfile(profileId);
        }
        catch (AppDataUnreadableException)
        {
            return CloudActionResult.Fail("app_data_unreadable", "Some app data could not be read. Try again.", 503);
        }
        var (bundle, cloudFailure) = await WithMovedAsideFromCloudAsync(accountId, profileId, appData, ct).ConfigureAwait(false);
        if (bundle is null)
        {
            return CloudActionResult.FromError(cloudFailure!);
        }
        if (AppDataTooLarge(bundle))
        {
            return CloudActionResult.Fail("app_data_too_large", "This profile's app data is too large to back up.", 413);
        }
        var hash = HashPayload(localExport, appData);
        var request = new CloudPutProfileRequest
        {
            Name = conflict.Name,
            BaseRevision = conflict.CloudRevision,
            Payload = localExport,
            AppData = AttachSetup(bundle, accountId, profileId, manual: true, out var pushedSetup, out var pushedCooling),
        };
        var result = await _accounts.WithAuthAsync(accountId, token => _api.PutProfileAsync(token, OwnInstallId(), profileId, request, ct), ct).ConfigureAwait(false);

        if (result.StatusCode == 409 && result.Value is { CurrentRevision: not null })
        {
            RecordConflict(profileId, conflict.Name, conflict.LocalUpdatedAt, result.Value.CurrentRevision.Value,
                result.Value.UpdatedAt ?? "", result.Value.Name ?? "", result.Value.UpdatedByInstallId ?? "");
            return CloudActionResult.Fail("conflict", "The cloud copy moved again - resolve once more.", 409);
        }
        if (!result.Success || result.Value?.Revision is not { } revision)
        {
            return CloudActionResult.FromError(result);
        }

        SetSyncRecord(accountId, profileId, revision, hash, pushedSetup, pushedCooling);
        _conflicts.TryRemove(profileId, out _);
        _dirtySince.TryRemove(profileId, out _);
        return CloudActionResult.Ok();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Account events are wired in the constructor, not here: BackgroundService does not
        // promise this method has started running by the time StartAsync returns, and a sign-in
        // that raced it would go unnoticed.

        // No periodic pass and no pass at boot: profiles reach the cloud only
        // when the user asks (TriggerNowAsync), so nothing is uploaded behind their
        // back. The timer still turns so the service has a cancellation-aware
        // idle loop for the hosted-service lifetime.
        using var timer = new PeriodicTimer(TickInterval, _clock);
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false))
        {
            ReconcileTick();
        }
    }

    /// <summary>Retries a discard that failed earlier; a UI that saw the restore pending refetches once it lands.</summary>
    internal void ReconcileTick()
    {
        if (TryReconcileHold() is { } reapply)
        {
            reapply();
            RaiseLibraryDecisionChanged();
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

    internal async Task RunGuardedAsync(Func<Task> action, CancellationToken ct)
    {
        try
        {
            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[cloud-sync] gate wait failed: {ex.Message}");
            return;
        }
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[cloud-sync] background task failed: {ex.GetType().Name}: {ex.Message}");
            _state = "error";
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>An ownerless library is adopted by the account that becomes active; a foreign one is pending by derivation. Subscribers are told either way.</summary>
    internal void HandleActivation(string accountId)
    {
        try
        {
            CloudLibraryOwnership.AdoptIfUnowned(_store, accountId);
            // The engines and trays hear about a discard only after every lock here is released.
            TryReconcileHold()?.Invoke();
        }
        finally
        {
            // Connected UIs refetch whatever happened above, so a failure in it must not swallow the push.
            RaiseLibraryDecisionChanged();
        }
    }

    /// <summary>Serializes the hold bookkeeping (activation, logout, keep) so a logout cannot slip between a keep's steps and discard edits the account just kept.</summary>
    private readonly object _holdLock = new();

    /// <summary>How a library replace ended: Abandoned left the library untouched, ReplacedStale replaced it after the account had moved on.</summary>
    internal enum SwitchOutcome
    {
        Done,
        NotDone,
        Abandoned,
        ReplacedStale,
    }

    /// <summary>Caller holds _holdLock. Moves the profile manager's hold to match the store: edits held for an account that is no longer the pending one are discarded, then a pending account is held. Returns the reapply to run after the locks are released.</summary>
    private Action? SyncHoldWithStoreLocked()
    {
        var now = CloudLibraryOwnership.PendingAccount(_store);
        Action? reapply = null;
        if (_profiles.HeldFor is { } held && !string.Equals(held, now, StringComparison.Ordinal))
        {
            using var cause = CoolingChangeCause.Begin(CoolingChangeCause.CloudSync);
            if (_profiles.DiscardHeldEdits() is { } notify)
            {
                reapply = () =>
                {
                    using var reapplyCause = CoolingChangeCause.Begin(CoolingChangeCause.CloudSync);
                    notify();
                };
            }
        }
        if (now is not null)
        {
            _profiles.BeginHold(now);
        }
        return reapply;
    }

    private DateTimeOffset _lastDiscardErrorAt = DateTimeOffset.MinValue;

    /// <summary>A failed discard leaves the hold in place, so the next account event or tick retries it.</summary>
    internal Action? TryReconcileHold()
    {
        lock (_holdLock)
        {
            try
            {
                var reapply = SyncHoldWithStoreLocked();
                _lastDiscardErrorAt = DateTimeOffset.MinValue;
                return reapply;
            }
            catch (Exception ex)
            {
                var now = _clock.GetUtcNow();
                if (now - _lastDiscardErrorAt >= TimeSpan.FromMinutes(1))
                {
                    _lastDiscardErrorAt = now;
                    Nexus.Service.Platform.ServiceLog.Error($"[cloud-sync] could not restore the owner's profile, will retry: {ex.GetType().Name}: {ex.Message}");
                }
                return null;
            }
        }
    }

    /// <summary>Caller holds _holdLock. After an answer changed the owner: the hold ends unless a different account is pending or the hold is another account's (a replace can finish while another account's restore is still failing), which is left as it is.</summary>
    private void SettleHoldAfterCommitLocked(string accountId)
    {
        if (CloudLibraryOwnership.PendingAccount(_store) is null
            && (_profiles.HeldFor is not { } held || string.Equals(held, accountId, StringComparison.Ordinal)))
        {
            _profiles.ReleaseHold();
        }
    }

    private const string RestorePendingMessage = "The previous account's profiles are still being restored. Try again in a moment.";

    /// <summary>Caller holds _holdLock. The library already holds (or is about to hold) this account's cloud profiles, so it becomes theirs even if the account moved on, and the store reaches disk now. True when the answer is stale.</summary>
    private bool CommitReplacedOwnerLocked(
        string toAccountId, List<CloudProfileSummaryDto> cloudRows, List<(string Id, string Name, NexusSettings Data, Dictionary<string, Dictionary<string, JsonElement>> AppData, string Hash)> pulled)
    {
        var committed = false;
        string? prevOwner = null;
        string? prevHeldFor = null;
        string? prevSwapPending = null;
        Dictionary<string, CloudProfileSyncRecord>? prevSync = null;
        var now = _clock.GetUtcNow().ToString("o");
        // Under the manager's lock, so the flush tick never sees the owner change before it is durable (or after it is undone).
        _profiles.RunLocked(() =>
        {
            _store.Update(st =>
            {
                st.Auth ??= new AuthSettings();
                prevOwner = st.Auth.LibraryOwnerAccountId;
                prevHeldFor = st.Auth.LibraryHeldFor;
                prevSwapPending = st.Auth.LibrarySwapPending;
                st.Auth.LibraryOwnerAccountId = toAccountId;
                st.Auth.LibrarySwapPending = ProfileManager.StagingDirName;
                if (string.Equals(st.Auth.ActiveCloudAccountId, toAccountId, StringComparison.Ordinal))
                {
                    st.Auth.LibraryHeldFor = null;
                    committed = true;
                }
                if (st.Auth.CloudAccounts.FirstOrDefault(a => a.AccountId == toAccountId) is { } rec)
                {
                    prevSync = rec.ProfileSync;
                    // The account's backup records describe the profiles being swapped in, so they travel with the owner change.
                    rec.ProfileSync = pulled.ToDictionary(m => m.Id, m => new CloudProfileSyncRecord
                    {
                        Revision = cloudRows.First(r => r.ProfileId == m.Id).Revision,
                        LastSyncedAt = now,
                        LastSyncedHash = m.Hash,
                    });
                }
            });
            if (!_store.TryFlushNow())
            {
                // Not durable: a crash now would pair the old owner with the new files, so nothing is swapped and the change is undone.
                _store.Update(st =>
                {
                    st.Auth!.LibraryOwnerAccountId = prevOwner;
                    st.Auth.LibraryHeldFor = prevHeldFor;
                    st.Auth.LibrarySwapPending = prevSwapPending;
                    if (prevSync is not null && st.Auth.CloudAccounts.FirstOrDefault(a => a.AccountId == toAccountId) is { } rec)
                    {
                        rec.ProfileSync = prevSync;
                    }
                });
                throw new IOException("the library hand-over could not be saved");
            }
        });
        return !committed;
    }

    /// <summary>Compare-and-set in one store update: the owner changes only if the account that was asked is still the active one and the owner is still the one the check saw. A sign-out or a switch that raced the answer leaves everything, the hold included, as it is.</summary>
    internal string? TryCommitKeep(string accountId, string owner)
    {
        lock (_holdLock)
        {
            if (CloudLibraryOwnership.SwapPending(_store))
            {
                return "library_restore_pending";
            }
            // A hold left on another account (its restore failed) still carries that account's edits.
            if (_profiles.HeldFor is { } held && !string.Equals(held, accountId, StringComparison.Ordinal))
            {
                return "library_restore_pending";
            }
            var committed = _store.TryUpdate(st =>
            {
                if (st.Auth is { } auth
                    && string.Equals(auth.ActiveCloudAccountId, accountId, StringComparison.Ordinal)
                    && string.Equals(auth.LibraryOwnerAccountId, owner, StringComparison.Ordinal))
                {
                    auth.LibraryOwnerAccountId = accountId;
                    auth.LibraryHeldFor = null;
                    return true;
                }
                return false;
            });
            if (!committed)
            {
                return "state_changed";
            }
            SettleHoldAfterCommitLocked(accountId);
            return null;
        }
    }

    /// <summary>Answers the pending question inside the sync gate, re-reading the active account and owner there. Keep adopts the library; replace archives it locally and loads the account's cloud profiles.</summary>
    public async Task<CloudActionResult> ResolveLibraryDecisionAsync(bool keep, string? forAccountId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(forAccountId))
        {
            return CloudActionResult.Fail("account_required", "Say which account this answer is for.", 400);
        }
        CloudActionResult? outcome = null;
        // The swap itself runs to completion: an abandoned HTTP request must not leave the state at "syncing" or the library half replaced, so only the wait for the gate honors ct.
        await RunGuardedAsync(async () =>
        {
            // A swap that has not finished owns the staging directory and the files, so no other answer may start.
            if (CloudLibraryOwnership.SwapPending(_store))
            {
                outcome = CloudActionResult.Fail("library_restore_pending", RestorePendingMessage, 409);
                return;
            }
            if (CloudLibraryOwnership.PendingAccount(_store) is not { } accountId)
            {
                outcome = CloudActionResult.Fail("not_found", "There is nothing to decide.", 404);
                return;
            }
            if (!string.Equals(forAccountId, accountId, StringComparison.Ordinal))
            {
                outcome = CloudActionResult.Fail("account_mismatch", "That question was for a different account.", 409);
                return;
            }
            var owner = CloudLibraryOwnership.Owner(_store)!;
            if (keep)
            {
                var keepFailure = TryCommitKeep(accountId, owner);
                if (keepFailure is not null)
                {
                    outcome = keepFailure == "library_restore_pending"
                        ? CloudActionResult.Fail(keepFailure, RestorePendingMessage, 409)
                        : CloudActionResult.Fail(keepFailure, "The signed-in account changed while you answered. Ask again.", 409);
                    return;
                }
                _pendingSwitch = null;
                ForgetPreviousOwnersSyncState(accountId);
                _store.FlushNow();
                return;
            }
            if (_profiles.HeldFor is { } heldFor && !string.Equals(heldFor, accountId, StringComparison.Ordinal))
            {
                outcome = CloudActionResult.Fail("library_restore_pending", RestorePendingMessage, 409);
                return;
            }
            AnnounceSwitch(owner, accountId);
            var switched = await HandleSwitchAsync(owner, accountId, CancellationToken.None).ConfigureAwait(false);
            if (switched == SwitchOutcome.Abandoned)
            {
                outcome = CloudActionResult.Fail("state_changed", "The signed-in account changed while the profiles were loading.", 409);
            }
            else if (switched == SwitchOutcome.ReplacedStale)
            {
                outcome = CloudActionResult.Fail("library_replaced", "The profiles were replaced, but the signed-in account changed meanwhile.", 409);
            }
            else if (CloudLibraryOwnership.PendingAccount(_store) is not null)
            {
                outcome = CloudActionResult.Fail(_state == "offline" ? "offline" : "switch_failed", "Could not load this account's cloud profiles.", 502);
            }
        }, ct).ConfigureAwait(false);
        RaiseLibraryDecisionChanged();
        return outcome ?? CloudActionResult.Ok();
    }

    /// <summary>Keep hands the library to a new account, so the previous owner's conflicts, dirty marks and sync records must not apply to it.</summary>
    private void ForgetPreviousOwnersSyncState(string newOwnerId)
    {
        _dirtySince.Clear();
        _conflicts.Clear();
        lock (_overCapWarned)
        {
            _overCapWarned.Clear();
        }
        _lastSyncAt = "";
        _state = "idle";
        _store.Update(s =>
        {
            s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == newOwnerId)?.ProfileSync.Clear();
        });
    }

    private void ClearLocalState(string accountId)
    {
        try
        {
            // Sync state first: a failure in the reapply must not leave a stalled switch armed for the next sign-in.
            ClearSyncStateFor(accountId);
            TryReconcileHold()?.Invoke();
        }
        finally
        {
            RaiseLibraryDecisionChanged();
        }
    }

    private void ClearSyncStateFor(string accountId)
    {
        if (accountId == _pendingSwitch?.To)
        {
            // The account a stalled switch was retrying into was just logged
            // out - forget the pending retry so RunSyncPassAsync stops trying
            // to switch into an account that no longer has a stored session.
            _pendingSwitch = null;
        }
        if (accountId != _syncedAccountId)
        {
            return;
        }
        _dirtySince.Clear();
        _conflicts.Clear();
        lock (_overCapWarned)
        {
            _overCapWarned.Clear();
        }
        _state = "idle";
        _lastSyncAt = "";
        _syncedAccountId = null;
    }

    // ── regular sync pass ────────────────────────────────────────────────

    internal async Task RunSyncPassAsync(string accountId, CancellationToken ct, bool manual = false, string? onlyProfileId = null)
    {
        try
        {
            await RunSyncPassCoreAsync(accountId, ct, manual, onlyProfileId).ConfigureAwait(false);
        }
        catch (LibraryDecisionPendingException)
        {
            // A hold began mid-pass: the library is another account's now.
            _state = "idle";
        }
    }

    private async Task RunSyncPassCoreAsync(string accountId, CancellationToken ct, bool manual, string? onlyProfileId)
    {
        if (accountId != _accounts.ActiveAccountId)
        {
            return;
        }

        // A prior HandleSwitchAsync for this account never completed (offline/
        // error abort) - the local library still belongs to the outgoing
        // account (pending.From). Retry the wholesale switch instead of
        // running an incremental pass, which would misread "no sync record
        // yet" as "push these as new profiles" and upload the outgoing
        // account's library under this one.
        if (_pendingSwitch is { } pending && pending.To == accountId)
        {
            await HandleSwitchAsync(pending.From, accountId, ct).ConfigureAwait(false);
            return;
        }

        // A library that belongs to another account never syncs under this one.
        if (CloudLibraryOwnership.IsForeign(_store, accountId))
        {
            _state = "idle";
            return;
        }

        _syncedAccountId = accountId;
        _state = "syncing";

        var listResult = await _accounts.WithAuthAsync(accountId, token => _api.ListProfilesAsync(token, ct), ct).ConfigureAwait(false);
        if (!listResult.Success)
        {
            _state = listResult.Offline ? "offline" : "error";
            return;
        }

        // The endpoint returns every machine's rows; a sync pass is a backup of
        // THIS machine only. Another machine's profiles are never pulled
        // automatically - they reach this library through the explicit import
        // flow, which is what stops two machines round-tripping renames of a
        // profile they both call "Default".
        var cloudRows = OwnRows(listResult.Value);
        if (cloudRows.Count > ProfileManager.MaxProfiles)
        {
            // The server caps an account at MaxProfiles; a row past that is an
            // anomaly rather than a case to retry every tick - ImportProfileWithId
            // would throw on it forever otherwise. Excluded rows log once per
            // profile id, not once per tick.
            foreach (var row in cloudRows.Skip(ProfileManager.MaxProfiles))
            {
                bool firstWarning;
                lock (_overCapWarned)
                {
                    firstWarning = _overCapWarned.Add(row.ProfileId);
                }
                if (firstWarning)
                {
                    Console.Error.WriteLine($"[cloud-sync] {accountId} has more than {ProfileManager.MaxProfiles} cloud profiles - {row.ProfileId} ({row.Name}) will not sync locally.");
                }
            }
            cloudRows = cloudRows.Take(ProfileManager.MaxProfiles).ToList();
        }
        var localProfiles = _profiles.GetManifest().Profiles;
        var syncMap = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)?.ProfileSync
            ?? new Dictionary<string, CloudProfileSyncRecord>();

        // No first-login bootstrap: pressing "Back up now" on a fresh machine
        // must not replace the local library with the cloud's. Pulling another
        // library in is the explicit import flow.

        var ids = new HashSet<string>(localProfiles.Select(p => p.Id), StringComparer.Ordinal);
        ids.UnionWith(cloudRows.Select(r => r.ProfileId));
        if (onlyProfileId is not null)
        {
            ids.RemoveWhere(id => id != onlyProfileId);
        }

        var now = _clock.GetUtcNow();
        var anyPending = false;
        var confirmed = new List<string>();

        foreach (var id in ids)
        {
            // The awaits below let an account switch land mid-pass; nothing past it may export or write for the previous account.
            if (_accounts.ActiveAccountId != accountId || CloudLibraryOwnership.IsForeign(_store, accountId))
            {
                _state = "idle";
                return;
            }
            var localEntry = localProfiles.FirstOrDefault(p => p.Id == id);
            var cloudRow = cloudRows.FirstOrDefault(r => r.ProfileId == id);
            syncMap.TryGetValue(id, out var syncRecord);

            string? localHash = null;
            ProfileExport? localExport = null;
            Dictionary<string, Dictionary<string, JsonElement>>? localAppData = null;
            if (localEntry is not null)
            {
                localExport = _profiles.ExportProfileForSync(id);
                if (localExport is null)
                {
                    // A profile that cannot be exported whole (a section this build could not read) is neither pushed nor replaced; it waits.
                    anyPending = true;
                    continue;
                }
                try
                {
                    localAppData = _appData.ReadProfile(id);
                }
                catch (AppDataUnreadableException)
                {
                    // Pushed without it, the backup would drop that save from the cloud copy; the profile waits.
                    _pushFailure = new PushFailure("app_data_unreadable", 503, "Some app data could not be read. Try again.");
                    anyPending = true;
                    continue;
                }
                localHash = HashPayload(localExport, localAppData);
            }

            var action = CloudSyncDecision.Decide(
                localExists: localEntry is not null,
                localHash: localHash,
                cloudExists: cloudRow is not null,
                cloudRevision: cloudRow?.Revision ?? 0,
                hasSyncRecord: syncRecord is not null,
                syncedRevision: syncRecord?.Revision ?? 0,
                syncedHash: syncRecord?.LastSyncedHash);

            // The PC setup is left out of the profile hash (the api's copy would never compare equal), so a
            // setup-only change shows up here instead: a manual Back up uploads it, a background pass never does.
            if (action == CloudSyncAction.None && manual && localEntry is not null && localExport is not null
                && cloudRow is not null && syncRecord is not null
                && ((PcSetupBackup.Digest(_pcSetup) is not null && !PcSetupBackup.Matches(_pcSetup, syncRecord.LastPushedSetupHash, out _))
                    || (CoolingLayoutBackup.Digest(_cooling) is { } coolingDigest && coolingDigest != syncRecord.LastPushedCoolingHash)))
            {
                action = CloudSyncAction.Push;
            }

            switch (action)
            {
                case CloudSyncAction.None:
                    _dirtySince.TryRemove(id, out _);
                    _conflicts.TryRemove(id, out _);
                    // "Back up now" on a profile the cloud already holds as is: it is backed up as of now.
                    if (manual && localEntry is not null && cloudRow is not null && syncRecord is not null)
                    {
                        confirmed.Add(id);
                    }
                    break;

                case CloudSyncAction.Push:
                    if (!manual && !DebounceElapsed(id, now))
                    {
                        anyPending = true;
                        break;
                    }
                    var pushed = await PushAsync(accountId, id, localEntry!.Name, localExport!, localAppData!, localHash!, syncRecord?.Revision ?? 0, manual, ct).ConfigureAwait(false);
                    if (pushed)
                    {
                        _dirtySince.TryRemove(id, out _);
                    }
                    else
                    {
                        anyPending = true;
                    }
                    break;

                case CloudSyncAction.Pull:
                    if (!await PullAsync(accountId, id, ct).ConfigureAwait(false))
                    {
                        _pushFailure = new PushFailure("app_data_unreadable", 503, "Some app data could not be read. Try again.");
                        anyPending = true;
                        break;
                    }
                    _conflicts.TryRemove(id, out _);
                    _dirtySince.TryRemove(id, out _);
                    break;

                case CloudSyncAction.Conflict:
                    RecordConflict(id, localEntry?.Name ?? "", localEntry?.UpdatedAt ?? "",
                        cloudRow!.Revision, cloudRow.UpdatedAt, cloudRow.Name, cloudRow.UpdatedByInstallId);
                    anyPending = true;
                    break;

                case CloudSyncAction.DeleteRemote:
                    await DeleteRemoteAsync(accountId, id, ct).ConfigureAwait(false);
                    _dirtySince.TryRemove(id, out _);
                    break;

                case CloudSyncAction.DeleteLocal:
                    await DeleteLocalOrRepushAsync(accountId, id, localEntry!.Name, localExport!, localAppData!, localHash!, syncRecord!.Revision, ct).ConfigureAwait(false);
                    _dirtySince.TryRemove(id, out _);
                    break;
            }
        }

        if (confirmed.Count > 0)
        {
            TouchSyncRecords(accountId, confirmed, now);
        }
        _lastSyncAt = now.ToString("o");
        _accounts.MarkSynced(accountId, now);
        _state = !_conflicts.IsEmpty || anyPending ? "dirty" : "idle";
    }

    /// <summary>
    /// The PC setup is uploaded only by a manual Back up. A background push replaces the cloud copy of the
    /// profile's app data wholesale, so it re-sends the setup only when the cloud already holds exactly that
    /// content (nothing new leaves the machine); otherwise it omits it and clears the pushed hash, because the
    /// cloud copy is then gone and the next manual Back up must upload the record again.
    /// </summary>
    private Dictionary<string, Dictionary<string, JsonElement>> AttachSetup(
        Dictionary<string, Dictionary<string, JsonElement>> appData, string accountId, string profileId, bool manual, out string? pushedSetup, out string? pushedCooling)
    {
        var withSetup = AttachPcSetup(appData, accountId, profileId, manual, out pushedSetup);
        if (manual)
        {
            var attached = CoolingLayoutBackup.Attach(withSetup, _cooling, out pushedCooling);
            pushedCooling ??= "";
            return attached;
        }
        // Same rule as the PC setup: a background push re-sends the layout only when the cloud already holds exactly that content.
        var pushed = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)
            ?.ProfileSync.GetValueOrDefault(profileId)?.LastPushedCoolingHash ?? "";
        if (pushed.Length > 0 && CoolingLayoutBackup.Digest(_cooling) == pushed)
        {
            var withLayout = CoolingLayoutBackup.Attach(withSetup, _cooling, out var digest);
            if (digest == pushed)
            {
                pushedCooling = pushed;
                return withLayout;
            }
        }
        pushedCooling = "";
        return withSetup;
    }

    private Dictionary<string, Dictionary<string, JsonElement>> AttachPcSetup(
        Dictionary<string, Dictionary<string, JsonElement>> appData, string accountId, string profileId, bool manual, out string? pushedSetup)
    {
        if (manual)
        {
            var attached = PcSetupBackup.Attach(appData, _pcSetup, out pushedSetup);
            pushedSetup ??= "";
            return attached;
        }
        var pushed = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)
            ?.ProfileSync.GetValueOrDefault(profileId)?.LastPushedSetupHash ?? "";
        if (pushed.Length > 0 && PcSetupBackup.Matches(_pcSetup, pushed, out var current))
        {
            var withSetup = PcSetupBackup.Attach(appData, _pcSetup, out var digest);
            if (digest == current)
            {
                // A hash stored in the older full form is rewritten in the current form here.
                pushedSetup = digest;
                return withSetup;
            }
        }
        pushedSetup = "";
        return appData;
    }

    private bool DebounceElapsed(string profileId, DateTimeOffset now)
    {
        var since = _dirtySince.GetOrAdd(profileId, now);
        return now - since >= PushDebounce;
    }

    /// <returns>True only when the push actually landed a new revision. False on a conflict or an offline/server error - callers must not clear their own dirty-tracking state in that case, or a failed push stops being retried until the profile changes again.</returns>
    private async Task<bool> PushAsync(string accountId, string profileId, string name, ProfileExport payload, Dictionary<string, Dictionary<string, JsonElement>> appData, string localHash, int baseRevision, bool manual, CancellationToken ct)
    {
        var (bundle, cloudFailure) = await WithMovedAsideFromCloudAsync(accountId, profileId, appData, ct).ConfigureAwait(false);
        if (bundle is null)
        {
            // Nothing was uploaded, so a manual Back up must not read as done, offline or 5xx included.
            _pushFailure = cloudFailure!.StatusCode is >= 400 and < 500 && !string.IsNullOrEmpty(cloudFailure.ErrorCode)
                ? new PushFailure(cloudFailure.ErrorCode, cloudFailure.StatusCode, cloudFailure.ErrorMessage ?? cloudFailure.ErrorCode)
                : new PushFailure("cloud_unavailable", 503, "The cloud copy of this profile could not be read. Try again.");
            return false;
        }
        appData = bundle;
        if (AppDataTooLarge(appData))
        {
            _pushFailure = new PushFailure("app_data_too_large", 413, "This profile's app data is too large to back up.");
            return false;
        }
        var request = new CloudPutProfileRequest
        {
            Name = name,
            BaseRevision = baseRevision,
            Payload = payload,
            AppData = AttachSetup(appData, accountId, profileId, manual, out var pushedSetup, out var pushedCooling),
        };
        var result = await _accounts.WithAuthAsync(accountId, token => _api.PutProfileAsync(token, OwnInstallId(), profileId, request, ct), ct).ConfigureAwait(false);

        if (result.StatusCode == 409 && result.Value is { CurrentRevision: not null })
        {
            var cr = result.Value;
            // The comparison sheet shows both sides' timestamps, so the local
            // one has to be real rather than blank.
            var localUpdatedAt = _profiles.GetManifest().Profiles
                .FirstOrDefault(p => p.Id == profileId)?.UpdatedAt ?? "";
            RecordConflict(profileId, name, localUpdatedAt, cr.CurrentRevision!.Value, cr.UpdatedAt ?? "", cr.Name ?? "", cr.UpdatedByInstallId ?? "");
            return false;
        }
        if (!result.Success || result.Value?.Revision is not { } revision)
        {
            if (result.StatusCode is >= 400 and < 500 && !string.IsNullOrEmpty(result.ErrorCode))
            {
                _pushFailure = new PushFailure(result.ErrorCode, result.StatusCode, result.ErrorMessage ?? result.ErrorCode);
            }
            return false;
        }

        SetSyncRecord(accountId, profileId, revision, localHash, pushedSetup, pushedCooling);
        return true;
    }

    /// <summary>
    /// <paramref name="appData"/> plus the cloud's copy of each save this PC moved aside and has not written since: the api replaces a
    /// profile's app data wholesale, so leaving the key out would delete the last good copy. Null bundle when the cloud copy could not be read.
    /// </summary>
    private async Task<(Dictionary<string, Dictionary<string, JsonElement>>? Bundle, CloudApiResult<CloudProfileDto>? Failure)> WithMovedAsideFromCloudAsync(
        string accountId, string profileId, Dictionary<string, Dictionary<string, JsonElement>> appData, CancellationToken ct)
    {
        var moved = _appData.MovedAsideKeys(profileId);
        if (moved.Count == 0)
        {
            return (appData, null);
        }
        var result = await _accounts.WithAuthAsync(accountId, token => _api.GetProfileAsync(token, OwnInstallId(), profileId, ct), ct).ConfigureAwait(false);
        if (result.StatusCode == 404)
        {
            return (appData, null);
        }
        if (!result.Success || result.Value is null)
        {
            return (null, result);
        }
        var cloud = ProfileBundle.Sanitize(result.Value.AppData);
        var bundle = appData.ToDictionary(a => a.Key, a => new Dictionary<string, JsonElement>(a.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (appId, keys) in moved)
        {
            if (!cloud.TryGetValue(appId, out var cloudDocs))
            {
                continue;
            }
            foreach (var key in keys)
            {
                if (!cloudDocs.TryGetValue(key, out var doc))
                {
                    continue;
                }
                if (!bundle.TryGetValue(appId, out var docs))
                {
                    docs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    bundle[appId] = docs;
                }
                docs.TryAdd(key, doc);
            }
        }
        return (bundle, null);
    }

    /// <summary>False when a local save could not be read; the pull then changed nothing, unless a save became unreadable while it ran.</summary>
    private async Task<bool> PullAsync(string accountId, string profileId, CancellationToken ct)
    {
        var result = await _accounts.WithAuthAsync(accountId, token => _api.GetProfileAsync(token, OwnInstallId(), profileId, ct), ct).ConfigureAwait(false);
        if (!result.Success || result.Value?.Payload?.Settings is null)
        {
            return true;
        }

        var dto = result.Value;
        // The PC setup in the bundle is applied only by a manual restore; a background pull must neither store it as app data nor hash it.
        var cloudAppData = CoolingLayoutBackup.Detach(PcSetupBackup.Detach(ProfileBundle.Sanitize(dto.AppData), out _), out _)!;
        var hash = HashPayload(dto.Payload!, cloudAppData);
        var name = string.IsNullOrEmpty(dto.Name) ? (dto.Payload!.Name ?? "Imported") : dto.Name;
        try
        {
            // Checked before the settings are written, so a save the replace below could not read leaves the profile as it was.
            _appData.ThrowIfUnreadable(profileId);
            using (CoolingChangeCause.Begin(CoolingChangeCause.CloudSync))
            {
                _profiles.ImportProfileWithId(profileId, name, dto.Payload!.Settings!);
            }
            // The pull awaited the network: if another account became active meanwhile, this app data must not reach its session.
            if (_accounts.ActiveAccountId != accountId || CloudLibraryOwnership.IsForeign(_store, accountId))
            {
                return true;
            }
            _appData.ReplaceProfile(profileId, cloudAppData);
        }
        catch (AppDataUnreadableException ex)
        {
            Console.Error.WriteLine($"[cloud-sync] pull {profileId} not applied: {ex.Message}");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"[cloud-sync] pull {profileId} skipped: {ex.Message}");
            return true;
        }

        SetSyncRecord(accountId, profileId, dto.Revision, hash);
        return true;
    }

    /// <summary>The profile was deleted locally after having synced - tell the cloud. Leaves the sync record in place on failure so the next tick retries the delete instead of forgetting it.</summary>
    private async Task DeleteRemoteAsync(string accountId, string profileId, CancellationToken ct)
    {
        var result = await _accounts.WithAuthAsync(accountId, token => _api.DeleteProfileAsync(token, OwnInstallId(), profileId, ct), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return;
        }
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            rec?.ProfileSync.Remove(profileId);
        });
    }

    /// <summary>The cloud row was deleted (another machine) after having synced. Deletes the local profile via ProfileManager's own last-profile/Primary guards; when those guards refuse (only profile, or Primary-locked), re-pushes the local content instead of losing it.</summary>
    private async Task DeleteLocalOrRepushAsync(string accountId, string profileId, string name, ProfileExport localExport, Dictionary<string, Dictionary<string, JsonElement>> localAppData, string localHash, int baseRevision, CancellationToken ct)
    {
        try
        {
            using var cause = CoolingChangeCause.Begin(CoolingChangeCause.CloudSync);
            _profiles.DeleteProfile(profileId);
        }
        catch (LibraryDecisionPendingException)
        {
            // Held for another account's decision: leave this deletion for the next pass rather than undoing it.
            return;
        }
        catch (InvalidOperationException)
        {
            await PushAsync(accountId, profileId, name, localExport, localAppData, localHash, baseRevision, manual: false, ct).ConfigureAwait(false);
            return;
        }
        catch (KeyNotFoundException)
        {
            // Already gone locally (a manual delete raced this tick) - nothing left to reconcile.
        }
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            rec?.ProfileSync.Remove(profileId);
        });
    }

    private void RecordConflict(string profileId, string localName, string localUpdatedAt, int cloudRevision, string cloudUpdatedAt, string cloudName, string updatedByInstallId)
    {
        _conflicts[profileId] = new CloudSyncConflictDto
        {
            ProfileId = profileId,
            Name = localName,
            LocalUpdatedAt = localUpdatedAt,
            LocalHostname = Environment.MachineName,
            CloudRevision = cloudRevision,
            CloudUpdatedAt = cloudUpdatedAt,
            CloudName = cloudName,
            // Rows are per-machine, so the writer of the cloud copy is normally
            // this same machine (two service instances, or a settings restore).
            // Anything else is left unnamed rather than guessed at.
            CloudHostname = string.Equals(updatedByInstallId, OwnInstallId(), StringComparison.Ordinal)
                ? Environment.MachineName
                : "",
            UpdatedByInstallId = updatedByInstallId,
        };
    }

    /// <summary>Moves these profiles' last backup time to <paramref name="at"/> in one store change, leaving their revisions and hashes as synced.</summary>
    private void TouchSyncRecords(string accountId, List<string> profileIds, DateTimeOffset at)
    {
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            if (rec is null)
            {
                return;
            }
            foreach (var profileId in profileIds)
            {
                if (rec.ProfileSync.TryGetValue(profileId, out var sync))
                {
                    sync.LastSyncedAt = at.ToString("o");
                }
            }
        });
    }

    private void SetSyncRecord(string accountId, string profileId, int revision, string hash, string? pushedSetupHash = null, string? pushedCoolingHash = null)
    {
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            if (rec is null)
            {
                return;
            }
            rec.ProfileSync[profileId] = new CloudProfileSyncRecord
            {
                Revision = revision,
                LastSyncedAt = DateTimeOffset.UtcNow.ToString("o"),
                LastSyncedHash = hash,
                // A pull does not touch the record, so what was last pushed stays.
                LastPushedSetupHash = pushedSetupHash ?? (rec.ProfileSync.TryGetValue(profileId, out var previous) ? previous.LastPushedSetupHash : ""),
                LastPushedCoolingHash = pushedCoolingHash ?? (rec.ProfileSync.TryGetValue(profileId, out var previousCooling) ? previousCooling.LastPushedCoolingHash : ""),
            };
        });
    }

    // ── account switch (archive + wholesale replace) ────────────────────

    /// <summary>
    /// Non-null while an account switch has been requested but has not yet
    /// completed a full archive+replace. RunSyncPassAsync checks this before
    /// doing an incremental pass for the same account - the local library
    /// still belongs to the OUTGOING account until the switch actually lands,
    /// so an incremental pass in that window would push the outgoing
    /// account's profiles under the incoming account's identity.
    /// </summary>
    private sealed record PendingSwitchPair(string From, string To);
    private volatile PendingSwitchPair? _pendingSwitch;

    internal (string? From, string? To) PendingSwitch => (_pendingSwitch?.From, _pendingSwitch?.To);

    /// <summary>Records that fromAccountId -> toAccountId is in flight. Set by the keep-or-replace answer before the replace runs. One volatile write of an immutable pair, so concurrent switch requests cannot interleave a mismatched From/To.</summary>
    internal void AnnounceSwitch(string fromAccountId, string toAccountId)
    {
        _syncedAccountId = toAccountId;
        _pendingSwitch = new PendingSwitchPair(fromAccountId, toAccountId);
    }

    internal async Task<SwitchOutcome> HandleSwitchAsync(string fromAccountId, string toAccountId, CancellationToken ct)
    {
        // Only the announced, still-pending switch may run: a duplicate, or one
        // superseded by a logout or a newer switch, must not replace the library again.
        if (_pendingSwitch is not { } current || current.From != fromAccountId || current.To != toAccountId)
        {
            return SwitchOutcome.NotDone;
        }
        if (_accounts.ActiveAccountId != toAccountId)
        {
            // The target is no longer the signed-in account (signed out, or switched back).
            _pendingSwitch = null;
            return SwitchOutcome.NotDone;
        }
        if (CloudLibraryOwnership.SwapPending(_store))
        {
            return SwitchOutcome.NotDone;
        }
        _state = "syncing";
        try
        {
            // Read the incoming account's full library BEFORE touching anything
            // local. A failed list or a failed fetch of any single profile
            // aborts here with the local library completely untouched - a
            // partial pull must never partially wipe or partially replace the
            // library (see ProfileManager.ReplaceLibrary's empty-set fallback:
            // silently proceeding on a failed list would look identical to
            // "this account has zero cloud profiles" and reset the outgoing
            // user's active library to a blank Default).
            var listResult = await _accounts.WithAuthAsync(toAccountId, token => _api.ListProfilesAsync(token, ct), ct).ConfigureAwait(false);
            if (!listResult.Success)
            {
                _state = listResult.Offline ? "offline" : "error";
                return SwitchOutcome.NotDone;
            }
            var cloudRows = OwnRows(listResult.Value);

            var pulled = await PullCloudProfilesAsync(toAccountId, cloudRows, ct).ConfigureAwait(false);
            if (pulled is null)
            {
                return SwitchOutcome.NotDone;
            }

            // The network awaits above let a sign-out or switch back land.
            if (_pendingSwitch is not { } still || still.From != fromAccountId || still.To != toAccountId || _accounts.ActiveAccountId != toAccountId)
            {
                // A switch left armed would replay for an account that has since answered or left.
                if (_pendingSwitch is { } armed && armed.From == fromAccountId && armed.To == toAccountId)
                {
                    _pendingSwitch = null;
                }
                _state = "idle";
                return SwitchOutcome.Abandoned;
            }

            // The incoming library is fully and successfully retrieved - safe
            // to touch local state now. The outgoing library is archived
            // locally, never uploaded.
            _profiles.ArchiveLibrary();
            // The incoming library, its app data and its sync records are staged or stored before the swap, and ownership with the swap intent is stored in one durable update, so a crash or a throw at any point either keeps the old pairing or finishes the swap.
            _profiles.StageLibrary(
                pulled.Select(p => (p.Id, p.Name, p.Data)).ToList(),
                pulled.ToDictionary(p => p.Id, p => p.AppData));
            bool stale;
            lock (_holdLock)
            {
                stale = CommitReplacedOwnerLocked(toAccountId, cloudRows, pulled);
            }
            try
            {
                try
                {
                    SwapLocalLibrary(toAccountId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"[cloud-sync] the library swap failed, retrying: {ex.GetType().Name}: {ex.Message}");
                    // A transient lock (a scanner on a profile file) often clears at once; otherwise the library stays hidden and the flush tick retries.
                    if (!_profiles.TryCompleteStagedSwap())
                    {
                        throw;
                    }
                    SwapLocalLibrary(toAccountId, filesAlreadySwapped: true);
                }
            }
            finally
            {
                // A switch is disarmed only if it is still the one that ran.
                if (ReferenceEquals(_pendingSwitch, current))
                {
                    _pendingSwitch = null;
                }
                lock (_holdLock)
                {
                    SettleHoldAfterCommitLocked(toAccountId);
                }
            }

            _state = "idle";
            // The account can also move on during the swap itself.
            stale |= _accounts.ActiveAccountId != toAccountId;
            return stale ? SwitchOutcome.ReplacedStale : SwitchOutcome.Done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[cloud-sync] account switch failed: {ex.GetType().Name}: {ex.Message}");
            _state = "error";
            return SwitchOutcome.NotDone;
        }
    }

    /// <summary>Fetches every payload for the given cloud rows. Returns null (and sets _state to "offline"/"error") on any single failure - a partial pull must never be applied, so callers only touch the local library after a non-null result.</summary>
    private async Task<List<(string Id, string Name, NexusSettings Data, Dictionary<string, Dictionary<string, JsonElement>> AppData, string Hash)>?> PullCloudProfilesAsync(
        string accountId, List<CloudProfileSummaryDto> cloudRows, CancellationToken ct)
    {
        var pulled = new List<(string Id, string Name, NexusSettings Data, Dictionary<string, Dictionary<string, JsonElement>> AppData, string Hash)>();
        foreach (var row in cloudRows.Take(ProfileManager.MaxProfiles))
        {
            ct.ThrowIfCancellationRequested();
            var profileResult = await _accounts.WithAuthAsync(accountId, token => _api.GetProfileAsync(token, OwnInstallId(), row.ProfileId, ct), ct).ConfigureAwait(false);
            if (!profileResult.Success || profileResult.Value?.Payload?.Settings is null)
            {
                _state = profileResult.Offline ? "offline" : "error";
                return null;
            }
            // Hash BEFORE handing the object to ReplaceLibrary, which strips
            // Auth/PrimaryProfileId/SharedCategories in place - the cloud
            // payload should already arrive stripped, but hashing first
            // avoids relying on that mutation ordering for correctness.
            var cloudAppData = CoolingLayoutBackup.Detach(PcSetupBackup.Detach(ProfileBundle.Sanitize(profileResult.Value.AppData), out _), out _)!;
            var hash = HashPayload(profileResult.Value.Payload, cloudAppData);
            pulled.Add((row.ProfileId, row.Name, profileResult.Value.Payload.Settings!, cloudAppData, hash));
        }
        return pulled;
    }

    /// <summary>Replaces the local library wholesale with the already-pulled cloud rows, updates per-profile sync bookkeeping, and resets in-flight dirty/conflict tracking; the caller has archived the old library.</summary>
    private void SwapLocalLibrary(string accountId, bool filesAlreadySwapped = false)
    {
        if (!filesAlreadySwapped)
        {
            // Only while the intent is still stored: a retry may have finished the swap already.
            _profiles.ApplyStagedLibrary(onlyWithMarker: true);
        }
        var now = _clock.GetUtcNow();

        _dirtySince.Clear();
        _conflicts.Clear();
        lock (_overCapWarned)
        {
            _overCapWarned.Clear();
        }
        _lastSyncAt = now.ToString("o");
        _accounts.MarkSynced(accountId, now);
    }

    /// <summary>
    /// True when settings' profile-scoped content (Lighting, Cooling, Theme,
    /// and the Dashboard-relevant fields per ProfileSharing.All - the same
    /// set LoadProfileIntoSettings round-trips on switch/pull) matches one of
    /// the two legitimately pristine states of a bootstrap Default profile:
    /// a blank NexusSettings, or one with the Silent/Balanced/Turbo/Max curves
    /// seeded by the same FanProfiles.SeedDefaultPresetCurves call
    /// AutoRestoreOnStart makes ~4s after boot - login can race that delay.
    /// Hardware-bound fields (Y70, Devices) are excluded since those vary by
    /// machine even on a profile the user never touched; Panels counts only
    /// records with a customized look, and never the cooler content.
    /// </summary>
    private bool IsPristineDefaultContent(NexusSettings settings)
    {
        var candidateJson = ProfileScopedJson(settings);
        foreach (var baseline in PristineBaselines())
        {
            if (candidateJson == ProfileScopedJson(baseline))
            {
                return true;
            }
        }
        return false;
    }

    private IEnumerable<NexusSettings> PristineBaselines()
    {
        yield return new NexusSettings();

        var scratch = new ScratchConfigStore();
        FanProfiles.SeedDefaultPresetCurves(_fans, scratch);
        yield return scratch.Settings;
    }

    private static string ProfileScopedJson(NexusSettings settings)
    {
        var projection = new NexusSettings();
        foreach (var category in ProfileSharing.All)
        {
            ProfileSharing.WriteCategory(projection, settings, category);
        }
        // Auto-allocated records and cooler content present before the user customizes anything must not
        // make a fresh profile look edited.
        var defaultLooks = settings.PanelDevices.Values.Where(PanelProfileData.IsDefaultLook).Select(r => r.Id).ToHashSet();
        projection.PanelDevices = projection.PanelDevices
            .Where(kv => !defaultLooks.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        projection.HasPanelsData = false;
        projection.Tryx = new TryxSettings();
        projection.Devices = new DevicesSettings();
        return JsonSerializer.Serialize(projection, PersistenceJsonContext.Default.NexusSettings);
    }

    /// <summary>Throwaway in-memory IConfigStore over one NexusSettings instance, used only to run FanProfiles.SeedDefaultPresetCurves for the pristine-baseline projection without touching the real settings file.</summary>
    private sealed class ScratchConfigStore : IConfigStore
    {
        public NexusSettings Settings { get; } = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => Settings;
        public void Update(Action<NexusSettings> mutator) => mutator(Settings);
        public void FlushNow() { }
        public void Reload() { }
        public event Action? OnChanged { add { } remove { } }
    }

    // ── shared helpers ───────────────────────────────────────────────────

    /// <summary>Covers settings and app data; a profile without app data hashes exactly as it did before app data was backed up. App data is canonicalized (sorted, compact) so row order never changes the hash.</summary>
    internal static string HashPayload(ProfileExport payload, Dictionary<string, Dictionary<string, JsonElement>>? appData = null)
    {
        var json = JsonSerializer.Serialize(payload, PersistenceJsonContext.Default.ProfileExport);
        if (appData is { Count: > 0 })
        {
            json += "\n" + Encoding.UTF8.GetString(CanonicalAppDataJson(appData));
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes);
    }

    /// <summary>Compact, key-sorted, unescaped UTF-8 JSON: the same measure the api applies to the appData body.</summary>
    internal static byte[] CanonicalAppDataJson(Dictionary<string, Dictionary<string, JsonElement>> appData)
    {
        using var ms = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var (appId, docs) in appData.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                w.WritePropertyName(appId);
                w.WriteStartObject();
                foreach (var (key, data) in docs.OrderBy(d => d.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(key);
                    data.WriteTo(w);
                }
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    internal static bool AppDataTooLarge(Dictionary<string, Dictionary<string, JsonElement>> appData) =>
        appData.Count > 0 && CanonicalAppDataJson(appData).Length > AppDataStore.MaxBundleBytes;
}
