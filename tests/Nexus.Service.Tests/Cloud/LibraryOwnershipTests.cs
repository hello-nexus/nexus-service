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
    private readonly CloudProfileSyncService _sync;
    private readonly List<(string Token, string ProfileId, string Name)> _puts = new();
    private readonly Dictionary<string, List<CloudProfileSummaryDto>> _cloudByAccount = new();

    public LibraryOwnershipTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-lib-owner-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _profiles = new ProfileManager(_store);
        _profiles.Initialize();
        _api = new FakeCloudApiClient();
        var fans = new StubCoolingProvider(_store);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _accounts = new CloudAccountService(_api, _store, clock);
        var appData = new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId);
        _sync = new CloudProfileSyncService(_api, _accounts, _profiles, _store, fans, appData, clock);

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
        using var profiles2 = new ProfileManager(store2);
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
}
