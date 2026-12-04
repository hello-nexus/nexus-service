using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

/// <summary>
/// NEX-740: the local profile library belongs to one account. Logging out of it and into
/// another on the same machine must never show its profiles under the newcomer, nor let a
/// Back up send them to the newcomer's cloud, until the newcomer answers keep-or-replace.
/// Drives the real account and sync services through their events (login, logout), not the
/// sync internals.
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
        await WaitForSwitchAsync();
    }

    private async Task WaitForSwitchAsync()
    {
        for (var i = 0; i < 200 && _sync.PendingSwitch.To is not null; i++)
        {
            await Task.Delay(25);
        }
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
    public async Task The_pending_question_survives_a_service_restart()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        _store.FlushNow();

        using var restarted = new CloudProfileSyncService(_api, _accounts, _profiles, _store, new StubCoolingProvider(_store),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId));

        Assert.Equal("acct-a", restarted.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(restarted.GetStatus().Profiles);
    }

    [Fact]
    public async Task Keeping_the_profiles_hands_the_library_to_the_new_account_and_Back_up_uploads_it()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        var result = await _sync.ResolveLibraryDecisionAsync(keep: true, CancellationToken.None);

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

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.DoesNotContain("Richmond", LocalNames());
        var archived = Assert.Single(Directory.GetDirectories(Path.Combine(_tempDir, "profiles-archive")));
        Assert.True(Directory.GetFiles(archived, "profile-*.json").Length >= 2);
        await _sync.TriggerNowAsync(null);
        Assert.DoesNotContain(_puts, p => p.Name == "Richmond");
    }

    [Fact]
    public async Task Declining_while_the_cloud_is_unreachable_keeps_the_question_open_and_the_library_untouched()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");
        _api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.NetworkError("down");

        var result = await _sync.ResolveLibraryDecisionAsync(keep: false, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Richmond", LocalNames());
        Assert.Equal("acct-a", _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(_puts);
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
    public async Task Switching_between_two_signed_in_accounts_still_archives_and_replaces_with_no_question()
    {
        await _sync.StartAsync(CancellationToken.None);
        await LoginAsync("acct-b");
        _profiles.CreateProfile("Richmond");

        await LoginAsync("acct-a");

        Assert.Null(_sync.GetStatus().LibraryDecisionAccountId);
        Assert.DoesNotContain("Richmond", LocalNames());
        Assert.Empty(_puts);
    }

    [Fact]
    public async Task Logging_out_of_the_account_that_has_a_pending_question_withdraws_it()
    {
        await SignInAsOwnerOfRichmondThenLogOutAsync();
        await LoginAsync("acct-a");

        await _accounts.LogoutAsync("acct-a", CancellationToken.None);

        Assert.Null(CloudLibraryOwnership.PendingAccount(_store));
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
