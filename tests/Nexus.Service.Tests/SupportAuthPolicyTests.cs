using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Relay;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests;

public sealed class SupportAuthPolicyTests
{
    private static readonly SupportSessionPrincipal TestPrincipal =
        new("support-sess-1", "ibuypower", "rep-42");

    [Theory]
    [InlineData(SupportSessionState.Off, SupportCapability.View, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.Off, SupportCapability.Change, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.Off, SupportCapability.Never, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.OfferOpen, SupportCapability.View, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.OfferOpen, SupportCapability.Change, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.OfferOpen, SupportCapability.Never, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.AwaitingIdentityApproval, SupportCapability.View, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.AwaitingIdentityApproval, SupportCapability.Change, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.AwaitingIdentityApproval, SupportCapability.Never, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.ActiveViewOnly, SupportCapability.View, SupportAuthDecision.Allow)]
    [InlineData(SupportSessionState.ActiveViewOnly, SupportCapability.Change, SupportAuthDecision.DenyWriteGrantRequired)]
    [InlineData(SupportSessionState.ActiveViewOnly, SupportCapability.Never, SupportAuthDecision.DenyCapabilityNever)]
    [InlineData(SupportSessionState.ActiveWriteGranted, SupportCapability.View, SupportAuthDecision.Allow)]
    [InlineData(SupportSessionState.ActiveWriteGranted, SupportCapability.Change, SupportAuthDecision.Allow)]
    [InlineData(SupportSessionState.ActiveWriteGranted, SupportCapability.Never, SupportAuthDecision.DenyCapabilityNever)]
    [InlineData(SupportSessionState.Ended, SupportCapability.View, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.Ended, SupportCapability.Change, SupportAuthDecision.DenySessionInactive)]
    [InlineData(SupportSessionState.Ended, SupportCapability.Never, SupportAuthDecision.DenySessionInactive)]
    public void Evaluate_enforces_state_by_capability_matrix(
        SupportSessionState state,
        SupportCapability capability,
        SupportAuthDecision expected)
    {
        using var sessionState = CreateManagerInState(state, TestPrincipal.SessionId);
        var ctx = BuildContext("GET", "/cooling/status", MarkerFor(capability));

        var decision = SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState);

