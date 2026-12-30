using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Security;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests;

public class SandboxIsolationDefenseTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("empty", true)]
    [InlineData("document", true)]
    [InlineData("DOCUMENT", true)]
    [InlineData("json", false)]
    [InlineData("script", false)]
    [InlineData("worker", false)]
    [InlineData("sharedworker", false)]
    [InlineData("serviceworker", false)]
    [InlineData("style", false)]
    [InlineData("image", false)]
    [InlineData("video", false)]
    public void PairFetchDest_AllowsOnlyAbsentEmptyOrDocument(string? dest, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/pair";
        if (dest is not null)
            ctx.Request.Headers["Sec-Fetch-Dest"] = dest;

        Assert.Equal(expected, AuthRequestPolicy.IsAllowedPairFetchDest(ctx));
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("empty", false, true)]
    [InlineData("document", false, true)]
    [InlineData("json", false, false)]
    [InlineData("script", false, false)]
    [InlineData("worker", false, false)]
    [InlineData("style", false, false)]
    [InlineData("image", false, false)]
    [InlineData("image", true, true)]
    [InlineData("video", true, true)]
    [InlineData("audio", true, true)]
    [InlineData("json", true, false)]
    [InlineData("script", true, false)]
    [InlineData("worker", true, false)]
    [InlineData("style", true, false)]
    public void QueryTokenFetchDest_BlocksModuleImportsAndRestrictsMediaToAllowQueryToken(
        string? dest,
        bool allowQueryToken,
        bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = allowQueryToken ? "/apps-api/installed/com.x.y/asset/a.png" : "/panel/phone/pair-qr";
        ctx.Request.QueryString = new QueryString("?token=tok123");
        if (dest is not null)
            ctx.Request.Headers["Sec-Fetch-Dest"] = dest;
        if (allowQueryToken)
        {
            ctx.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(AllowQueryTokenAccess.Instance),
                "test"));
        }

        Assert.Equal(expected, AuthRequestPolicy.IsAllowedQueryTokenFetchDest(ctx));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void QueryTokenFetchDest_AllowsWebsocketDestOnlyOnAnUpgrade(bool isUpgrade, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/ws";
        ctx.Request.QueryString = new QueryString("?token=tok123");
        ctx.Request.Headers["Sec-Fetch-Dest"] = "websocket";
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new StubWebSocketFeature(isUpgrade));

        Assert.Equal(expected, AuthRequestPolicy.IsAllowedQueryTokenFetchDest(ctx));
    }

    private sealed class StubWebSocketFeature(bool isUpgrade) : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => isUpgrade;
        public Task<System.Net.WebSockets.WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new NotSupportedException();
    }

    [Fact]
    public async Task WebKitUpgradeWithQueryToken_ReachesTheSocket_AndAPlainGetWithThatDestIsRefused()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var store = new InMemoryConfigStore();
        var tokens = new TokenService(store);
        var hub = new MultiplexHub();
        var pairing = new PanelPhonePairingService(store, hub);
        builder.Services.AddSingleton<IConfigStore>(store);
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton(hub);
        builder.Services.AddSingleton(pairing);

        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next();
        });
        app.UseWebSockets();
        app.UseRouting();
        app.UseNexusPathAuth();
        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
        });

        await app.StartAsync();
        var server = app.GetTestServer();
        var wsUri = new Uri($"ws://localhost:9400/ws?token={Uri.EscapeDataString(tokens.Token)}");

        var wsClient = server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers["Sec-Fetch-Dest"] = "websocket";
        using (var socket = await wsClient.ConnectAsync(wsUri, CancellationToken.None))
        {
            Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket.State);
        }

        using var client = app.GetTestClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:9400/ws?token={Uri.EscapeDataString(tokens.Token)}");
        req.Headers.Add("Sec-Fetch-Dest", "websocket");
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public void ExtractRequestToken_RejectsQueryTokenOnJsonRoutesAndMutations()
    {
        var jsonGet = new DefaultHttpContext();
        jsonGet.Request.Method = "GET";
        jsonGet.Request.Path = "/panel/phone/pair-qr";
        jsonGet.Request.QueryString = new QueryString("?token=secret");
        Assert.Null(AuthRequestPolicy.ExtractRequestToken(jsonGet));

        var postWithMetadata = new DefaultHttpContext();
        postWithMetadata.Request.Method = "POST";
        postWithMetadata.Request.Path = "/apps-api/installed/com.x.y/asset/a.png";
        postWithMetadata.Request.QueryString = new QueryString("?token=secret");
        postWithMetadata.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(AllowQueryTokenAccess.Instance),
            "post"));
        Assert.Null(AuthRequestPolicy.ExtractRequestToken(postWithMetadata));

        var bearerGet = new DefaultHttpContext();
        bearerGet.Request.Method = "GET";
        bearerGet.Request.Path = "/panel/phone/pair-qr";
        bearerGet.Request.Headers.Authorization = "Bearer secret";
        Assert.Equal("secret", AuthRequestPolicy.ExtractRequestToken(bearerGet));
    }

    [Fact]
    public void ExtractRequestToken_AllowsQueryTokenOnAnnotatedMediaGetAndWebSocketPaths()
    {
        var mediaGet = new DefaultHttpContext();
        mediaGet.Request.Method = "GET";
        mediaGet.Request.Path = "/apps-api/installed/com.x.y/asset/a.png";
        mediaGet.Request.QueryString = new QueryString("?token=secret");
        mediaGet.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(AllowQueryTokenAccess.Instance),
            "media"));
        Assert.Equal("secret", AuthRequestPolicy.ExtractRequestToken(mediaGet));

        var wsGet = new DefaultHttpContext();
        wsGet.Request.Method = "GET";
        wsGet.Request.Path = "/ws";
        wsGet.Request.QueryString = new QueryString("?token=secret");
        Assert.Equal("secret", AuthRequestPolicy.ExtractRequestToken(wsGet));

        var lightingWs = new DefaultHttpContext();
        lightingWs.Request.Method = "GET";
        lightingWs.Request.Path = "/lighting/output";
        lightingWs.Request.QueryString = new QueryString("?token=secret");
        Assert.Equal("secret", AuthRequestPolicy.ExtractRequestToken(lightingWs));
    }

    [Fact]
    public void ServiceTokenRequests_RejectsQueryTokenEvenWithValidLoopbackToken()
    {
        var store = new InMemoryConfigStore();
        var tokens = new TokenService(store);
        var validToken = tokens.Token;

        var queryCtx = new DefaultHttpContext();
        queryCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        queryCtx.Request.Host = new HostString("localhost", 9400);
        queryCtx.Request.Method = "GET";
        queryCtx.Request.Path = "/panel/phone/sessions";
        queryCtx.Request.QueryString = new QueryString($"?token={Uri.EscapeDataString(validToken)}");
        Assert.False(ServiceTokenRequests.HasServiceToken(queryCtx, tokens));

        var bearerCtx = new DefaultHttpContext();
        bearerCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        bearerCtx.Request.Host = new HostString("localhost", 9400);
        bearerCtx.Request.Method = "GET";
        bearerCtx.Request.Path = "/panel/phone/sessions";
        bearerCtx.Request.Headers.Authorization = $"Bearer {validToken}";
        Assert.True(ServiceTokenRequests.HasServiceToken(bearerCtx, tokens));
    }

    [Fact]
    public async Task PathAuthAndSecurityHeaders_EnforceH6DefensesEndToEnd()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var store = new InMemoryConfigStore();
        var tokens = new TokenService(store);
        var hub = new MultiplexHub();
        var pairing = new PanelPhonePairingService(store, hub);
        builder.Services.AddSingleton<IConfigStore>(store);
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton(hub);
        builder.Services.AddSingleton(pairing);

        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next();
        });
        app.UseNexusSecurityHeaders();
        app.UseRouting();
        app.UseNexusPathAuth();

        app.MapGet("/pair", (HttpContext ctx) =>
        {
            if (!AuthRequestPolicy.IsAllowedPairFetchDest(ctx))
                return Results.Json(new { error = true }, statusCode: 403);
            return Results.Ok(new { token = tokens.Token });
        }).AllowPublic();
        app.MapGet("/panel/phone/pair-qr", () => Results.Ok(new { pairToken = "qr-secret" }));
        app.MapGet("/apps-api/installed/{id}/asset/{**path}", () => Results.Bytes([1, 2, 3], "image/png"))
            .AllowPanel()
            .AllowQueryToken();
        app.MapGet("/sandbox.html", () => Results.Content("<!doctype html>", "text/html")).AllowPublic();

        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://localhost:9400");

        // 1. /pair rejects Sec-Fetch-Dest: json and script, allows empty/absent
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/pair"))
        {
            req.Headers.Add("Sec-Fetch-Dest", "json");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/pair"))
        {
            req.Headers.Add("Sec-Fetch-Dest", "empty");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // 2. JSON route /panel/phone/pair-qr rejects ?token= (401 on empty, 403 on json), accepts Bearer
        using (var res = await client.GetAsync($"/panel/phone/pair-qr?token={Uri.EscapeDataString(tokens.Token)}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/panel/phone/pair-qr?token={Uri.EscapeDataString(tokens.Token)}"))
        {
            req.Headers.Add("Sec-Fetch-Dest", "json");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/panel/phone/pair-qr"))
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokens.Token);
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // 3. Media route marked .AllowQueryToken() accepts ?token= for image dest, rejects json dest
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/apps-api/installed/com.x.y/asset/a.png?token={Uri.EscapeDataString(tokens.Token)}"))
        {
            req.Headers.Add("Sec-Fetch-Dest", "image");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/apps-api/installed/com.x.y/asset/a.png?token={Uri.EscapeDataString(tokens.Token)}"))
        {
            req.Headers.Add("Sec-Fetch-Dest", "json");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // 4. /sandbox.html carries isolated opaque-origin CSP without 'self'
        using (var res = await client.GetAsync("/sandbox.html"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var csp = res.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("sandbox allow-scripts", csp);
            Assert.Contains("default-src 'none'", csp);
            Assert.DoesNotContain("'self'", csp);
            // The sandbox boots its worker from a data: URL so the worker stays a secure context; web public/sandbox.html must match.
            Assert.Equal(
                "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline' blob: 'wasm-unsafe-eval'; worker-src blob: data:; connect-src blob: data:;",
                csp);
        }

        // 5. Slash/backslash spellings normalize to /sandbox.html
        Assert.Equal("/sandbox.html", SecurityHeadersMiddleware.NormalizeHeaderPath("//sandbox.html"));
        Assert.Equal("/sandbox.html", SecurityHeadersMiddleware.NormalizeHeaderPath(@"/\sandbox.html"));
        Assert.Equal("/sandbox.html", SecurityHeadersMiddleware.NormalizeHeaderPath("/sandbox.html/"));
    }
}
