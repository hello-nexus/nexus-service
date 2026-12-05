using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

/// <summary>Runs only when NEXUS_E2E_API_BASE points at a throwaway local nexus-api whose database holds the two accounts named by NEXUS_E2E_ACCOUNT_A / _B (password in NEXUS_E2E_PASSWORD). Reported as skipped otherwise.</summary>
public sealed class LocalApiFactAttribute : FactAttribute
{
    public LocalApiFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NEXUS_E2E_API_BASE")))
            Skip = "Needs a local nexus-api (NEXUS_E2E_API_BASE).";
    }
}

/// <summary>NEX-740 against the real HTTP client and a real local nexus-api: B backs up, B logs out, A signs in on the same PC.</summary>
public sealed class LibraryOwnershipLocalApiTests : IDisposable
{
    private sealed class PlainHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "nexus-lib-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly CloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private readonly CloudProfileSyncService _sync;
    private readonly string _accountA = Environment.GetEnvironmentVariable("NEXUS_E2E_ACCOUNT_A") ?? "";
    private readonly string _accountB = Environment.GetEnvironmentVariable("NEXUS_E2E_ACCOUNT_B") ?? "";
    private readonly string _password = Environment.GetEnvironmentVariable("NEXUS_E2E_PASSWORD") ?? "";

