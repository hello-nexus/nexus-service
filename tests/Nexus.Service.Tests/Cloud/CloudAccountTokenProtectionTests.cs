using Nexus.Service.Cloud;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Nexus.Service.Security;
using Nexus.Service.Tests.Security;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

/// <summary>How the account service stores its refresh tokens once a platform cipher is supplied (macOS).</summary>
public sealed class CloudAccountTokenProtectionTests
{
    private readonly FakeCloudApiClient _api = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly FakeMacKeyStore _keys = new();

    public CloudAccountTokenProtectionTests()
    {
        _api.OnRefresh = presented => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-for-" + presented,
            RefreshToken = presented + "+rotated",
            Account = new CloudAccountDto { Id = "acct-1", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
    }

    private CloudAccountService Service(bool seal = true) =>
        new(_api, _store, new ManualTimeProvider(DateTimeOffset.UtcNow), new MacKeychainTokenCipher(_keys, seal));

    private void StoreAccounts(params (string Id, string Token)[] accounts) => _store.Update(s =>
    {
        s.Auth ??= new AuthSettings();
        foreach (var (id, token) in accounts)
        {
            s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = id, RefreshToken = token });
        }
        s.Auth.ActiveCloudAccountId = accounts[0].Id;
    });

    private string Stored(string accountId) => _store.Load().Auth!.CloudAccounts.Single(a => a.AccountId == accountId).RefreshToken;

    private string Reveal(string accountId) => new MacKeychainTokenCipher(_keys, sealNewValues: false).Unprotect(Stored(accountId));

    [Fact]
    public async Task Plain_tokens_from_an_earlier_build_are_sealed_at_the_first_refresh_for_every_account()
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));
        var svc = Service();

        var access = await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("access-for-plain-1", access);
        Assert.StartsWith(MacKeychainTokenCipher.Prefix, Stored("acct-1"));
        Assert.StartsWith(MacKeychainTokenCipher.Prefix, Stored("acct-2"));
        Assert.Equal("plain-1+rotated", Reveal("acct-1"));
        Assert.Equal("plain-2", Reveal("acct-2"));
        Assert.DoesNotContain("plain-2", Stored("acct-2"));
        // The untouched account's sealed token is on disk before the rotation call, not left to the debounce.
        Assert.True(_store.FlushedRefreshTokens.Count >= 2);
        Assert.Equal("acct-1", svc.ActiveAccountId);
    }

    [Fact]
    public async Task A_fresh_login_is_stored_sealed_and_survives_a_restart()
    {
        _api.OnLogin = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-1",
            RefreshToken = "refresh-1",
            Account = new CloudAccountDto { Id = "acct-1", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        await Service().LoginAsync("x@example.com", "password1", CancellationToken.None);

        Assert.StartsWith(MacKeychainTokenCipher.Prefix, Stored("acct-1"));

        var access = await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("access-for-refresh-1", access);
        Assert.Equal("refresh-1+rotated", Reveal("acct-1"));
    }

    [Fact]
    public async Task A_keychain_that_cannot_be_used_leaves_the_tokens_plain_and_the_account_working()
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));
        _keys.RefuseCreate = true;
        var svc = Service();

        var access = await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("access-for-plain-1", access);
        Assert.Equal("plain-1+rotated", Stored("acct-1"));
        Assert.Equal("plain-2", Stored("acct-2"));
        Assert.Equal(2, svc.ListAccounts().Count);
    }

    [Fact]
    public async Task A_locked_keychain_reads_as_an_outage_keeps_the_account_and_works_again_once_it_opens()
    {
        StoreAccounts(("acct-1", "plain-1"));
        await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        var sealedToken = Stored("acct-1");
        _keys.Locked = true;
        var svc = Service();
        var loggedOut = new List<string>();
        svc.OnAccountLoggedOut += loggedOut.Add;

        var access = await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        var call = await svc.WithAuthAsync("acct-1", _ => Task.FromResult(CloudApiResult<CloudVoid>.Ok(CloudVoid.Instance)), CancellationToken.None);

        Assert.Null(access);
        Assert.True(call.Offline);
        Assert.Equal(1, _api.RefreshCalls);
        Assert.Equal(sealedToken, Stored("acct-1"));
        Assert.Equal("acct-1", svc.ActiveAccountId);
        Assert.Single(svc.ListAccounts());
        Assert.Empty(loggedOut);

        _keys.Locked = false;

        Assert.Equal("access-for-plain-1+rotated", await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_sealed_token_this_build_can_never_open_signs_that_account_out_cleanly(bool refused, bool keyDeleted)
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));
        await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        _keys.Refused = refused;
        if (keyDeleted)
        {
            _keys.Stored = null;
        }
        var svc = Service(seal: false);
        var loggedOut = new List<string>();
        svc.OnAccountLoggedOut += loggedOut.Add;

        var access = await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        var call = await svc.WithAuthAsync("acct-1", _ => Task.FromResult(CloudApiResult<CloudVoid>.Ok(CloudVoid.Instance)), CancellationToken.None);

        Assert.Null(access);
        Assert.Equal(1, _api.RefreshCalls);
        Assert.Equal(new[] { "acct-1" }, loggedOut);
        Assert.Null(svc.ActiveAccountId);
        Assert.Equal("acct-2", Assert.Single(svc.ListAccounts()).AccountId);
        // Signed out, not offline: the page offers the sign-in form.
        Assert.False(call.Offline);
        Assert.Equal(401, call.StatusCode);
        Assert.Equal("no_session", call.ErrorCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Sealing_writes_the_settings_only_when_a_token_changes(bool seal, bool expectWrite)
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));
        // The refresh itself fails, so any settings write seen is the sealing step's own.
        _api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.NetworkError("offline");
        var writes = 0;
        _store.OnChanged += () => writes++;

        await Service(seal).GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal(expectWrite ? 1 : 0, writes);
        Assert.Equal(expectWrite ? 1 : 0, _store.FlushedRefreshTokens.Count);
        Assert.Equal(seal, Stored("acct-1").StartsWith(MacKeychainTokenCipher.Prefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sealing_on_with_nothing_left_to_seal_writes_nothing()
    {
        StoreAccounts(("acct-1", "plain-1"));
        await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        _api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.NetworkError("offline");
        var writes = 0;
        _store.OnChanged += () => writes++;

        await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task With_sealing_off_a_sealed_token_is_still_read_and_the_rotated_one_is_stored_plain()
    {
        StoreAccounts(("acct-1", "plain-1"));
        await Service().GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        Assert.StartsWith(MacKeychainTokenCipher.Prefix, Stored("acct-1"));

        var access = await Service(seal: false).GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("access-for-plain-1+rotated", access);
        Assert.Equal("plain-1+rotated+rotated", Stored("acct-1"));
    }

    [Fact]
    public async Task With_sealing_off_plain_tokens_are_left_exactly_as_they_are()
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));

        await Service(seal: false).GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("plain-1+rotated", Stored("acct-1"));
        Assert.Equal("plain-2", Stored("acct-2"));
        Assert.Equal(0, _keys.Reads);
        Assert.Equal(0, _keys.Creates);
    }

    [Fact]
    public async Task Logging_out_presents_the_unsealed_token_to_the_cloud()
    {
        StoreAccounts(("acct-1", "plain-1"));
        var svc = Service();
        await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);
        string? presented = null;
        _api.OnLogout = token =>
        {
            presented = token;
            return CloudApiResult<CloudVoid>.Ok(CloudVoid.Instance);
        };

        await svc.LogoutAsync("acct-1", CancellationToken.None);

        Assert.Equal("plain-1+rotated", presented);
        Assert.Empty(svc.ListAccounts());
    }

    [Fact]
    public async Task Without_a_platform_cipher_nothing_about_storage_changes()
    {
        StoreAccounts(("acct-1", "plain-1"), ("acct-2", "plain-2"));
        var svc = new CloudAccountService(_api, _store, new ManualTimeProvider(DateTimeOffset.UtcNow));

        await svc.GetValidAccessTokenAsync("acct-1", CancellationToken.None);

        Assert.Equal("plain-1+rotated", SecretProtector.Unprotect(Stored("acct-1")));
        Assert.Equal("plain-2", Stored("acct-2"));
    }
}
