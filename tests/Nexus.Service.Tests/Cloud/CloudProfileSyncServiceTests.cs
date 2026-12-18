using System.Globalization;
using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

/// <summary>Real ProfileManager + JsonConfigStore against a temp dir (matching Integration/ProfileSwitchTests.cs), a FakeCloudApiClient standing in for api.hellonexus.com, and CloudProfileSyncService's internal methods invoked directly (bypassing the BackgroundService loop, which only matters for scheduling, not the sync logic itself).</summary>
public sealed class CloudProfileSyncServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly FakeCloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private readonly StubCoolingProvider _fans;
    private readonly Nexus.Service.Widgets.AppDataStore _appData;
    private readonly CloudProfileSyncService _sync;
    private readonly ManualTimeProvider _clock;

    public CloudProfileSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-cloud-sync-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _profiles = new ProfileManager(_store, autosave: false);
        _profiles.Initialize();

        _api = new FakeCloudApiClient();
        _fans = new StubCoolingProvider(_store);
        _clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _accounts = new CloudAccountService(_api, _store, _clock);
        _appData = new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId);
        _sync = new CloudProfileSyncService(_api, _accounts, _profiles, _store, _fans, _appData, _clock);
    }

    public void Dispose()
    {
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    /// <summary>This machine's install id. A sync pass only ever considers rows carrying it.</summary>
    private string OwnId => _accounts.ResolveStableInstallId();

    private void SeedAccount(string accountId, string refreshToken)
    {
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = accountId, RefreshToken = refreshToken });
            s.Auth.ActiveCloudAccountId = accountId;
        });
        _api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-" + accountId,
            RefreshToken = refreshToken,
            Account = new CloudAccountDto { Id = accountId, Email = "x@example.com", Username = "x", EmailVerified = true },
        });
    }

    // ── conflict resolution ──────────────────────────────────────────────

    [Fact]
    public async Task RunSyncPass_detects_a_conflict_when_local_is_dirty_and_cloud_moved_past_the_synced_base()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;

        var baseExport = _profiles.ExportProfileForSync(profileId)!;
        var baseHash = CloudProfileSyncService.HashPayload(baseExport);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord
        { Revision = 1, LastSyncedHash = baseHash, LastSyncedAt = "2026-01-01T00:00:00Z" });

        // Local edit after the last sync - now dirty relative to baseHash.
        _store.Update(s => s.Lighting.GlobalBrightness = 0.2f);
        _store.FlushNow();

        // Cloud also moved past revision 1 in the meantime.
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "2026-01-02T00:00:00Z", UpdatedByInstallId = "other-machine" },
        });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        var status = _sync.GetStatus();
        Assert.Equal("dirty", status.State);
        var conflict = Assert.Single(status.Conflicts);
        Assert.Equal(profileId, conflict.ProfileId);
        Assert.Equal(2, conflict.CloudRevision);
        Assert.Equal("other-machine", conflict.UpdatedByInstallId);

        // Neither side was clobbered - no push, no pull happened automatically.
        Assert.Equal(0, _api.PutProfileCalls);
        Assert.Equal(0, _api.GetProfileCalls);
    }

    [Fact]
    public async Task ResolveConflict_choice_local_pushes_using_the_conflicting_cloud_revision_as_base()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(profileId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _store.FlushNow();
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
        });
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);

        int? capturedBaseRevision = null;
        _api.OnPutProfile = (_, _, _, body) =>
        {
            capturedBaseRevision = body.BaseRevision;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 3 });
        };

        var result = await _sync.ResolveConflictAsync(profileId, "local", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, capturedBaseRevision); // the CURRENT (conflicting) cloud revision, not the stale synced one.
        Assert.Empty(_sync.GetStatus().Conflicts);
        Assert.Equal(3, _store.Load().Auth!.CloudAccounts[0].ProfileSync[profileId].Revision);
    }

    [Fact]
    public async Task ResolveConflict_choice_cloud_overwrites_local_with_the_cloud_payload()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(profileId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _store.FlushNow();
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
        });
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);

        var cloudSettings = new NexusSettings();
        cloudSettings.Lighting.GlobalBrightness = 0.9f;
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = profileId,
            Name = "Default",
            Revision = 2,
            Payload = new ProfileExport { Name = "Default", Settings = cloudSettings },
        });

        var result = await _sync.ResolveConflictAsync(profileId, "cloud", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Empty(_sync.GetStatus().Conflicts);
        Assert.Equal(0.9f, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(2, _store.Load().Auth!.CloudAccounts[0].ProfileSync[profileId].Revision);
    }

    [Fact]
    public async Task ResolveConflict_choice_cloud_changes_nothing_while_a_local_save_cannot_be_read()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;
        _appData.Put(profileId, "com.test.app", "save", 0, J("1"));
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(profileId)!, _appData.ReadProfile(profileId));
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _store.FlushNow();
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
        });
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);
        var cloudSettings = new NexusSettings();
        cloudSettings.Lighting.GlobalBrightness = 0.9f;
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = profileId,
            Name = "Default",
            Revision = 2,
            Payload = new ProfileExport { Name = "Default", Settings = cloudSettings },
        });
        var save = Directory.GetFiles(Path.Combine(_tempDir, "app-data"), "save.json", SearchOption.AllDirectories).Single();

        CloudActionResult result;
        using (new FileStream(save, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await _sync.ResolveConflictAsync(profileId, "cloud", CancellationToken.None);
        }

        Assert.Equal("app_data_unreadable", result.ErrorCode);
        Assert.Single(_sync.GetStatus().Conflicts);
        Assert.Equal(0.3f, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(1, _appData.Get(profileId, "com.test.app", "save").Revision);
        Assert.Equal(1, _store.Load().Auth!.CloudAccounts[0].ProfileSync[profileId].Revision);
    }

    [Fact]
    public async Task ResolveConflict_invalid_choice_is_rejected()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(profileId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
        });
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        var result = await _sync.ResolveConflictAsync(profileId, "sideways", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("invalid_choice", result.ErrorCode);
    }

    // ── delete propagation ───────────────────────────────────────────────

    [Fact]
    public async Task RunSyncPass_keeps_the_backup_when_the_local_profile_was_deleted()
    {
        SeedAccount("acct-1", "refresh-1");
        var defaultId = _profiles.GetActiveEntry()!.Id;
        var deletedId = _profiles.CreateProfile("ToDelete").Id;
        _profiles.SwitchProfile(defaultId);

        var hash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(deletedId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[deletedId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = hash });
        _profiles.DeleteProfile(deletedId); // local delete - a second, still-present profile exists.

        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = deletedId, Name = "ToDelete", Revision = 1 },
        });
        string? deletedProfileId = null;
        _api.OnDeleteProfile = (_, _, profileId) => { deletedProfileId = profileId; return CloudApiResult<CloudVoid>.Ok(CloudVoid.Instance); };

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);

        // Deleting locally must not destroy the backup: the user restores from
        // it via import, or removes it deliberately from the cloud list.
        Assert.Null(deletedProfileId);
        Assert.Equal(0, _api.DeleteProfileCalls);
    }

    [Fact]
    public async Task RunSyncPass_deletes_local_when_cloud_was_deleted_on_another_machine()
    {
        SeedAccount("acct-1", "refresh-1");
        var defaultId = _profiles.GetActiveEntry()!.Id;
        var otherId = _profiles.CreateProfile("Other").Id;
        _profiles.SwitchProfile(defaultId);

        var hash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(otherId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[otherId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = hash });

        // Cloud list no longer carries "Other" (deleted from another machine).
        // "Default" has no sync record, so it decides Push, not DeleteLocal -
        // wired to fail silently so it does not interfere with the assertions.
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.NetworkError("not wired");

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        Assert.DoesNotContain(_profiles.GetManifest().Profiles, p => p.Id == otherId);
        Assert.DoesNotContain(otherId, _store.Load().Auth!.CloudAccounts[0].ProfileSync.Keys);
        // Default (never synced, cloud-missing) is untouched by the delete path.
        Assert.Contains(_profiles.GetManifest().Profiles, p => p.Id == defaultId);
    }

    [Fact]
    public async Task RunSyncPass_repushes_instead_of_deleting_the_only_local_profile()
    {
        SeedAccount("acct-1", "refresh-1");
        var onlyId = _profiles.GetActiveEntry()!.Id;
        var hash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(onlyId)!);
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[onlyId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = hash });

        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 2 });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        Assert.Single(_profiles.GetManifest().Profiles);
        Assert.Equal(onlyId, _profiles.GetManifest().Profiles[0].Id);
        Assert.Equal(1, _api.PutProfileCalls);
        Assert.Equal(2, _store.Load().Auth!.CloudAccounts[0].ProfileSync[onlyId].Revision);
    }

    [Fact]
    public async Task TriggerNow_with_a_profile_id_backs_up_only_that_profile()
    {
        SeedAccount("acct-1", "refresh-1");
        var defaultId = _profiles.GetActiveEntry()!.Id;
        var secondId = _profiles.CreateProfile("Second").Id;

        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        var pushed = new List<string>();
        _api.OnPutProfile = (_, _, profileId, _) =>
        {
            pushed.Add(profileId);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        await _sync.TriggerNowAsync(secondId);

        Assert.Equal(new[] { secondId }, pushed);
        var syncMap = _store.Load().Auth!.CloudAccounts[0].ProfileSync;
        Assert.Contains(secondId, syncMap.Keys);
        Assert.DoesNotContain(defaultId, syncMap.Keys);
    }

    [Fact]
    public async Task TriggerNow_on_an_unchanged_profile_marks_it_backed_up_now_without_a_push()
    {
        SeedAccount("acct-1", "refresh-1");
        var profileId = _profiles.GetActiveEntry()!.Id;
        var hash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(profileId)!, _appData.ReadProfile(profileId));
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord
        { Revision = 2, LastSyncedHash = hash, LastSyncedAt = "2026-01-01T00:00:00Z" });
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "2026-01-01T00:00:00Z", UpdatedByInstallId = OwnId },
        });

        // The background pass leaves an unchanged profile's time alone.
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal("2026-01-01T00:00:00Z", _store.Load().Auth!.CloudAccounts[0].ProfileSync[profileId].LastSyncedAt);

        await _sync.TriggerNowAsync(profileId);

        var record = _store.Load().Auth!.CloudAccounts[0].ProfileSync[profileId];
        Assert.Equal(0, _api.PutProfileCalls);
        Assert.Equal(2, record.Revision);
        Assert.Equal(hash, record.LastSyncedHash);
        Assert.Equal(_clock.GetUtcNow(), DateTimeOffset.Parse(record.LastSyncedAt, CultureInfo.InvariantCulture));
    }

    // ── sync status profiles ─────────────────────────────────────────────

    [Fact]
    public void GetStatus_profiles_joins_local_manifest_with_sync_records_and_sorts_by_name()
    {
        SeedAccount("acct-1", "refresh-1");
        var defaultId = _profiles.GetActiveEntry()!.Id; // "Default"
        var zebraId = _profiles.CreateProfile("Zebra").Id;
        var appleId = _profiles.CreateProfile("apple").Id;
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[appleId] = new CloudProfileSyncRecord
        { Revision = 3, LastSyncedAt = "2026-01-01T00:00:00Z", LastSyncedHash = "h" });

        var profiles = _sync.GetStatus().Profiles;

        Assert.Equal(3, profiles.Count);
        Assert.Equal(new[] { "apple", "Default", "Zebra" }, profiles.Select(p => p.Name)); // OrdinalIgnoreCase: apple < Default < Zebra.

        var appleDto = profiles.Single(p => p.ProfileId == appleId);
        Assert.Equal(3, appleDto.Revision);
        Assert.Equal("2026-01-01T00:00:00Z", appleDto.LastSyncedAt);

        var zebraDto = profiles.Single(p => p.ProfileId == zebraId);
        Assert.Equal(0, zebraDto.Revision);
        Assert.Equal("", zebraDto.LastSyncedAt);

        var defaultDto = profiles.Single(p => p.ProfileId == defaultId);
        Assert.Equal(0, defaultDto.Revision);
        Assert.Equal("", defaultDto.LastSyncedAt);
    }

    [Fact]
    public void GetStatus_profiles_empty_when_logged_out()
    {
        Assert.Null(_accounts.ActiveAccountId);

        Assert.Empty(_sync.GetStatus().Profiles);
    }

    // ── account switch (archive + wholesale replace) ────────────────────

    [Fact]
    public async Task HandleSwitch_never_uploads_the_outgoing_library_archives_it_then_replaces_with_the_incoming_library()
    {
        SeedAccount("from-acct", "refresh-from");
        var oldDefaultId = _profiles.GetActiveEntry()!.Id;
        _profiles.CreateProfile("Work"); // 2 local-only profiles now under "from-acct", never synced.
        _profiles.SwitchProfile(oldDefaultId);

        // Seed the incoming ("to") account too so WithAuthAsync can mint a token for it.
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        var refreshTokenToAccount = new Dictionary<string, string> { ["refresh-from"] = "from-acct", ["refresh-to"] = "to-acct" };
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-for-" + refreshTokenToAccount[rt],
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = refreshTokenToAccount[rt], Email = "x@example.com", Username = "x", EmailVerified = true },
        });

        var pushedProfileIds = new List<string>();
        _api.OnPutProfile = (token, _, profileId, _) =>
        {
            pushedProfileIds.Add(profileId);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        var incomingSettings = new NexusSettings();
        incomingSettings.Lighting.GlobalBrightness = 0.42f;
        _api.OnListProfiles = token =>
        {
            Assert.Equal("access-for-to-acct", token);
            return CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
            {
                new() { InstallId = OwnId, ProfileId = "cloud-profile-1", Name = "Incoming", Revision = 5 },
            });
        };
        _api.OnGetProfile = (token, _, profileId) =>
        {
            Assert.Equal("access-for-to-acct", token);
            Assert.Equal("cloud-profile-1", profileId);
            return CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                ProfileId = profileId,
                Name = "Incoming",
                Revision = 5,
                Payload = new ProfileExport { Name = "Incoming", Settings = incomingSettings },
            });
        };

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);

        // A switch never uploads the outgoing library.
        Assert.Empty(pushedProfileIds);
        Assert.Equal(0, _api.PutProfileCalls);

        // Archive exists and holds the outgoing library.
        var archiveRoot = Path.Combine(_tempDir, "profiles-archive");
        Assert.True(Directory.Exists(archiveRoot));
        var archiveDirs = Directory.GetDirectories(archiveRoot);
        var archived = Assert.Single(archiveDirs);
        Assert.Equal(2, Directory.GetFiles(archived, "profile-*.json").Length);

        // Local library now mirrors the incoming account exactly.
        var manifest = _profiles.GetManifest();
        Assert.Single(manifest.Profiles);
        Assert.Equal("cloud-profile-1", manifest.Profiles[0].Id);
        Assert.Equal("cloud-profile-1", manifest.ActiveProfileId);
        Assert.Equal(0.42f, _store.Load().Lighting.GlobalBrightness);

        var toRecord = _store.Load().Auth!.CloudAccounts.Single(a => a.AccountId == "to-acct");
        Assert.Equal(5, toRecord.ProfileSync["cloud-profile-1"].Revision);

        // A queued duplicate (the OnAccountActivated pass completed the switch
        // first via its redirect) must be a no-op.
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);
        Assert.Empty(pushedProfileIds);
        Assert.Single(Directory.GetDirectories(archiveRoot));
    }

    [Fact]
    public async Task HandleSwitch_with_an_empty_incoming_cloud_library_falls_back_to_a_default_profile()
    {
        SeedAccount("from-acct", "refresh-from");
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "tok-" + rt,
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = rt == "refresh-from" ? "from-acct" : "to-acct", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);

        var manifest = _profiles.GetManifest();
        Assert.Single(manifest.Profiles);
        Assert.Equal("Default", manifest.Profiles[0].Name);
    }

    [Fact]
    public async Task HandleSwitch_aborts_without_touching_the_local_library_when_the_incoming_list_call_fails()
    {
        SeedAccount("from-acct", "refresh-from");
        var originalProfileId = _profiles.GetActiveEntry()!.Id;
        _profiles.CreateProfile("Work");
        _profiles.SwitchProfile(originalProfileId);
        var originalCount = _profiles.GetManifest().Profiles.Count;

        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "tok-" + rt,
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = rt == "refresh-from" ? "from-acct" : "to-acct", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        // The incoming account's profile list is unreachable - must NOT be
        // treated as "this account has zero cloud profiles".
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.NetworkError("dns failure");

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);

        Assert.Equal("offline", _sync.GetStatus().State);
        Assert.Equal(originalCount, _profiles.GetManifest().Profiles.Count);
        Assert.Contains(_profiles.GetManifest().Profiles, p => p.Id == originalProfileId);
        // No archive was created - ArchiveLibrary is only called after the
        // incoming library is fully and successfully retrieved.
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "profiles-archive")));
    }

    [Fact]
    public async Task HandleSwitch_aborts_without_touching_the_local_library_when_a_single_profile_fetch_fails()
    {
        SeedAccount("from-acct", "refresh-from");
        var originalCount = _profiles.GetManifest().Profiles.Count;

        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "tok-" + rt,
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = rt == "refresh-from" ? "from-acct" : "to-acct", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = "cloud-1", Name = "One", Revision = 1 },
            new() { InstallId = OwnId, ProfileId = "cloud-2", Name = "Two", Revision = 1 },
        });
        // First profile fetches fine, second fails - a partial pull must not
        // silently drop the second profile from the resulting library.
        _api.OnGetProfile = (_, _, profileId) => profileId == "cloud-1"
            ? CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                ProfileId = "cloud-1", Name = "One", Revision = 1,
                Payload = new ProfileExport { Name = "One", Settings = new NexusSettings() },
            })
            : CloudApiResult<CloudProfileDto>.NetworkError("timeout");

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);

        Assert.Equal("offline", _sync.GetStatus().State);
        Assert.Equal(originalCount, _profiles.GetManifest().Profiles.Count);
    }

    [Fact]
    public async Task RunSyncPass_retries_a_stalled_switch_instead_of_an_incremental_pass()
    {
        SeedAccount("from-acct", "refresh-from");
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        _store.Update(s => s.Auth!.ActiveCloudAccountId = "to-acct"); // the switch already flipped the active pointer
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "tok-" + rt,
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = rt == "refresh-from" ? "from-acct" : "to-acct", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.NetworkError("dns failure");
        var pushTokens = new List<string>();
        _api.OnPutProfile = (token, _, _, _) =>
        {
            pushTokens.Add(token);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        // First attempt fails and leaves a pending switch.
        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);
        Assert.Equal("offline", _sync.GetStatus().State);

        // The list call now succeeds - a plain RunSyncPassAsync tick for the
        // (already active) "to-acct" must redo the wholesale switch, not an
        // incremental pass that would upload "from-acct"'s local library
        // under "to-acct"'s identity.
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        await _sync.RunSyncPassAsync("to-acct", CancellationToken.None);

        Assert.Equal("idle", _sync.GetStatus().State);
        // FlushAccountAsync legitimately pushes from-acct's never-synced local
        // profile as part of the switch's outgoing flush - the point being
        // tested is that every such push authenticates as from-acct, never as
        // to-acct (which would mean the redirect ran an incremental pass
        // against to-acct's identity instead of retrying the wholesale switch).
        Assert.All(pushTokens, t => Assert.Equal("tok-refresh-from", t));
        var manifest = _profiles.GetManifest();
        Assert.Single(manifest.Profiles);
        Assert.Equal("Default", manifest.Profiles[0].Name);
    }

    // ── first login (a backup never replaces the local library) ────────

    [Fact]
    public async Task RunSyncPass_on_a_pristine_machine_does_not_adopt_the_cloud_library()
    {
        SeedAccount("acct-1", "refresh-1");
        var bootstrapId = _profiles.GetActiveEntry()!.Id;

        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = "cloud-default", Name = "Default", Revision = 4 },
        });
        _api.OnGetProfile = (_, _, _) => throw new InvalidOperationException("a backup must never fetch a cloud profile");
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);

        // Pressing "Back up now" on a fresh machine used to swap its whole
        // library for the cloud's. Adopting another library is the import flow.
        var manifest = _profiles.GetManifest();
        Assert.Single(manifest.Profiles);
        Assert.Equal(bootstrapId, manifest.Profiles[0].Id);
    }

    [Fact]
    public async Task RunSyncPass_uploads_the_local_profile_and_never_pulls_the_cloud_one()
    {
        SeedAccount("acct-1", "refresh-1");
        var localId = _profiles.GetActiveEntry()!.Id;
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f); // real user edit before first login.
        _store.FlushNow();

        var cloudSettings = new NexusSettings();
        cloudSettings.Lighting.GlobalBrightness = 0.9f;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = "cloud-default", Name = "Default", Revision = 3 },
        });
        _api.OnGetProfile = (_, _, profileId) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = profileId,
            Name = "Default",
            Revision = 3,
            Payload = new ProfileExport { Name = "Default", Settings = cloudSettings },
        });
        var putCallsForLocalId = 0;
        _api.OnPutProfile = (_, _, profileId, _) =>
        {
            Assert.Equal(localId, profileId);
            putCallsForLocalId++;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);

        // The local profile is backed up; the cloud-only one is NOT pulled
        // down. Backing up must never import, and a machine's library only
        // grows when the user imports on purpose.
        Assert.Equal(1, putCallsForLocalId);
        var manifest = _profiles.GetManifest();
        Assert.Single(manifest.Profiles);
        Assert.Contains(manifest.Profiles, p => p.Id == localId);
        Assert.DoesNotContain(manifest.Profiles, p => p.Id == "cloud-default");
    }

    [Fact]
    public async Task RunSyncPass_first_login_with_an_empty_cloud_library_still_uploads_the_pristine_default()
    {
        SeedAccount("acct-1", "refresh-1");
        var bootstrapId = _profiles.GetActiveEntry()!.Id;

        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, profileId, _) =>
        {
            Assert.Equal(bootstrapId, profileId);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        // The replace fast path requires a non-empty cloud library - an empty
        // one takes the ordinary Push branch (first tick only seeds the
        // debounce window, matching RunSyncPass_preserves_dirty_tracking...).
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal(0, _api.PutProfileCalls);

        _clock.Advance(TimeSpan.FromSeconds(61));
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        Assert.Single(_profiles.GetManifest().Profiles);
        Assert.Equal(bootstrapId, _profiles.GetManifest().Profiles[0].Id);
        Assert.Equal(1, _api.PutProfileCalls);
    }

    [Fact]
    public async Task RunSyncPass_preserves_dirty_tracking_across_a_failed_push_so_the_next_tick_retries()
    {
        SeedAccount("acct-1", "refresh-1");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.NetworkError("dns failure");

        // Local-only profile, no sync record yet -> Push decision. The first
        // pass only SEEDS dirtySince (a fresh debounce window starts counting
        // from "first noticed dirty", not from any earlier clock state) - no
        // push is attempted yet.
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal(0, _api.PutProfileCalls);

        // Debounce window elapses - the push is attempted and fails.
        _clock.Advance(TimeSpan.FromSeconds(61));
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal(1, _api.PutProfileCalls);

        // Same instant (no further clock advance) - a fix that reset the
        // dirty-since timestamp on a failed push would make this attempt wait
        // another full 60s; it must retry immediately instead.
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal(2, _api.PutProfileCalls);
    }

    [Fact]
    public async Task RunGuardedAsync_swallows_a_timeout_shaped_cancellation_instead_of_faulting_the_service_loop()
    {
        // Simulates HttpClient.Timeout: a TaskCanceledException whose own
        // CancellationToken is not the caller's ct, so ct.IsCancellationRequested
        // stays false. A filter that rethrows on any OperationCanceledException
        // regardless of ct would let this escape RunGuardedAsync and fault the
        // BackgroundService's execute task.
        Task Action() => throw new TaskCanceledException("simulated timeout", null, CancellationToken.None);

        var exception = await Record.ExceptionAsync(() => _sync.RunGuardedAsync(Action, CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task RunGuardedAsync_rethrows_when_the_callers_own_ct_was_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        // Never reached: the gate wait itself (_syncGate.WaitAsync(ct)) is the
        // first thing RunGuardedAsync does, and throws on the already-cancelled
        // token before action() is ever invoked - proving the propagation
        // happens at the earliest possible point, not just inside the action.
        Task Action() => throw new InvalidOperationException("should not run");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _sync.RunGuardedAsync(Action, cts.Token));
    }

    [Fact]
    public void AnnounceSwitch_sets_pending_fields_immediately()
    {
        Assert.Equal((null, null), _sync.PendingSwitch);

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");

        Assert.Equal(("from-acct", "to-acct"), _sync.PendingSwitch);
    }

    [Fact]
    public async Task Interleaved_sync_pass_between_switch_announce_and_switch_handle_redirects_instead_of_running_incrementally()
    {
        SeedAccount("from-acct", "refresh-from");
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        // CloudAccountService flips ActiveCloudAccountId to the incoming
        // account before firing OnAccountSwitching - a racing RunSyncPassAsync
        // for "to-acct" would otherwise bail out immediately on its own
        // active-account guard, defeating the point of this test.
        _store.Update(s => s.Auth!.ActiveCloudAccountId = "to-acct");
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "tok-" + rt,
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = rt == "refresh-from" ? "from-acct" : "to-acct", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        var pushTokens = new List<string>();
        _api.OnPutProfile = (token, _, _, _) =>
        {
            pushTokens.Add(token);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());

        // AnnounceSwitch is exactly what the real OnAccountSwitching handler
        // runs synchronously before its Task.Run(HandleSwitchAsync) dispatch -
        // this is the earliest possible moment a second, racing
        // RunSyncPassAsync call (the sibling OnAccountActivated dispatch, or a
        // concurrent 15s tick) could interleave, before any background work
        // has run at all.
        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");

        await _sync.RunSyncPassAsync("to-acct", CancellationToken.None);

        // Redirected into the wholesale switch instead of an incremental pass,
        // which would read "no sync record for to-acct" and upload the
        // still-outgoing local library under to-acct's identity. Nothing is
        // uploaded either way: a switch only archives and replaces.
        Assert.Empty(pushTokens);
        // The switch actually completed (not just redirected-and-stuck).
        Assert.Equal((null, null), _sync.PendingSwitch);
    }

    // ── per-machine isolation ────────────────────────────────────────────

    [Fact]
    public async Task Sync_pass_ignores_another_machines_rows()
    {
        SeedAccount("acct-1", "refresh-1");
        var localCount = _profiles.GetManifest().Profiles.Count;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = "some-other-machine", ProfileId = "their-profile", Name = "Default", Revision = 9, UpdatedAt = "t" },
        });
        _api.OnGetProfile = (_, _, _) => throw new InvalidOperationException("must not fetch another machine's profile");

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        // No pull, no local library growth, and nothing to rename - which is
        // exactly what stopped the "Default (2) (2)" duplication loop.
        Assert.Equal(0, _api.GetProfileCalls);
        Assert.Equal(localCount, _profiles.GetManifest().Profiles.Count);
        Assert.Empty(_sync.GetStatus().Conflicts);
    }

    [Fact]
    public async Task Sync_pass_addresses_its_own_install_id_when_pushing()
    {
        SeedAccount("acct-1", "refresh-1");
        string? pushedInstallId = null;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, installId, _, _) =>
        {
            pushedInstallId = installId;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        // First pass only starts the debounce window; the push lands on the
        // pass after it elapses.
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(90));
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        Assert.Equal(OwnId, pushedInstallId);
    }

    [Fact]
    public async Task A_manual_pass_pushes_without_waiting_out_the_debounce()
    {
        SeedAccount("acct-1", "refresh-1");
        var pushes = 0;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) =>
        {
            pushes++;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        // Background passes no longer run, so the debounce would otherwise mean
        // "Back up now" did nothing until a minute after the last edit.
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Equal(0, pushes);

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);
        Assert.True(pushes > 0);
    }

    // ── app data rides the explicit backup ───────────────────────────────

    private static System.Text.Json.JsonElement J(string raw) => System.Text.Json.JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public async Task A_manual_backup_sends_that_profiles_app_data_and_only_that_profiles()
    {
        SeedAccount("acct-1", "refresh-1");
        var firstId = _profiles.GetActiveEntry()!.Id;
        var secondId = _profiles.CreateProfile("Second").Id;
        _appData.Put(firstId, "com.test.app", "save", 0, J("""{"fish":1}"""));
        _appData.Put(secondId, "com.test.app", "save", 0, J("""{"fish":2}"""));
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        CloudPutProfileRequest? sent = null;
        _api.OnPutProfile = (_, _, _, body) =>
        {
            sent = body;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        await _sync.TriggerNowAsync(secondId);

        Assert.NotNull(sent?.AppData);
        Assert.Equal(2, sent!.AppData!["com.test.app"]["save"].GetProperty("fish").GetInt32());
        Assert.Null(sent.Payload!.AppData);
    }

    [Fact]
    public async Task A_profile_without_app_data_still_sends_an_empty_appData_object()
    {
        SeedAccount("acct-1", "refresh-1");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        CloudPutProfileRequest? sent = null;
        _api.OnPutProfile = (_, _, _, body) =>
        {
            sent = body;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        await _sync.TriggerNowAsync(null);

        Assert.NotNull(sent?.AppData);
        Assert.Empty(sent!.AppData!);
        var json = System.Text.Json.JsonSerializer.Serialize(sent, Nexus.Service.Serialization.AppJsonContext.Default.CloudPutProfileRequest);
        Assert.Contains("\"appData\":{}", json);
    }

    [Fact]
    public async Task Changing_only_app_data_makes_the_profile_dirty_again()
    {
        SeedAccount("acct-1", "refresh-1");
        var id = _profiles.GetActiveEntry()!.Id;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = id, Name = "Default", Revision = 1 },
        });
        var pushes = 0;
        _api.OnPutProfile = (_, _, _, _) =>
        {
            pushes++;
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[id] = new CloudProfileSyncRecord
        {
            Revision = 1,
            LastSyncedHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!, _appData.ReadProfile(id)),
        });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);
        Assert.Equal(0, pushes);

        _appData.Put(id, "com.test.app", "save", 0, J("1"));
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);
        Assert.Equal(1, pushes);
    }

    [Fact]
    public void A_profile_with_no_app_data_hashes_as_it_did_before_app_data_was_backed_up()
    {
        var export = _profiles.ExportProfileForSync(_profiles.GetActiveEntry()!.Id)!;

        Assert.Equal(CloudProfileSyncService.HashPayload(export), CloudProfileSyncService.HashPayload(export, new()));
    }

    [Fact]
    public async Task A_backup_whose_app_data_exceeds_the_cap_fails_with_app_data_too_large_without_calling_the_api()
    {
        SeedAccount("acct-1", "refresh-1");
        var id = _profiles.GetActiveEntry()!.Id;
        // 2 apps x 2 documents near the per-document cap; together far above the bundle cap.
        for (var app = 0; app < 2; app++)
        {
            for (var k = 0; k < 2; k++)
            {
                _appData.Put(id, $"com.test.app{app}", $"k{k}", 0, J("\"" + new string('x', 200 * 1024) + "\""));
            }
        }
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());

        var result = await _sync.TriggerNowAsync(id);

        Assert.False(result.Success);
        Assert.Equal("app_data_too_large", result.ErrorCode);
        Assert.Equal(413, result.StatusCode);
        Assert.Equal(0, _api.PutProfileCalls);
    }

    [Fact]
    public async Task A_backup_never_uploads_a_profile_whose_save_cannot_be_read()
    {
        SeedAccount("acct-1", "refresh-1");
        var id = _profiles.GetActiveEntry()!.Id;
        _appData.Put(id, "com.test.app", "save", 0, J("1"));
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        var save = Directory.GetFiles(Path.Combine(_tempDir, "app-data"), "save.json", SearchOption.AllDirectories).Single();

        CloudActionResult result;
        using (new FileStream(save, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await _sync.TriggerNowAsync(id);
        }

        Assert.Equal("app_data_unreadable", result.ErrorCode);
        Assert.Equal(0, _api.PutProfileCalls);
    }

    [Fact]
    public async Task An_api_413_app_data_too_large_is_surfaced_to_the_backup_caller()
    {
        SeedAccount("acct-1", "refresh-1");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Fail(413, "app_data_too_large", "too big");

        var result = await _sync.TriggerNowAsync(null);

        Assert.Equal("app_data_too_large", result.ErrorCode);
    }

    [Fact]
    public async Task A_following_successful_backup_clears_the_failure()
    {
        SeedAccount("acct-1", "refresh-1");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Fail(413, "app_data_too_large", "too big");
        await _sync.TriggerNowAsync(null);

        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        var result = await _sync.TriggerNowAsync(null);

        Assert.True(result.Success);
    }

    [Fact]
    public async Task Nothing_uploads_until_the_user_triggers_a_backup()
    {
        SeedAccount("acct-1", "refresh-1");
        _appData.Put(_profiles.GetActiveEntry()!.Id, "com.test.app", "save", 0, J("1"));
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });

        // Edits, a profile switch, a background-style (non-manual) pass and a hosted-service stop are all upload-free.
        _appData.Put(_profiles.GetActiveEntry()!.Id, "com.test.app", "save", 1, J("2"));
        var other = _profiles.CreateProfile("Other").Id;
        _profiles.SwitchProfile(other);
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        await _sync.StopAsync(CancellationToken.None);

        Assert.Equal(0, _api.PutProfileCalls);

        await _sync.TriggerNowAsync(null);
        Assert.True(_api.PutProfileCalls > 0);
    }

    [Fact]
    public void The_sync_service_has_no_shutdown_flush_hook()
    {
        var methods = typeof(CloudProfileSyncService).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(methods, m => m.Name is "FlushPendingSyncBlocking" or "FlushAccountAsync" or "StopAsync");
    }

    [Fact]
    public async Task A_cloud_pull_applies_the_backed_up_app_data_to_the_local_profile()
    {
        SeedAccount("acct-1", "refresh-1");
        var id = _profiles.GetActiveEntry()!.Id;
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = id, Name = "Default", Revision = 3 },
        });
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = id,
            Name = "Default",
            Revision = 3,
            Payload = new ProfileExport { Name = "Default", Settings = new NexusSettings() },
            AppData = new() { ["com.test.app"] = new() { ["save"] = J("""{"fish":9}"""), ["BadKey"] = J("1") } },
        });
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[id] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!, _appData.ReadProfile(id)) });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);

        var restored = _appData.ReadProfile(id);
        Assert.Equal(new[] { "save" }, restored["com.test.app"].Keys);
        Assert.Equal(9, restored["com.test.app"]["save"].GetProperty("fish").GetInt32());
    }

    [Fact]
    public async Task HandleSwitch_applies_each_incoming_profiles_app_data_and_archives_the_outgoing_profiles_app_data()
    {
        SeedAccount("from-acct", "refresh-from");
        var outgoing = _profiles.GetActiveEntry()!.Id;
        _appData.Put(outgoing, "com.test.app", "save", 0, J("""{"mine":true}"""));
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "to-acct", RefreshToken = "refresh-to" }));
        var map = new Dictionary<string, string> { ["refresh-from"] = "from-acct", ["refresh-to"] = "to-acct" };
        _api.OnRefresh = rt => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-for-" + map[rt],
            RefreshToken = rt,
            Account = new CloudAccountDto { Id = map[rt], Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = "cloud-profile-1", Name = "Incoming", Revision = 5 },
        });
        _api.OnGetProfile = (_, _, profileId) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = profileId,
            Name = "Incoming",
            Revision = 5,
            Payload = new ProfileExport { Name = "Incoming", Settings = new NexusSettings() },
            AppData = new() { ["com.test.app"] = new() { ["save"] = J("""{"theirs":true}""") } },
        });
        // The wiring DI does for a library replace.
        _profiles.LibraryReplaced += () => _appData.ArchiveProfilesExcept(_profiles.GetManifest().Profiles.Select(p => p.Id).ToList());

        _store.Update(st => st.Auth!.ActiveCloudAccountId = "to-acct");
        _sync.AnnounceSwitch("from-acct", "to-acct");
        await _sync.HandleSwitchAsync("from-acct", "to-acct", CancellationToken.None);

        Assert.True(_appData.ReadProfile("cloud-profile-1")["com.test.app"]["save"].GetProperty("theirs").GetBoolean());
        Assert.Empty(_appData.ReadProfile(outgoing));
        Assert.Single(Directory.GetFiles(Path.Combine(_tempDir, "app-data", ".archive"), "save.json", SearchOption.AllDirectories));
        Assert.Equal(0, _api.PutProfileCalls);
    }

    [Fact]
    public async Task Any_api_4xx_with_a_code_fails_the_backup_with_that_code_and_status()
    {
        SeedAccount("acct-1", "refresh-1");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (_, _, _, _) => CloudApiResult<CloudPutProfileResult>.Fail(400, "invalid_app_data", "bad");

        var result = await _sync.TriggerNowAsync(null);

        Assert.False(result.Success);
        Assert.Equal("invalid_app_data", result.ErrorCode);
        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task A_cloud_pull_removes_local_apps_the_cloud_copy_does_not_have()
    {
        SeedAccount("acct-1", "refresh-1");
        var id = _profiles.GetActiveEntry()!.Id;
        _appData.Put(id, "com.local.app", "save", 0, J("1"));
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
        {
            new() { InstallId = OwnId, ProfileId = id, Name = "Default", Revision = 3 },
        });
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = id, Name = "Default", Revision = 3,
            Payload = new ProfileExport { Name = "Default", Settings = new NexusSettings() },
            AppData = new() { ["com.test.app"] = new() { ["save"] = J("1") } },
        });
        _store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[id] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!, _appData.ReadProfile(id)) });

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None, manual: true);

        Assert.Equal(new[] { "com.test.app" }, _appData.ReadProfile(id).Keys);
    }

    [Fact]
    public void The_hash_does_not_depend_on_app_or_key_order()
    {
        var export = _profiles.ExportProfileForSync(_profiles.GetActiveEntry()!.Id)!;
        var a = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> { ["com.a.app"] = new() { ["x"] = J("1"), ["y"] = J("2") }, ["com.b.app"] = new() { ["z"] = J("3") } };
        var b = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> { ["com.b.app"] = new() { ["z"] = J("3") }, ["com.a.app"] = new() { ["y"] = J("2"), ["x"] = J("1") } };

        Assert.Equal(CloudProfileSyncService.HashPayload(export, a), CloudProfileSyncService.HashPayload(export, b));
    }

    [Fact]
    public void The_size_cap_measures_compact_unescaped_utf8()
    {
        var docs = new Dictionary<string, System.Text.Json.JsonElement>();
        for (var k = 0; k < 4; k++)
        {
            docs[$"k{k}"] = J("\"" + new string('\u00e9', 40_000) + "\"");
        }
        var bundle = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> { ["com.test.app"] = docs };

        Assert.False(CloudProfileSyncService.AppDataTooLarge(bundle));
        Assert.InRange(CloudProfileSyncService.CanonicalAppDataJson(bundle).Length, 320_000, 330_000);
    }

    // ── a save moved aside keeps the cloud's last good copy ──────────────

    /// <summary>One machine's rows in the cloud: PUT replaces a profile's app data wholesale, as the api does.</summary>
    private sealed class CloudRows
    {
        public readonly Dictionary<string, (int Revision, ProfileExport Payload, Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> AppData)> Rows = new();
        public readonly List<(string ProfileId, CloudPutProfileRequest Body)> Puts = new();

        public void Wire(FakeCloudApiClient api, string ownId)
        {
            api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(Rows
                .Select(r => new CloudProfileSummaryDto { InstallId = ownId, ProfileId = r.Key, Name = r.Key, Revision = r.Value.Revision })
                .ToList());
            api.OnGetProfile = (_, _, id) => Rows.TryGetValue(id, out var row)
                ? CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto { ProfileId = id, Name = id, Revision = row.Revision, Payload = row.Payload, AppData = row.AppData })
                : CloudApiResult<CloudProfileDto>.Fail(404, "not_found", "Not Found");
            api.OnPutProfile = (_, _, id, body) =>
            {
                Puts.Add((id, body));
                var revision = (Rows.TryGetValue(id, out var row) ? row.Revision : 0) + 1;
                Rows[id] = (revision, body.Payload!, body.AppData!);
                return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = revision });
            };
        }
    }

    private void BreakSave(string profileId, string appId = "com.test.app", string key = "save") =>
        File.WriteAllText(Path.Combine(_tempDir, "app-data", "profiles", profileId, appId, key + ".json"), "{ broken");

    /// <summary>Two profiles backed up with two apps each; returns their ids, the active one first.</summary>
    private async Task<(string First, string Second)> BackedUpLibraryAsync(CloudRows cloud)
    {
        SeedAccount("acct-1", "refresh-1");
        var other = _profiles.CreateProfile("Second").Id;
        var first = _profiles.ActiveProfileId;
        var second = other == first ? _profiles.GetManifest().Profiles.First(p => p.Id != first).Id : other;
        foreach (var (id, n) in new[] { (first, 1), (second, 2) })
        {
            _appData.Put(id, "com.test.app", "save", 0, J($$"""{"fish":{{n}}}"""));
            _appData.Put(id, "com.other.app", "save", 0, J($$"""{"bird":{{n}}}"""));
        }
        cloud.Wire(_api, OwnId);
        await _sync.TriggerNowAsync(null);
        Assert.Equal(2, cloud.Rows.Count);
        cloud.Puts.Clear();
        return (first, second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_backup_after_a_save_was_moved_aside_keeps_the_clouds_last_good_copy_of_that_key(bool manual)
    {
        var cloud = new CloudRows();
        var (first, second) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);

        if (manual)
        {
            Assert.True((await _sync.TriggerNowAsync(null)).Success);
        }
        else
        {
            await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
            _clock.Advance(TimeSpan.FromMinutes(5));
            await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        }

        var (id, body) = Assert.Single(cloud.Puts);
        Assert.Equal(first, id);
        Assert.Equal(1, body.AppData!["com.test.app"]["save"].GetProperty("fish").GetInt32());
        Assert.Equal(1, body.AppData["com.other.app"]["save"].GetProperty("bird").GetInt32());
        Assert.Equal(2, cloud.Rows[second].AppData["com.test.app"]["save"].GetProperty("fish").GetInt32());
        Assert.False(_appData.ReadProfile(first).ContainsKey("com.test.app"));
    }

    [Fact]
    public async Task A_pull_after_that_backup_brings_back_the_last_good_save()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        await _sync.TriggerNowAsync(null);
        // Another write of the same row moves the cloud ahead, so the next pass pulls it.
        var row = cloud.Rows[first];
        cloud.Rows[first] = (row.Revision + 1, row.Payload, row.AppData);

        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        Assert.Equal(1, _appData.ReadProfile(first)["com.test.app"]["save"].GetProperty("fish").GetInt32());
        Assert.Empty(_appData.MovedAsideKeys(first));
    }

    [Fact]
    public async Task Using_the_cloud_copy_in_a_conflict_after_that_backup_brings_back_the_last_good_save()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        await _sync.TriggerNowAsync(null);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _store.FlushNow();
        var row = cloud.Rows[first];
        cloud.Rows[first] = (row.Revision + 1, row.Payload, row.AppData);
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);

        Assert.True((await _sync.ResolveConflictAsync(first, "cloud", CancellationToken.None)).Success);

        Assert.Equal(1, _appData.ReadProfile(first)["com.test.app"]["save"].GetProperty("fish").GetInt32());
    }

    [Fact]
    public async Task A_save_the_app_writes_again_is_backed_up_normally_and_replaces_the_cloud_copy()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        await _sync.TriggerNowAsync(null);
        _appData.Put(first, "com.test.app", "save", 0, J("""{"fish":5}"""));
        cloud.Puts.Clear();
        var gets = _api.GetProfileCalls;

        await _sync.TriggerNowAsync(null);

        Assert.Equal(5, Assert.Single(cloud.Puts).Body.AppData!["com.test.app"]["save"].GetProperty("fish").GetInt32());
        Assert.Equal(gets, _api.GetProfileCalls);
    }

    [Fact]
    public async Task A_save_the_app_deletes_after_it_was_moved_aside_leaves_the_cloud_too()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        await _sync.TriggerNowAsync(null);
        _appData.Delete(first, "com.test.app", "save");
        _appData.Put(first, "com.other.app", "save", 1, J("""{"bird":7}"""));
        cloud.Puts.Clear();

        await _sync.TriggerNowAsync(null);

        Assert.False(Assert.Single(cloud.Puts).Body.AppData!.ContainsKey("com.test.app"));
    }

    [Fact]
    public async Task A_backup_that_cannot_read_the_cloud_copy_of_a_moved_aside_save_waits()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.NetworkError("offline");

        var result = await _sync.TriggerNowAsync(null);

        Assert.False(result.Success);
        Assert.Empty(cloud.Puts);
        Assert.Equal(1, cloud.Rows[first].AppData["com.test.app"]["save"].GetProperty("fish").GetInt32());
    }

    [Fact]
    public async Task Keeping_this_pcs_copy_in_a_conflict_keeps_the_clouds_last_good_copy_of_a_moved_aside_save()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        _store.FlushNow();
        var row = cloud.Rows[first];
        cloud.Rows[first] = (row.Revision + 1, row.Payload, row.AppData);
        await _sync.RunSyncPassAsync("acct-1", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);
        BreakSave(first);
        _appData.ReadProfile(first);

        Assert.True((await _sync.ResolveConflictAsync(first, "local", CancellationToken.None)).Success);

        Assert.Equal(1, Assert.Single(cloud.Puts).Body.AppData!["com.test.app"]["save"].GetProperty("fish").GetInt32());
    }

    [Fact]
    public async Task Back_up_now_fails_when_the_cloud_copy_of_a_moved_aside_save_comes_back_as_a_server_error()
    {
        var cloud = new CloudRows();
        var (first, _) = await BackedUpLibraryAsync(cloud);
        BreakSave(first);
        _api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Fail(500, "internal", "boom");

        var result = await _sync.TriggerNowAsync(null);

        Assert.False(result.Success);
        Assert.Empty(cloud.Puts);
    }
}