    public LibraryOwnershipLocalApiTests()
    {
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _profiles = new ProfileManager(_store);
        _profiles.Initialize();
        _api = new CloudApiClient(new PlainHttpFactory(), Environment.GetEnvironmentVariable("NEXUS_E2E_API_BASE") ?? "http://localhost:3740", TimeSpan.FromSeconds(10));
        _accounts = new CloudAccountService(_api, _store);
        _sync = new CloudProfileSyncService(_api, _accounts, _profiles, _store, new StubCoolingProvider(_store),
            new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(_tempDir, "app-data"), () => _profiles.ActiveProfileId));
    }

    public void Dispose()
    {
        _sync.Dispose();
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<string> SignInAsync(string identifier)
    {
        var (result, id) = await _accounts.LoginAsync(identifier, _password, CancellationToken.None);
        Assert.True(result.Success, result.ErrorMessage);
        return id!;
    }

    private async Task<List<string>> CloudNamesAsync(string accountId)
    {
        var rows = await _accounts.WithAuthAsync(accountId, t => _api.ListProfilesAsync(t, CancellationToken.None), CancellationToken.None);
        Assert.True(rows.Success);
        return rows.Value!.Select(r => r.Name).ToList();
    }

    private async Task<(string BId, string AId, string Marker)> BacksUpThenLogsOutThenAsASignsInAsync()
    {
        await _sync.StartAsync(CancellationToken.None);
        var marker = "Richmond-" + Guid.NewGuid().ToString("N")[..6];
        var bId = await SignInAsync(_accountB);
        _profiles.CreateProfile(marker);
        Assert.True((await _sync.TriggerNowAsync(null)).Success);
        Assert.Contains(marker, await CloudNamesAsync(bId));

        await _accounts.LogoutAsync(bId, CancellationToken.None);
        var aId = await SignInAsync(_accountA);
        return (bId, aId, marker);
    }

    [LocalApiFact]
    public async Task Different_account_is_asked_and_declining_never_puts_the_previous_profiles_in_its_cloud()
    {
        var (_, aId, marker) = await BacksUpThenLogsOutThenAsASignsInAsync();

        Assert.Equal(aId, _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(_sync.GetStatus().Profiles);
        Assert.False((await _sync.TriggerNowAsync(null)).Success);
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));

        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: false, aId, CancellationToken.None)).Success);
        Assert.DoesNotContain(marker, _profiles.GetManifest().Profiles.Select(p => p.Name));
        Assert.True((await _sync.TriggerNowAsync(null)).Success);
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));
    }

    [LocalApiFact]
    public async Task Different_account_keeping_the_profiles_uploads_them_only_on_its_own_Back_up()
    {
        var (_, aId, marker) = await BacksUpThenLogsOutThenAsASignsInAsync();

        Assert.Equal(aId, _sync.GetStatus().LibraryDecisionAccountId);
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));

        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: true, aId, CancellationToken.None)).Success);
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));
        Assert.True((await _sync.TriggerNowAsync(null)).Success);
        Assert.Contains(marker, await CloudNamesAsync(aId));
    }

    [LocalApiFact]
    public async Task Switching_the_active_account_without_a_logout_asks_and_uploads_nothing_until_answered()
    {
        await _sync.StartAsync(CancellationToken.None);
        var marker = "Richmond-" + Guid.NewGuid().ToString("N")[..6];
        var bId = await SignInAsync(_accountB);
        _profiles.CreateProfile(marker);
        Assert.True((await _sync.TriggerNowAsync(null)).Success);

        var aId = await SignInAsync(_accountA);

        Assert.Equal(aId, _sync.GetStatus().LibraryDecisionAccountId);
        Assert.Empty(_sync.GetStatus().Profiles);
        Assert.False((await _sync.TriggerNowAsync(null)).Success);
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));
        Assert.Contains(marker, await CloudNamesAsync(bId));

        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: false, aId, CancellationToken.None)).Success);
        Assert.DoesNotContain(marker, _profiles.GetManifest().Profiles.Select(p => p.Name));
        Assert.DoesNotContain(marker, await CloudNamesAsync(aId));
    }

    [LocalApiFact]
    public async Task Keeping_the_library_carries_no_conflict_from_the_previous_account()
    {
        await _sync.StartAsync(CancellationToken.None);
        var bId = await SignInAsync(_accountB);
        var profileId = _profiles.GetActiveEntry()!.Id;
        Assert.True((await _sync.TriggerNowAsync(null)).Success);

        // Another writer moves B's cloud copy, then this machine edits it: a real conflict on B's side.
        var export = _profiles.ExportProfileForSync(profileId)!;
        var moved = await _accounts.WithAuthAsync(bId, t => _api.PutProfileAsync(t, _accounts.ResolveStableInstallId(), profileId,
            new CloudPutProfileRequest { Name = "Default", BaseRevision = 1, Payload = export }, CancellationToken.None), CancellationToken.None);
        Assert.True(moved.Success);
        _store.Update(s => s.Lighting.GlobalBrightness = 0.2f);
        await _sync.TriggerNowAsync(null);
        Assert.Single(_sync.GetStatus().Conflicts);

        await _accounts.LogoutAsync(bId, CancellationToken.None);
        var aId = await SignInAsync(_accountA);
        Assert.Empty(_sync.GetStatus().Conflicts);
        Assert.True((await _sync.ResolveLibraryDecisionAsync(keep: true, aId, CancellationToken.None)).Success);

        Assert.Empty(_sync.GetStatus().Conflicts);
        Assert.Equal("not_found", (await _sync.ResolveConflictAsync(profileId, "local", CancellationToken.None)).ErrorCode);
    }

    [LocalApiFact]
    public async Task Pending_then_logout_leaves_the_owners_saved_profile_and_the_new_accounts_cloud_unchanged()
    {
        var (bId, aId, marker) = await BacksUpThenLogsOutThenAsASignsInAsync();
        var file = Directory.GetFiles(_tempDir, $"profile-{_profiles.GetManifest().ActiveProfileId}.json", SearchOption.AllDirectories).Single();
        var savedBefore = File.ReadAllText(file);
        var brightnessBefore = _store.Load().Lighting.GlobalBrightness;
        var cloudBefore = await CloudNamesAsync(aId);

        _store.Update(s => s.Lighting.GlobalBrightness = 0.123f);
        _profiles.SaveActiveProfile();
        await _accounts.LogoutAsync(aId, CancellationToken.None);
        _profiles.SaveActiveProfile();

        Assert.Equal(savedBefore, File.ReadAllText(file));
        Assert.Equal(brightnessBefore, _store.Load().Lighting.GlobalBrightness);
        // The session is gone after the logout, so read both clouds with a fresh sign-in each.
        Assert.Equal(cloudBefore, await CloudNamesByFreshLoginAsync(_accountA));
        Assert.DoesNotContain(marker, await CloudNamesByFreshLoginAsync(_accountA));
        Assert.Contains(marker, await CloudNamesByFreshLoginAsync(_accountB));
    }

    private async Task<List<string>> CloudNamesByFreshLoginAsync(string identifier)
    {
        var login = await _api.LoginAsync(new CloudLoginRequest { Identifier = identifier, Password = _password, DeviceName = "probe", InstallId = "probe-" + Guid.NewGuid().ToString("N")[..8] }, CancellationToken.None);
        Assert.True(login.Success);
        var rows = await _api.ListProfilesAsync(login.Value!.AccessToken, CancellationToken.None);
        Assert.True(rows.Success);
        return rows.Value!.Select(r => r.Name).ToList();
    }
}