        Assert.Equal(expected, decision);
    }

    [Fact]
    public void Evaluate_denies_when_session_id_does_not_match_active_session()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, "other-session");
        var ctx = BuildContext("GET", "/cooling/status", SupportCapabilityAccess.View);

        Assert.Equal(
            SupportAuthDecision.DenySessionInactive,
            SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState));
    }

    [Fact]
    public void Evaluate_denies_unclassified_or_multi_classified_endpoints()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);

        var unmarked = BuildContext("GET", "/unmarked");
        Assert.Equal(SupportAuthDecision.DenyUnclassified, SupportAuthPolicy.Evaluate(unmarked, TestPrincipal, sessionState));

        var duplicate = BuildContext("GET", "/dup", SupportCapabilityAccess.View, SupportCapabilityAccess.Change);
        Assert.Equal(SupportAuthDecision.DenyUnclassified, SupportAuthPolicy.Evaluate(duplicate, TestPrincipal, sessionState));

        var noEndpoint = new DefaultHttpContext();
        noEndpoint.Request.Method = "GET";
        noEndpoint.Request.Path = "/missing";
        Assert.Equal(SupportAuthDecision.DenyUnclassified, SupportAuthPolicy.Evaluate(noEndpoint, TestPrincipal, sessionState));
    }

    [Fact]
    public void Evaluate_always_denies_RequireAdmin_and_non_exempt_LocalhostOnly_even_if_marked_View()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);

        var adminCtx = BuildContext("POST", "/service/stop", SupportCapabilityAccess.View, RequireAdminAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyAdminOrLocalhost, SupportAuthPolicy.Evaluate(adminCtx, TestPrincipal, sessionState));

        var localCtx = BuildContext("GET", "/ready", SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyAdminOrLocalhost, SupportAuthPolicy.Evaluate(localCtx, TestPrincipal, sessionState));
    }

    [Fact]
    public void Evaluate_allows_diagnostics_exports_up_to_two_each_per_session()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveViewOnly, TestPrincipal.SessionId);

        for (int i = 0; i < ISupportSessionState.MaxBundlesPerSession; i++)
        {
            var ctx = BuildContext("GET", SupportAuthPolicy.SupportBundlePath,
                SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
            Assert.Equal(SupportAuthDecision.Allow, SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState));
        }
        var thirdBundle = BuildContext("GET", SupportAuthPolicy.SupportBundlePath,
            SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyDownloadCapExceeded, SupportAuthPolicy.Evaluate(thirdBundle, TestPrincipal, sessionState));

        for (int i = 0; i < ISupportSessionState.MaxReportsPerSession; i++)
        {
            var ctx = BuildContext("GET", SupportAuthPolicy.DiagnosticsReportPath,
                SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
            Assert.Equal(SupportAuthDecision.Allow, SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState));
        }
        var thirdReport = BuildContext("GET", SupportAuthPolicy.DiagnosticsReportPath,
            SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyDownloadCapExceeded, SupportAuthPolicy.Evaluate(thirdReport, TestPrincipal, sessionState));
    }

    [Fact]
    public async Task Parallel_download_requests_enforce_exact_quota_caps_without_races()
    {
        using var manager = CreateManagerInState(SupportSessionState.ActiveViewOnly, TestPrincipal.SessionId);
        const int workers = 16;

        var bundleTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
        {
            var ctx = BuildContext("GET", SupportAuthPolicy.SupportBundlePath,
                SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
            return SupportAuthPolicy.Evaluate(ctx, TestPrincipal, manager);
        })).ToArray();

        var reportTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
        {
            var ctx = BuildContext("GET", SupportAuthPolicy.DiagnosticsReportPath,
                SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
            return SupportAuthPolicy.Evaluate(ctx, TestPrincipal, manager);
        })).ToArray();

        var bundleResults = await Task.WhenAll(bundleTasks);
        var reportResults = await Task.WhenAll(reportTasks);

        Assert.Equal(ISupportSessionState.MaxBundlesPerSession, bundleResults.Count(d => d == SupportAuthDecision.Allow));
        Assert.Equal(workers - ISupportSessionState.MaxBundlesPerSession, bundleResults.Count(d => d == SupportAuthDecision.DenyDownloadCapExceeded));
        Assert.Equal(ISupportSessionState.MaxReportsPerSession, reportResults.Count(d => d == SupportAuthDecision.Allow));
        Assert.Equal(workers - ISupportSessionState.MaxReportsPerSession, reportResults.Count(d => d == SupportAuthDecision.DenyDownloadCapExceeded));
    }

    [Fact]
    public void Write_grant_revocation_and_session_end_cancel_in_flight_tokens_and_invalidate_epoch()
    {
        using var manager = new SupportSessionManager();
        manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch1 = manager.GrantWrite(TestPrincipal.SessionId);
        Assert.Equal(1u, epoch1);

        var viewAuth = manager.TryAuthorize(TestPrincipal.SessionId, SupportCapability.View);
        var changeAuth = manager.TryAuthorize(TestPrincipal.SessionId, SupportCapability.Change, requiredGrantEpoch: epoch1);
        Assert.Equal(SupportAuthDecision.Allow, viewAuth.Decision);
        Assert.Equal(SupportAuthDecision.Allow, changeAuth.Decision);
        Assert.True(manager.IsWriteGrantStillValid(TestPrincipal.SessionId, epoch1));
        Assert.False(viewAuth.RequestCancellationToken.IsCancellationRequested);
        Assert.False(changeAuth.RequestCancellationToken.IsCancellationRequested);

        // Revoking write grant cancels Change token immediately, keeps View alive.
        Assert.True(manager.RevokeWriteGrant(TestPrincipal.SessionId));
        Assert.True(changeAuth.RequestCancellationToken.IsCancellationRequested);
        Assert.False(viewAuth.RequestCancellationToken.IsCancellationRequested);
        Assert.False(manager.IsWriteGrantStillValid(TestPrincipal.SessionId, epoch1));

        // Re-granting increments monotonic grant epoch; old epoch stays rejected.
        var epoch2 = manager.GrantWrite(TestPrincipal.SessionId);
        Assert.Equal(2u, epoch2);
        var staleEpochAuth = manager.TryAuthorize(TestPrincipal.SessionId, SupportCapability.Change, requiredGrantEpoch: epoch1);
        Assert.Equal(SupportAuthDecision.DenyWriteGrantRequired, staleEpochAuth.Decision);

        var freshChangeAuth = manager.TryAuthorize(TestPrincipal.SessionId, SupportCapability.Change, requiredGrantEpoch: epoch2);
        Assert.Equal(SupportAuthDecision.Allow, freshChangeAuth.Decision);

        // Ending the session cancels both View and Change tokens immediately.
        manager.EndSession(TestPrincipal.SessionId);
        Assert.True(viewAuth.RequestCancellationToken.IsCancellationRequested);
        Assert.True(freshChangeAuth.RequestCancellationToken.IsCancellationRequested);
        Assert.False(manager.IsWriteGrantStillValid(TestPrincipal.SessionId, epoch2));
    }

    [Fact]
    public void Support_capability_extensions_reject_MapGroup_registration()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        var group = app.MapGroup("/grouped");

        Assert.Throws<InvalidOperationException>(() => group.SupportView());
        Assert.Throws<InvalidOperationException>(() => group.SupportChange());
        Assert.Throws<InvalidOperationException>(() => group.SupportNever());
    }

    [Fact]
    public async Task Support_principal_is_rejected_by_desktop_and_phone_lanes_even_with_valid_tokens()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);
        var (pipeline, tokens, pairing, services) = BuildAuthPipeline(sessionState);

        var desktopCtx = BuildContext("POST", "/system/power/shutdown", SupportCapabilityAccess.Never, AllowPanelAccess.Instance);
        desktopCtx.RequestServices = services;
        desktopCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        desktopCtx.Request.Host = new HostString("localhost", 9400);
        desktopCtx.Request.Headers.Authorization = $"Bearer {tokens.Token}";
        SupportSessionContext.AttachPrincipal(desktopCtx, TestPrincipal);

        await pipeline(desktopCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, desktopCtx.Response.StatusCode);
        Assert.False(desktopCtx.Items.ContainsKey(PathAuthMiddleware.DesktopCallerItem));
        Assert.Null(PathAuthMiddleware.GetDesktopCaller(desktopCtx));

        var phoneCtx = BuildContext("POST", "/system/volume", SupportCapabilityAccess.Never, AllowPanelAccess.Instance);
        phoneCtx.RequestServices = services;
        phoneCtx.Items[RelayHttpDispatcher.TrustedRelayDispatchKey] = RelayHttpDispatcher.TrustedMarker;
        phoneCtx.Items[PathAuthMiddleware.PhoneSessionIdItem] = "phone-sess-1";
        SupportSessionContext.AttachPrincipal(phoneCtx, TestPrincipal);

        Assert.False(PathAuthMiddleware.IsTrustedRelayDispatch(phoneCtx, out _));
        await pipeline(phoneCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, phoneCtx.Response.StatusCode);
        Assert.False(phoneCtx.Items.ContainsKey(PathAuthMiddleware.PhoneSessionIdItem));

        var publicCtx = BuildContext("GET", "/pair", SupportCapabilityAccess.Never, AllowPublicAccess.Any);
        publicCtx.RequestServices = services;
        publicCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        SupportSessionContext.AttachPrincipal(publicCtx, TestPrincipal);

        await pipeline(publicCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, publicCtx.Response.StatusCode);

        var viewCtx = BuildContext("GET", "/cooling/status", SupportCapabilityAccess.View);
        viewCtx.RequestServices = services;
        SupportSessionContext.AttachPrincipal(viewCtx, TestPrincipal);

        await pipeline(viewCtx);
        Assert.Equal(StatusCodes.Status200OK, viewCtx.Response.StatusCode);
        Assert.False(viewCtx.Items.ContainsKey(PathAuthMiddleware.DesktopCallerItem));
        Assert.False(viewCtx.Items.ContainsKey(PathAuthMiddleware.PhoneSessionIdItem));
        _ = pairing;
    }

    [Fact]
    public async Task Partial_support_dispatch_marker_fails_closed_with_403_and_never_falls_through()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);
        var (pipeline, _, _, services) = BuildAuthPipeline(sessionState);

        var ctx = BuildContext("GET", "/ping", SupportCapabilityAccess.View, AllowPublicAccess.Any);
        ctx.RequestServices = services;
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Items[SupportSessionContext.DispatchMarkerItem] = SupportSessionContext.TrustedDispatchMarker;
        // PrincipalItem deliberately omitted (L1).

        await pipeline(ctx);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task Forged_support_principal_without_sentinel_does_not_enter_support_lane()
    {
        using var sessionState = CreateManagerInState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);
        var (pipeline, _, _, services) = BuildAuthPipeline(sessionState);

        var ctx = BuildContext("GET", "/cooling/status", SupportCapabilityAccess.View);
        ctx.RequestServices = services;
        ctx.Items[SupportSessionContext.PrincipalItem] = TestPrincipal;
        ctx.Items[SupportSessionContext.DispatchMarkerItem] = new object();

        await pipeline(ctx);

        Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
    }

    private static SupportSessionManager CreateManagerInState(SupportSessionState state, string sessionId)
    {
        var manager = new SupportSessionManager();
        switch (state)
        {
            case SupportSessionState.Off:
                break;
            case SupportSessionState.OfferOpen:
                manager.TransitionToOfferOpen(sessionId);
                break;
            case SupportSessionState.AwaitingIdentityApproval:
                manager.TransitionToAwaitingApproval(sessionId);
                break;
            case SupportSessionState.ActiveViewOnly:
                manager.ActivateViewOnly(sessionId);
                break;
            case SupportSessionState.ActiveWriteGranted:
                manager.ActivateViewOnly(sessionId);
                manager.GrantWrite(sessionId);
                break;
            case SupportSessionState.Ended:
                manager.ActivateViewOnly(sessionId);
                manager.EndSession(sessionId);
                break;
        }
        return manager;
    }

    private static (RequestDelegate Pipeline, TokenService Tokens, PanelPhonePairingService Pairing, IServiceProvider Services)
        BuildAuthPipeline(ISupportSessionState supportState)
    {
        var sc = new ServiceCollection();
        var config = new InMemoryConfigStore();
        var hub = new MultiplexHub();
        var tokens = new TokenService(config);
        var pairing = new PanelPhonePairingService(config, hub);

        sc.AddSingleton<IConfigStore>(config);
        sc.AddSingleton(hub);
        sc.AddSingleton(tokens);
        sc.AddSingleton(pairing);
        sc.AddSingleton(supportState);

        var sp = sc.BuildServiceProvider();
        var appBuilder = new ApplicationBuilder(sp);
        appBuilder.UseNexusPathAuth();
        appBuilder.Run(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        return (appBuilder.Build(), tokens, pairing, sp);
    }

    private static DefaultHttpContext BuildContext(string method, string path, params object[] metadata)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), path));
        return ctx;
    }

    private static SupportCapabilityAccess MarkerFor(SupportCapability cap) => cap switch
    {
        SupportCapability.View => SupportCapabilityAccess.View,
        SupportCapability.Change => SupportCapabilityAccess.Change,
        _ => SupportCapabilityAccess.Never,
    };
}
