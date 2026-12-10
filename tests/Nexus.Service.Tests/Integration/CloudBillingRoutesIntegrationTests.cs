using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Cloud;

namespace Nexus.Service.Tests.Integration;

#if DEV_TOOLS || INTERNAL_ALPHA
public sealed class CloudBillingAppFactory : NexusAppFactory
{
    public FakeCloudApiClient Api { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICloudApiClient>();
            services.AddSingleton<ICloudApiClient>(Api);
        });
    }
}

public sealed class CloudBillingRoutesIntegrationTests : IClassFixture<CloudBillingAppFactory>
{
    private readonly CloudBillingAppFactory _factory;

    public CloudBillingRoutesIntegrationTests(CloudBillingAppFactory factory) => _factory = factory;

    private HttpClient DesktopClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    // The factory and its config store are shared by every test in the class.
    private void SignOut() =>
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.Clear();
            s.Auth.ActiveCloudAccountId = null;
        });

    private void SignIn()
    {
        SignOut();
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
        {
            s.Auth!.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-billing", RefreshToken = "refresh-billing" });
            s.Auth.ActiveCloudAccountId = "acct-billing";
        });
        _factory.Api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-billing",
            RefreshToken = "refresh-billing",
            Account = new CloudAccountDto { Id = "acct-billing", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
    }

    private static CloudApiResult<CloudRawResponse> Raw(int status, string body) =>
        CloudApiResult<CloudRawResponse>.Ok(new CloudRawResponse { Body = body, ContentType = "application/json" }, status);

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("GET", "/cloud/billing/config")]
    [InlineData("GET", "/cloud/billing/me")]
    [InlineData("GET", "/cloud/billing/invoices")]
    [InlineData("POST", "/cloud/billing/checkout")]
    [InlineData("POST", "/cloud/billing/cancel")]
    [InlineData("POST", "/cloud/billing/resume")]
    [InlineData("POST", "/cloud/billing/withdraw")]
    [InlineData("POST", "/cloud/billing/payment-method")]
    public async Task Every_billing_route_needs_the_desktop_token(string verb, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(verb), path);

        var res = await _factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Theory]
    [InlineData("/cloud/billing/config", "/billing/config", "{\"enabled\":true,\"termsVersion\":\"2026-12\",\"plans\":[{\"id\":\"pro\",\"name\":\"Nexus Pro\",\"priceCents\":999}]}")]
    [InlineData("/cloud/billing/me", "/billing/me", "{\"enabled\":true,\"access\":\"none\",\"features\":[],\"plan\":null,\"canSubscribe\":true}")]
    [InlineData("/cloud/billing/invoices", "/billing/invoices", "{\"invoices\":[{\"id\":\"in_1\",\"totalCents\":999,\"hostedUrl\":null}]}")]
    public async Task A_read_relays_the_cloud_body_byte_for_byte(string route, string upstream, string body)
    {
        SignIn();
        string? path = null;
        HttpMethod? method = null;
        _factory.Api.OnSendRaw = (m, p, _, _) =>
        {
            (method, path) = (m, p);
            return Raw(200, body);
        };

        var res = await DesktopClient().GetAsync(route);

        Assert.Equal(HttpMethod.Get, method);
        Assert.Equal(upstream, path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/json", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal(body, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/cloud/billing/checkout", "/billing/checkout", "{\"planId\":\"pro\",\"surface\":\"app\",\"acceptedTermsVersion\":\"2026-12\"}")]
    [InlineData("/cloud/billing/withdraw", "/billing/withdraw", "{\"confirm\":true}")]
    [InlineData("/cloud/billing/payment-method", "/billing/payment-method", "{\"surface\":\"app\"}")]
    public async Task A_write_forwards_the_request_body_unchanged_with_the_account_bearer(string route, string upstream, string sent)
    {
        SignIn();
        string? path = null;
        string? body = null;
        string? token = null;
        _factory.Api.OnSendRaw = (_, p, b, t) =>
        {
            (path, body, token) = (p, b, t);
            return Raw(200, "{\"url\":\"https://checkout.stripe.com/c/pay/cs_test_1\"}");
        };

        var res = await DesktopClient().PostAsync(route, Json(sent));

        Assert.Equal(upstream, path);
        Assert.Equal(sent, body);
        Assert.Equal("access-billing", token);
        Assert.Equal("{\"url\":\"https://checkout.stripe.com/c/pay/cs_test_1\"}", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/cloud/billing/cancel")]
    [InlineData("/cloud/billing/resume")]
    public async Task A_write_without_a_body_forwards_none(string route)
    {
        SignIn();
        string? body = "unset";
        _factory.Api.OnSendRaw = (_, _, b, _) =>
        {
            body = b;
            return Raw(200, "{\"enabled\":true,\"access\":\"subscription\",\"features\":[\"wingman_cloud\"]}");
        };

        var res = await DesktopClient().PostAsync(route, null);

        Assert.Null(body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Theory]
    [InlineData("/cloud/billing/checkout", 400, "{\"code\":\"email_unverified\",\"message\":\"Verify your email first.\"}")]
    [InlineData("/cloud/billing/checkout", 400, "{\"code\":\"terms_outdated\",\"message\":\"Accept the current terms.\"}")]
    [InlineData("/cloud/billing/checkout", 403, "{\"code\":\"billing_disabled\",\"message\":\"Billing is not available.\"}")]
    [InlineData("/cloud/billing/checkout", 404, "{\"code\":\"plan_not_found\",\"message\":\"No such plan.\"}")]
    [InlineData("/cloud/billing/checkout", 409, "{\"code\":\"already_subscribed\",\"message\":\"Already subscribed.\"}")]
    [InlineData("/cloud/billing/cancel", 409, "{\"code\":\"no_subscription\",\"message\":\"Nothing to cancel.\"}")]
    [InlineData("/cloud/billing/withdraw", 409, "{\"code\":\"withdrawal_not_available\",\"message\":\"The withdrawal period is over.\"}")]
    [InlineData("/cloud/billing/payment-method", 429, "{\"code\":\"rate_limited\",\"message\":\"Slow down.\"}")]
    public async Task A_cloud_error_keeps_its_status_and_code_body(string route, int status, string errorBody)
    {
        SignIn();
        _factory.Api.OnSendRaw = (_, _, _, _) => Raw(status, errorBody);

        var res = await DesktopClient().PostAsync(route, Json("{}"));

        Assert.Equal(status, (int)res.StatusCode);
        Assert.Equal(errorBody, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Signed_out_answers_forbidden_no_session_without_calling_the_cloud()
    {
        SignOut();
        var before = _factory.Api.SendRawCalls;

        var res = await DesktopClient().GetAsync("/cloud/billing/me");

        // Never the unauthorized status: the dashboard takes that as its own pairing token being refused.
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("{\"code\":\"no_session\",\"message\":\"Not logged in.\"}", await res.Content.ReadAsStringAsync());
        Assert.Equal(before, _factory.Api.SendRawCalls);
    }

    [Theory]
    [InlineData("GET", "/cloud/billing/me")]
    [InlineData("GET", "/cloud/billing/invoices")]
    [InlineData("POST", "/cloud/billing/checkout")]
    public async Task A_session_the_cloud_refuses_answers_forbidden_no_session_too(string verb, string path)
    {
        SignIn();
        _factory.Api.OnSendRaw = (_, _, _, _) => Raw(401, "{\"code\":\"unauthorized\",\"message\":\"Token expired.\"}");
        using var request = new HttpRequestMessage(new HttpMethod(verb), path);

        var res = await DesktopClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("{\"code\":\"no_session\",\"message\":\"Not logged in.\"}", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Config_is_asked_as_the_signed_in_account()
    {
        SignIn();
        string? token = null;
        _factory.Api.OnSendRaw = (_, _, _, t) =>
        {
            token = t;
            return Raw(200, "{\"enabled\":true,\"plans\":[{\"id\":\"pro\"}]}");
        };

        var res = await DesktopClient().GetAsync("/cloud/billing/config");

        Assert.Equal("access-billing", token);
        Assert.Equal("{\"enabled\":true,\"plans\":[{\"id\":\"pro\"}]}", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unreachable_cloud_answers_502_offline()
    {
        SignIn();
        _factory.Api.OnSendRaw = (_, _, _, _) => CloudApiResult<CloudRawResponse>.NetworkError("dns failure");

        var res = await DesktopClient().GetAsync("/cloud/billing/me");

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Equal("{\"code\":\"offline\",\"message\":\"Could not reach the Nexus cloud.\"}", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_oversized_body_is_refused_before_the_cloud_is_called()
    {
        SignIn();
        var before = _factory.Api.SendRawCalls;

        var res = await DesktopClient().PostAsync("/cloud/billing/checkout", Json("{\"pad\":\"" + new string('x', 20_000) + "\"}"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
        Assert.Contains("body_too_large", await res.Content.ReadAsStringAsync());
        Assert.Equal(before, _factory.Api.SendRawCalls);
    }
}
#else
/// <summary>Release contract: a build with neither DEV_TOOLS nor INTERNAL_ALPHA maps no billing route.</summary>
public sealed class CloudBillingRoutesIntegrationTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public CloudBillingRoutesIntegrationTests(NexusAppFactory factory) => _factory = factory;

    [Theory]
    [InlineData("GET", "/cloud/billing/config")]
    [InlineData("GET", "/cloud/billing/me")]
    [InlineData("GET", "/cloud/billing/invoices")]
    [InlineData("POST", "/cloud/billing/checkout")]
    [InlineData("POST", "/cloud/billing/cancel")]
    [InlineData("POST", "/cloud/billing/resume")]
    [InlineData("POST", "/cloud/billing/withdraw")]
    [InlineData("POST", "/cloud/billing/payment-method")]
    public async Task Billing_routes_are_absent_in_a_release_build(string verb, string path)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        using var request = new HttpRequestMessage(new HttpMethod(verb), path);

        var res = await client.SendAsync(request);

        // 405 for a POST, 404 for a GET; either means no handler owns the route.
        Assert.Contains(res.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Null(_factory.Services.GetService<CloudBillingService>());
    }
}
#endif
