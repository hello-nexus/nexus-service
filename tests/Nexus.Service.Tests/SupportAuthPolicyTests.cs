using System;
using System.Net;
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
    [InlineData((SupportSessionState)99, SupportCapability.View, SupportAuthDecision.DenySessionInactive)]
    public void Evaluate_enforces_state_by_capability_matrix(
        SupportSessionState state,
        SupportCapability capability,
        SupportAuthDecision expected)
    {
        var sessionState = new StubSupportSessionState(state, TestPrincipal.SessionId);
        var ctx = BuildContext("GET", "/cooling/status", MarkerFor(capability));

        var decision = SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState);

        Assert.Equal(expected, decision);
    }

    [Fact]
    public void Evaluate_denies_when_session_id_does_not_match_active_session()
    {
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveWriteGranted, "other-session");
        var ctx = BuildContext("GET", "/cooling/status", SupportCapabilityAccess.View);

        Assert.Equal(
            SupportAuthDecision.DenySessionInactive,
            SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState));
    }

    [Fact]
    public void Evaluate_denies_unclassified_or_multi_classified_endpoints()
    {
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);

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
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);

        var adminCtx = BuildContext("POST", "/service/stop", SupportCapabilityAccess.View, RequireAdminAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyAdminOrLocalhost, SupportAuthPolicy.Evaluate(adminCtx, TestPrincipal, sessionState));

        var localCtx = BuildContext("GET", "/ready", SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyAdminOrLocalhost, SupportAuthPolicy.Evaluate(localCtx, TestPrincipal, sessionState));
    }

    [Fact]
    public void Evaluate_allows_diagnostics_exports_up_to_two_each_per_session()
    {
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveViewOnly, TestPrincipal.SessionId);

        // Two support bundles allowed, third denied.
        for (int i = 0; i < ISupportSessionState.MaxBundlesPerSession; i++)
        {
            var ctx = BuildContext("GET", SupportAuthPolicy.SupportBundlePath,
                SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
            Assert.Equal(SupportAuthDecision.Allow, SupportAuthPolicy.Evaluate(ctx, TestPrincipal, sessionState));
        }
        var thirdBundle = BuildContext("GET", SupportAuthPolicy.SupportBundlePath,
            SupportCapabilityAccess.View, LocalhostOnlyAccess.Instance);
        Assert.Equal(SupportAuthDecision.DenyDownloadCapExceeded, SupportAuthPolicy.Evaluate(thirdBundle, TestPrincipal, sessionState));

        // PDF report quota is independent: two allowed, third denied.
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
    public async Task Support_principal_is_rejected_by_desktop_and_phone_lanes_even_with_valid_tokens()
    {
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);
        var (pipeline, tokens, pairing, services) = BuildAuthPipeline(sessionState);

        // 1. Desktop lane rejection: valid loopback desktop bearer token + loopback IP + localhost Host,
        //    but carrying a SupportSessionPrincipal on a SupportNever route.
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

        // 2. Phone lane rejection: valid AllowPanel route + TrustedRelayDispatchKey,
        //    but AttachPrincipal strips phone/relay markers and support lane rejects Never.
        var phoneCtx = BuildContext("POST", "/system/volume", SupportCapabilityAccess.Never, AllowPanelAccess.Instance);
        phoneCtx.RequestServices = services;
        phoneCtx.Items[RelayHttpDispatcher.TrustedRelayDispatchKey] = RelayHttpDispatcher.TrustedMarker;
        phoneCtx.Items[PathAuthMiddleware.PhoneSessionIdItem] = "phone-sess-1";
        SupportSessionContext.AttachPrincipal(phoneCtx, TestPrincipal);

        Assert.False(PathAuthMiddleware.IsTrustedRelayDispatch(phoneCtx, out _));
        await pipeline(phoneCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, phoneCtx.Response.StatusCode);
        Assert.False(phoneCtx.Items.ContainsKey(PathAuthMiddleware.PhoneSessionIdItem));

        // 3. AllowPublic bypass rejection: SupportNever route marked AllowPublic (like /pair)
        //    still returns 403 to a support principal.
        var publicCtx = BuildContext("GET", "/pair", SupportCapabilityAccess.Never, AllowPublicAccess.Any);
        publicCtx.RequestServices = services;
        publicCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        SupportSessionContext.AttachPrincipal(publicCtx, TestPrincipal);

        await pipeline(publicCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, publicCtx.Response.StatusCode);

        // 4. Active support principal succeeds on View without populating desktop or phone markers.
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
    public async Task Forged_support_principal_without_sentinel_does_not_enter_support_lane()
    {
        var sessionState = new StubSupportSessionState(SupportSessionState.ActiveWriteGranted, TestPrincipal.SessionId);
        var (pipeline, _, _, services) = BuildAuthPipeline(sessionState);

        var ctx = BuildContext("GET", "/cooling/status", SupportCapabilityAccess.View);
        ctx.RequestServices = services;
        // Forged items without the internal TrustedDispatchMarker sentinel.
        ctx.Items[SupportSessionContext.PrincipalItem] = TestPrincipal;
        ctx.Items[SupportSessionContext.DispatchMarkerItem] = new object();

        await pipeline(ctx);

        // Falls through to normal auth and gets 401 Unauthorized, never 200.
        Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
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

    private sealed class StubSupportSessionState : ISupportSessionState
    {
        private int _bundles;
        private int _reports;

        public StubSupportSessionState(SupportSessionState state, string? activeSessionId)
        {
            State = state;
            ActiveSessionId = activeSessionId;
        }

        public SupportSessionState State { get; }
        public string? ActiveSessionId { get; }

        public bool TryConsumeDownloadQuota(string sessionId, SupportDownloadKind kind)
        {
            if (!string.Equals(sessionId, ActiveSessionId, StringComparison.Ordinal))
                return false;

            if (kind == SupportDownloadKind.SupportBundle)
            {
                if (_bundles >= ISupportSessionState.MaxBundlesPerSession)
                    return false;
                _bundles++;
                return true;
            }

            if (_reports >= ISupportSessionState.MaxReportsPerSession)
                return false;
            _reports++;
            return true;
        }
    }
}
