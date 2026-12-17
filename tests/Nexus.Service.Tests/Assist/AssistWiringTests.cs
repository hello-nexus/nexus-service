using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.Relay;
using Nexus.Service.Routes;
using Nexus.Service.Store;
using Nexus.Service.Tests.Integration;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistWiringTests : IClassFixture<NexusAppFactory>
{
    private static readonly string UserId = AssistSessionEndToEndTests.TestUserId;
    private readonly NexusAppFactory _factory;

    public AssistWiringTests(NexusAppFactory factory)
    {
        _factory = factory;
    }

    // =========================================================================
    // 1. DI Composition & Inert When Unprovisioned
    // =========================================================================

    [Fact]
    public void Service_starts_with_assist_host_registered()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var sp = _factory.Services;
        var coord = sp.GetService<AssistSessionCoordinator>();
        var eps = sp.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => (e.RoutePattern.RawText ?? "").StartsWith("/assist/", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.RoutePattern.RawText)
            .ToList();
        Assert.True(coord is not null, $"AssistSessionCoordinator is null! endpoints={string.Join(",", eps)}");

        Assert.NotNull(sp.GetService<AssistBrandLookup>());
        Assert.NotNull(sp.GetService<IDeviceIdentityKeyProvider>());
        Assert.NotNull(sp.GetService<ISmbiosProofChecker>());
        Assert.NotNull(sp.GetService<ILocalAuditChainStore>());
        Assert.NotNull(sp.GetService<IAssistApiClient>());
        Assert.NotNull(sp.GetService<ISupportRelayTransport>());
        Assert.NotNull(sp.GetService<IAppEligibilityChecker>());
        Assert.NotNull(sp.GetService<ISessionEnvironmentMonitor>());
        Assert.NotNull(sp.GetService<IApprovalService>());
        Assert.NotNull(sp.GetService<AssistSessionCoordinator>());
    }

    [Theory]
    [InlineData("GET", "/assist/status")]
    [InlineData("POST", "/assist/offers")]
    [InlineData("POST", "/assist/offers/cancel")]
    [InlineData("GET", "/assist/cobrowse")]
    [InlineData("POST", "/assist/session/end")]
    [InlineData("POST", "/assist/session/extend")]
    [InlineData("POST", "/assist/approval/decide")]
    [InlineData("GET", "/assist/receipts")]
    [InlineData("GET", "/assist/receipts/00000000-0000-0000-0000-000000000001/export")]
    [InlineData("GET", "/assist/apps/com.ibuypower.control/status")]
    [InlineData("POST", "/assist/apps/com.ibuypower.control/approve")]
    [InlineData("DELETE", "/assist/apps/com.ibuypower.control/approve")]
    public async Task Build_without_credential_returns_404_on_every_assist_route_even_for_desktop_caller(string method, string path)
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        using var factory = WithBuildCredential("");
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<TokenService>().Token;
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == "POST")
            req.Content = new StringContent("{\"appId\":\"com.ibuypower.control\"}", Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public void Every_assist_customer_route_is_LocalhostOnly_denylisted_and_never_AllowPanel_or_Public()
    {
        AssertAssistRegistrationMatchesBuildFlags();
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var assistEndpoints = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(ep => (ep.RoutePattern.RawText ?? "").StartsWith("/assist/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(assistEndpoints);

        foreach (var ep in assistEndpoints)
        {
            Assert.True(RemoteAssistDenylist.IsRouteDenied(ep.RoutePattern.RawText));
            Assert.NotNull(ep.Metadata.GetMetadata<LocalhostOnlyAccess>());
            Assert.Null(ep.Metadata.GetMetadata<AllowPanelAccess>());
            Assert.Null(ep.Metadata.GetMetadata<AllowPublicAccess>());
            // A browser WebSocket cannot send an Authorization header, so the co-browse socket alone takes ?token=.
            var takesQueryToken = string.Equals(ep.RoutePattern.RawText, "/assist/cobrowse", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(takesQueryToken, ep.Metadata.GetMetadata<AllowQueryTokenAccess>() is not null);
        }
    }

    // =========================================================================
    // 2. Proof of Absence of Dev Hooks Without DEV_TOOLS
    // =========================================================================

    [Fact]
    public void Dev_harness_types_exist_only_with_DEV_TOOLS_and_no_dev_routes_are_mapped()
    {
        var asm = typeof(AssistSessionCoordinator).Assembly;
        var devTypes = asm.GetTypes()
            .Where(t => t.FullName is not null && (
                t.FullName.Contains("AssistDev", StringComparison.Ordinal) ||
                t.FullName.Contains("DevApprovalService", StringComparison.Ordinal) ||
                t.FullName.Contains("DevAppEligibilityChecker", StringComparison.Ordinal)))
            .ToList();

        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var devRoutes = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(ep => (ep.RoutePattern.RawText ?? "").Contains("/assist/dev/", StringComparison.OrdinalIgnoreCase))
            .ToList();

#if DEV_TOOLS
        Assert.NotEmpty(devTypes);
#else
        Assert.Empty(devTypes);
#endif
        Assert.Empty(devRoutes);
    }

    // =========================================================================
    // 3. Provisioned Customer Route Caller Checks
    // =========================================================================

    [Theory]
    [InlineData("GET", "/assist/status")]
    [InlineData("POST", "/assist/offers")]
    [InlineData("POST", "/assist/offers/cancel")]
    [InlineData("GET", "/assist/cobrowse")]
    [InlineData("POST", "/assist/session/end")]
    [InlineData("POST", "/assist/session/extend")]
    [InlineData("POST", "/assist/approval/decide")]
    [InlineData("GET", "/assist/receipts")]
    [InlineData("GET", "/assist/receipts/00000000-0000-0000-0000-000000000001/export")]
    [InlineData("GET", "/assist/apps/com.ibuypower.control/status")]
    [InlineData("POST", "/assist/apps/com.ibuypower.control/approve")]
    [InlineData("DELETE", "/assist/apps/com.ibuypower.control/approve")]
    public async Task Provisioned_assist_routes_refuse_unauthenticated_lan_phone_panel_relay_support_and_opaque_origin(
        string method,
        string path)
    {
        AssertAssistRegistrationMatchesBuildFlags();
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var server = _factory.Server;
        var desktopToken = _factory.Services.GetRequiredService<TokenService>().Token;

        // 1. Unauthenticated loopback -> 401
        var unauthCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
        });
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthCtx.Response.StatusCode);

        // 2. Non-loopback (LAN) -> 404 (LocalhostOnly)
        var lanCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.42");
            ctx.Request.Host = new HostString("192.168.1.10", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = $"Bearer {desktopToken}";
        });
        Assert.Equal(StatusCodes.Status404NotFound, lanCtx.Response.StatusCode);

        // 3. Trusted Pair relay dispatch -> 403
        var relayCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Items[RelayHttpDispatcher.TrustedRelayDispatchKey] = RelayHttpDispatcher.TrustedMarker;
            ctx.Items[PathAuthMiddleware.PhoneSessionIdItem] = "phone-sess-1";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, relayCtx.Response.StatusCode);

        // 4. Opaque-origin SDK worker (Origin: null even with desktop token) -> 403
        var opaqueCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = $"Bearer {desktopToken}";
            ctx.Request.Headers.Origin = "null";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, opaqueCtx.Response.StatusCode);

        // 6. Paired phone session token -> 403
        var phoneToken = MintPhoneSessionToken(_factory.Services, "TestPhone");
        var phoneCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = $"Bearer {phoneToken}";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, phoneCtx.Response.StatusCode);

        // 7. Verified interactive desktop caller reaches the route (never 401/404-unprovisioned)
        var desktopCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = $"Bearer {desktopToken}";
            if (method == "POST")
            {
                ctx.Request.ContentType = "application/json";
                ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"appId\":\"com.ibuypower.control\"}"));
            }
        });
        Assert.NotEqual(StatusCodes.Status401Unauthorized, desktopCtx.Response.StatusCode);
        if (path == "/assist/status" || path == "/assist/receipts" || path == "/assist/offers/cancel" || path == "/assist/session/end" || path == "/assist/apps/com.ibuypower.control/approve" && method == "DELETE")
        {
            Assert.Equal(StatusCodes.Status200OK, desktopCtx.Response.StatusCode);
        }
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> WithBuildCredential(string credential) =>
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<AssistBuildCredential>();
            services.AddSingleton(new AssistBuildCredential(credential));
        }));

    [Fact]
    public async Task Provisioned_assist_route_refuses_PanelOnly_and_unverified_process_callers()
    {
        AssertAssistRegistrationMatchesBuildFlags();
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        // PanelOnly (adb executable) -> 403
        using var panelFactory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                services.RemoveAll<ILoopbackPeerResolver>();
                services.AddSingleton<ILoopbackPeerResolver>(new FixedPeerResolver(
                    new LoopbackPeerInfo(99999, "user-1", 1, IsAdmin: false, IsServiceUser: true, ExecutablePath: "/usr/bin/adb")));
            });
        });

        var panelToken = panelFactory.Services.GetRequiredService<TokenService>().Token;
        foreach (var panelPath in new[] { "/assist/status", "/assist/apps/com.ibuypower.control/status" })
        {
            var panelCtx = await panelFactory.Server.SendAsync(ctx =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                ctx.Request.Host = new HostString("localhost", 9400);
                ctx.Request.Method = "GET";
                ctx.Request.Path = panelPath;
                ctx.Request.Headers.Authorization = $"Bearer {panelToken}";
            });
            Assert.Equal(StatusCodes.Status403Forbidden, panelCtx.Response.StatusCode);

            // Query-string token auth must also be rejected on /assist/* (no AllowQueryTokenAccess).
            var queryTokenCtx = await panelFactory.Server.SendAsync(ctx =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                ctx.Request.Host = new HostString("localhost", 9400);
                ctx.Request.Method = "GET";
                ctx.Request.Path = panelPath;
                ctx.Request.QueryString = new QueryString($"?token={Uri.EscapeDataString(panelToken)}");
            });
            Assert.True(
                queryTokenCtx.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden,
                $"Expected 401/403 for query token on {panelPath}, got {queryTokenCtx.Response.StatusCode}");
        }

        // Unverified local tool (curl) -> 401
        using var curlFactory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                services.RemoveAll<ILoopbackPeerResolver>();
                services.AddSingleton<ILoopbackPeerResolver>(new FixedPeerResolver(
                    new LoopbackPeerInfo(99998, "user-1", 1, IsAdmin: false, IsServiceUser: true, ExecutablePath: "/usr/bin/curl")));
            });
        });

        var curlToken = curlFactory.Services.GetRequiredService<TokenService>().Token;
        var curlCtx = await curlFactory.Server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/assist/status";
            ctx.Request.Headers.Authorization = $"Bearer {curlToken}";
        });
        Assert.Equal(StatusCodes.Status401Unauthorized, curlCtx.Response.StatusCode);
    }

    // =========================================================================
    // 4. Every Eligibility Negative Case (PLAN.md 7.2)
    // =========================================================================

    [Fact]
    public void MarketplaceAppEligibilityChecker_enforces_every_positive_and_negative_case()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var userApps = Path.Combine(tempRoot, "user-apps");
            var bundledApps = Path.Combine(tempRoot, "bundled-apps");
            Directory.CreateDirectory(userApps);
            Directory.CreateDirectory(bundledApps);

            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storePubB64 = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var provenance = new StoreProvenanceStore(protectedDataRoot: tempRoot);
            var registry = new AppRegistry(() => new[]
            {
                new AppInstallPaths.Root(userApps, AppInstallPaths.Source.User),
                new AppInstallPaths.Root(bundledApps, AppInstallPaths.Source.Bundled),
            });

            var checker = new MarketplaceAppEligibilityChecker(registry, provenance, storePubB64);

            // Install valid Marketplace app files on disk
            const string appId = "com.ibuypower.control";
            const string version = "1.2.0";
            var appDir = WriteAppBundle(userApps, appId, version, supportAssist: true);
            var manifestHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(appDir, "manifest.json"));
            var archiveSha = new string('a', 64);
            var validSig = SignStoreArtifact(storeKey, appId, version, archiveSha);
            registry.Refresh();

            // Negative 1: Side-loaded (no provenance record) -> refused
            Assert.False(checker.IsAppEligible(appId, UserId, out var reason));
            Assert.Contains("provenance", reason!, StringComparison.OrdinalIgnoreCase);

            // Negative 2: Developer mode copy -> refused
            provenance.RecordMarketplaceInstall(appId, version, archiveSha, validSig, manifestHash, declaredSupportAssist: true, isDeveloperMode: true);
            Assert.False(checker.IsAppEligible(appId, UserId, out reason));
            Assert.Contains("Developer mode", reason!, StringComparison.OrdinalIgnoreCase);

            // Negative 3: Approve-on-update (Marketplace install with support.assist, not yet approved by user) -> refused
            provenance.RecordMarketplaceInstall(appId, version, archiveSha, validSig, manifestHash, declaredSupportAssist: true, isDeveloperMode: false);
            Assert.False(checker.IsAppEligible(appId, UserId, out reason));
            Assert.Contains("approved", reason!, StringComparison.OrdinalIgnoreCase);

            // Approved -> POSITIVE CASE!
            Assert.True(provenance.SetSupportAssistApproved(appId, UserId, approved: true));
            Assert.True(checker.IsAppEligible(appId, UserId, out reason), $"Expected eligible, got: {reason}");

            // Negative 4: Invalid StoreSignature -> refused
            provenance.RecordMarketplaceInstall(appId, version, archiveSha, "AAAA" + validSig[4..], manifestHash, declaredSupportAssist: true, isDeveloperMode: false);
            Assert.False(checker.IsAppEligible(appId, UserId, out reason));
            Assert.Contains("StoreSignature", reason!, StringComparison.OrdinalIgnoreCase);

            // Restore valid signature, then tamper manifest.json on disk (Developer edit) -> Negative 5: refused
            provenance.RecordMarketplaceInstall(appId, version, archiveSha, validSig, manifestHash, declaredSupportAssist: true, isDeveloperMode: false);
            Assert.True(checker.IsAppEligible(appId, UserId, out _));
            File.AppendAllText(Path.Combine(appDir, "manifest.json"), " ");
            Assert.False(checker.IsAppEligible(appId, UserId, out reason));
            Assert.Contains("digest", reason!, StringComparison.OrdinalIgnoreCase);

            // Negative 6: Bundled app (even with valid manifest) -> refused
            const string bundledId = "com.bundled.app";
            WriteAppBundle(bundledApps, bundledId, "1.0.0", supportAssist: true);
            registry.Refresh();
            Assert.False(checker.IsAppEligible(bundledId, UserId, out reason));
            Assert.Contains("bundled", reason!, StringComparison.OrdinalIgnoreCase);

            // Negative 7: Manifest without support.assist -> refused
            const string noCapId = "com.nocap.app";
            var noCapDir = WriteAppBundle(userApps, noCapId, "1.0.0", supportAssist: false);
            var noCapHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(noCapDir, "manifest.json"));
            var noCapSig = SignStoreArtifact(storeKey, noCapId, "1.0.0", archiveSha);
            provenance.RecordMarketplaceInstall(noCapId, "1.0.0", archiveSha, noCapSig, noCapHash, declaredSupportAssist: false);
            registry.Refresh();
            Assert.False(checker.IsAppEligible(noCapId, UserId, out reason));
            Assert.Contains("support.assist", reason!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // 5. Windows Fail-Closed Check (Requirement 5)
    // =========================================================================

    [Fact]
    public async Task Windows_refuses_offers_when_environment_monitor_is_null()
    {
        var tempRoot = CreateTempDir();
        try
        {
            using var keyProvider = new ProtectedFileDeviceIdentityKeyStore(tempRoot);
            var auditStore = new LocalAuditChainStore(keyProvider, tempRoot);
            using var authMgr = new SupportSessionManager();
            var options = new AssistCoordinatorOptions("2.0.0", new string('0', 40), "cred");
            var smbios = new SmbiosProofChecker(() => ("iBUYPOWER", "Y70"));
            var apiClient = new ThrowingAssistApiClient();
            var relay = new ThrowingRelayTransport();

            // Windows + NullSessionEnvironmentMonitor -> refused
            await using var coordNullMonitor = new AssistSessionCoordinator(
                keyProvider, smbios, auditStore, apiClient, relay, authMgr, options,
                multiplexHub: null,
                uiSink: NullSupportHostUiSink.Instance,
                approval: new DummyApprovalService(),
                environmentMonitor: NullSessionEnvironmentMonitor.Instance,
                appEligibility: new AlwaysEligibleChecker(),
                clock: new FixedAssistClock(1_780_000_000L),
                isWindows: () => true);

            var r1 = await coordNullMonitor.StartOfferAsync("com.ibuypower.control");
            Assert.False(r1.Succeeded);
            Assert.Contains("environment monitor", r1.FailureReason!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // 6. Receipts List & Export + Approve-on-Update Flow
    // =========================================================================

    [Fact]
    public async Task Provisioned_receipts_list_and_export_return_signed_receipt_for_desktop_caller()
    {
        AssertAssistRegistrationMatchesBuildFlags();
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            using var keyProvider = new ProtectedFileDeviceIdentityKeyStore(tempRoot);
            var auditStore = new LocalAuditChainStore(keyProvider, tempRoot);
            var localSessionId = Guid.NewGuid().ToString("D");
            var sessionId = Guid.NewGuid().ToString("D");
            auditStore.StartSession(localSessionId, new AuditEntryInput(
                EventType: AuditEventTypes.OfferCreated,
                TimestampMonoMs: 1000,
                TimestampUtcMs: 1_780_000_000_000UL,
                SessionId: sessionId,
                RedactedSummary: $"brand=ibuypower;locator=1234;owner={AuditReceiptOwner.Tag(UserId)}"));
            auditStore.FinalizeSession(localSessionId, 2000, 1_780_000_001_000UL, sessionId, null, "customer_end");

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<ILocalAuditChainStore>();
                    services.AddSingleton<ILocalAuditChainStore>(auditStore);
                });
            });

            using var client = factory.CreateClient();
            var token = factory.Services.GetRequiredService<TokenService>().Token;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var listResp = await client.GetAsync("/assist/receipts");
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var listJson = await listResp.Content.ReadAsStringAsync();
            Assert.Contains(localSessionId, listJson, StringComparison.Ordinal);
            Assert.Contains("customer_end", listJson, StringComparison.Ordinal);

            using var exportResp = await client.GetAsync($"/assist/receipts/{localSessionId}/export");
            Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
            var exportJson = await exportResp.Content.ReadAsStringAsync();
            Assert.Contains(localSessionId, exportJson, StringComparison.Ordinal);
            Assert.Contains("checkpoints", exportJson, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void StoreProvenanceStore_requires_approve_on_update_when_support_assist_is_newly_added()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var store = new StoreProvenanceStore(tempRoot);
            const string appId = "com.ibuypower.control";
            string? revokedReason = null;
            store.CapabilityRevokedOrRemoved += (id, reason, _) => { if (id == appId) revokedReason = reason; };

            // v1 does not declare support.assist -> zero provenance record and zero disk I/O
            store.RecordMarketplaceInstall(appId, "1.0.0", new string('a', 64), "sig1", new string('b', 64), declaredSupportAssist: false);
            Assert.False(store.TryGet(appId, out _));
            Assert.False(File.Exists(Path.Combine(tempRoot, "assist", "store-provenance.json")));

            // Auto-update to v2 adds support.assist -> MUST NOT be auto-approved
            store.RecordMarketplaceInstall(appId, "1.1.0", new string('c', 64), "sig2", new string('d', 64), declaredSupportAssist: true);
            Assert.True(store.TryGet(appId, out var v2));
            Assert.False(v2!.IsSupportAssistApprovedBy(UserId));

            // Explicit user approval enables it
            Assert.True(store.SetSupportAssistApproved(appId, UserId, approved: true));
            Assert.True(store.TryGet(appId, out var v2Approved));
            Assert.True(v2Approved!.IsSupportAssistApprovedBy(UserId));

            // Routine update to v3 that keeps support.assist preserves approval
            store.RecordMarketplaceInstall(appId, "1.2.0", new string('e', 64), "sig3", new string('f', 64), declaredSupportAssist: true);
            Assert.True(store.TryGet(appId, out var v3));
            Assert.True(v3!.IsSupportAssistApprovedBy(UserId));

            // Withdrawing approval fires revocation event
            Assert.True(store.SetSupportAssistApproved(appId, UserId, approved: false));
            Assert.Equal("capability_revoked", revokedReason);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // 8. Regression: Normal Desktop, Phone, Panel, and Pair Remote Unchanged
    // =========================================================================

    [Fact]
    public async Task Regression_normal_desktop_phone_panel_and_pair_remote_paths_are_unchanged()
    {
        var server = _factory.Server;
        var desktopToken = _factory.Services.GetRequiredService<TokenService>().Token;
        var phoneToken = MintPhoneSessionToken(_factory.Services, "RegressionPhone");

        // 1. Desktop caller on /ping and desktop-only route (/cooling/status)
        var pingCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/ping";
            ctx.Request.Headers.Authorization = $"Bearer {desktopToken}";
        });
        Assert.Equal(StatusCodes.Status200OK, pingCtx.Response.StatusCode);

        var desktopCoolingCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/cooling/status";
            ctx.Request.Headers.Authorization = $"Bearer {desktopToken}";
        });
        Assert.Equal(StatusCodes.Status200OK, desktopCoolingCtx.Response.StatusCode);

        // 2. Paired phone session on AllowPanel route (/cooling/status) -> 200 OK
        var phoneCoolingCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/cooling/status";
            ctx.Request.Headers.Authorization = $"Bearer {phoneToken}";
        });
        Assert.Equal(StatusCodes.Status200OK, phoneCoolingCtx.Response.StatusCode);

        // 3. Trusted Pair remote relay dispatch on AllowPanel route -> 200 OK
        var relayCoolingCtx = await server.SendAsync(ctx =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Host = new HostString("localhost", 9400);
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/cooling/status";
            ctx.Items[RelayHttpDispatcher.TrustedRelayDispatchKey] = RelayHttpDispatcher.TrustedMarker;
            ctx.Items[PathAuthMiddleware.PhoneSessionIdItem] = "regression-phone-session";
        });
        Assert.Equal(StatusCodes.Status200OK, relayCoolingCtx.Response.StatusCode);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string MintPhoneSessionToken(IServiceProvider services, string deviceName)
    {
        var store = services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
        var rawToken = "phone-tok-" + Guid.NewGuid().ToString("N");
        var hash = AssistControlMessages.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Update(s =>
        {
            s.Auth ??= new Nexus.Service.Persistence.AuthSettings();
            s.Auth.PanelPhoneSessions.Add(new Nexus.Service.Persistence.PanelPhoneSessionToken
            {
                Id = "sess-" + Guid.NewGuid().ToString("N"),
                Hash = hash,
                Name = deviceName,
                CreatedAt = nowMs,
                LastSeenAt = nowMs,
                ClaimedOverHttps = true,
            });
        });
        return rawToken;
    }

    private static bool ShouldAssistBeRegisteredInCurrentBuild()
    {
#if DEV_TOOLS
        return true;
#else
        return Nexus.Service.Common.ClientCredential.IsOfficial;
#endif
    }

    private void AssertAssistRegistrationMatchesBuildFlags()
    {
        var coordinator = _factory.Services.GetService<AssistSessionCoordinator>();
        if (ShouldAssistBeRegisteredInCurrentBuild())
        {
            Assert.NotNull(coordinator);
        }
        else
        {
            Assert.Null(coordinator);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-assist-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static string WriteAppBundle(string root, string appId, string version, bool supportAssist)
    {
        var dir = Path.Combine(root, appId);
        Directory.CreateDirectory(dir);
        var capJson = supportAssist ? "{\"support.assist\":true}" : "{}";
        var manifestJson = $"{{\"schema\":\"nexus.app/1\",\"id\":\"{appId}\",\"name\":\"Test App\",\"version\":\"{version}\",\"runtime\":\"sdk\",\"capabilities\":{capJson}}}";
        File.WriteAllText(Path.Combine(dir, "manifest.json"), manifestJson);
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default {};");
        return dir;
    }

    private static string SignStoreArtifact(ECDsa key, string appId, string version, string sha256)
    {
        var msg = StoreSignature.Message(appId, version, sha256);
        var sig = key.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(sig);
    }

    private sealed class FixedAssistClock : IAssistClock
    {
        private readonly long _unixSec;
        public FixedAssistClock(long unixSec) => _unixSec = unixSec;
        public long UtcNowUnixSeconds => _unixSec;
        public ulong UtcNowUnixMs => (ulong)_unixSec * 1000UL;
        public long MonotonicNowSeconds => 1000L;
        public ulong MonotonicNowMs => 1_000_000UL;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    }

    private sealed class FixedPeerResolver : ILoopbackPeerResolver
    {
        private readonly LoopbackPeerInfo _peer;
        public FixedPeerResolver(LoopbackPeerInfo peer) => _peer = peer;
        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            peer = _peer;
            return true;
        }
    }

    private sealed class DummyApprovalService : IApprovalService
    {
        public void ShowIdentityPrompt(IdentityPromptRequest request) { }
        public void CancelPrompt(string approvalId, string reason) { }
    }

    private sealed class DummyEnvironmentMonitor : ISessionEnvironmentMonitor
    {
        public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered { add { } remove { } }
    }

    private sealed class AlwaysEligibleChecker : IAppEligibilityChecker
    {
        public bool IsAppEligible(string appId, string userId, out string? failureReason)
        {
            failureReason = null;
            return true;
        }
    }

    private sealed class ThrowingAssistApiClient : IAssistApiClient
    {
        public Task<AssistBrand?> GetBrandAsync(string appId, CancellationToken ct) => throw new InvalidOperationException("Should not reach API");
        public Task<AssistChallengeResponse> RequestOfferChallengeAsync(string brandId, string deviceKeyFp, CancellationToken ct) => throw new InvalidOperationException("Should not reach API");
        public Task<AssistCreateOfferResponse> CreateOfferAsync(AssistCreateOfferRequest request, CancellationToken ct) => throw new InvalidOperationException("Should not reach API");
        public Task<AssistChallengeResponse> RequestOfferCancelChallengeAsync(string sessionId, CancellationToken ct) => throw new InvalidOperationException();
        public Task CancelOfferAsync(string sessionId, byte[] challenge, byte[] cancelSig, CancellationToken ct) => throw new InvalidOperationException();
        public Task<AssistChallengeResponse> RequestOfferBurnChallengeAsync(string sessionId, CancellationToken ct) => throw new InvalidOperationException();
        public Task BurnOfferAsync(string sessionId, byte[] challenge, byte[] burnSig, CancellationToken ct) => throw new InvalidOperationException();
        public Task<AssistChallengeResponse> RequestActivateChallengeAsync(string sessionId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<AssistActivateResponse> ActivateSessionAsync(string sessionId, byte[] activateChallenge, byte[] activateSig, CancellationToken ct) => throw new InvalidOperationException();
        public Task<AssistChallengeResponse> RequestDeviceEndChallengeAsync(string sessionId, CancellationToken ct) => throw new InvalidOperationException();
        public Task EndSessionByDeviceAsync(string sessionId, string endReason, byte[] endChallenge, byte[] deviceEndSig, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class ThrowingRelayTransport : ISupportRelayTransport
    {
        public Task<ISupportRelayConnection> ConnectHostAsync(string relayUrl, SupportRelayHostAuth auth, CancellationToken ct)
            => throw new InvalidOperationException("Should not reach relay");
    }
}
