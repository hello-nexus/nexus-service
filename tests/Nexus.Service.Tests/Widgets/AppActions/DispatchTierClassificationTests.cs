using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Relay;
using Nexus.Service.Routes;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>
/// The dispatch gate's tier rule against the real caller classification: a relayed phone through
/// <see cref="RelayHttpDispatcher"/>, a wired phone through <see cref="PhoneTunnelPorts.Reclassify"/> and the auth
/// middleware with a paired session, and the desktop token. A probe route runs the gate's own check
/// (<see cref="AppRoutes.RefusesPhone"/>) behind the real pipeline.
/// </summary>
public sealed class DispatchTierClassificationTests : IAsyncLifetime
{
    private const string SessionId = "sess-tier";
    private WebApplication _app = null!;
    private PanelPhonePairingService _pairing = null!;
    private TokenService _tokens = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.RemoteControlEnabled = true;
            s.Auth.RelayEnabled = true;
            s.Auth.PanelPhoneSessions = new List<PanelPhoneSessionToken>
            {
                new() { Id = SessionId, Hash = "hash-placeholder", Name = "iPhone", UserAgent = "iPhone", RemoteAddress = "192.168.1.50",
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ClaimedOverHttps = true },
            };
        });
        var hub = new MultiplexHub();
        _tokens = new TokenService(store);
        _pairing = new PanelPhonePairingService(store, hub) { PublicLinkHost = "" };
        var registry = new AppActionRegistry();
        registry.Register("probe.desktop", (_, _, _) => Task.FromResult<System.Text.Json.JsonElement?>(null));
        registry.Register("probe.phone", (_, _, _) => Task.FromResult<System.Text.Json.JsonElement?>(null), AppActionTier.Phone);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IConfigStore>(store);
        builder.Services.AddSingleton(hub);
        builder.Services.AddSingleton(_tokens);
        builder.Services.AddSingleton(_pairing);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<RelayHttpDispatcher>();
        _app = builder.Build();

        var dispatcher = _app.Services.GetRequiredService<RelayHttpDispatcher>();
        var ports = new int[1];
        _app.Use(async (ctx, next) =>
        {
            if (!dispatcher.IsReady) dispatcher.SetPipeline(c => next(c));
            // The wired phone's listener: Program.cs relabels these requests before auth, as here.
            new PhoneTunnelPorts(ports[0], null).Reclassify(ctx);
            await next(ctx);
        });
        _app.UseRouting();
        _app.UseNexusPathAuth();
        _app.MapPost("/panel/probe-gate/{action}", (string action, AppActionRegistry actions, HttpContext ctx) =>
            AppRoutes.RefusesPhone(actions, action, ctx) ? Results.StatusCode(403) : Results.Text("ran")).AllowPanel();
        await _app.StartAsync();

        var primeCtx = new DefaultHttpContext { RequestServices = _app.Services };
        primeCtx.Request.Method = "GET";
        primeCtx.Request.Path = RelayHttpDispatcher.PrimePath;
        primeCtx.Response.Body = System.IO.Stream.Null;
        await ((IApplicationBuilder)_app).Build()(primeCtx);

        _port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        // A listener the phone's port is reversed onto; any port other than this one is the desktop's.
        ports[0] = _port;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<int> Relay(string action)
    {
        var dispatcher = _app.Services.GetRequiredService<RelayHttpDispatcher>();
        var resp = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 1, Method = "POST", Path = "/panel/probe-gate/" + action }, SessionId, CancellationToken.None);
        return resp.Status;
    }

    [Fact]
    public async Task A_relayed_phone_is_refused_a_desktop_only_action_and_allowed_a_phone_one()
    {
        Assert.Equal(StatusCodes.Status403Forbidden, await Relay("probe.desktop"));
        Assert.Equal(StatusCodes.Status200OK, await Relay("probe.phone"));
    }

    [Fact]
    public async Task A_wired_phone_on_the_tunnel_port_with_a_session_is_refused_a_desktop_only_action()
    {
        _pairing.CreatePairQr();
        var pairToken = _pairing.GetOutstandingPairTokens()[0].Token;
        var claim = _pairing.ClaimCoreApproved(pairToken, "Wired Phone", "TestUA", PhoneTunnelPorts.PhoneRemote.ToString(), "wired-device", overRelay: false, claimedOverHttps: true);
        Assert.True(claim.Ok, claim.Error);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", claim.SessionToken);
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");

        var desktopOnly = await client.PostAsync("/panel/probe-gate/probe.desktop", null);
        var phoneAllowed = await client.PostAsync("/panel/probe-gate/probe.phone", null);

        Assert.Equal(HttpStatusCode.Forbidden, desktopOnly.StatusCode);
        Assert.Equal(HttpStatusCode.OK, phoneAllowed.StatusCode);
    }

    [Fact]
    public async Task The_desktop_token_over_loopback_is_not_a_phone_and_runs_a_desktop_only_action()
    {
        // The main listener, not the phone tunnel's: only the tunnel's port is relabeled.
        using var app = await StartDesktopHost();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{app.Port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Token);

        var res = await client.PostAsync("/panel/probe-gate/probe.desktop", null);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private sealed class Host : IDisposable
    {
        public int Port { get; init; }
        public Action Stop { get; init; } = () => { };
        public void Dispose() => Stop();
    }

    // The same pipeline with no tunnel listener configured, so loopback stays loopback.
    private async Task<Host> StartDesktopHost()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_app.Services.GetRequiredService<IConfigStore>());
        builder.Services.AddSingleton(_app.Services.GetRequiredService<MultiplexHub>());
        builder.Services.AddSingleton(_tokens);
        builder.Services.AddSingleton(_pairing);
        builder.Services.AddSingleton(_app.Services.GetRequiredService<AppActionRegistry>());
        var app = builder.Build();
        app.UseRouting();
        app.UseNexusPathAuth();
        app.MapPost("/panel/probe-gate/{action}", (string action, AppActionRegistry actions, HttpContext ctx) =>
            AppRoutes.RefusesPhone(actions, action, ctx) ? Results.StatusCode(403) : Results.Text("ran")).AllowPanel();
        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        return new Host { Port = port, Stop = () => app.DisposeAsync().AsTask().GetAwaiter().GetResult() };
    }
}
