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
    private readonly FlushFailingStore _store;
    private readonly ProfileManager _profiles;
    private readonly FakeCloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private CloudProfileSyncService _sync;
    private readonly ManualTimeProvider _clock;
    private readonly Nexus.Service.Widgets.AppDataStore _appData;
    private readonly List<(string Token, string ProfileId, string Name)> _puts = new();
    private readonly Dictionary<string, List<CloudProfileSummaryDto>> _cloudByAccount = new();

    public LibraryOwnershipTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-lib-owner-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new FlushFailingStore(new JsonConfigStore(Path.Combine(_tempDir, "settings.json")));
        // No real flush tick: tests that exercise the autosave call FlushIfDirty themselves, so a timer cannot mask or cause what they assert.
        _profiles = new ProfileManager(_store, autosave: false);
        _profiles.Initialize();
        _appData = new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId);
        _api = new FakeCloudApiClient();
        _clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _accounts = new CloudAccountService(_api, _store, _clock);
        _sync = NewSync();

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

    private CloudProfileSyncService NewSync() =>
        new(_api, _accounts, _profiles, _store, new StubCoolingProvider(_store), _appData, _clock);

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
        Assert.False(LibraryProfileView.TrySwitch(_profiles, _store, other, "test"));
        Assert.Equal(before, _profiles.GetManifest().ActiveProfileId);

        await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);

        Assert.NotEmpty(LibraryProfileView.Visible(_profiles, _store).Profiles);
        Assert.True(LibraryProfileView.TrySwitch(_profiles, _store, other, "test"));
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
        Assert.Null(_profiles.HeldFor);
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
        Assert.Null(_profiles.HeldFor);
    }

    [Fact]
    public async Task A_held_cooling_edit_that_is_discarded_is_logged_as_cloud_sync()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _store.Update(s => s.Cooling.ActivePreset = "turbo");
        var lines = new List<string>();
        _ = new CoolingChangeLog(_store, lines.Add);
        lines.Clear();

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Equal(new[] { "[cooling] preset turbo -> off, cause: automation (cloud sync)" }, lines);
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
        // C becomes active after the answer for A was checked and before it commits.
        Assert.True(_accounts.Activate("acct-c").Success);

        Assert.Equal("library_restore_pending", _sync.TryCommitKeep("acct-a", "acct-b"));

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.NotNull(_profiles.HeldFor);
        Assert.NotEqual(0.123f, _store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task An_answer_that_races_the_account_signing_out_does_not_hand_the_library_to_a_signed_out_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        await LoginAsync("acct-a");
        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Equal("state_changed", _sync.TryCommitKeep("acct-a", "acct-b"));

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Null(_profiles.HeldFor);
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
        Assert.NotNull(_profiles.HeldFor);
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
    public async Task A_restart_while_pending_restores_the_owners_saved_profile_and_never_writes_the_held_edits()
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
        Assert.NotNull(profiles2.HeldFor);
        profiles2.FlushIfDirty();
        Assert.Equal(before, File.ReadAllText(file));

        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.FlushIfDirty();

        Assert.Equal(saved, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task A_restart_while_pending_with_no_saved_profile_restores_defaults_and_never_keeps_the_held_edits()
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

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        Assert.NotNull(profiles2.HeldFor);

        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        profiles2.FlushIfDirty();

        Assert.Null(profiles2.HeldFor);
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
            Assert.NotNull(_profiles.HeldFor);
            Assert.NotEqual(0.5f, SavedBrightness(file));
            _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);

            await LoginAsync("acct-c");

            Assert.NotNull(_profiles.HeldFor);
        }
        finally
        {
            File.SetUnixFileMode(dir, original);
        }

        Assert.True(_accounts.Activate("acct-b").Success);
        _profiles.FlushIfDirty();

        Assert.Null(_profiles.HeldFor);
        Assert.Equal(0.5f, _store.Load().Lighting.GlobalBrightness);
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

        Assert.NotNull(profiles2.HeldFor);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.False(store2.Load().DeviceCategorySeeded);

        // The seeds that copy live state into other files run once the hold has ended and the owner's state is back.
        var accounts2 = new CloudAccountService(_api, store2);
        using var restarted = new CloudProfileSyncService(_api, accounts2, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);
        Assert.Null(profiles2.HeldFor);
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
        Assert.Null(_profiles.HeldFor);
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
        Assert.Equal("library_replaced", result.ErrorCode);
        Assert.Equal("acct-c", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.NotNull(_profiles.HeldFor);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal(0.77f, SavedBrightness(file));
        Assert.Equal(0.77f, _store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task A_replace_whose_account_signs_out_during_the_swap_never_writes_the_previous_owners_settings_into_the_new_library()
    {
        var (result, file) = await ReplaceRacingAsync(() => _accounts.LogoutAsync("acct-a", CancellationToken.None).GetAwaiter().GetResult());

        Assert.Equal(409, result.StatusCode);
        Assert.Equal("library_replaced", result.ErrorCode);
        Assert.Null(_profiles.HeldFor);
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal(0.77f, SavedBrightness(file));
        Assert.Equal(0.77f, _store.Load().Lighting.GlobalBrightness);
    }

    private static void MakeUnwritable(string file)
    {
        File.Move(file, file + ".hidden");
        Directory.CreateDirectory(file);
    }

    private static void MakeWritable(string file)
    {
        Directory.Delete(file);
        File.Move(file + ".hidden", file);
    }

    [Fact]
    public async Task Every_library_mutator_and_export_is_refused_while_held()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        var id = _profiles.GetManifest().ActiveProfileId;
        await LoginAsync("acct-a");
        Assert.NotNull(_profiles.HeldFor);

        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.RenameProfile(id, "Renamed"));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ImportProfile("Imported", new NexusSettings()));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ImportProfileWithId(id, "Overwritten", new NexusSettings()));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ResetCategory(id, "lighting"));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ResetProfile(id));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.SetPrimary(id));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.SetCategoryShared("lighting", true));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ExportProfile(id));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ExportProfileForSync(id));
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.ExportProfileJson(id));
        Assert.Contains("Richmond", LocalNames());
    }

    [Fact]
    public async Task A_failed_pre_hold_flush_parks_the_owners_edit_and_a_decline_archives_it()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        MakeUnwritable(file);

        await LoginAsync("acct-a");

        _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);
        MakeWritable(file);
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.True(result.Success);
        var archived = Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
        Assert.Equal(0.5f, SavedBrightness(Path.Combine(archived, Path.GetFileName(file))));
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);
    }

    [Fact]
    public async Task A_parked_edit_survives_a_crash_after_the_marker_through_its_sidecar()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        MakeUnwritable(file);
        await LoginAsync("acct-a");
        Assert.Single(Directory.GetFiles(_tempDir, "profile-*.json.parked"));
        _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);
        _store.FlushNow();
        MakeWritable(file);

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Equal(0.5f, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.5f, SavedBrightness(file));
        Assert.Empty(Directory.GetFiles(_tempDir, "profile-*.json.parked"));
    }

    [Fact]
    public async Task A_crash_before_the_marker_saves_the_owners_unflushed_edit_into_its_file_at_boot_and_then_holds()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        // The account change reached settings.json; the process died before the hold began.
        _store.Update(s => s.Auth!.ActiveCloudAccountId = "acct-a");
        _store.FlushNow();
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);

        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();

        Assert.Equal("acct-a", profiles2.HeldFor);
        Assert.Equal("acct-a", store2.Load().Auth!.LibraryHeldFor);
        Assert.Equal(0.5f, SavedBrightness(file));
    }

    [Fact]
    public async Task A_crash_right_after_the_marker_holds_at_boot_and_never_trusts_the_live_edits()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        var before = File.ReadAllText(file);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _store.FlushNow();
        Assert.Equal("acct-a", _store.Load().Auth!.LibraryHeldFor);

        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        profiles2.FlushIfDirty();
        profiles2.SaveActiveProfile();

        Assert.Equal("acct-a", profiles2.HeldFor);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task Keeping_the_library_clears_the_marker_in_the_same_update_that_hands_over_the_owner()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None)).Success);
        _store.FlushNow();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.Null(profiles2.HeldFor);
        Assert.Null(store2.Load().Auth!.LibraryHeldFor);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(store2));
        Assert.Equal(0.123f, store2.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task A_back_up_that_an_account_switch_interrupts_exports_and_uploads_nothing_more()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Second");
        await LoginAsync("acct-a");
        Assert.True(_accounts.Activate("acct-b").Success);
        _api.OnPutProfile = (token, _, profileId, body) =>
        {
            _puts.Add((token, profileId, body.Name));
            Assert.True(_accounts.Activate("acct-a").Success);
            _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 1 });
        };

        await _sync.TriggerNowAsync(null);

        var put = Assert.Single(_puts);
        Assert.Equal("access-acct-b", put.Token);
    }

    [Fact]
    public async Task A_pull_that_an_account_switch_interrupts_writes_nothing_for_the_new_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        var id = _profiles.GetActiveEntry()!.Id;
        var file = ActiveProfileFile();
        _profiles.SaveActiveProfile();
        var before = File.ReadAllText(file);
        var baseHash = CloudProfileSyncService.HashPayload(_profiles.ExportProfileForSync(id)!);
        _store.Update(s => s.Auth!.CloudAccounts.First(a => a.AccountId == "acct-b").ProfileSync[id] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        await LoginAsync("acct-a");
        Assert.True(_accounts.Activate("acct-b").Success);
        _cloudByAccount["access-acct-b"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = id, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = _accounts.ResolveStableInstallId() },
        };
        var incoming = new NexusSettings();
        incoming.Lighting.GlobalBrightness = 0.77f;
        _api.OnGetProfile = (_, _, profileId) =>
        {
            Assert.True(_accounts.Activate("acct-a").Success);
            return CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                ProfileId = profileId,
                Name = "Default",
                Revision = 2,
                Payload = new ProfileExport { Name = "Default", Settings = incoming },
                AppData = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>
                {
                    ["com.test.app"] = new() { ["note"] = System.Text.Json.JsonDocument.Parse("\"b-secret\"").RootElement },
                },
            });
        };

        await _sync.RunSyncPassAsync("acct-b", CancellationToken.None);

        Assert.Equal(before, File.ReadAllText(file));
        Assert.NotEqual(0.77f, _store.Load().Lighting.GlobalBrightness);
        Assert.Empty(_appData.ReadProfile(id));
    }

    [Fact]
    public async Task App_data_changes_are_not_broadcast_while_the_library_is_held()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        var hub = new Nexus.Service.Sockets.MultiplexHub();
        var captured = new List<string>();
        hub.OnBroadcastForTest += (topic, _) => captured.Add(topic);
        using var sub = hub.AddTestSubscription(Nexus.Service.Sockets.AppDataTopics.TopicFor("com.test.app", "note"));
        var wired = Nexus.Service.Widgets.AppDataStoreWiring.Wire(_appData, _profiles, hub);
        var bundle = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>
        {
            ["com.test.app"] = new() { ["note"] = System.Text.Json.JsonDocument.Parse("\"x\"").RootElement },
        };

        wired.ReplaceProfile(_profiles.ActiveProfileId, bundle);
        Assert.NotEmpty(captured);
        captured.Clear();
        await LoginAsync("acct-a");
        wired.ReplaceProfile(_profiles.ActiveProfileId, bundle);

        Assert.Empty(captured);
    }

    [Fact]
    public async Task A_conflict_answer_that_waits_for_the_gate_is_refused_when_the_account_changed_meanwhile()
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
        var release = new TaskCompletionSource();
        var running = _sync.RunGuardedAsync(() => release.Task, CancellationToken.None);
        var answer = _sync.ResolveConflictAsync(id, "local", CancellationToken.None);

        await LoginAsync("acct-a");
        release.SetResult();
        await running;
        var result = await answer;

        Assert.Equal("library_decision_pending", result.ErrorCode);
        Assert.Empty(_puts);
    }

    [Fact]
    public async Task A_cloud_import_whose_fetch_outlasts_an_account_switch_imports_nothing()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        await LoginAsync("acct-a");
        Assert.True(_accounts.Activate("acct-b").Success);
        var library = new CloudProfileLibraryService(_api, _accounts, _profiles, _store, _appData);
        _api.OnGetProfile = (_, _, profileId) =>
        {
            Assert.True(_accounts.Activate("acct-a").Success);
            return CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                ProfileId = profileId,
                Name = "Fetched",
                Revision = 1,
                Payload = new ProfileExport { Name = "Fetched", Settings = new NexusSettings() },
            });
        };

        var result = await library.ImportAsync(new CloudImportRequest { InstallId = "other-machine", ProfileId = "p" }, CancellationToken.None);

        Assert.Equal("library_decision_pending", result.ErrorCode);
        Assert.DoesNotContain(LocalNames(), n => n.StartsWith("Fetched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_replace_that_the_owner_returning_interrupts_mid_fetch_disarms_the_switch_and_reports_the_change()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        await LoginAsync("acct-a");
        _cloudByAccount["access-acct-a"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = "cloud-profile-1", Name = "Incoming", Revision = 5 },
        };
        _api.OnGetProfile = (_, _, id) =>
        {
            Assert.True(_accounts.Activate("acct-b").Success);
            return CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                ProfileId = id,
                Name = "Incoming",
                Revision = 5,
                Payload = new ProfileExport { Name = "Incoming", Settings = new NexusSettings() },
            });
        };

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

        Assert.Equal("state_changed", result.ErrorCode);
        Assert.Equal((null, null), _sync.PendingSwitch);
        Assert.Equal("idle", _sync.GetStatus().State);
        Assert.Contains("Richmond", LocalNames());
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
    }

    [Fact]
    public async Task A_user_who_never_signed_in_or_has_one_account_saves_switches_imports_and_exports_as_before()
    {
        var created = _profiles.CreateProfile("One");
        _profiles.SwitchProfile(created.Id);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.4f);
        _profiles.SaveActiveProfile();
        Assert.Equal(0.4f, SavedBrightness(ActiveProfileFile()));
        Assert.NotNull(_profiles.ExportProfileForSync(created.Id));
        var imported = _profiles.ImportProfile("Two", new NexusSettings());
        _profiles.RenameProfile(imported.Id, "Three");
        Assert.Null(_profiles.HeldFor);

        await LoginAsync("acct-a");

        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        _profiles.SwitchProfile(imported.Id);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.6f);
        _profiles.SaveActiveProfile();
        Assert.Equal(0.6f, SavedBrightness(ActiveProfileFile()));
        Assert.NotNull(_profiles.ExportProfile(created.Id));
        _profiles.ImportProfile("Four", new NexusSettings());
        Assert.Null(_profiles.HeldFor);
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);
        Assert.Empty(Sidecars(_tempDir));
    }

    [Fact]
    public void A_restart_of_an_ownerless_install_starts_no_hold_and_writes_no_hold_state()
    {
        _profiles.SaveActiveProfile();
        _store.FlushNow();

        using var store2 = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        store2.FlushNow();

        Assert.Null(profiles2.HeldFor);
        Assert.Null(store2.Load().Auth?.LibraryHeldFor);
        Assert.DoesNotContain("libraryHeldFor", File.ReadAllText(Path.Combine(_tempDir, "settings.json")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Adopting_an_ownerless_library_is_one_compare_and_set_that_never_takes_a_foreign_one()
    {
        Assert.True(CloudLibraryOwnership.AdoptIfUnowned(_store, "acct-a"));
        Assert.False(CloudLibraryOwnership.AdoptIfUnowned(_store, "acct-b"));
        Assert.True(CloudLibraryOwnership.AdoptIfUnowned(_store, "acct-a"));

        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
    }

    private static string[] Sidecars(string dir) => Directory.GetFiles(dir, "profile-*.json.parked");

    [Fact]
    public async Task The_owners_file_locked_through_the_hold_and_a_restart_loses_no_owner_edit()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        MakeUnwritable(file);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);
        _store.FlushNow();

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        Assert.NotNull(profiles2.HeldFor);
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);

        // The restore ended the hold although the owner's file could not be written yet.
        Assert.Null(profiles2.HeldFor);
        Assert.Equal(0.5f, store2.Load().Lighting.GlobalBrightness);
        Assert.Null(store2.Load().Auth!.LibraryHeldFor);
        MakeWritable(file);
        profiles2.FlushIfDirty();
        Assert.Equal(0.5f, SavedBrightness(file));
        Assert.Empty(Sidecars(_tempDir));
    }

    [Fact]
    public async Task A_corrupt_owner_file_during_the_hold_is_restored_from_the_sidecar_and_spreads_no_defaults()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var saved = _store.Load().Lighting.GlobalBrightness;
        var file = ActiveProfileFile();
        var other = Directory.GetFiles(_tempDir, "profile-*.json").Single(f => f != file);
        var otherBefore = File.ReadAllText(other);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        File.WriteAllText(file, "{ not json");

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Null(_profiles.HeldFor);
        Assert.Equal(saved, _store.Load().Lighting.GlobalBrightness);
        Assert.Equal(saved, SavedBrightness(file));
        // The unreadable original is kept aside; the restored state replaces it.
        Assert.Single(Directory.GetFiles(_tempDir, Path.GetFileName(file) + ".corrupt-*"));
        Assert.Equal(otherBefore, File.ReadAllText(other));
        Assert.Empty(Sidecars(_tempDir));
    }

    [Fact]
    public async Task A_marker_with_no_usable_snapshot_falls_back_to_the_owners_file_and_quarantines_a_corrupt_one()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _store.FlushNow();
        foreach (var sidecar in Sidecars(_tempDir))
        {
            File.Delete(sidecar);
        }
        File.WriteAllText(file, "{ not json");

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Null(profiles2.HeldFor);
        Assert.Single(Directory.GetFiles(_tempDir, Path.GetFileName(file) + ".corrupt-*"));
        Assert.Equal(new NexusSettings().Lighting.GlobalBrightness, store2.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task A_marker_with_no_usable_snapshot_keeps_the_good_sections_of_a_partly_readable_owner_file()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        _store.FlushNow();
        foreach (var sidecar in Sidecars(_tempDir))
        {
            File.Delete(sidecar);
        }
        // One section has the wrong shape; the rest is a good profile.
        File.WriteAllText(file, "{\"lighting\":{\"globalBrightness\":0.31},\"cooling\":\"bad\"}");

        var (store2, profiles2, accounts2, sync2) = Restart();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        await accounts2.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Null(profiles2.HeldFor);
        profiles2.FlushIfDirty();
        // Read with its good sections, not replaced by defaults (the loader's own audit copy of the bad section is its business).
        Assert.Equal(0.31f, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.31f, SavedBrightness(file));
    }

    [Fact]
    public async Task A_well_formed_owner_file_whose_migration_or_second_read_fails_stays_in_place_and_the_hold_keeps_retrying()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        _store.FlushNow();
        foreach (var sidecar in Sidecars(_tempDir))
        {
            File.Delete(sidecar);
        }
        var before = File.ReadAllText(file);
        using var inner = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        using var store2 = new FlushFailingStore(inner);
        using var profiles2 = new ProfileManager(store2, autosave: false);
        profiles2.Initialize();
        var accounts2Holder = new Nexus.Service.Cloud.CloudAccountService(_api, store2);
        using var sync2 = new CloudProfileSyncService(_api, accounts2Holder, profiles2, store2, new StubCoolingProvider(store2),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => profiles2.ActiveProfileId));
        Assert.NotNull(profiles2.HeldFor);

        // The migration step of the owner's file read fails (a locked file, a migration that cannot run); the file itself is well formed.
        store2.ThrowOnLoadFrom = "ApplyProfileMigrations";
        await accounts2Holder.LogoutAsync("acct-a", CancellationToken.None);

        Assert.NotNull(profiles2.HeldFor);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.DoesNotContain(Directory.GetFiles(_tempDir), f => f.Contains(Path.GetFileName(file) + ".corrupt", StringComparison.Ordinal));

        store2.ThrowOnLoadFrom = null;
        sync2.ReconcileTick();
        Assert.Null(profiles2.HeldFor);
    }

    [Fact]
    public async Task A_second_unreadable_owner_file_never_replaces_the_copy_kept_of_the_first()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();

        await LoginAsync("acct-a");
        File.WriteAllText(file, "{ first bad");
        await _accounts.LogoutAsync("acct-a", CancellationToken.None);
        await LoginAsync("acct-a");
        File.WriteAllText(file, "{ second bad");
        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        var copies = Directory.GetFiles(_tempDir, Path.GetFileName(file) + ".corrupt-*").Select(File.ReadAllText).OrderBy(t => t).ToList();
        Assert.Equal(new[] { "{ first bad", "{ second bad" }, copies);
    }

    [Fact]
    public async Task A_restart_whose_marker_is_no_longer_the_pending_account_discards_from_the_sidecar()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.9f);
        // The sign-out reached settings.json; the process died before the discard.
        _store.Update(s => s.Auth!.ActiveCloudAccountId = null);
        _store.FlushNow();
        var file = ActiveProfileFile();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;
        profiles2.FlushIfDirty();

        Assert.Null(profiles2.HeldFor);
        Assert.Equal(0.5f, store2.Load().Lighting.GlobalBrightness);
        Assert.Equal(0.5f, SavedBrightness(file));
        Assert.Empty(Sidecars(_tempDir));
    }

    [Fact]
    public async Task The_sidecar_names_its_owner_and_profile_and_is_gone_after_a_keep_and_after_a_decline()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var sidecar = Assert.Single(Sidecars(_tempDir));
        var text = File.ReadAllText(sidecar);
        Assert.Contains("acct-b", text);
        Assert.Contains(_profiles.GetManifest().ActiveProfileId, text);
        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None)).Success);
        Assert.Empty(Sidecars(_tempDir));
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);

        await LoginAsync("acct-c");
        Assert.Single(Sidecars(_tempDir));
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>());
        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-c", CancellationToken.None)).Success);
        Assert.Empty(Sidecars(_tempDir));
        Assert.Null(_store.Load().Auth!.LibraryHeldFor);
    }

    [Fact]
    public async Task A_boot_migration_during_the_hold_does_not_touch_the_owners_file()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-a");
        var data = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(file), Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;
        data.Keeb ??= new KeebSettings();
        data.Keeb.FirmwareLighting = new KeebFirmwareLighting { Brightness = KeebBrightnessMigration.OldDefault };
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(data, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings));
        _store.Update(s => s.KeebBrightnessProfilesMigrated = false);
        _store.FlushNow();
        var before = File.ReadAllText(file);

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.NotNull(profiles2.HeldFor);
        Assert.Equal(before, File.ReadAllText(file));
    }

    /// <summary>A hold whose restore cannot finish: the marker is set, the snapshot file is gone and the owner's file is unreadable. Returns the restarted stack.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private async Task<(JsonConfigStore Store, ProfileManager Profiles, CloudAccountService Accounts, CloudProfileSyncService Sync, string File)> StuckHoldAsync()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.SaveActiveProfile();
        var file = ActiveProfileFile();
        await LoginAsync("acct-c");
        await LoginAsync("acct-a");
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _store.FlushNow();
        foreach (var sidecar in Sidecars(_tempDir))
        {
            File.Delete(sidecar);
        }
        File.SetUnixFileMode(file, UnixFileMode.None);
        var (store2, profiles2, accounts2, sync2) = Restart();
        return (store2, profiles2, accounts2, sync2, file);
    }

    [UnprivilegedUnixFact]
    public async Task A_stuck_restore_answers_a_distinct_code_and_the_tick_that_clears_it_refreshes_the_ui()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var (store2, profiles2, accounts2, sync2, file) = await StuckHoldAsync();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        try
        {
            await accounts2.LogoutAsync("acct-a", CancellationToken.None);
            var stuck = Assert.Throws<LibraryDecisionPendingException>(() => profiles2.CreateProfile("Nope"));
            Assert.Equal("library_restore_pending", stuck.Code);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        var changes = 0;
        sync2.OnLibraryDecisionChanged += () => changes++;

        sync2.ReconcileTick();

        Assert.Null(profiles2.HeldFor);
        Assert.Equal(1, changes);
        profiles2.CreateProfile("Fine");
    }

    [UnprivilegedUnixFact]
    public async Task A_keep_is_refused_while_the_hold_still_carries_another_accounts_edits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var (store2, profiles2, accounts2, sync2, file) = await StuckHoldAsync();
        using var _ = store2;
        using var __ = profiles2;
        using var ___ = sync2;
        try
        {
            Assert.True(accounts2.Activate("acct-c").Success);
            Assert.Equal("acct-a", profiles2.HeldFor);

            var result = await sync2.ResolveLibraryDecisionAsync(keep: true, "acct-c", CancellationToken.None);

            Assert.Equal("library_restore_pending", result.ErrorCode);
            Assert.Equal("acct-b", CloudLibraryOwnership.Owner(store2));
            Assert.Equal("acct-a", profiles2.HeldFor);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>B's library holds Richmond and A is pending, with one cloud profile for A that carries app data. Nothing is answered yet.</summary>
    private async Task ReplaceSetupAsync(bool withAppData = true)
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _cloudByAccount["access-acct-a"] = new List<CloudProfileSummaryDto>
        {
            new() { InstallId = _accounts.ResolveStableInstallId(), ProfileId = "cloud-profile-1", Name = "Incoming", Revision = 5 },
        };
        _api.OnGetProfile = (_, _, id) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
        {
            ProfileId = id,
            Name = "Incoming",
            Revision = 5,
            Payload = new ProfileExport { Name = "Incoming", Settings = new NexusSettings() },
            AppData = withAppData
                ? new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>
                {
                    ["com.test.app"] = new() { ["note"] = System.Text.Json.JsonDocument.Parse("\"x\"").RootElement },
                }
                : null,
        });
    }

    private void BlockAppData() => File.WriteAllText(Path.Combine(_tempDir, "app-data"), "not a directory");

    private void UnblockAppData() => File.Delete(Path.Combine(_tempDir, "app-data"));

    private Task<CloudActionResult> AnswerReplaceAsync() => _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);

    private async Task ReplaceThatFailsAfterTheSwapAsync()
    {
        await ReplaceSetupAsync();
        BlockAppData();
        await AnswerReplaceAsync();
    }

    [Fact]
    public async Task The_tray_sends_no_locked_profile_ids_or_owner_names_while_the_library_is_hidden()
    {
        var locked = () => new Dictionary<string, string> { ["p1"] = "std" };
        Assert.Equal("std", LibraryProfileView.LockedProfiles(_store, locked)["p1"]);

        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        Assert.Empty(LibraryProfileView.LockedProfiles(_store, locked));
    }

    private IEnumerable<string> ProfileFileNames() => Directory.GetFiles(_tempDir, "profile-*.json").Select(f => Path.GetFileName(f));

    [Fact]
    public async Task A_replace_whose_app_data_cannot_be_applied_stays_hidden_and_pushes_nothing_until_it_completes_with_its_app_data()
    {
        await ReplaceThatFailsAfterTheSwapAsync();

        // Owner and records moved together; the swap has not finished, so the library is hidden and refuses everything.
        Assert.Equal("error", _sync.GetStatus().State);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.Equal(ProfileManager.StagingDirName, _store.Load().Auth!.LibrarySwapPending);
        Assert.True(CloudLibraryOwnership.IsHidden(_store));
        Assert.Empty(LibraryProfileView.Visible(_profiles, _store).Profiles);
        Assert.Empty(_sync.GetStatus().Profiles);
        var refused = await _sync.TriggerNowAsync(null);
        Assert.Equal("library_restore_pending", refused.ErrorCode);
        await _sync.RunSyncPassAsync("acct-a", CancellationToken.None, manual: true);
        Assert.Empty(_puts);
        Assert.Single(_store.Load().Auth!.CloudAccounts.First(a => a.AccountId == "acct-a").ProfileSync);
        var archived = Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
        Assert.True(Directory.GetFiles(archived, "profile-*.json").Length >= 2);

        UnblockAppData();
        _profiles.FlushIfDirty();

        Assert.Null(_store.Load().Auth!.LibrarySwapPending);
        Assert.False(CloudLibraryOwnership.IsHidden(_store));
        Assert.True(_appData.ReadProfile("cloud-profile-1").ContainsKey("com.test.app"));
        var appDataPushed = new List<bool>();
        _api.OnPutProfile = (token, _, profileId, body) =>
        {
            _puts.Add((token, profileId, body.Name));
            appDataPushed.Add(body.AppData?.ContainsKey("com.test.app") == true);
            return CloudApiResult<CloudPutProfileResult>.Ok(new CloudPutProfileResult { Revision = 6 });
        };
        await _sync.TriggerNowAsync(null);
        Assert.DoesNotContain(false, appDataPushed);
        Assert.DoesNotContain(_puts, p => p.Name == "Richmond");
    }

    [Fact]
    public async Task A_crash_with_staged_app_data_pending_finishes_it_after_boot_and_never_exposes_the_library_before()
    {
        await ReplaceThatFailsAfterTheSwapAsync();
        _store.FlushNow();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        // The files are the new account's, but the swap is unfinished, so nothing is visible or pushable.
        Assert.True(CloudLibraryOwnership.IsHidden(store2));
        Assert.Contains("Incoming", profiles2.GetManifest().Profiles.Select(p => p.Name));
        UnblockAppData();
        profiles2.FlushIfDirty();
        Assert.False(CloudLibraryOwnership.IsHidden(store2));
        Assert.NotNull(Directory.GetFiles(Path.Combine(_tempDir, "app-data"), "*", SearchOption.AllDirectories).FirstOrDefault());
    }

    [Fact]
    public async Task A_swap_that_throws_midway_keeps_the_library_hidden_writes_no_live_settings_and_pushes_nothing_until_it_finishes()
    {
        await ReplaceSetupAsync(withAppData: false);
        var oldActive = _profiles.GetManifest().ActiveProfileId;
        // A directory where the incoming profile file belongs makes the file swap throw after the old files are deleted.
        Directory.CreateDirectory(Path.Combine(_tempDir, "profile-cloud-profile-1.json"));
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);

        await AnswerReplaceAsync();

        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
        Assert.True(CloudLibraryOwnership.IsHidden(_store));
        Assert.Empty(LibraryProfileView.Visible(_profiles, _store).Profiles);
        Assert.Throws<LibraryDecisionPendingException>(() => _profiles.CreateProfile("Nope"));
        // The old owner's live settings reach no profile file.
        _profiles.SaveActiveProfile();
        _profiles.FlushIfDirty();
        Assert.DoesNotContain($"profile-{oldActive}.json", ProfileFileNames());
        var refused = await _sync.TriggerNowAsync(null);
        Assert.Equal("library_restore_pending", refused.ErrorCode);
        await _sync.RunSyncPassAsync("acct-a", CancellationToken.None, manual: true);
        Assert.Empty(_puts);

        Directory.Delete(Path.Combine(_tempDir, "profile-cloud-profile-1.json"));
        _profiles.FlushIfDirty();

        Assert.False(CloudLibraryOwnership.IsHidden(_store));
        Assert.Equal(new[] { "Incoming" }, LocalNames().ToArray());
        await _sync.TriggerNowAsync(null);
        Assert.DoesNotContain(_puts, p => p.Name == "Richmond" || p.ProfileId == oldActive);
    }

    [Fact]
    public async Task A_boot_redo_that_fails_leaves_the_library_hidden_instead_of_running_on_the_old_live_settings()
    {
        await ReplaceSetupAsync(withAppData: false);
        var oldActive = _profiles.GetManifest().ActiveProfileId;
        Directory.CreateDirectory(Path.Combine(_tempDir, "profile-cloud-profile-1.json"));
        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        await AnswerReplaceAsync();
        _store.FlushNow();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.True(CloudLibraryOwnership.IsHidden(store2));
        Assert.Throws<LibraryDecisionPendingException>(() => profiles2.CreateProfile("Nope"));
        profiles2.FlushIfDirty();
        Assert.DoesNotContain($"profile-{oldActive}.json", ProfileFileNames());

        Directory.Delete(Path.Combine(_tempDir, "profile-cloud-profile-1.json"));
        profiles2.FlushIfDirty();

        Assert.False(CloudLibraryOwnership.IsHidden(store2));
        Assert.Equal(new[] { "Incoming" }, profiles2.GetManifest().Profiles.Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task A_hand_over_that_cannot_be_made_durable_swaps_nothing_and_a_crash_keeps_the_old_pairing()
    {
        await ReplaceSetupAsync(withAppData: false);
        _store.FailDurableFlush = true;

        await AnswerReplaceAsync();

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Null(_store.Load().Auth!.LibrarySwapPending);
        Assert.Contains("Richmond", LocalNames());
        Assert.DoesNotContain("Incoming", LocalNames());
        _store.FailDurableFlush = false;
        _store.FlushNow();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(store2));
        Assert.Contains("Richmond", profiles2.GetManifest().Profiles.Select(p => p.Name));
        Assert.DoesNotContain("Incoming", profiles2.GetManifest().Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task The_owner_change_is_made_durable_and_undone_under_the_managers_lock_so_the_flush_tick_cannot_finish_it_in_between()
    {
        await ReplaceSetupAsync(withAppData: false);
        _store.FailDurableFlush = true;
        var lockHeld = new List<bool>();
        _store.DuringDurableFlush = () => lockHeld.Add(_profiles.LockHeldByCurrentThread);

        await AnswerReplaceAsync();
        _store.DuringDurableFlush = null;

        Assert.Equal(new[] { true }, lockHeld);
        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(_store));
        Assert.Null(_store.Load().Auth!.LibrarySwapPending);
        Assert.Contains("Richmond", LocalNames());
        Assert.DoesNotContain("profile-cloud-profile-1.json", ProfileFileNames());
    }

    [Fact]
    public async Task A_retry_that_finds_the_intent_undone_swaps_nothing()
    {
        await StageIncomingAsync();

        // The marker was set when the retry looked and is gone by the time it holds the lock.
        _profiles.ApplyStagedLibrary(onlyWithMarker: true);

        Assert.True(_profiles.TryCompleteStagedSwap());
        Assert.Contains("Richmond", LocalNames());
        Assert.DoesNotContain("Incoming", LocalNames());
        Assert.DoesNotContain("profile-cloud-profile-1.json", ProfileFileNames());
    }

    [Fact]
    public async Task A_tick_that_clears_the_marker_in_memory_with_a_failed_flush_does_not_let_the_swap_delete_the_staging()
    {
        await StageIncomingAsync();
        CommitSwapIntent();
        _store.FailDurableFlush = true;

        Assert.True(_profiles.TryCompleteStagedSwap());
        // What the hand-over's own swap does next.
        _profiles.ApplyStagedLibrary();

        Assert.True(Directory.Exists(Path.Combine(_tempDir, ProfileManager.StagingDirName)));
        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.False(CloudLibraryOwnership.IsHidden(store2));
        Assert.Equal(new[] { "Incoming" }, profiles2.GetManifest().Profiles.Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task A_stuck_swap_refuses_every_new_answer_and_leaves_its_staging_and_marker_alone()
    {
        await ReplaceThatFailsAfterTheSwapAsync();
        var staging = Path.Combine(_tempDir, ProfileManager.StagingDirName);
        var stagedBefore = Directory.GetFiles(staging).Select(Path.GetFileName).OrderBy(n => n).ToList();

        var keep = await _sync.ResolveLibraryDecisionAsync(keep: true, "acct-a", CancellationToken.None);
        var replace = await _sync.ResolveLibraryDecisionAsync(keep: false, "acct-a", CancellationToken.None);
        _sync.AnnounceSwitch("acct-a", "acct-c");
        var switched = await _sync.HandleSwitchAsync("acct-a", "acct-c", CancellationToken.None);

        Assert.Equal("library_restore_pending", keep.ErrorCode);
        Assert.Equal("library_restore_pending", replace.ErrorCode);
        Assert.Equal("library_restore_pending", _sync.TryCommitKeep("acct-a", "acct-a"));
        Assert.Equal(CloudProfileSyncService.SwitchOutcome.NotDone, switched);
        Assert.Equal(stagedBefore, Directory.GetFiles(staging).Select(Path.GetFileName).OrderBy(n => n).ToList());
        Assert.Equal(ProfileManager.StagingDirName, _store.Load().Auth!.LibrarySwapPending);
        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(_store));
    }

    [Fact]
    public async Task A_cleared_marker_that_cannot_be_made_durable_keeps_the_staging_so_a_crash_finishes_the_swap_instead_of_hiding_it_forever()
    {
        await StageIncomingAsync();
        CommitSwapIntent();
        _store.FailDurableFlush = true;

        _profiles.ApplyStagedLibrary();

        Assert.True(Directory.Exists(Path.Combine(_tempDir, ProfileManager.StagingDirName)));
        // The process dies before the debounced write: the disk still says swap pending.
        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.False(CloudLibraryOwnership.IsHidden(store2));
        Assert.Null(store2.Load().Auth!.LibrarySwapPending);
        Assert.Equal(new[] { "Incoming" }, profiles2.GetManifest().Profiles.Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task A_pending_swap_marker_with_no_staging_keeps_the_library_hidden()
    {
        await StageIncomingAsync();
        CommitSwapIntent();
        Directory.Delete(Path.Combine(_tempDir, ProfileManager.StagingDirName), recursive: true);

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.True(CloudLibraryOwnership.IsHidden(store2));
        Assert.NotNull(store2.Load().Auth!.LibrarySwapPending);
        Assert.Throws<LibraryDecisionPendingException>(() => profiles2.CreateProfile("Nope"));
    }

    /// <summary>B's library holds Richmond, A is pending, and A's incoming library is archived-over and staged; returns after the staging step only.</summary>
    private async Task StageIncomingAsync()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");
        _profiles.SaveActiveProfile();
        await LoginAsync("acct-a");
        _profiles.ArchiveLibrary();
        _profiles.StageLibrary(new List<(string, string, NexusSettings)> { ("cloud-profile-1", "Incoming", new NexusSettings()) });
    }

    private void CommitSwapIntent()
    {
        _store.Update(s =>
        {
            s.Auth!.LibraryOwnerAccountId = "acct-a";
            s.Auth.LibraryHeldFor = null;
            s.Auth.LibrarySwapPending = ProfileManager.StagingDirName;
        });
        _store.FlushNow();
    }

    [Fact]
    public async Task A_crash_after_staging_and_before_the_intent_boots_with_the_old_owner_and_its_own_files()
    {
        await StageIncomingAsync();
        _store.FlushNow();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.Equal("acct-b", CloudLibraryOwnership.Owner(store2));
        Assert.Contains("Richmond", profiles2.GetManifest().Profiles.Select(p => p.Name));
        Assert.DoesNotContain("Incoming", profiles2.GetManifest().Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task A_crash_after_the_intent_and_before_the_swap_finishes_the_swap_at_boot_for_the_new_owner()
    {
        await StageIncomingAsync();
        CommitSwapIntent();

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(store2));
        Assert.Null(profiles2.HeldFor);
        Assert.Null(store2.Load().Auth!.LibrarySwapPending);
        var names = profiles2.GetManifest().Profiles.Select(p => p.Name).ToList();
        Assert.Contains("Incoming", names);
        Assert.DoesNotContain("Richmond", names);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, ProfileManager.StagingDirName)));
        var archived = Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
        Assert.True(Directory.GetFiles(archived, "profile-*.json").Length >= 2);
    }

    [Fact]
    public async Task A_crash_in_the_middle_of_the_swap_is_redone_at_boot()
    {
        await StageIncomingAsync();
        CommitSwapIntent();
        // The old files were already deleted; the staged ones were not copied in yet.
        foreach (var file in Directory.GetFiles(_tempDir, "profile-*.json"))
        {
            File.Delete(file);
        }

        var (store2, profiles2, _, sync2) = Restart();
        using var ___ = store2;
        using var ____ = profiles2;
        using var _____ = sync2;

        Assert.Equal("acct-a", CloudLibraryOwnership.Owner(store2));
        Assert.Equal(new[] { "Incoming" }, profiles2.GetManifest().Profiles.Select(p => p.Name).ToArray());
        Assert.NotEmpty(Directory.GetFiles(_tempDir, "profile-cloud-profile-1.json"));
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

/// <summary>Delegates to a real store; <see cref="FailDurableFlush"/> makes the flush that reports durability say it failed.</summary>
internal sealed class FlushFailingStore(JsonConfigStore inner) : IConfigStore, IDisposable
{
    public bool FailDurableFlush { get; set; }

    /// <summary>Runs inside the durable flush, before it reports, so a test can act at exactly that moment.</summary>
    public Action? DuringDurableFlush { get; set; }
    /// <summary>When set, a Load made from inside a method whose name contains this text throws, so a test can fail one step deterministically.</summary>
    public string? ThrowOnLoadFrom { get; set; }

    public NexusSettings Load()
    {
        if (ThrowOnLoadFrom is { } from && new System.Diagnostics.StackTrace().ToString().Contains(from, StringComparison.Ordinal))
        {
            throw new IOException("injected failure while reading the owner's profile");
        }
        return inner.Load();
    }
    public void Update(Action<NexusSettings> mutator) => inner.Update(mutator);
    public bool TryUpdate(Func<NexusSettings, bool> mutator) => inner.TryUpdate(mutator);
    public void Read(Action<NexusSettings> reader) => inner.Read(reader);
    public void FlushNow() => inner.FlushNow();
    public bool TryFlushNow()
    {
        DuringDurableFlush?.Invoke();
        return !FailDurableFlush && inner.TryFlushNow();
    }
    public string SettingsPath => inner.SettingsPath;
    public void Reload() => inner.Reload();
    public event Action? OnChanged
    {
        add => inner.OnChanged += value;
        remove => inner.OnChanged -= value;
    }

    public event Action<NexusSettings>? OnMutated { add => inner.OnMutated += value; remove => inner.OnMutated -= value; }
    public void Dispose() => inner.Dispose();
}
