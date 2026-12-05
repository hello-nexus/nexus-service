using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

/// <summary>
/// NEX-740: the local profile library belongs to one account. Whenever a different account is
/// active (sign-in after a logout, a switch between signed-in accounts, a restart) its profiles
/// must not be shown, and a Back up must not send them to that account's cloud, until that
/// account answers keep-or-replace. Drives the real account and sync services through their
/// events (login, logout, activate), not the sync internals.
/// </summary>
public sealed class LibraryOwnershipTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly FakeCloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private CloudProfileSyncService _sync;
    private readonly ManualTimeProvider _clock;
    private readonly List<(string Token, string ProfileId, string Name)> _puts = new();
    private readonly Dictionary<string, List<CloudProfileSummaryDto>> _cloudByAccount = new();

    public LibraryOwnershipTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-lib-owner-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        // No real flush tick: tests that exercise the autosave call FlushIfDirty themselves, so a timer cannot mask or cause what they assert.
        _profiles = new ProfileManager(_store, autosave: false);
        _profiles.Initialize();
        _api = new FakeCloudApiClient();
        _clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _accounts = new CloudAccountService(_api, _store, _clock);
        _sync = NewSync(null);

        _api.OnLogin = req => LoginResult(req.Identifier);
        _api.OnRefresh = rt => LoginResult(rt.Replace("refresh-", ""));
        _api.OnListProfiles = token => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(
            _cloudByAccount.TryGetValue(token, out var rows) ? rows : new List<CloudProfileSummaryDto>());
        _api.OnPutProfile = (token, _, profileId, body) =>
        {
            _puts.Add((token, profileId, body.Name));
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };
    }

    private CloudProfileSyncService NewSync(Action? beforeKeepCommit) =>
        new(_api, _accounts, _profiles, _store, new StubCoolingProvider(_store),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId), _clock, beforeKeepCommit: beforeKeepCommit);

    /// <summary>Swaps in a sync service whose keep runs <paramref name="beforeCommit"/> between its check and its commit, where an account change can race it.</summary>
    private void UseSyncWithKeepRace(Action beforeCommit)
    {
        _sync.Dispose();
        _sync = NewSync(beforeCommit);
    }

    public void Dispose()
    {
        _sync.Dispose();
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static CloudApiResult<CloudAuthSession> LoginResult(string accountId) =>
        CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-" + accountId,
            RefreshToken = "refresh-" + accountId,
            Account = new CloudAccountDto { Id = accountId, Email = accountId + "@example.com", Username = accountId, EmailVerified = true },
        });

    private async Task LoginAsync(string accountId)
    {
        var (result, _) = await _accounts.LoginAsync(accountId, "pw", CancellationToken.None);
        Assert.True(result.Success);
    }

    private List<string> LocalNames() => _profiles.GetManifest().Profiles.Select(p => p.Name).ToList();

    private async Task SignInAsOwnerOfRichmondThenLogOutAsync()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        await _accounts.LogoutAsync("acct-b", CancellationToken.None);
    }

    [Fact]
    public async Task A_different_account_signing_in_gets_a_pending_question_and_sees_none_of_the_previous_accounts_profiles()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();

        await LoginAsync("acct-a");

        var status = _sync.GetStatus();
        Assert.Equal("acct-a", status.LibraryDecisionAccountId);
        Assert.Empty(status.Profiles);
    }

    [Fact]
    public async Task Back_up_while_the_question_is_pending_uploads_nothing()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var result = await _sync.TriggerNowAsync(null);

        Assert.False(result.Success);
        Assert.Equal("library_decision_pending", result.ErrorCode);
        Assert.Empty(_puts);
    }

    [Fact]
    public async Task The_pending_question_survives_a_real_restart_of_the_store_and_the_service()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        _store.FlushNow();

        // A new process: fresh store reading the file the first one wrote, fresh managers.
        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        var accounts2 = new CloudAccountService(_api, store2);
        using var restarted = new CloudProfileSyncService(_api, accounts2, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        await restarted.StartAsync(CancellationToken.None);

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(store2));
        Assert.Equal("acct-a", restarted.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(restarted.GetStatus().Profiles);
        Assert.True(CloudLibraryOwnership.IsHidden(store2));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_install_with_an_active_account_and_no_owner_is_adopted_at_boot_and_then_asks_the_next_account()
    {
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-b", RefreshToken = "refresh-acct-b" });
            s.Auth.ActiveCloudAccountId = "acct-b";
        });
        Assert.Null(CloudLibraryOwnership.Owner(_store));

        // The service boots: a new instance over the existing settings.
        using var booted = new CloudProfileSyncService(_api, _accounts, _profiles, _store, new StubCoolingProvider(_store),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId));
        await booted.StartAsync(CancellationToken.None);

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        await _accounts.LogoutAsync("acct-b", CancellationToken.None);
        await LoginAsync("acct-a");
        Assert.Equal("acct-a", booted.GetStatus().LibraryDecisionAccountId);
    }

    [Fact]
    public async Task Keeping_the_profiles_hands_the_library_to_the_new_account_and_Back_up_uploads_it()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var result = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Contains(_sync.GetStatus().Profiles, p => p.Name == "Richmond");
        Assert.Empty(_puts);
        await _sync.TriggerNowAsync(null);
        Assert.Contains(_puts, p => p.Name == "Richmond" && p.Token == "access-acct-a");
    }

    [Fact]
    public async Task Declining_archives_the_previous_library_and_never_uploads_it()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.DoesNotContain("Richmond", LocalNames());
        var archived = Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
        Assert.True(Directory.GetFiles(archived, "profile-*.json").Length >= 2);
        await _sync.TriggerNowAsync(null);
        Assert.DoesNotContain(_puts, p => p.Name == "Richmond");
    }

    [Fact]
    public async Task A_failed_decline_leaves_the_question_open_the_library_untouched_and_a_retry_works()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.NetworkError("down");

        var failed = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.False(failed.Success);
        Assert.Contains("Richmond", LocalNames());
        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(_puts);

        _api.OnListProfiles = token => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        var retried = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.True(retried.Success);
        Assert.DoesNotContain("Richmond", LocalNames());
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
    }

    [Fact]
    public async Task An_answer_meant_for_another_account_is_refused()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var result = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-someone-else", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
    }

    [Fact]
    public async Task Switching_back_to_the_owner_during_a_decline_does_not_replace_the_library()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        await LoginAsync("acct-a");
        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
        _api.OnListProfiles = _ =>
        {
            Assert.True(_accounts.Activate("acct-b").Success);
            return CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        };

        await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.Contains("Richmond", LocalNames());
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "profiles-archive")));
    }

    [Fact]
    public async Task The_same_account_signing_back_in_keeps_its_library_without_a_question()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();

        await LoginAsync("acct-b");

        Assert.Contains("Richmond", LocalNames());
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Contains(_sync.GetStatus().Profiles, p => p.Name == "Richmond");
    }

    [Fact]
    public async Task A_machine_library_that_never_belonged_to_an_account_is_adopted_silently_by_the_first_sign_in()
    {
        await _sync.StartAsync(CancellationToken.None);
        _profiles.CreateProfile("Mine");

        await LoginAsync("acct-a");

        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Contains("Mine", LocalNames());
        await _sync.TriggerNowAsync(null);
        Assert.Contains(_puts, p => p.Name == "Mine" && p.Token == "access-acct-a");
    }

    [Fact]
    public async Task Switching_between_two_signed_in_accounts_asks_instead_of_archiving_silently()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");

        await LoginAsync("acct-a");

        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(_sync.GetStatus().Profiles);
        Assert.Contains("Richmond", LocalNames());
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "profiles-archive")));
        Assert.Empty(_puts);

        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None)).Success);
        Assert.DoesNotContain("Richmond", LocalNames());
        Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
    }

    [Fact]
    public async Task A_conflict_naming_the_owners_profile_is_not_reported_to_a_different_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        var id = _profiles.GetActiveEntry()!.Id;
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!);
        _store.Update(s => s.Auth!.CloudAccounts.First(a => a.AccountId == "acct-b").ProfileSync[id] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.2f);
        _cloudByAccount["access-acct-b"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = id, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
        };
        await _sync.RunSyncPassAsync("acct-b", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);

        await LoginAsync("acct-a");

        Assert.Empty(_sync.GetStatus().Conflicts);
        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
    }

    [Fact]
    public async Task Logging_out_of_the_account_that_has_a_pending_question_withdraws_it()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Contains("Richmond", LocalNames());
    }

    [Fact]
    public async Task Cloud_import_is_refused_while_the_question_is_pending()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        var library = new CloudProfileLibraryService(_api, _accounts, _profiles, _store,
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId));

        var result = await library.ImportAsync(new CloudImportRequest { InstallId = _accounts.ResolveStableInstallId(), ProfileId = "x" }, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("library_decision_pending", result.ErrorCode);
    }

    [Fact]
    public async Task Keeping_the_library_drops_the_previous_owners_conflicts_dirty_marks_and_sync_records()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        var id = _profiles.GetActiveEntry()!.Id;
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!);
        _store.Update(s => s.Auth!.CloudAccounts.First(a => a.AccountId == "acct-b").ProfileSync[id] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        _store.Update(s => s.Lighting.GlobalBrightness = 0.2f);
        _cloudByAccount["access-acct-b"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = id, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other-machine" },
        };
        await _sync.RunSyncPassAsync("acct-b", CancellationToken.None);
        Assert.Single(_sync.GetStatus().Conflicts);
        // The new account also holds a stale record for the same profile id from an earlier session.
        _store.Update(s => s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-a", RefreshToken = "refresh-acct-a", ProfileSync = { [id] = new CloudProfileSyncRecord { Revision = 9, LastSyncedHash = "stale" } } }));
        await LoginAsync("acct-a");

        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None)).Success);

        var status = _sync.GetStatus();
        Assert.Empty(status.Conflicts);
        Assert.Equal("", status.LastSyncAt);
        Assert.Equal("idle", status.State);
        Assert.Empty(_store.Load().Auth!.CloudAccounts.First(a => a.AccountId == "acct-a").ProfileSync);
        var resolved = await _sync.ResolveConflictAsync(id, "local", CancellationToken.None);
        Assert.Equal("not_found", resolved.ErrorCode);
        Assert.Empty(_puts);
    }

    [Fact]
    public async Task A_missing_account_id_is_refused_and_a_mismatched_one_conflicts()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var missing = await _sync.ResolveLibraryDecisionAsync(keep: true, "", CancellationToken.None);
        var mismatched = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-b", CancellationToken.None);

        Assert.Equal(400, missing.StatusCode);
        Assert.Equal(409, mismatched.StatusCode);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
    }

    [Fact]
    public async Task A_cancelled_request_token_does_not_abandon_the_replace_halfway()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        using var cts = new CancellationTokenSource();
        _api.OnListProfiles = _ =>
        {
            cts.Cancel();
            return CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        };

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", cts.Token);

        Assert.True(result.Success);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal("idle", _sync.GetStatus().State);
        Assert.DoesNotContain("Richmond", LocalNames());
    }

    [Fact]
    public async Task Everything_that_lists_profiles_is_told_on_sign_in_logout_and_decision()
    {
        await _sync.StartAsync(CancellationToken.None);
        var changes = 0;
        _sync.OnLibraryDecisionChanged += () => changes++;
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        Assert.Equal(1, changes);
        await _accounts.LogoutAsync("acct-b", CancellationToken.None);
        Assert.Equal(2, changes);
        await LoginAsync("acct-a");
        Assert.Equal(3, changes);

        await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.Equal(4, changes);
    }

    [Fact]
    public async Task The_tray_list_and_switch_follow_the_decision()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        var other = _profiles.GetManifest().Profiles.First(p => p.Name == "Richmond").Id;
        var before = _profiles.GetManifest().ActiveProfileId;
        Assert.NotEmpty(LibraryProfileView.Visible(_profiles, _store).Profiles);

        await LoginAsync("acct-a");

        Assert.Empty(LibraryProfileView.Visible(_profiles, _store).Profiles);
        Assert.False(LibraryProfileView.TrySwitch(_profiles, _store, other));
        Assert.Equal(before, _profiles.GetManifest().ActiveProfileId);

        await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.NotEmpty(LibraryProfileView.Visible(_profiles, _store).Profiles);
        Assert.True(LibraryProfileView.TrySwitch(_profiles, _store, other));
    }

    [Fact]
    public async Task Edits_made_while_the_question_is_open_are_not_written_into_the_owners_saved_profile_until_kept()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var activeId = _profiles.GetManifest().ActiveProfileId;
        var file = Directory.GetFiles(_tempDir, $"profile-{activeId}.json", SearchOption.AllDirectories).Single();
        await LoginAsync("acct-a");
        var before = File.ReadAllText(file);

        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _profiles.SaveActiveProfile();
        _profiles.FlushIfDirty();

        Assert.Equal(before, File.ReadAllText(file));

        await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);
        _profiles.SaveActiveProfile();

        Assert.Equal(0.123f, SavedBrightness(file));
    }

    private string ActiveProfileFile() =>
        Directory.GetFiles(_tempDir, $"profile-{_profiles.GetManifest().ActiveProfileId}.json", SearchOption.AllDirectories).Single();

    [Fact]
    public async Task Held_edits_are_discarded_when_the_pending_account_logs_out_and_install_settings_persist_meanwhile()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        await LoginAsync("acct-a");

        _store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.123f;
            s.Update.UpdateChannel = "beta";
        });
        _profiles.SaveActiveProfile();
        _store.FlushNow();

        Assert.Equal(before, File.ReadAllText(file));
        Assert.Contains("beta", File.ReadAllText(Path.Combine(_tempDir, "settings.json")));

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);
        _profiles.SaveActiveProfile();

        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal("beta", _store.Load().Update.UpdateChannel);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task Held_edits_are_discarded_when_the_owner_signs_back_in()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var before = File.ReadAllText(ActiveProfileFile());
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _profiles.SaveActiveProfile();

        Assert.True(_accounts.Activate("acct-b").Success);
        _profiles.SaveActiveProfile();

        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(before, File.ReadAllText(ActiveProfileFile()));
    }

    [Fact]
    public async Task Held_edits_are_discarded_when_another_account_takes_over()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);

        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);

        await LoginAsync("acct-c");
        _profiles.SaveActiveProfile();

        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task Held_edits_survive_a_keep()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);

        await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);
        _profiles.SaveActiveProfile();

        Assert.Equal(0.123f, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.123f, SavedBrightness(ActiveProfileFile()));
    }

    [Fact]
    public async Task Held_edits_are_discarded_when_the_pending_account_logs_out_after_a_restart()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var before = File.ReadAllText(ActiveProfileFile());
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _store.FlushNow();

        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        var accounts2 = new CloudAccountService(_api, store2);
        using var restarted = new CloudProfileSyncService(_api, accounts2, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        Assert.Equal("acct-a", restarted.GetStatus().LibraryDecisionAccountId);

        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.SaveActiveProfile();

        Assert.Equal(saved, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(before, File.ReadAllText(ActiveProfileFile()));
    }

    [Fact]
    public async Task An_autosave_between_the_logout_and_the_discard_does_not_write_held_edits_into_the_owners_file()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);

        // The account service has changed the store but the sync service has not heard yet.
        _store.Update(s => s.Auth!.ActiveCloudAccountId = null);
        _profiles.FlushIfDirty();

        Assert.Equal(before, File.ReadAllText(file));

        _sync.HandleActivation("acct-a");
        await _accounts.LogoutAsync("acct-a", CancellationToken.None);
        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task An_autosave_between_the_owner_signing_back_in_and_the_discard_does_not_write_held_edits()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);

        _store.Update(s => s.Auth!.ActiveCloudAccountId = "acct-b");
        _profiles.FlushIfDirty();

        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task The_owners_own_unflushed_edit_is_saved_when_another_account_signs_in_and_survives_the_trip_back()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);

        await LoginAsync("acct-a");
        Assert.Equal(0.5f, SavedBrightness(ActiveProfileFile()));
        Assert.True(_accounts.Activate("acct-b").Success);

        Assert.Equal(0.5f, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.5f, SavedBrightness(ActiveProfileFile()));
        Assert.False(_profiles.EditsHeld);
    }

    [Fact]
    public async Task Logging_out_with_no_held_edit_leaves_the_owners_state_as_it_was()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        await LoginAsync("acct-a");

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.False(_profiles.EditsHeld);
    }

    [Fact]
    public async Task The_owners_unflushed_edit_is_saved_by_the_hold_not_by_a_timer()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        var before = SavedBrightness(file);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        Assert.Equal(before, SavedBrightness(file));

        await LoginAsync("acct-a");

        Assert.Equal(0.5f, SavedBrightness(file));
    }

    [Fact]
    public async Task An_answer_that_races_a_switch_to_a_third_account_commits_nothing_and_leaves_the_hold_for_that_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        await LoginAsync("acct-c");
        Assert.True(_accounts.Activate("acct-a").Success);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        UseSyncWithKeepRace(() => Assert.True(_accounts.Activate("acct-c").Success));

        var result = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(409, result.StatusCode);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.True(_profiles.EditsHeld);
        Assert.NotEqual(0.123f, _store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task An_answer_that_races_the_account_signing_out_does_not_hand_the_library_to_a_signed_out_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        await LoginAsync("acct-a");
        UseSyncWithKeepRace(() => _accounts.LogoutAsync("acct-a", CancellationToken.None).GetAwaiter().GetResult());

        var result = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.Equal(409, result.StatusCode);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.False(_profiles.EditsHeld);
    }

    [Fact]
    public async Task A_decline_that_races_a_switch_to_a_third_account_leaves_that_account_with_a_fresh_hold()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        await LoginAsync("acct-a");
        // The pull for A's library lands while C becomes the active account.
        _api.OnListProfiles = _ =>
        {
            Assert.True(_accounts.Activate("acct-c").Success);
            return CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        };
        await LoginAsync("acct-c");
        Assert.True(_accounts.Activate("acct-a").Success);

        await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        // The replace was abandoned (A was no longer active); C is pending and held.
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.True(_profiles.EditsHeld);
    }

    private (JsonConfigStore Store, ProfileManager Profiles, CloudAccountService Accounts, CloudProfileSyncService Sync) Restart()
    {
        var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        var accounts2 = new CloudAccountService(_api, store2);
        var sync2 = new CloudProfileSyncService(_api, accounts2, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        return (store2, profiles2, accounts2, sync2);
    }

    [Fact]
    public async Task A_restart_while_pending_restores_the_snapshot_from_when_the_hold_began_and_never_writes_the_held_edits()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _store.FlushNow();

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        Assert.True(profiles2.EditsHeld);
        profiles2.FlushIfDirty();
        Assert.Equal(before, File.ReadAllText(file));

        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.FlushIfDirty();

        Assert.Equal(saved, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(_tempDir, "hold-snapshot-*.json"));
    }

    [Fact]
    public async Task A_restart_while_pending_with_neither_snapshot_nor_saved_profile_restores_defaults_and_never_keeps_the_held_edits()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        _store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.123f;
            s.DeviceCategorySeeded = false;
        });
        _store.FlushNow();
        File.Delete(file);
        foreach (var snapshot in Directory.GetFiles(_tempDir, "hold-snapshot-*.json"))
        {
            File.Delete(snapshot);
        }

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        Assert.True(profiles2.EditsHeld);

        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.FlushIfDirty();

        Assert.False(profiles2.EditsHeld);
        Assert.Equal(new NexusSettings().Lighting.GlobalBrightness, store2.Load().Lighting.GlobalBrightness);
        Assert.NotEqual(0.123f, SavedBrightness(file));
        // The seeds postponed by the hold ran on this path too.
        Assert.True(store2.Load().DeviceCategorySeeded);
    }

    [UnprivilegedUnixFact]
    public async Task A_failed_owner_flush_keeps_the_owners_edit_in_memory_through_a_switch_to_a_third_account_and_back()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        var dir = Path.GetDirectoryName(file)!;
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        var original = File.GetUnixFileMode(dir);
        try
        {
            // The owner's flush cannot write: the directory refuses new files.
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await LoginAsync("acct-a");
            Assert.True(_profiles.EditsHeld);
            Assert.NotEqual(0.5f, SavedBrightness(file));
            _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);

            await LoginAsync("acct-c");

            // A's held edit is gone, the owner's unsaved edit is not.
            Assert.Equal(0.5f, _store.Load().Lighting.GlobalBrightness);
            Assert.True(_profiles.EditsHeld);
        }
        finally
        {
            File.SetUnixFileMode(dir, original);
        }

        Assert.True(_accounts.Activate("acct-b").Success);
        _profiles.FlushIfDirty();

        Assert.False(_profiles.EditsHeld);
        Assert.Equal(0.5f, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.5f, SavedBrightness(file));
    }

    [Fact]
    public async Task The_owners_edit_survives_a_restart_while_pending_from_the_persisted_snapshot_even_if_the_saved_profile_is_gone()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);
        _store.FlushNow();
        Assert.NotEmpty(Directory.GetFiles(_tempDir, "hold-snapshot-*.json"));
        File.Delete(file);

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.FlushIfDirty();

        Assert.Equal(0.5f, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.5f, SavedBrightness(file));
    }

    [Fact]
    public async Task A_cooler_screen_changed_only_while_pending_is_discarded_and_never_reaches_the_owners_file()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        var savedMedia = _store.Load().Devices.Corsair.LcdSelectedMediaId;
        await LoginAsync("acct-a");
        _store.Update(s => s.Devices.Corsair.LcdSelectedMediaId = "held-media");
        _profiles.SaveActiveProfile();
        Assert.Equal(before, File.ReadAllText(file));

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);
        _profiles.SaveActiveProfile();

        Assert.Equal(savedMedia, _store.Load().Devices.Corsair.LcdSelectedMediaId);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task Switching_creating_or_deleting_a_profile_is_refused_while_held()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        var other = _profiles.GetManifest().Profiles.First(p => p.Name == "Richmond").Id;
        await LoginAsync("acct-a");

        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.SwitchProfile(other));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.CreateProfile("Nope"));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.DeleteProfile(other));
    }

    [Fact]
    public async Task A_restart_while_pending_keeps_boot_seeds_out_of_the_owners_files()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        _store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.123f;
            s.DeviceCategorySeeded = false;
        });
        _store.FlushNow();
        var before = File.ReadAllText(file);

        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();

        Assert.True(profiles2.EditsHeld);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.False(store2.Load().DeviceCategorySeeded);

        // The seeds that copy live state into other files run once the hold has ended and the owner's state is back.
        var accounts2 = new CloudAccountService(_api, store2);
        using var restarted = new CloudProfileSyncService(_api, accounts2, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        Assert.False(profiles2.EditsHeld);
        Assert.True(store2.Load().DeviceCategorySeeded);
    }

    [Fact]
    public async Task A_handler_that_throws_cannot_keep_the_others_from_hearing_of_the_discard_or_leave_the_logout_half_done()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        var heard = 0;
        _profiles.ActiveProfileChanged += _ => throw new InvalidOperationException("boom");
        _profiles.ActiveProfileChanged += _ => heard++;
        _profiles.OnProfileSwitched += () => throw new InvalidOperationException("boom");
        _profiles.OnProfileSwitched += () => heard++;

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Equal(2, heard);
        Assert.Equal((null, null), _sync.PendingSwitch);
        Assert.False(_profiles.EditsHeld);
    }

    /// <summary>B owns a library holding 0.31; A answers Replace and A's cloud holds 0.77; <paramref name="duringSwap"/> runs when the library has just been replaced. Returns the answer and the path of A's incoming profile file.</summary>
    private async Task<(CloudActionResult Result, string File)> ReplaceRacingAsync(Action duringSwap)
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.31f);
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-c");
        await LoginAsync("acct-a");
        var incoming = new NexusSettings();
        incoming.Lighting.GlobalBrightness = 0.77f;
        _cloudByAccount["access-acct-a"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = "cloud-profile-1", Name = "Incoming", Revision = 5 },
        };
        _api.OnGetProfile = (_, _, id) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = id,
            Name = "Incoming",
            Revision = 5,
            Payload = new ProfileExport { Name = "Incoming", Settings = incoming },
        });
        _profiles.LibraryReplaced += duringSwap;

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        _profiles.FlushIfDirty();
        return (result, Directory.GetFiles(_tempDir, "profile-cloud-profile-1.json", SearchOption.AllDirectories).Single());
    }

    [Fact]
    public async Task A_replace_whose_account_moves_on_during_the_swap_never_writes_the_previous_owners_settings_into_the_new_library()
    {
        var (result, file) = await ReplaceRacingAsync(() => _accounts.Activate("acct-c"));

        Assert.Equal(409, result.StatusCode);
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.True(_profiles.EditsHeld);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal(0.77f, SavedBrightness(file));
        Assert.Equal(0.77f, _store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task A_replace_whose_account_signs_out_during_the_swap_never_writes_the_previous_owners_settings_into_the_new_library()
    {
        var (result, file) = await ReplaceRacingAsync(() => _accounts.LogoutAsync("acct-a", CancellationToken.None).GetAwaiter().GetResult());

        Assert.Equal(409, result.StatusCode);
        Assert.False(_profiles.EditsHeld);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal(0.77f, SavedBrightness(file));
        Assert.Equal(0.77f, _store.Load().Lighting.GlobalBrightness);
    }

    /// <summary>The lighting brightness a saved profile file carries, parsed rather than matched as text.</summary>
    private static float SavedBrightness(string file)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        foreach (var top in doc.RootElement.EnumerateObject())
        {
            if (!top.Name.Equals("lighting", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var inner in top.Value.EnumerateObject())
            {
                if (inner.Name.Equals("globalBrightness", StringComparison.OrdinalIgnoreCase))
                {
                    return inner.Value.GetSingle();
                }
            }
        }
        throw new InvalidOperationException("no lighting brightness in " + file);
    }
}
