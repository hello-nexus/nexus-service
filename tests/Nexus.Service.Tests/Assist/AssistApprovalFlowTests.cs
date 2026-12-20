using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Tests.Integration;
using Xunit;
using static Nexus.Service.Tests.Assist.AssistSessionEndToEndTests;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistApprovalFlowTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public AssistApprovalFlowTests(NexusAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void InAppApprovalService_sanitizes_tracks_priority_and_clears_only_matching_approval_id()
    {
        var svc = new InAppApprovalService();
        Assert.Null(svc.Current);

        svc.ShowIdentityPrompt(new IdentityPromptRequest(
            ApprovalId: "id-1",
            SessionId: "550e8400-e29b-41d4-a716-446655440001",
            BrandName: "iBUYPOWER\u0000\u202ESupport",
            RepDisplayName: "Alex\nRivera",
            RepId: "rep-42\t\r",
            TimeoutSeconds: 60));

        var current = svc.Current;
        Assert.NotNull(current);
        Assert.Equal(InAppApprovalService.KindIdentity, current!.Kind);
        Assert.Equal("id-1", current.ApprovalId);
        Assert.Equal("550e8400-e29b-41d4-a716-446655440001", current.SessionId);
        Assert.DoesNotContain("\u0000", current.BrandName, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", current.BrandName, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", current.RepDisplayName, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", current.RepId, StringComparison.Ordinal);
        Assert.Equal(0, current.ExtensionMinutes);

        // Wrong approvalId does not clear the pending prompt.
        svc.Clear("wrong-id");
        Assert.NotNull(svc.Current);
        Assert.Equal("id-1", svc.Current!.ApprovalId);

        // Extension prompt returns true and waits behind identity while identity is active.
        Assert.True(svc.ShowExtensionPrompt(new ExtensionPromptRequest(
            ApprovalId: "ext-1",
            SessionId: "550e8400-e29b-41d4-a716-446655440001",
            BrandName: "iBUYPOWER",
            RepDisplayName: "Alex Rivera",
            RepId: "rep-42",
            ExtensionMinutes: 30,
            NewMaxSessionExpUnixSeconds: 1_900_000_000L,
            TimeoutSeconds: 60)));
        Assert.Equal("id-1", svc.Current!.ApprovalId);

        // Clearing identity exposes the pending extension; CancelPrompt removes it.
        svc.Clear("id-1");
        Assert.NotNull(svc.Current);
        Assert.Equal(InAppApprovalService.KindExtension, svc.Current!.Kind);
        Assert.Equal("ext-1", svc.Current.ApprovalId);
        Assert.Equal(30, svc.Current.ExtensionMinutes);

        svc.CancelPrompt("ext-1", "extension_prompt_timeout");
        Assert.Null(svc.Current);
    }

    [Fact]
    public async Task Approval_decide_enforces_owner_origin_rep_marker_auth_remote_wrong_and_reused_id_and_allows_connection()
    {
        if (!AssistRoutesMappedOrAssertAbsent())
            return;

        var approvals = new InAppApprovalService();
        await using var env = await TestHarness.CreateAsync(approvalOverride: approvals);
        var ownerPeer = MakeDesktopPeer("owner-sid", sessionId: 1);
        var peers = new SwitchablePeerResolver(ownerPeer);

        using var app = CreateTestHost(env, approvals, peers);
        var server = app.Server;
        var token = app.Services.GetRequiredService<TokenService>().Token;

        var offerRes = await env.Coordinator.StartOfferAsync(
            "com.ibuypower.control",
            ownerUserId: ownerPeer.UserId,
            ownerSessionId: ownerPeer.SessionId);
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync(() => approvals.Current is not null);

        var approvalId = approvals.Current!.ApprovalId;
        Assert.False(string.IsNullOrEmpty(approvalId));

        // GET /assist/status surfaces pendingApproval for the owner.
        var statusCtx = await SendAsync(server, "GET", "/assist/status", token: token);
        Assert.Equal(StatusCodes.Status200OK, statusCtx.Response.StatusCode);
        using (var doc = await ReadJsonAsync(statusCtx))
        {
            Assert.Equal("awaiting_identity_approval", doc.RootElement.GetProperty("state").GetString());
            var pending = doc.RootElement.GetProperty("pendingApproval");
            Assert.Equal(InAppApprovalService.KindIdentity, pending.GetProperty("kind").GetString());
            Assert.Equal(approvalId, pending.GetProperty("approvalId").GetString());
            Assert.Equal("iBUYPOWER", pending.GetProperty("brandName").GetString());
            Assert.Equal("Jane D.", pending.GetProperty("repDisplayName").GetString());
        }

        var validAllowBody = JsonSerializer.Serialize(new { approvalId, allowed = true });

        // 1. Unauthenticated caller -> 401.
        var unauthCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: null, jsonBody: validAllowBody);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthCtx.Response.StatusCode);

        // 2. Remote (LAN) caller even with valid token -> 404 (LocalhostOnly).
        var remoteCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: validAllowBody,
            remoteIp: IPAddress.Parse("192.168.1.55"),
            host: new HostString("192.168.1.10", 9400));
        Assert.Equal(StatusCodes.Status404NotFound, remoteCtx.Response.StatusCode);

        // 3. Opaque origin (Origin: null, sandboxed brand app) -> 403.
        var originNullCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: validAllowBody,
            origin: "null");
        Assert.Equal(StatusCodes.Status403Forbidden, originNullCtx.Response.StatusCode);

        // 4. Rep-marked request (X-Nexus-Assist-Actor: rep) -> 403.
        var repMarkedCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: validAllowBody,
            repMarked: true);
        Assert.Equal(StatusCodes.Status403Forbidden, repMarkedCtx.Response.StatusCode);

        // 5. Different OS user (owner check) -> 403.
        peers.Current = MakeDesktopPeer("other-sid", sessionId: 1);
        var otherUserCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: token, jsonBody: validAllowBody);
        Assert.Equal(StatusCodes.Status403Forbidden, otherUserCtx.Response.StatusCode);

        // 6. Same OS user, different WTS session (owner check) -> 403.
        peers.Current = MakeDesktopPeer("owner-sid", sessionId: 2);
        var otherSessionCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: token, jsonBody: validAllowBody);
        Assert.Equal(StatusCodes.Status403Forbidden, otherSessionCtx.Response.StatusCode);

        // Restore owner; every refused attempt above must have left the prompt pending.
        peers.Current = ownerPeer;
        Assert.NotNull(approvals.Current);
        Assert.Equal(AssistProtocolState.AwaitingIdentityApproval, env.Coordinator.State);

        // 7. Wrong approvalId and invalid JSON -> 409; prompt stays pending.
        var wrongIdCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = "wrong-approval-id", allowed = true }));
        Assert.Equal(StatusCodes.Status409Conflict, wrongIdCtx.Response.StatusCode);
        Assert.NotNull(approvals.Current);

        var badJsonCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: token, jsonBody: "{not json");
        Assert.Equal(StatusCodes.Status409Conflict, badJsonCtx.Response.StatusCode);
        Assert.NotNull(approvals.Current);

        // 8. Owner Allow with valid approvalId -> 200 OK, session activates, prompt clears.
        var allowCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: token, jsonBody: validAllowBody);
        Assert.Equal(StatusCodes.Status200OK, allowCtx.Response.StatusCode);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        Assert.Null(approvals.Current);

        // 9. Reusing the same approvalId -> 409.
        var reuseCtx = await SendAsync(server, "POST", "/assist/approval/decide", token: token, jsonBody: validAllowBody);
        Assert.Equal(StatusCodes.Status409Conflict, reuseCtx.Response.StatusCode);
    }

    [Fact]
    public async Task Approval_decide_deny_and_timeout_both_refuse_connection_and_clear_prompt()
    {
        if (!AssistRoutesMappedOrAssertAbsent())
            return;

        // Part A: explicit Deny via POST /assist/approval/decide.
        {
            var approvals = new InAppApprovalService();
            await using var env = await TestHarness.CreateAsync(approvalOverride: approvals);
            var ownerPeer = MakeDesktopPeer("owner-deny", sessionId: 1);
            using var app = CreateTestHost(env, approvals, new SwitchablePeerResolver(ownerPeer));
            var server = app.Server;
            var token = app.Services.GetRequiredService<TokenService>().Token;

            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control", ownerUserId: ownerPeer.UserId, ownerSessionId: ownerPeer.SessionId);
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrsFromDisplayCode(offerRes.Code.DisplayCode));
            await env.WaitForIdentityPromptAsync(() => approvals.Current is not null);
            var approvalId = approvals.Current!.ApprovalId;

            var denyCtx = await SendAsync(
                server,
                "POST",
                "/assist/approval/decide",
                token: token,
                jsonBody: JsonSerializer.Serialize(new { approvalId, allowed = false }));
            Assert.Equal(StatusCodes.Status200OK, denyCtx.Response.StatusCode);
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("identity_declined", env.UiSink.LastEndedReason);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("identity_declined", env.Api.LastDeviceEndReason);
            Assert.Null(approvals.Current);

            // Reusing the denied approvalId is refused.
            var reuseCtx = await SendAsync(
                server,
                "POST",
                "/assist/approval/decide",
                token: token,
                jsonBody: JsonSerializer.Serialize(new { approvalId, allowed = true }));
            Assert.Equal(StatusCodes.Status409Conflict, reuseCtx.Response.StatusCode);
        }

        // Part B: timeout detected by deadline watcher counts as Deny (identity_timeout).
        {
            var approvals = new InAppApprovalService();
            await using var env = await TestHarness.CreateAsync(approvalOverride: approvals);
            var ownerPeer = MakeDesktopPeer("owner-timeout-watch", sessionId: 1);
            using var app = CreateTestHost(env, approvals, new SwitchablePeerResolver(ownerPeer));
            var server = app.Server;
            var token = app.Services.GetRequiredService<TokenService>().Token;

            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control", ownerUserId: ownerPeer.UserId, ownerSessionId: ownerPeer.SessionId);
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrsFromDisplayCode(offerRes.Code.DisplayCode));
            await env.WaitForIdentityPromptAsync(() => approvals.Current is not null);
            var approvalId = approvals.Current!.ApprovalId;

            env.Clock.AdvanceSeconds(AssistSessionCoordinator.IdentityPromptTimeoutSeconds + 1);
            await env.Coordinator.CheckDeadlinesOnceAsync();

            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("identity_timeout", env.UiSink.LastEndedReason);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("identity_timeout", env.Api.LastDeviceEndReason);
            Assert.Null(approvals.Current);

            // Late Allow after timeout is refused.
            var lateCtx = await SendAsync(
                server,
                "POST",
                "/assist/approval/decide",
                token: token,
                jsonBody: JsonSerializer.Serialize(new { approvalId, allowed = true }));
            Assert.Equal(StatusCodes.Status409Conflict, lateCtx.Response.StatusCode);
        }

        // Part C: late Allow arriving after 60s before watcher ticks still fails closed as identity_timeout.
        {
            var approvals = new InAppApprovalService();
            await using var env = await TestHarness.CreateAsync(approvalOverride: approvals);
            var ownerPeer = MakeDesktopPeer("owner-timeout-late", sessionId: 1);
            using var app = CreateTestHost(env, approvals, new SwitchablePeerResolver(ownerPeer));
            var server = app.Server;
            var token = app.Services.GetRequiredService<TokenService>().Token;

            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control", ownerUserId: ownerPeer.UserId, ownerSessionId: ownerPeer.SessionId);
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrsFromDisplayCode(offerRes.Code.DisplayCode));
            await env.WaitForIdentityPromptAsync(() => approvals.Current is not null);
            var approvalId = approvals.Current!.ApprovalId;

            env.Clock.AdvanceSeconds(AssistSessionCoordinator.IdentityPromptTimeoutSeconds + 1);

            var lateCtx = await SendAsync(
                server,
                "POST",
                "/assist/approval/decide",
                token: token,
                jsonBody: JsonSerializer.Serialize(new { approvalId, allowed = true }));
            Assert.Equal(StatusCodes.Status409Conflict, lateCtx.Response.StatusCode);
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("identity_timeout", env.UiSink.LastEndedReason);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("identity_timeout", env.Api.LastDeviceEndReason);
            Assert.Null(approvals.Current);
        }
    }

    [Fact]
    public async Task Extension_approval_via_decide_supports_deny_timeout_and_allow_with_single_use_id()
    {
        if (!AssistRoutesMappedOrAssertAbsent())
            return;

        var approvals = new InAppApprovalService();
        await using var env = await TestHarness.CreateAsync(approvalOverride: approvals);
        var ownerPeer = MakeDesktopPeer("owner-ext", sessionId: 1);
        using var app = CreateTestHost(env, approvals, new SwitchablePeerResolver(ownerPeer));
        var server = app.Server;
        var token = app.Services.GetRequiredService<TokenService>().Token;

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control", ownerUserId: ownerPeer.UserId, ownerSessionId: ownerPeer.SessionId);
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrsFromDisplayCode(offerRes.Code.DisplayCode));
        await env.WaitForIdentityPromptAsync(() => approvals.Current is not null);

        var idAllowCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = approvals.Current!.ApprovalId, allowed = true }));
        Assert.Equal(StatusCodes.Status200OK, idAllowCtx.Response.StatusCode);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // 1. Request extension -> Deny returns 200 OK, clears prompt, and leaves session unextended.
        var extReq1 = await SendAsync(server, "POST", "/assist/session/extend", token: token);
        Assert.Equal(StatusCodes.Status202Accepted, extReq1.Response.StatusCode);
        Assert.NotNull(approvals.Current);
        Assert.Equal(InAppApprovalService.KindExtension, approvals.Current!.Kind);
        var extId1 = approvals.Current.ApprovalId;

        var extDenyCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = extId1, allowed = false }));
        Assert.Equal(StatusCodes.Status200OK, extDenyCtx.Response.StatusCode);
        Assert.Null(approvals.Current);
        Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Reusing the declined extension approvalId -> 409.
        var extReplayCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = extId1, allowed = true }));
        Assert.Equal(StatusCodes.Status409Conflict, extReplayCtx.Response.StatusCode);

        // 2. Request extension -> timeout clears prompt, leaves session unextended, and late Allow -> 409.
        var extReqTimeout = await SendAsync(server, "POST", "/assist/session/extend", token: token);
        Assert.Equal(StatusCodes.Status202Accepted, extReqTimeout.Response.StatusCode);
        var extIdTimeout = approvals.Current!.ApprovalId;

        // Keep liveness/lease valid while stepping past ExtensionPromptTimeoutSeconds (60 s).
        for (var step = 0; step < 7; step++)
        {
            env.Clock.AdvanceSeconds(10);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            while (console.RestConn is not null && env.Coordinator.State == AssistProtocolState.ActiveConnected)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                try
                {
                    var incoming = await console.RestConn.ReceiveAsync(cts.Token);
                    using var doc = JsonDocument.Parse(console.RestAead!.Open(incoming.Payload));
                    if (doc.RootElement.GetProperty("t").GetString() == "liveness_challenge")
                    {
                        await console.SendLivenessResponseAsync(
                            doc.RootElement.GetProperty("epoch").GetUInt32(),
                            doc.RootElement.GetProperty("challenge_id").GetString()!,
                            doc.RootElement.GetProperty("nonce").GetString()!);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        Assert.Null(approvals.Current);
        Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);
        var extLateCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = extIdTimeout, allowed = true }));
        Assert.Equal(StatusCodes.Status409Conflict, extLateCtx.Response.StatusCode);

        // 3. Request extension -> Allow returns 200 OK, extends session, and clears prompt.
        var extReq2 = await SendAsync(server, "POST", "/assist/session/extend", token: token);
        Assert.Equal(StatusCodes.Status202Accepted, extReq2.Response.StatusCode);
        var extId2 = approvals.Current!.ApprovalId;

        var extAllowCtx = await SendAsync(
            server,
            "POST",
            "/assist/approval/decide",
            token: token,
            jsonBody: JsonSerializer.Serialize(new { approvalId = extId2, allowed = true }));
        Assert.Equal(StatusCodes.Status200OK, extAllowCtx.Response.StatusCode);
        Assert.Null(approvals.Current);
        Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);
    }

    // The /assist routes exist only in an official (client-token) or dev-tools build; any other build must not map them.
    private bool AssistRoutesMappedOrAssertAbsent()
    {
#if DEV_TOOLS
        return true;
#else
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
            return true;
        var endpoints = _factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints;
        Assert.DoesNotContain(endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>(),
            e => (e.RoutePattern.RawText ?? "").StartsWith("/assist/", StringComparison.Ordinal));
        return false;
#endif
    }

    private WebApplicationFactoryWithCleanup CreateTestHost(
        TestHarness env,
        InAppApprovalService approvals,
        ILoopbackPeerResolver peerResolver)
    {
        var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                services.RemoveAll<InAppApprovalService>();
                services.AddSingleton(approvals);
                services.RemoveAll<IApprovalService>();
                services.AddSingleton<IApprovalService>(approvals);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
                services.RemoveAll<ILoopbackPeerResolver>();
                services.AddSingleton(peerResolver);
            });
        });
        // On Windows a peer outside the console session needs its own helper to reach the owner check.
        factory.Services.GetRequiredService<DesktopCallerAuthority>().HasVerifiedHelperOverride = (_, _) => true;
        return new WebApplicationFactoryWithCleanup(factory);
    }

    private static LoopbackPeerInfo MakeDesktopPeer(string userId, int sessionId) => new(
        Pid: Environment.ProcessId,
        UserId: userId,
        SessionId: sessionId,
        IsAdmin: true,
        IsServiceUser: true,
        ExecutablePath: Environment.ProcessPath);

    private static Task<HttpContext> SendAsync(
        Microsoft.AspNetCore.TestHost.TestServer server,
        string method,
        string path,
        string? token,
        string? jsonBody = null,
        IPAddress? remoteIp = null,
        HostString? host = null,
        string? origin = null,
        bool repMarked = false)
    {
        return server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = remoteIp ?? IPAddress.Loopback;
            ctx.Request.Host = host ?? new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            if (token is not null)
                ctx.Request.Headers.Authorization = $"Bearer {token}";
            if (origin is not null)
                ctx.Request.Headers.Origin = origin;
            if (repMarked)
                ctx.Request.Headers[RemoteAssistDenylist.ActorHeader] = RemoteAssistDenylist.ActorRep;
            if (jsonBody is not null)
            {
                ctx.Request.ContentType = "application/json";
                ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(jsonBody));
            }
        });
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpContext ctx)
    {
        if (ctx.Response.Body.CanSeek)
            ctx.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(ctx.Response.Body);
    }

    private sealed class SwitchablePeerResolver : ILoopbackPeerResolver
    {
        public SwitchablePeerResolver(LoopbackPeerInfo initial) => Current = initial;
        public LoopbackPeerInfo Current { get; set; }
        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote is not null && IPAddress.IsLoopback(remote))
            {
                peer = Current;
                return true;
            }
            peer = null;
            return false;
        }
    }

    private sealed class WebApplicationFactoryWithCleanup : IDisposable
    {
        private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _inner;
        public WebApplicationFactoryWithCleanup(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> inner) => _inner = inner;
        public Microsoft.AspNetCore.TestHost.TestServer Server => _inner.Server;
        public IServiceProvider Services => _inner.Services;
        public void Dispose() => _inner.Dispose();
    }
}
