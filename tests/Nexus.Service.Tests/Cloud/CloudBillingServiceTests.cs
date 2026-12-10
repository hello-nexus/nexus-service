using System.Net.Http;
using Nexus.Service.Cloud;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Cloud;

public sealed class CloudBillingServiceTests
{
    private const string EntitledMe =
        "{\"enabled\":true,\"access\":\"subscription\",\"features\":[\"wingman_cloud\"]," +
        "\"wingmanCloud\":{\"usedPercent\":42,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false},\"canSubscribe\":false}";

    private sealed record Fixture(CloudBillingService Billing, FakeCloudApiClient Api, InMemoryConfigStore Store, ManualTimeProvider Clock);

    private static Fixture Make(bool signedIn = true)
    {
        var api = new FakeCloudApiClient();
        var store = new InMemoryConfigStore();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var accounts = new CloudAccountService(api, store, clock);
        if (signedIn)
        {
            store.Update(s =>
            {
                s.Auth ??= new AuthSettings();
                s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-1", RefreshToken = "refresh-1" });
                s.Auth.ActiveCloudAccountId = "acct-1";
            });
            api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
            {
                AccessToken = "access-" + (api.RefreshCalls),
                RefreshToken = "refresh-next",
                Account = new CloudAccountDto { Id = "acct-1", Email = "x@example.com", Username = "x", EmailVerified = true },
            });
        }
        return new Fixture(new CloudBillingService(api, accounts, clock), api, store, clock);
    }

    private static CloudApiResult<CloudRawResponse> Raw(int status, string body, string contentType = "application/json") =>
        CloudApiResult<CloudRawResponse>.Ok(new CloudRawResponse { Body = body, ContentType = contentType }, status);

    [Theory]
    [InlineData("GET", CloudBillingService.Me)]
    [InlineData("GET", CloudBillingService.Invoices)]
    [InlineData("POST", CloudBillingService.Checkout)]
    [InlineData("POST", CloudBillingService.Cancel)]
    [InlineData("POST", CloudBillingService.Resume)]
    [InlineData("POST", CloudBillingService.Withdraw)]
    [InlineData("POST", CloudBillingService.PaymentMethod)]
    public async Task Forward_sends_the_same_method_path_and_body_as_the_active_account(string verb, string name)
    {
        var f = Make();
        HttpMethod? method = null;
        string? path = null;
        string? body = null;
        string? token = null;
        f.Api.OnSendRaw = (m, p, b, t) =>
        {
            (method, path, body, token) = (m, p, b, t);
            return Raw(200, "{\"url\":\"https://checkout.stripe.com/c/pay/cs_test_1\"}");
        };
        var sent = verb == "POST" ? "{\"planId\":\"pro\",\"surface\":\"app\",\"acceptedTermsVersion\":\"2026-12\"}" : null;

        var result = await f.Billing.ForwardAsync(new HttpMethod(verb), name, sent, CancellationToken.None);

        Assert.Equal(verb, method!.Method);
        Assert.Equal("/billing/" + name, path);
        Assert.Equal(sent, body);
        Assert.Equal("access-1", token);
        Assert.True(result.Success);
        Assert.Equal("{\"url\":\"https://checkout.stripe.com/c/pay/cs_test_1\"}", result.Value!.Body);
    }

    [Theory]
    [InlineData(400, "{\"code\":\"email_unverified\",\"message\":\"Verify your email first.\"}")]
    [InlineData(403, "{\"code\":\"billing_disabled\",\"message\":\"Billing is not available.\"}")]
    [InlineData(404, "{\"code\":\"plan_not_found\",\"message\":\"No such plan.\"}")]
    [InlineData(409, "{\"code\":\"already_subscribed\",\"message\":\"Already subscribed.\"}")]
    public async Task Forward_returns_a_cloud_error_with_its_status_and_body_untouched(int status, string errorBody)
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(status, errorBody);

        var result = await f.Billing.ForwardAsync(HttpMethod.Post, CloudBillingService.Checkout, "{}", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(errorBody, result.Value!.Body);
    }

    [Fact]
    public async Task Forward_config_goes_out_as_the_account_when_one_is_signed_in()
    {
        var f = Make();
        string? token = null;
        f.Api.OnSendRaw = (_, path, _, t) =>
        {
            token = t;
            Assert.Equal("/billing/config", path);
            return Raw(200, "{\"enabled\":true,\"termsVersion\":\"2026-12\",\"plans\":[{\"id\":\"pro\"}]}");
        };

        var result = await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Config, null, CancellationToken.None);

        Assert.Equal("access-1", token);
        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Forward_config_falls_back_to_the_public_answer_when_the_session_has_ended()
    {
        var f = Make();
        f.Api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Fail(401, "invalid_refresh_token", "revoked");
        var tokens = new List<string?>();
        f.Api.OnSendRaw = (_, _, _, t) =>
        {
            tokens.Add(t);
            return Raw(200, "{\"enabled\":false,\"plans\":[]}");
        };

        var result = await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Config, null, CancellationToken.None);

        Assert.Equal(new string?[] { null }, tokens);
        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Forward_config_goes_out_bare_when_nobody_is_signed_in()
    {
        var f = Make(signedIn: false);
        string? token = "unset";
        f.Api.OnSendRaw = (_, path, _, t) =>
        {
            token = t;
            Assert.Equal("/billing/config", path);
            return Raw(200, "{\"enabled\":true,\"termsVersion\":\"2026-12\",\"plans\":[]}");
        };

        var result = await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Config, null, CancellationToken.None);

        Assert.Null(token);
        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Forward_without_an_account_is_a_local_401_and_never_calls_the_cloud()
    {
        var f = Make(signedIn: false);

        var result = await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Me, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(401, result.StatusCode);
        Assert.Equal("no_session", result.ErrorCode);
        Assert.Equal(0, f.Api.SendRawCalls);
    }

    [Fact]
    public async Task Forward_refreshes_once_and_retries_on_a_401()
    {
        var f = Make();
        var tokens = new List<string?>();
        f.Api.OnSendRaw = (_, _, _, t) =>
        {
            tokens.Add(t);
            return tokens.Count == 1 ? Raw(401, "{\"code\":\"unauthorized\",\"message\":\"expired\"}") : Raw(200, EntitledMe);
        };

        var result = await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Me, null, CancellationToken.None);

        Assert.Equal(new[] { "access-1", "access-2" }, tokens);
        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task An_unofficial_build_reports_billing_offline()
    {
        var store = new InMemoryConfigStore();
        var offline = new OfflineCloudApiClient();
        var billing = new CloudBillingService(offline, new CloudAccountService(offline, store));

        var config = await billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Config, null, CancellationToken.None);

        Assert.False(config.Success);
        Assert.True(config.Offline);

        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-1", RefreshToken = "refresh-1" });
            s.Auth.ActiveCloudAccountId = "acct-1";
        });
        var me = await billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Me, null, CancellationToken.None);

        Assert.True(me.Offline);
        Assert.Equal(CloudBillingState.Offline, (await billing.GetSnapshotAsync(CancellationToken.None)).State);
        Assert.Equal("acct-1", store.Load().Auth!.ActiveCloudAccountId);
    }

    [Fact]
    public async Task Snapshot_is_read_once_and_reused_until_it_goes_stale()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, EntitledMe);

        var first = await f.Billing.GetSnapshotAsync(CancellationToken.None);
        var second = await f.Billing.GetSnapshotAsync(CancellationToken.None);

        Assert.Equal(CloudBillingState.Ok, first.State);
        Assert.Contains("wingman_cloud", first.Me!.Features);
        Assert.Equal(42, first.Me.WingmanCloud!.UsedPercent);
        Assert.Equal("2027-01-10T00:00:00Z", first.Me.WingmanCloud.ResetsAt);
        Assert.Same(first, second);
        Assert.Equal(1, f.Api.SendRawCalls);

        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Billing.GetSnapshotAsync(CancellationToken.None);

        Assert.Equal(2, f.Api.SendRawCalls);
    }

    [Theory]
    [InlineData(404, CloudBillingState.Unavailable)]
    [InlineData(403, CloudBillingState.Unavailable)]
    [InlineData(500, CloudBillingState.Offline)]
    [InlineData(503, CloudBillingState.Offline)]
    public async Task Snapshot_classifies_a_cloud_error(int status, CloudBillingState expected)
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(status, "{\"code\":\"x\",\"message\":\"y\"}");

        Assert.Equal(expected, (await f.Billing.GetSnapshotAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task Snapshot_is_offline_when_the_cloud_is_unreachable_and_signed_out_without_an_account()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => CloudApiResult<CloudRawResponse>.NetworkError("dns");
        Assert.Equal(CloudBillingState.Offline, (await f.Billing.GetSnapshotAsync(CancellationToken.None)).State);

        var signedOut = Make(signedIn: false);
        Assert.Equal(CloudBillingState.SignedOut, (await signedOut.Billing.GetSnapshotAsync(CancellationToken.None)).State);
        Assert.Equal(0, signedOut.Api.SendRawCalls);
    }

    [Fact]
    public async Task Snapshot_with_a_malformed_body_is_unavailable()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, "<html>gateway</html>", "text/html");

        Assert.Equal(CloudBillingState.Unavailable, (await f.Billing.GetSnapshotAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task The_billing_tab_reading_me_refreshes_the_kept_snapshot()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, "{\"features\":[],\"wingmanCloud\":null}");
        Assert.Empty((await f.Billing.GetSnapshotAsync(CancellationToken.None)).Me!.Features);

        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, EntitledMe);
        await f.Billing.ForwardAsync(HttpMethod.Get, CloudBillingService.Me, null, CancellationToken.None);

        Assert.Contains("wingman_cloud", (await f.Billing.GetSnapshotAsync(CancellationToken.None)).Me!.Features);
        Assert.Equal(2, f.Api.SendRawCalls);
    }

    [Fact]
    public async Task A_refused_change_leaves_the_kept_snapshot_alone()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, EntitledMe);
        await f.Billing.GetSnapshotAsync(CancellationToken.None);

        f.Api.OnSendRaw = (_, _, _, _) => Raw(409, "{\"code\":\"no_subscription\",\"message\":\"Nothing to cancel.\"}");
        await f.Billing.ForwardAsync(HttpMethod.Post, CloudBillingService.Cancel, null, CancellationToken.None);

        Assert.Equal(CloudBillingState.Ok, f.Billing.LastSnapshot!.State);
    }

    [Fact]
    public async Task A_reported_allowance_replaces_the_kept_one_for_that_account_only()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, EntitledMe);
        await f.Billing.GetSnapshotAsync(CancellationToken.None);

        f.Billing.ReportWingmanAllowance("someone-else", new CloudWingmanAllowance { UsedPercent = 99, Exhausted = true });
        Assert.Equal(42, f.Billing.LastSnapshot!.Me!.WingmanCloud!.UsedPercent);

        f.Billing.ReportWingmanAllowance("acct-1", new CloudWingmanAllowance { UsedPercent = 57, ResetsAt = "2027-01-10T00:00:00Z" });

        var me = (await f.Billing.GetSnapshotAsync(CancellationToken.None)).Me!;
        Assert.Equal(57, me.WingmanCloud!.UsedPercent);
        Assert.Contains("wingman_cloud", me.Features);
        Assert.Equal(1, f.Api.SendRawCalls);
    }

    [Fact]
    public async Task Invalidate_forces_the_next_read_to_ask_the_cloud()
    {
        var f = Make();
        f.Api.OnSendRaw = (_, _, _, _) => Raw(200, EntitledMe);
        await f.Billing.GetSnapshotAsync(CancellationToken.None);

        f.Billing.Invalidate();

        Assert.Null(f.Billing.LastSnapshot);
        await f.Billing.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(2, f.Api.SendRawCalls);
    }
}
