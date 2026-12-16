using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.FocusModes;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Sensors;
using Nexus.Service.Store;
using Nexus.Service.Tests.Integration;
using Nexus.Service.Widgets;
#if DEV_TOOLS
using Nexus.Service.Assist.Dev;
#endif

namespace Nexus.Service.Tests.Assist;

/// <summary>
/// Comprehensive fix-pass tests for Phase 1 service wiring:
/// H1, H2, H3, H4, M1, M2, M3, L1, L2, and Untested Rules 1 to 8 from the independent review.
/// </summary>
public sealed class AssistWiringFixPassTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public AssistWiringFixPassTests(NexusAppFactory factory) => _factory = factory;

    // =========================================================================
    // H1 & Untested Rule 5: StoreInstaller / AppInstaller <-> StoreProvenanceStore
    // =========================================================================

    [Fact]
    public async Task H1_Non_assist_app_install_writes_no_provenance_file_and_update_dropping_assist_removes_record()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var userRoot = Path.Combine(tempRoot, "user-apps");
            Directory.CreateDirectory(userRoot);
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());

            var registry = new AppRegistry(() => new[] { new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User) });
            var provenance = new StoreProvenanceStore(tempRoot);
            var provenancePath = Path.Combine(tempRoot, "assist", "store-provenance.json");

            // 1. Install a normal non-assist app -> NO provenance file written.
            var normalZip = BuildSignedAppZip("com.example.normal", "1.0.0", supportAssist: false);
            var normalSha = Convert.ToHexString(SHA256.HashData(normalZip)).ToLowerInvariant();
            var normalSig = SignStoreArtifact(storeKey, "com.example.normal", "1.0.0", normalSha);

            var artifacts = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [$"/apps/com.example.normal/1.0.0.nexus-app"] = normalZip,
            };
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                if (artifacts.TryGetValue(req.RequestUri!.AbsolutePath, out var bytes))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var installer = new StoreInstaller(http, registry, () => userRoot, spki, telemetry: null, provenance: provenance);
            var normalRes = await installer.InstallAsync(
                new StoreInstallRequest { AppId = "com.example.normal", Version = "1.0.0", Sha256 = normalSha, Signature = normalSig },
                CancellationToken.None);

            Assert.True(normalRes.Ok, normalRes.Reason);
            Assert.True(registry.TryGet("com.example.normal", out _));
            Assert.False(provenance.TryGet("com.example.normal", out _));
            Assert.False(File.Exists(provenancePath));

            // 2. Install an assist-capable app -> provenance record IS written (unapproved).
            var assistV1Zip = BuildSignedAppZip("com.ibuypower.control", "1.0.0", supportAssist: true);
            var assistV1Sha = Convert.ToHexString(SHA256.HashData(assistV1Zip)).ToLowerInvariant();
            var assistV1Sig = SignStoreArtifact(storeKey, "com.ibuypower.control", "1.0.0", assistV1Sha);
            artifacts["/apps/com.ibuypower.control/1.0.0.nexus-app"] = assistV1Zip;

            var assistRes = await installer.InstallAsync(
                new StoreInstallRequest { AppId = "com.ibuypower.control", Version = "1.0.0", Sha256 = assistV1Sha, Signature = assistV1Sig },
                CancellationToken.None);
            Assert.True(assistRes.Ok, assistRes.Reason);
            Assert.True(File.Exists(provenancePath));
            Assert.True(provenance.TryGet("com.ibuypower.control", out var rec));
            Assert.False(rec!.SupportAssistApproved);
            Assert.True(provenance.SetSupportAssistApproved("com.ibuypower.control", approved: true));

            // 3. Update that drops support.assist -> record removed and revocation event fired.
            string? revokedReason = null;
            provenance.CapabilityRevokedOrRemoved += (id, reason) => { if (id == "com.ibuypower.control") revokedReason = reason; };
            var assistV2Zip = BuildSignedAppZip("com.ibuypower.control", "1.1.0", supportAssist: false);
            var assistV2Sha = Convert.ToHexString(SHA256.HashData(assistV2Zip)).ToLowerInvariant();
            var assistV2Sig = SignStoreArtifact(storeKey, "com.ibuypower.control", "1.1.0", assistV2Sha);
            artifacts["/apps/com.ibuypower.control/1.1.0.nexus-app"] = assistV2Zip;

            var updateRes = await installer.UpdateAsync(
                new StoreInstallRequest { AppId = "com.ibuypower.control", Version = "1.1.0", Sha256 = assistV2Sha, Signature = assistV2Sig },
                CancellationToken.None);
            Assert.True(updateRes.Ok, updateRes.Reason);
            Assert.False(provenance.TryGet("com.ibuypower.control", out _));
            Assert.Equal("capability_revoked", revokedReason);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task H1_Locked_or_unwritable_provenance_leaves_install_update_sideload_and_uninstall_identical_to_main()
    {
        var tempRoot = CreateTempDir();
        try
        {
            // 1. Install while provRoot is WRITABLE so _records actually contains the app.
            var userRoot = Path.Combine(tempRoot, "user-apps");
            var bundledRoot = Path.Combine(tempRoot, "bundled-apps");
            var provRoot = Path.Combine(tempRoot, "prov-root");
            Directory.CreateDirectory(userRoot);
            Directory.CreateDirectory(bundledRoot);
            Directory.CreateDirectory(provRoot);

            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var registry = new AppRegistry(() => new[]
            {
                new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User),
                new AppInstallPaths.Root(bundledRoot, AppInstallPaths.Source.Bundled),
            });
            var provenance = new StoreProvenanceStore(provRoot);

            var v1Zip = BuildSignedAppZip("com.ibuypower.control", "1.0.0", supportAssist: true);
            var v1Sha = Convert.ToHexString(SHA256.HashData(v1Zip)).ToLowerInvariant();
            var v1Sig = SignStoreArtifact(storeKey, "com.ibuypower.control", "1.0.0", v1Sha);

            var v2Zip = BuildSignedAppZip("com.ibuypower.control", "1.1.0", supportAssist: true);
            var v2Sha = Convert.ToHexString(SHA256.HashData(v2Zip)).ToLowerInvariant();
            var v2Sig = SignStoreArtifact(storeKey, "com.ibuypower.control", "1.1.0", v2Sha);

            var artifacts = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["/apps/com.ibuypower.control/1.0.0.nexus-app"] = v1Zip,
                ["/apps/com.ibuypower.control/1.1.0.nexus-app"] = v2Zip,
            };
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                if (artifacts.TryGetValue(req.RequestUri!.AbsolutePath, out var bytes))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var storeInstaller = new StoreInstaller(http, registry, () => userRoot, spki, telemetry: null, provenance: provenance);
            var appInstaller = new AppInstaller(registry, new OemInfo(), telemetry: null, userRootOverride: () => userRoot, provenance: provenance);

            // Seed provenance while writable so _records has com.ibuypower.control.
            var seedRes = await storeInstaller.InstallAsync(
                new StoreInstallRequest { AppId = "com.ibuypower.control", Version = "1.0.0", Sha256 = v1Sha, Signature = v1Sig },
                CancellationToken.None);
            Assert.True(seedRes.Ok, seedRes.Reason);
            Assert.True(provenance.TryGet("com.ibuypower.control", out _));

            // Now replace provRoot/assist with a regular FILE so every subsequent SaveLocked() throws IOException!
            Directory.Delete(Path.Combine(provRoot, "assist"), recursive: true);
            File.WriteAllText(Path.Combine(provRoot, "assist"), "blocker-file");

            // 2. Update succeeds despite unwritable provenance; assist fails closed (record removed).
            var updateRes = await storeInstaller.UpdateAsync(
                new StoreInstallRequest { AppId = "com.ibuypower.control", Version = "1.1.0", Sha256 = v2Sha, Signature = v2Sig },
                CancellationToken.None);
            Assert.True(updateRes.Ok, updateRes.Reason);
            Assert.True(registry.TryGet("com.ibuypower.control", out var installedV2));
            Assert.Equal("1.1.0", installedV2.Manifest.Version);
            Assert.False(provenance.TryGet("com.ibuypower.control", out _));

            // 3. Uninstall via AppInstaller with a POPULATED provenance store whose SaveLocked() throws!
            var provRootUninstall = Path.Combine(tempRoot, "prov-uninstall");
            Directory.CreateDirectory(provRootUninstall);
            var provUninstall = new StoreProvenanceStore(provRootUninstall);
            provUninstall.RecordMarketplaceInstall("com.ibuypower.control", "1.1.0", v2Sha, v2Sig, new string('d', 64), declaredSupportAssist: true);
            Assert.True(provUninstall.TryGet("com.ibuypower.control", out _));
            Directory.Delete(Path.Combine(provRootUninstall, "assist"), recursive: true);
            File.WriteAllText(Path.Combine(provRootUninstall, "assist"), "blocker-file");

            var appInstallerUninstall = new AppInstaller(registry, new OemInfo(), telemetry: null, userRootOverride: () => userRoot, provenance: provUninstall);
            var uninstallRes = appInstallerUninstall.Uninstall("com.ibuypower.control");
            Assert.False(uninstallRes.Installed);
            Assert.Null(uninstallRes.Error);
            Assert.False(Directory.Exists(Path.Combine(userRoot, "com.ibuypower.control")));
            Assert.False(provUninstall.TryGet("com.ibuypower.control", out _));

            // 4. Side-load via AppInstaller.Install with a POPULATED provenance store whose SaveLocked() throws!
            var provRootSideload = Path.Combine(tempRoot, "prov-sideload");
            Directory.CreateDirectory(provRootSideload);
            var provSideload = new StoreProvenanceStore(provRootSideload);
            provSideload.RecordMarketplaceInstall("com.ibuypower.control", "1.1.0", v2Sha, v2Sig, new string('e', 64), declaredSupportAssist: true);
            Assert.True(provSideload.TryGet("com.ibuypower.control", out _));
            Directory.Delete(Path.Combine(provRootSideload, "assist"), recursive: true);
            File.WriteAllText(Path.Combine(provRootSideload, "assist"), "blocker-file");

            WriteTestApp(bundledRoot, "com.ibuypower.control", "2.0.0", supportAssist: true);
            registry.Refresh();
            var appInstallerSideload = new AppInstaller(registry, new OemInfo(), telemetry: null, userRootOverride: () => userRoot, provenance: provSideload);
            var sideloadRes = appInstallerSideload.Install("com.ibuypower.control");
            Assert.True(sideloadRes.Installed, sideloadRes.Error);
            Assert.Null(sideloadRes.Error);
            Assert.False(provSideload.TryGet("com.ibuypower.control", out _));

            // 5. Fresh install into an unwritable provenance store also succeeds and fails closed for assist.
            var freshInstaller = new StoreInstaller(http, registry, () => userRoot, spki, telemetry: null, provenance: provenance);
            var freshInstallRes = await freshInstaller.InstallAsync(
                new StoreInstallRequest { AppId = "com.ibuypower.control", Version = "1.0.0", Sha256 = v1Sha, Signature = v1Sig },
                CancellationToken.None);
            Assert.True(freshInstallRes.Ok, freshInstallRes.Reason);
            Assert.False(provenance.TryGet("com.ibuypower.control", out _));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // H2 & Untested Rule 3: POST/DELETE /assist/apps/{appId}/approve
    // =========================================================================

    [Fact]
    public async Task H2_Post_approve_refuses_invalid_id_sideloaded_tampered_manifest_and_not_in_loaded_directory()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            var userRoot = Path.Combine(tempRoot, "user-apps");
            Directory.CreateDirectory(userRoot);
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storeSpki = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var clock = new FixedClock(1_780_000_000L);

            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);
            var signedDir = CreateSignedDirectory(dirKey, "dir-1", apiKey, version: 1, now: clock.UtcNowUnixSeconds, entryPointAppId: "com.ibuypower.control");
            Assert.True(dirService.ApplySignedDirectory(signedDir, clock.UtcNowUnixSeconds).IsValid);

            var provenance = new StoreProvenanceStore(tempRoot);

            // Side-loaded app (in userRoot, no provenance)
            WriteTestApp(userRoot, "com.example.sideload", "1.0.0", supportAssist: true);

            // Tampered app (has provenance, then manifest.json modified on disk)
            var tamperedDir = WriteTestApp(userRoot, "com.ibuypower.tampered", "1.0.0", supportAssist: true);
            var tamperedHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(tamperedDir, "manifest.json"));
            var shaA = new string('a', 64);
            provenance.RecordMarketplaceInstall("com.ibuypower.tampered", "1.0.0", shaA, SignStoreArtifact(storeKey, "com.ibuypower.tampered", "1.0.0", shaA), tamperedHash, declaredSupportAssist: true);
            File.AppendAllText(Path.Combine(tamperedDir, "manifest.json"), " ");

            // Valid Marketplace app NOT in loaded brand directory
            var unlistedDir = WriteTestApp(userRoot, "com.other.unlisted", "1.0.0", supportAssist: true);
            var unlistedHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(unlistedDir, "manifest.json"));
            var shaB = new string('b', 64);
            provenance.RecordMarketplaceInstall("com.other.unlisted", "1.0.0", shaB, SignStoreArtifact(storeKey, "com.other.unlisted", "1.0.0", shaB), unlistedHash, declaredSupportAssist: true);

            // Valid Marketplace app IN loaded brand directory
            var validDir = WriteTestApp(userRoot, "com.ibuypower.control", "1.0.0", supportAssist: true);
            var validHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(validDir, "manifest.json"));
            var shaC = new string('c', 64);
            provenance.RecordMarketplaceInstall("com.ibuypower.control", "1.0.0", shaC, SignStoreArtifact(storeKey, "com.ibuypower.control", "1.0.0", shaC), validHash, declaredSupportAssist: true);

            var registry = new AppRegistry(() => new[] { new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User) });
            var checker = new MarketplaceAppEligibilityChecker(registry, provenance, dirService, clock, storeSpki);

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(dirService);
                    services.RemoveAll<IAssistClock>();
                    services.AddSingleton<IAssistClock>(clock);
                    services.RemoveAll<StoreProvenanceStore>();
                    services.AddSingleton(provenance);
                    services.RemoveAll<MarketplaceAppEligibilityChecker>();
                    services.AddSingleton(checker);
                    services.RemoveAll<IAppEligibilityChecker>();
                    services.AddSingleton<IAppEligibilityChecker>(checker);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. Invalid appId -> 400
            using var badIdResp = await client.PostAsync("/assist/apps/invalid!id/approve", null);
            Assert.Equal(HttpStatusCode.BadRequest, badIdResp.StatusCode);

            // 2. Side-loaded app -> 403
            using var sideloadResp = await client.PostAsync("/assist/apps/com.example.sideload/approve", null);
            Assert.Equal(HttpStatusCode.Forbidden, sideloadResp.StatusCode);

            // 3. Tampered manifest -> 403
            using var tamperedResp = await client.PostAsync("/assist/apps/com.ibuypower.tampered/approve", null);
            Assert.Equal(HttpStatusCode.Forbidden, tamperedResp.StatusCode);

            // 4. Not in loaded brand directory -> 403
            using var unlistedResp = await client.PostAsync("/assist/apps/com.other.unlisted/approve", null);
            Assert.Equal(HttpStatusCode.Forbidden, unlistedResp.StatusCode);
            Assert.True(provenance.TryGet("com.other.unlisted", out var unlistedProv));
            Assert.False(unlistedProv!.SupportAssistApproved);

            // 5. Valid Marketplace app in loaded brand directory -> 200
            using var okResp = await client.PostAsync("/assist/apps/com.ibuypower.control/approve", null);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.True(provenance.TryGet("com.ibuypower.control", out var validProv));
            Assert.True(validProv!.SupportAssistApproved);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

#if DEV_TOOLS
    [Fact]
    public async Task Dev_eligible_sideloaded_app_reports_verified_and_approves_in_memory_while_other_sideloads_stay_refused()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            var userRoot = Path.Combine(tempRoot, "user-apps");
            Directory.CreateDirectory(userRoot);
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storeSpki = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var clock = new FixedClock(1_780_000_000L);

            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);
            var signedDir = CreateSignedDirectory(dirKey, "dir-1", apiKey, version: 1, now: clock.UtcNowUnixSeconds, entryPointAppId: "com.ibuypower.control");
            Assert.True(dirService.ApplySignedDirectory(signedDir, clock.UtcNowUnixSeconds).IsValid);

            var provenance = new StoreProvenanceStore(tempRoot);
            WriteTestApp(userRoot, "com.ibuypower.control", "1.0.0", supportAssist: true);
            WriteTestApp(userRoot, "com.example.sideload", "1.0.0", supportAssist: true);

            var registry = new AppRegistry(() => new[] { new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User) });
            var marketplace = new MarketplaceAppEligibilityChecker(registry, provenance, dirService, clock, storeSpki);
            var devChecker = new DevAppEligibilityChecker(marketplace, dirService, clock, "com.ibuypower.control");

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(dirService);
                    services.RemoveAll<IAssistClock>();
                    services.AddSingleton<IAssistClock>(clock);
                    services.RemoveAll<StoreProvenanceStore>();
                    services.AddSingleton(provenance);
                    services.RemoveAll<MarketplaceAppEligibilityChecker>();
                    services.AddSingleton(marketplace);
                    services.RemoveAll<IAppEligibilityChecker>();
                    services.AddSingleton<IAppEligibilityChecker>(devChecker);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            async Task<(bool Verified, bool Approved)> StatusAsync()
            {
                using var resp = await client.GetAsync("/assist/apps/com.ibuypower.control/status");
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                return (doc.RootElement.GetProperty("marketplaceVerified").GetBoolean(), doc.RootElement.GetProperty("approved").GetBoolean());
            }

            Assert.Equal((true, false), await StatusAsync());
            Assert.False(devChecker.IsLocallyEligible("com.ibuypower.control", out _));

            using (var okResp = await client.PostAsync("/assist/apps/com.ibuypower.control/approve", null))
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Equal((true, true), await StatusAsync());
            Assert.True(devChecker.IsLocallyEligible("com.ibuypower.control", out _));
            Assert.False(provenance.TryGet("com.ibuypower.control", out _));

            using (var otherResp = await client.PostAsync("/assist/apps/com.example.sideload/approve", null))
                Assert.Equal(HttpStatusCode.Forbidden, otherResp.StatusCode);

            using (var revokeResp = await client.DeleteAsync("/assist/apps/com.ibuypower.control/approve"))
                Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);
            Assert.Equal((true, false), await StatusAsync());
            Assert.False(devChecker.IsLocallyEligible("com.ibuypower.control", out _));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }
#endif

    [Fact]
    public async Task H2_Delete_approve_ends_active_session_end_to_end()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var provenance = new StoreProvenanceStore(tempRoot);
            provenance.RecordMarketplaceInstall(
                "com.ibuypower.control",
                "1.0.0",
                new string('a', 64),
                "sig",
                new string('b', 64),
                declaredSupportAssist: true,
                explicitUserInstallApproval: true);

            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
            env.Coordinator.AttachProvenanceStore(provenance);

            var (_, _) = await env.StartActiveSessionAsync();
            Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

            // Revoking approval (the exact action DELETE /assist/apps/{appId}/approve performs) ends the live session.
            Assert.True(provenance.SetSupportAssistApproved("com.ibuypower.control", approved: false));
            await env.WaitForEndedAsync("app_capability_revoked");
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // H3: TOCTOU between app eligibility check and offer commit / activation
    // =========================================================================

    [Fact]
    public async Task H3_Revocation_while_StartOfferAsync_in_flight_aborts_offer()
    {
        var eligibility = new ToggleEligibilityChecker { IsEligible = true };
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(eligibilityOverride: eligibility);

        var enteredCreateOffer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreateOffer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Api.OnCreateOfferCancellableAsync = async ct =>
        {
            enteredCreateOffer.TrySetResult();
            await releaseCreateOffer.Task.WaitAsync(ct);
        };

        var startTask = env.Coordinator.StartOfferAsync("com.ibuypower.control");
        await enteredCreateOffer.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Revoke capability while StartOfferAsync is in flight (state is still Off).
        eligibility.IsEligible = false;
        env.Coordinator.NotifyAppCapabilityRevokedOrRemoved("com.ibuypower.control", removed: false);
        releaseCreateOffer.TrySetResult();

        var res = await startTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(res.Succeeded);
        Assert.Equal(AssistProtocolState.Off, env.Coordinator.State);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
    }

    [Fact]
    public async Task H3_Revocation_while_SubmitIdentityDecisionAsync_in_flight_prevents_ActiveConnected()
    {
        var eligibility = new ToggleEligibilityChecker { IsEligible = true };
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(eligibilityOverride: eligibility);

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();

        var enteredActivate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActivate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Api.OnActivateSessionAsync = async ct =>
        {
            enteredActivate.TrySetResult();
            await releaseActivate.Task.WaitAsync(ct);
        };

        var decisionTask = env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true);
        await enteredActivate.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Flip eligibility to false while ActivateSessionAsync is in flight.
        eligibility.IsEligible = false;
        releaseActivate.TrySetResult();

        var accepted = await decisionTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(accepted);
        await env.WaitForEndedAsync();
    }

    // =========================================================================
    // H4 & Untested Rule 2: Extension PENDING_COMMIT retry, lease confirm, 4xx, headroom
    // =========================================================================

    [Fact]
    public async Task H4_Ambiguous_extension_failure_retains_PENDING_COMMIT_and_reordered_lease_update_confirms_it()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        var (offerRes, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        long expectedNewMax = 0;
        env.Api.OnExtendSessionAsync = (_, envelopeBytes, _) =>
        {
            var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
            using var doc = JsonDocument.Parse(payload);
            expectedNewMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
            // Simulate lost HTTP response after nexus-api committed.
            throw new HttpRequestException("Simulated connection reset after server commit.");
        };

        var failRes = await env.Coordinator.ExtendSessionByCustomerAsync();
        Assert.False(failRes.Succeeded);
        Assert.True(expectedNewMax > 0);
        // Not yet confirmed, so Extended is still false.
        Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);

        // Reordered K_api-signed lease_update carrying the pending max_session_exp confirms PENDING_COMMIT!
        env.Clock.AdvanceSeconds(10);
        var confirmingLease = env.Api.MintLease(
            offerRes.Code!.SessionId,
            console.ConsoleKeyFpHex,
            seq: 2,
            iat: env.Clock.UtcNowUnixSeconds,
            maxSessionExpOverride: expectedNewMax);
        await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(confirmingLease));

        await env.WaitForAsync(() => env.Coordinator.GetHostStatusSnapshot().Extended, "extension confirmed");
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Second extension MUST be refused.
        var secondRes = await env.Coordinator.ExtendSessionByCustomerAsync();
        Assert.False(secondRes.Succeeded);
    }

    [Fact]
    public async Task H4_Ambiguous_failure_retries_with_identical_ext_nonce_and_definitive_4xx_clears_pending()
    {
        // Part 1: 503 ambiguous failure -> retry sends exact same ext_nonce and succeeds.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

            var seenNonces = new List<string>();
            var attempt = 0;
            env.Api.OnExtendSessionAsync = (_, envelopeBytes, _) =>
            {
                var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
                using var doc = JsonDocument.Parse(payload);
                seenNonces.Add(doc.RootElement.GetProperty("ext_nonce").GetString()!);
                var newMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
                attempt++;
                if (attempt == 1)
                    throw new AssistApiException(503, "Temporary API 503");
                return Task.FromResult(new AssistExtendResponse("extended", newMax));
            };

            var first = await env.Coordinator.ExtendSessionByCustomerAsync();
            Assert.False(first.Succeeded);

            var retry = await env.Coordinator.ExtendSessionByCustomerAsync();
            Assert.True(retry.Succeeded, retry.FailureReason);
            Assert.Equal(2, seenNonces.Count);
            Assert.Equal(seenNonces[0], seenNonces[1]); // exact same ext_nonce!
            Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);

            // Second extension refused after confirmation.
            var second = await env.Coordinator.ExtendSessionByCustomerAsync();
            Assert.False(second.Succeeded);
        }

        // Part 2: Definitive 4xx clears PENDING_COMMIT so a subsequent attempt mints a fresh ext_nonce.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var seenNonces = new List<string>();
            var attempt = 0;
            env.Api.OnExtendSessionAsync = (_, envelopeBytes, _) =>
            {
                var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
                using var doc = JsonDocument.Parse(payload);
                seenNonces.Add(doc.RootElement.GetProperty("ext_nonce").GetString()!);
                var newMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
                attempt++;
                if (attempt == 1)
                    throw new AssistApiException(409, "Definitive 409 rejection");
                return Task.FromResult(new AssistExtendResponse("extended", newMax));
            };

            var first = await env.Coordinator.ExtendSessionByCustomerAsync();
            Assert.False(first.Succeeded);

            var second = await env.Coordinator.ExtendSessionByCustomerAsync();
            Assert.True(second.Succeeded, second.FailureReason);
            Assert.Equal(2, seenNonces.Count);
            Assert.NotEqual(seenNonces[0], seenNonces[1]); // fresh ext_nonce after definitive 4xx
        }
    }

    [Fact]
    public async Task H4_Shortened_brand_headroom_60_to_75_min_and_R1_resumption_confirms_PENDING_COMMIT()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(brandMaxDurationMin: 75);
        var (offerRes, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        long expectedNewMax = 0;
        long oldMax = 0;
        env.Api.OnExtendSessionAsync = (_, envelopeBytes, _) =>
        {
            var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
            using var doc = JsonDocument.Parse(payload);
            oldMax = doc.RootElement.GetProperty("old_max_session_exp").GetInt64();
            expectedNewMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
            throw new TaskCanceledException("Simulated timeout.");
        };

        var failRes = await env.Coordinator.ExtendSessionByCustomerAsync();
        Assert.False(failRes.Succeeded);
        // 60 -> 75 min = +900s shortened positive headroom
        Assert.Equal(900L, expectedNewMax - oldMax);

        // Trigger disconnect/freeze, then resume via R1 carrying expectedNewMax -> confirms PENDING_COMMIT!
        var prevHost = env.Relay.GetHostConnection(env.Api.LastRidRest!);
        await console.RestConn!.CloseAsync();
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen for resumption");
        await env.WaitForAsync(() =>
            !ReferenceEquals(env.Relay.GetHostConnection(env.Api.LastRidRest!), prevHost) &&
            env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "fresh rest host open");

        env.Clock.AdvanceSeconds(5);
        var r1Lease = env.Api.MintLease(
            offerRes.Code!.SessionId,
            console.ConsoleKeyFpHex,
            seq: 2,
            iat: env.Clock.UtcNowUnixSeconds,
            maxSessionExpOverride: expectedNewMax);

        await console.ReconnectRestAsync(env.Relay);
        await console.CompleteResumptionAsync(epoch: 1, customLeaseEnv: r1Lease);
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 1, "active epoch 1");
        Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);
    }

    // =========================================================================
    // M1: POST /assist/offers validates appId and local eligibility before fetch
    // =========================================================================

    [Fact]
    public async Task M1_Post_offers_validates_appId_and_local_eligibility_before_directory_fetch()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);
            var countingFetcher = new CountingDirectoryFetcher();

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(dirService);
                    services.RemoveAll<IBrandDirectoryFetcher>();
                    services.AddSingleton<IBrandDirectoryFetcher>(countingFetcher);
                    services.RemoveAll<IAppEligibilityChecker>();
                    services.AddSingleton<IAppEligibilityChecker>(FailClosedAppEligibilityChecker.Instance);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // Invalid appId -> 400 and ZERO fetches
            using var badResp = await client.PostAsync(
                "/assist/offers",
                new StringContent("{\"appId\":\"../escape\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            Assert.Equal(0, countingFetcher.FetchCount);

            // Valid appId and consentVersion but not locally eligible -> 403 and ZERO fetches
            using var ineligibleResp = await client.PostAsync(
                "/assist/offers",
                new StringContent("{\"appId\":\"com.ibuypower.control\",\"consentVersion\":\"2026-12-15-v1\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, ineligibleResp.StatusCode);
            Assert.Equal(0, countingFetcher.FetchCount);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // M2: Opening caller OS user/session binding + native approval for extension
    // =========================================================================

    [Fact]
    public async Task M2_Different_OS_user_or_session_is_refused_403_on_status_cancel_end_and_extend()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        // Start offer owned by User A (Session 1)
        var startRes = await env.Coordinator.StartOfferAsync(
            "com.ibuypower.control",
            CancellationToken.None,
            ownerUserId: "S-1-5-21-USER-A",
            ownerSessionId: 1);
        Assert.True(startRes.Succeeded, startRes.FailureReason);

        var peerResolver = new SwitchablePeerResolver();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILoopbackPeerResolver>();
                services.AddSingleton<ILoopbackPeerResolver>(peerResolver);
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        // Authorize as User B (different user / session) via a valid verified desktop client
        var authority = factory.Services.GetRequiredService<DesktopCallerAuthority>();
        authority.IsWindowsOverride = () => true;
        authority.IsMacOsOverride = () => false;
        authority.IsLinuxOverride = () => false;
        authority.ActiveConsoleSessionOverride = () => 1;
        authority.HasVerifiedHelperOverride = (uid, sid) => true;

        var userAPeer = new LoopbackPeerInfo(Environment.ProcessId, "S-1-5-21-USER-A", SessionId: 1, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe");
        var userBPeer = new LoopbackPeerInfo(Environment.ProcessId, "S-1-5-21-USER-B", SessionId: 2, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe");

        using var client = factory.CreateClient();

        // Pair User A -> status succeeds (200)
        peerResolver.CurrentPeer = userAPeer;
        var tokenA = await PairDesktopTokenAsync(client);
        using (var reqA = new HttpRequestMessage(HttpMethod.Get, "/assist/status"))
        {
            reqA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var respA = await client.SendAsync(reqA);
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
        }

        // Pair User B -> status, app status, receipts, receipt export, cancel, end, extend ALL return 403!
        peerResolver.CurrentPeer = userBPeer;
        var tokenB = await PairDesktopTokenAsync(client);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/assist/status"),
            (HttpMethod.Get, "/assist/apps/com.ibuypower.control/status"),
            (HttpMethod.Get, "/assist/receipts"),
            (HttpMethod.Get, $"/assist/receipts/{startRes.LocalSessionId}/export"),
            (HttpMethod.Post, "/assist/offers/cancel"),
            (HttpMethod.Post, "/assist/session/end"),
            (HttpMethod.Post, "/assist/session/extend"),
        })
        {
            using var reqB = new HttpRequestMessage(method, path);
            reqB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
            using var respB = await client.SendAsync(reqB);
            Assert.Equal(HttpStatusCode.Forbidden, respB.StatusCode);
        }

        // Offer is still open because User B was refused!
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);
    }

    [Fact]
    public async Task Integration_LiveGetAssistStatus_OwnerBinding_AndExportIndicator()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var bundleBytes = new byte[SupportHttpDispatcher.MaxExportChunkRawBytes + 1024];
        for (int i = 0; i < bundleBytes.Length; i++)
            bundleBytes[i] = (byte)(i % 251);

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });

        // Start offer owned by User A (Session 1) and drive it to ActiveConnected.
        var startRes = await env.Coordinator.StartOfferAsync(
            "com.ibuypower.control",
            CancellationToken.None,
            ownerUserId: "S-1-5-21-USER-A",
            ownerSessionId: 1);
        Assert.True(startRes.Succeeded, startRes.FailureReason);
        Assert.NotNull(startRes.Code);

        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(startRes.Code!.DisplayCode);
        var console = env.CreateConsole(startRes.Code.SessionId, startRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();
        Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true));
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active connected");

        // Drain identity_decision and initial liveness_challenge from the console stream.
        _ = await console.ReadNextSealedJsonAsync();
        _ = await console.ReadNextSealedJsonAsync();

        var peerResolver = new SwitchablePeerResolver();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILoopbackPeerResolver>();
                services.AddSingleton<ILoopbackPeerResolver>(peerResolver);
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        var authority = factory.Services.GetRequiredService<DesktopCallerAuthority>();
        authority.IsWindowsOverride = () => true;
        authority.IsMacOsOverride = () => false;
        authority.IsLinuxOverride = () => false;
        authority.ActiveConsoleSessionOverride = () => 1;
        authority.HasVerifiedHelperOverride = (uid, sid) => true;

        var userAPeer = new LoopbackPeerInfo(Environment.ProcessId, "S-1-5-21-USER-A", SessionId: 1, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe");
        var userBPeer = new LoopbackPeerInfo(Environment.ProcessId, "S-1-5-21-USER-B", SessionId: 2, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe");

        using var client = factory.CreateClient();
        peerResolver.CurrentPeer = userAPeer;
        var tokenA = await PairDesktopTokenAsync(client);
        peerResolver.CurrentPeer = userBPeer;
        var tokenB = await PairDesktopTokenAsync(client);

        // Pause export mid-stream after chunk 0 so activeExport is visible on live GET /assist/status.
        var midExportReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var midExportRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frameCount = 0;
        bool exportStarted = false;
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (!Volatile.Read(ref exportStarted))
                return;
            if (Interlocked.Increment(ref frameCount) == 2)
            {
                midExportReached.TrySetResult();
                await midExportRelease.Task;
            }
        };
        Volatile.Write(ref exportStarted, true);

        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new Nexus.Service.Models.Panel.RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        await midExportReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1. Mid-export: Owner (User A) sees activeExport in GET /assist/status JSON.
        peerResolver.CurrentPeer = userAPeer;
        using (var reqA = new HttpRequestMessage(HttpMethod.Get, "/assist/status"))
        {
            reqA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var respA = await client.SendAsync(reqA);
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
            var jsonA = await respA.Content.ReadAsStringAsync();
            using var docA = JsonDocument.Parse(jsonA);
            Assert.True(docA.RootElement.TryGetProperty("activeExport", out var activeEl) && activeEl.ValueKind == JsonValueKind.Object, jsonA);
            Assert.Equal("support_bundle", activeEl.GetProperty("kind").GetString());
            Assert.Equal("in_progress", activeEl.GetProperty("status").GetString());
            Assert.Equal(bundleBytes.LongLength, activeEl.GetProperty("totalBytes").GetInt64());
        }

        // 2. Mid-export: Non-owner (User B) is refused 403 and sees no export metadata.
        peerResolver.CurrentPeer = userBPeer;
        using (var reqB = new HttpRequestMessage(HttpMethod.Get, "/assist/status"))
        {
            reqB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
            using var respB = await client.SendAsync(reqB);
            Assert.Equal(HttpStatusCode.Forbidden, respB.StatusCode);
            var bodyB = await respB.Content.ReadAsStringAsync();
            Assert.DoesNotContain("support_bundle", bodyB);
            Assert.DoesNotContain("activeExport", bodyB);
        }

        // Release export and drain export_start + 2 chunks.
        midExportRelease.TrySetResult();
        _ = await console.ReadNextSealedJsonAsync();
        _ = await console.ReadNextSealedJsonAsync();
        _ = await console.ReadNextSealedJsonAsync();

        await env.WaitForAsync(() =>
        {
            var snap = env.Coordinator.GetHostStatusSnapshot();
            return snap.ActiveExport is null && snap.CompletedExports is { Count: 1 };
        }, "export completed");

        // 3. Post-export: Owner (User A) sees completedExports in GET /assist/status JSON; User B still gets 403.
        peerResolver.CurrentPeer = userAPeer;
        using (var reqA2 = new HttpRequestMessage(HttpMethod.Get, "/assist/status"))
        {
            reqA2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var respA2 = await client.SendAsync(reqA2);
            Assert.Equal(HttpStatusCode.OK, respA2.StatusCode);
            var jsonA2 = await respA2.Content.ReadAsStringAsync();
            using var docA2 = JsonDocument.Parse(jsonA2);
            Assert.True(!docA2.RootElement.TryGetProperty("activeExport", out var activeEl2) || activeEl2.ValueKind == JsonValueKind.Null, jsonA2);
            var completedArr = docA2.RootElement.GetProperty("completedExports");
            Assert.Equal(1, completedArr.GetArrayLength());
            Assert.Equal("support_bundle", completedArr[0].GetProperty("kind").GetString());
            Assert.Equal("completed", completedArr[0].GetProperty("status").GetString());
            Assert.Equal(bundleBytes.LongLength, completedArr[0].GetProperty("totalBytes").GetInt64());
        }

        peerResolver.CurrentPeer = userBPeer;
        using (var reqB2 = new HttpRequestMessage(HttpMethod.Get, "/assist/status"))
        {
            reqB2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
            using var respB2 = await client.SendAsync(reqB2);
            Assert.Equal(HttpStatusCode.Forbidden, respB2.StatusCode);
        }
    }

    // =========================================================================
    // Host-element routes: GET /assist/apps/{appId}/status, consentVersion,
    // enriched GET /assist/receipts, and extensionPending on GET /assist/status
    // =========================================================================

    [Fact]
    public async Task HostElement_AppStatus_ReturnsEligibilityFields_ValidatesAppId_AndMakesZeroNetworkFetches()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"nexus-assist-appstatus-{Guid.NewGuid():N}");
        var bundledRoot = Path.Combine(tempRoot, "bundled");
        var userRoot = Path.Combine(tempRoot, "user");
        Directory.CreateDirectory(bundledRoot);
        Directory.CreateDirectory(userRoot);
        try
        {
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storeSpkiBase64 = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());

            var registry = new AppRegistry(() => new[]
            {
                new AppInstallPaths.Root(bundledRoot, AppInstallPaths.Source.Bundled),
                new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User),
            });
            var provenance = new StoreProvenanceStore(tempRoot);

            // Install a signed Marketplace app that declares support.assist (NOT yet approved).
            const string appId = "com.ibuypower.control";
            WriteTestApp(userRoot, appId, "1.0.0", supportAssist: true);
            registry.Refresh();
            var manifestPath = Path.Combine(userRoot, appId, "manifest.json");
            var manifestSha = StoreProvenanceStore.ComputeFileSha256Hex(manifestPath);
            var archiveSha = new string('a', 64);
            var sigPayload = StoreSignature.Message(appId, "1.0.0", archiveSha);
            var sigBase64 = Convert.ToBase64String(storeKey.SignData(sigPayload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            provenance.RecordMarketplaceInstall(appId, "1.0.0", archiveSha, sigBase64, manifestSha, declaredSupportAssist: true);

            // Create a provisioned directory service with NO loaded directory initially.
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
            using var emptyDirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var emptyPinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-empty", emptyDirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var emptyDirService = new BrandDirectoryService(
                emptyPinnedKeys,
                pinnedMinVersion: 1,
                protectedDataRoot: Path.Combine(tempRoot, "empty-dir-cache"));

            var countingFetcher = new CountingDirectoryFetcher();
            var smbiosMfg = "iBUYPOWER";
            var smbiosChecker = new SmbiosProofChecker(() => (smbiosMfg, "Y70"));
            var checker = new MarketplaceAppEligibilityChecker(registry, provenance, emptyDirService, env.Clock, storeSpkiBase64);

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(emptyDirService);
                    services.RemoveAll<IBrandDirectoryFetcher>();
                    services.AddSingleton<IBrandDirectoryFetcher>(countingFetcher);
                    services.RemoveAll<MarketplaceAppEligibilityChecker>();
                    services.AddSingleton(checker);
                    services.RemoveAll<ISmbiosProofChecker>();
                    services.AddSingleton<ISmbiosProofChecker>(smbiosChecker);
                    services.RemoveAll<AssistSessionCoordinator>();
                    services.AddSingleton(env.Coordinator);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. Invalid appId -> 400 and ZERO fetches
            using (var badResp = await client.GetAsync("/assist/apps/bad!id/status"))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            }
            Assert.Equal(0, countingFetcher.FetchCount);

            // 2. Uninstalled app -> all false, directoryListed: null, ZERO fetches
            using (var missingResp = await client.GetAsync("/assist/apps/com.unknown.app/status"))
            {
                Assert.Equal(HttpStatusCode.OK, missingResp.StatusCode);
                using var doc = JsonDocument.Parse(await missingResp.Content.ReadAsStringAsync());
                Assert.Equal("com.unknown.app", doc.RootElement.GetProperty("appId").GetString());
                Assert.False(doc.RootElement.GetProperty("marketplaceVerified").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("declaresSupportAssist").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("approved").GetBoolean());
                Assert.True(doc.RootElement.TryGetProperty("directoryListed", out var dl) && dl.ValueKind == JsonValueKind.Null);
            }
            Assert.Equal(0, countingFetcher.FetchCount);

            // 3. Marketplace-verified app declaring support.assist, NOT yet approved, no directory loaded -> ZERO fetches
            using (var unapprovedResp = await client.GetAsync($"/assist/apps/{appId}/status"))
            {
                Assert.Equal(HttpStatusCode.OK, unapprovedResp.StatusCode);
                using var doc = JsonDocument.Parse(await unapprovedResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("marketplaceVerified").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("declaresSupportAssist").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("approved").GetBoolean());
                Assert.True(doc.RootElement.TryGetProperty("directoryListed", out var dl) && dl.ValueKind == JsonValueKind.Null);
            }
            Assert.Equal(0, countingFetcher.FetchCount);

            // 4. Approve app + switch to loaded directory -> directoryListed: true, pcEligible: true, brandId/brandName populated, ZERO fetches
            Assert.True(provenance.SetSupportAssistApproved(appId, approved: true));
            var loadedChecker = new MarketplaceAppEligibilityChecker(registry, provenance, env.DirectoryService, env.Clock, storeSpkiBase64);
            using var loadedFactory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                    services.RemoveAll<IBrandDirectoryFetcher>();
                    services.AddSingleton<IBrandDirectoryFetcher>(countingFetcher);
                    services.RemoveAll<MarketplaceAppEligibilityChecker>();
                    services.AddSingleton(loadedChecker);
                    services.RemoveAll<ISmbiosProofChecker>();
                    services.AddSingleton<ISmbiosProofChecker>(smbiosChecker);
                    services.RemoveAll<AssistSessionCoordinator>();
                    services.AddSingleton(env.Coordinator);
                });
            });

            using var loadedClient = loadedFactory.CreateClient();
            var loadedToken = await PairDesktopTokenAsync(loadedClient);
            loadedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loadedToken);

            using (var okResp = await loadedClient.GetAsync($"/assist/apps/{appId}/status"))
            {
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
                using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("marketplaceVerified").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("declaresSupportAssist").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("approved").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("directoryListed").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("pcEligible").GetBoolean());
                Assert.Equal("ibuypower", doc.RootElement.GetProperty("brandId").GetString());
                Assert.Equal("iBUYPOWER", doc.RootElement.GetProperty("brandName").GetString());
            }

            // 5. Non-matching SMBIOS -> pcEligible: false
            smbiosMfg = "OtherVendor";
            using (var mismatchResp = await loadedClient.GetAsync($"/assist/apps/{appId}/status"))
            {
                Assert.Equal(HttpStatusCode.OK, mismatchResp.StatusCode);
                using var doc = JsonDocument.Parse(await mismatchResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("directoryListed").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("pcEligible").GetBoolean());
            }

            Assert.Equal(0, countingFetcher.FetchCount);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task HostElement_PostOffers_ConsentVersion_RequiredValidatedAndRecordedInAuditReceipt()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        var countingFetcher = new CountingDirectoryFetcher();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<IBrandDirectoryFetcher>();
                services.AddSingleton<IBrandDirectoryFetcher>(countingFetcher);
                services.RemoveAll<IAppEligibilityChecker>();
                services.AddSingleton<IAppEligibilityChecker>(new ToggleEligibilityChecker { IsEligible = true });
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        using var client = factory.CreateClient();
        var token = await PairDesktopTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. Missing consentVersion -> 400 and ZERO fetches
        using (var missingResp = await client.PostAsync(
            "/assist/offers",
            new StringContent("{\"appId\":\"com.ibuypower.control\"}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingResp.StatusCode);
        }

        // 2. Invalid consentVersion formats -> 400 and ZERO fetches
        foreach (var bad in new[] { "", "v1", "2026-12-15", "2026-13-01-v1", "2026-12-15-v0", "2026-12-15-v1;evil=1", "2026-12-15-v1234567890123456789012345" })
        {
            var json = JsonSerializer.Serialize(new { appId = "com.ibuypower.control", consentVersion = bad });
            using var badResp = await client.PostAsync("/assist/offers", new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }
        Assert.Equal(0, countingFetcher.FetchCount);

        // 3. Valid consentVersion -> 200 and recorded in OfferCreated local audit entry
        using (var okResp = await client.PostAsync(
            "/assist/offers",
            new StringContent("{\"appId\":\"com.ibuypower.control\",\"consentVersion\":\"2026-12-15-v1\"}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var localSessionId = doc.RootElement.GetProperty("localSessionId").GetString();
            Assert.False(string.IsNullOrEmpty(localSessionId));

            var receipt = env.AuditStore.LoadSession(localSessionId!);
            Assert.NotNull(receipt);
            var offerEntry = receipt!.Entries.First(e => e.EventType == AuditEventTypes.OfferCreated);
            Assert.Contains("consent=2026-12-15-v1", offerEntry.RedactedSummary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HostElement_GetReceipts_IncludesSanitizedRepDisplayName_BrandName_ConsentVersion_AndExports()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var bundleBytes = new byte[32 * 1024];
        for (int i = 0; i < bundleBytes.Length; i++)
            bundleBytes[i] = (byte)(i % 239);

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });

        // Start offer with explicit consentVersion and drive to ActiveConnected.
        var startRes = await env.Coordinator.StartOfferAsync(
            "com.ibuypower.control",
            CancellationToken.None,
            consentVersion: "2026-12-15-v1");
        Assert.True(startRes.Succeeded, startRes.FailureReason);
        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(startRes.Code!.DisplayCode);
        var console = env.CreateConsole(startRes.Code.SessionId, startRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();
        Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true));
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active connected");

        // Drain identity_decision + initial liveness_challenge, then perform one support_bundle export.
        _ = await console.ReadNextSealedJsonAsync();
        _ = await console.ReadNextSealedJsonAsync();
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new Nexus.Service.Models.Panel.RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        _ = await console.ReadNextSealedJsonAsync(); // export_start
        _ = await console.ReadNextSealedJsonAsync(); // export_chunk 0
        await env.WaitForAsync(() => env.Coordinator.GetHostStatusSnapshot().CompletedExports is { Count: 1 }, "export completed");

        await env.Coordinator.EndSessionByCustomerAsync();
        await env.WaitForEndedAsync();

        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<IAssistClock>();
                services.AddSingleton<IAssistClock>(env.Clock);
                services.RemoveAll<ILocalAuditChainStore>();
                services.AddSingleton<ILocalAuditChainStore>(env.AuditStore);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        using var client = factory.CreateClient();
        var token = await PairDesktopTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.GetAsync("/assist/receipts");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var receipts = doc.RootElement.GetProperty("receipts");
        Assert.Equal(1, receipts.GetArrayLength());
        var summary = receipts[0];

        Assert.Equal(startRes.LocalSessionId, summary.GetProperty("localSessionId").GetString());
        Assert.Equal("iBUYPOWER", summary.GetProperty("brandName").GetString());
        Assert.Equal("2026-12-15-v1", summary.GetProperty("consentVersion").GetString());
        Assert.False(string.IsNullOrWhiteSpace(summary.GetProperty("repDisplayName").GetString()));

        var exports = summary.GetProperty("exports");
        Assert.Equal(1, exports.GetArrayLength());
        var exp = exports[0];
        Assert.Equal("support_bundle", exp.GetProperty("kind").GetString());
        Assert.Equal("completed", exp.GetProperty("status").GetString());
        Assert.Equal(bundleBytes.LongLength, exp.GetProperty("totalBytes").GetInt64());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bundleBytes)), exp.GetProperty("sha256Digest").GetString());
        Assert.True(exp.GetProperty("completedAtUtcMs").GetUInt64() >= exp.GetProperty("startedAtUtcMs").GetUInt64());
    }

    [Fact]
    public async Task HostElement_GetStatus_ExtensionPending_ReflectsPendingNativePrompt()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        using var client = factory.CreateClient();
        var token = await PairDesktopTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. Before requesting extension: extensionPending == false
        using (var resp = await client.GetAsync("/assist/status"))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("extensionPending").GetBoolean());
        }

        // 2. Request extension -> 202 pending: true, and GET /assist/status reports extensionPending == true
        using (var extResp = await client.PostAsync("/assist/session/extend", content: null))
        {
            Assert.Equal(HttpStatusCode.Accepted, extResp.StatusCode);
        }

        using (var resp = await client.GetAsync("/assist/status"))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("extensionPending").GetBoolean());
        }

        // 3. Decline native extension prompt -> extensionPending returns to false
        Assert.NotNull(env.NativeApproval.LastExtensionPrompt);
        var decision = await env.Coordinator.SubmitExtensionDecisionAsync(env.NativeApproval.LastExtensionPrompt!.ApprovalId, allowed: false);
        Assert.False(decision.Succeeded);

        using (var resp = await client.GetAsync("/assist/status"))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("extensionPending").GetBoolean());
        }
    }

    [Fact]
    public async Task HostElement_AppStatus_EdgeCases_SideloadedDevModeBundledBadSigTamperedAndNotListed()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"nexus-assist-appstatus-edge-{Guid.NewGuid():N}");
        var bundledRoot = Path.Combine(tempRoot, "bundled");
        var userRoot = Path.Combine(tempRoot, "user");
        Directory.CreateDirectory(bundledRoot);
        Directory.CreateDirectory(userRoot);
        try
        {
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storeSpkiBase64 = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var archiveSha = new string('b', 64);

            string SignApp(string id, string version)
            {
                var payload = StoreSignature.Message(id, version, archiveSha);
                return Convert.ToBase64String(storeKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            }

            // 1. Side-loaded (in userRoot, no provenance)
            WriteTestApp(userRoot, "com.test.sideloaded", "1.0.0", supportAssist: true);
            // 2. Bundled (in bundledRoot)
            WriteTestApp(bundledRoot, "com.test.bundled", "1.0.0", supportAssist: true);
            // 3. Developer-mode provenance
            WriteTestApp(userRoot, "com.test.devmode", "1.0.0", supportAssist: true);
            // 4. Bad StoreSignature
            WriteTestApp(userRoot, "com.test.badsig", "1.0.0", supportAssist: true);
            // 5. Tampered manifest after provenance recording
            WriteTestApp(userRoot, "com.test.tampered", "1.0.0", supportAssist: true);
            // 6. Valid Marketplace app, approved, but NOT listed in the loaded brand directory
            WriteTestApp(userRoot, "com.test.notlisted", "1.0.0", supportAssist: true);

            var registry = new AppRegistry(() => new[]
            {
                new AppInstallPaths.Root(bundledRoot, AppInstallPaths.Source.Bundled),
                new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User),
            });
            registry.Refresh();

            var provenance = new StoreProvenanceStore(tempRoot);
            var devManifestSha = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(userRoot, "com.test.devmode", "manifest.json"));
            provenance.RecordMarketplaceInstall("com.test.devmode", "1.0.0", archiveSha, SignApp("com.test.devmode", "1.0.0"), devManifestSha, declaredSupportAssist: true, isDeveloperMode: true);

            var badSigManifestSha = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(userRoot, "com.test.badsig", "manifest.json"));
            provenance.RecordMarketplaceInstall("com.test.badsig", "1.0.0", archiveSha, Convert.ToBase64String(new byte[64]), badSigManifestSha, declaredSupportAssist: true);

            var tamperedManifestPath = Path.Combine(userRoot, "com.test.tampered", "manifest.json");
            var tamperedManifestSha = StoreProvenanceStore.ComputeFileSha256Hex(tamperedManifestPath);
            provenance.RecordMarketplaceInstall("com.test.tampered", "1.0.0", archiveSha, SignApp("com.test.tampered", "1.0.0"), tamperedManifestSha, declaredSupportAssist: true);
            File.AppendAllText(tamperedManifestPath, "\n"); // tamper on-disk manifest

            var notListedManifestSha = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(userRoot, "com.test.notlisted", "manifest.json"));
            provenance.RecordMarketplaceInstall("com.test.notlisted", "1.0.0", archiveSha, SignApp("com.test.notlisted", "1.0.0"), notListedManifestSha, declaredSupportAssist: true);
            Assert.True(provenance.SetSupportAssistApproved("com.test.notlisted", approved: true));

            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
            var smbiosChecker = new SmbiosProofChecker(() => ("iBUYPOWER", "Y70"));
            var checker = new MarketplaceAppEligibilityChecker(registry, provenance, env.DirectoryService, env.Clock, storeSpkiBase64);

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                    services.RemoveAll<MarketplaceAppEligibilityChecker>();
                    services.AddSingleton(checker);
                    services.RemoveAll<ISmbiosProofChecker>();
                    services.AddSingleton<ISmbiosProofChecker>(smbiosChecker);
                    services.RemoveAll<AssistSessionCoordinator>();
                    services.AddSingleton(env.Coordinator);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);

            // Query-string token must be refused on live HTTP (401/403).
            using (var qResp = await client.GetAsync($"/assist/apps/com.test.notlisted/status?token={Uri.EscapeDataString(token)}"))
            {
                Assert.True(qResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"Got {qResp.StatusCode}");
            }

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            foreach (var badApp in new[] { "com.test.sideloaded", "com.test.bundled", "com.test.devmode", "com.test.badsig", "com.test.tampered" })
            {
                using var resp = await client.GetAsync($"/assist/apps/{badApp}/status");
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.False(doc.RootElement.GetProperty("marketplaceVerified").GetBoolean(), badApp);
                Assert.False(doc.RootElement.GetProperty("approved").GetBoolean(), badApp);
            }

            // Valid approved app NOT listed in loaded directory -> directoryListed: false, pcEligible/brandId/brandName omitted
            using (var resp = await client.GetAsync("/assist/apps/com.test.notlisted/status"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                Assert.True(doc.RootElement.GetProperty("marketplaceVerified").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("declaresSupportAssist").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("approved").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("directoryListed").GetBoolean());
                Assert.False(doc.RootElement.TryGetProperty("pcEligible", out _), body);
                Assert.False(doc.RootElement.TryGetProperty("brandId", out _), body);
                Assert.False(doc.RootElement.TryGetProperty("brandName", out _), body);
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task HostElement_ConsentVersion_BoundaryDates_StartOfferValidation_AndAuditChainVerification()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        // Boundary validation unit checks (L2: DateOnly.TryParseExact)
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion("2026-00-15-v1")); // month 00
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion("2026-12-00-v1")); // day 00
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion("2026-12-32-v1")); // day 32
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion("2026-02-31-v1")); // impossible date
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion("2025-02-29-v1")); // non-leap year
        Assert.True(AssistSessionCoordinator.IsValidConsentVersion("2024-02-29-v1"));  // leap year
        var exact32 = "2026-12-15-v12345678901234567890";
        Assert.Equal(32, exact32.Length);
        Assert.True(AssistSessionCoordinator.IsValidConsentVersion(exact32));
        Assert.False(AssistSessionCoordinator.IsValidConsentVersion(exact32 + "1")); // length 33

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();

        // Direct StartOfferAsync rejects invalid non-null consentVersion (defense in depth, L2).
        var badDirect = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: "2026-02-31-v1");
        Assert.False(badDirect.Succeeded);
        var badInject = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: "2026-12-15-v1;evil=1");
        Assert.False(badInject.Succeeded);

        // 1. Receipt WITH whitespace-padded consentVersion -> trimmed, stored, and passes AuditChainVerifier + ExportReceiptJson
        var consentOffer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: " 2026-12-15-v1 ");
        Assert.True(consentOffer.Succeeded, consentOffer.FailureReason);
        var consentLocalId = consentOffer.LocalSessionId!;
        await env.Coordinator.CancelOfferAsync();
        await env.WaitForEndedAsync();

        var consentReceipt = env.AuditStore.LoadSession(consentLocalId);
        Assert.NotNull(consentReceipt);
        var consentVerify = AuditChainVerifier.VerifyChain(
            consentReceipt!.Entries,
            consentReceipt.Checkpoints,
            env.DeviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(consentVerify.IsValid, consentVerify.Error);
        var consentExportJson = Encoding.UTF8.GetString(env.AuditStore.ExportReceiptJson(consentLocalId));
        Assert.Contains("consent=2026-12-15-v1", consentExportJson, StringComparison.Ordinal);

        // 2. Legacy receipt WITHOUT consentVersion -> passes AuditChainVerifier + ExportReceiptJson
        var legacyOffer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: null);
        Assert.True(legacyOffer.Succeeded, legacyOffer.FailureReason);
        var legacyLocalId = legacyOffer.LocalSessionId!;
        await env.Coordinator.CancelOfferAsync();
        await env.WaitForEndedAsync();

        var legacyReceipt = env.AuditStore.LoadSession(legacyLocalId);
        Assert.NotNull(legacyReceipt);
        var legacyVerify = AuditChainVerifier.VerifyChain(
            legacyReceipt!.Entries,
            legacyReceipt.Checkpoints,
            env.DeviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(legacyVerify.IsValid, legacyVerify.Error);
        var legacyExportJson = Encoding.UTF8.GetString(env.AuditStore.ExportReceiptJson(legacyLocalId));
        Assert.DoesNotContain("consent=", legacyExportJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostElement_GetReceipts_HostileRepName_AbortedAndReportExports_ExpiredDirLegacy_AndNoSecrets()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var reportBytes = new byte[16 * 1024];
        for (int i = 0; i < reportBytes.Length; i++)
            reportBytes[i] = (byte)(i % 199);

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/report.pdf", () => Results.Bytes(reportBytes, "application/pdf"))
                .LocalhostOnly()
                .SupportView();
        });

        // Inject hostile repDisplayName (control chars, bidi override U+202E, semicolon injection; <=64 chars for handshake).
        var hostileRep = "\u0007\u202EJane;consent=evil\nSupport";
        env.Api.RepDisplayNameOverride = hostileRep;

        var startRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: "2026-12-15-v1");
        Assert.True(startRes.Succeeded, startRes.FailureReason);
        var displayCode = startRes.Code!.DisplayCode;
        var locator4 = startRes.Code.Locator4;
        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(displayCode);
        var console = env.CreateConsole(startRes.Code.SessionId, locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();
        Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true));
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active connected");

        _ = await console.ReadNextSealedJsonAsync(); // identity_decision
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // 1. Completed diagnostics_report export
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new Nexus.Service.Models.Panel.RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/report.pdf",
        }));
        _ = await console.ReadNextSealedJsonAsync(); // export_start
        _ = await console.ReadNextSealedJsonAsync(); // export_chunk 0
        await env.WaitForAsync(() => env.Coordinator.GetHostStatusSnapshot().CompletedExports is { Count: 1 }, "report export completed");

        // 2. Append a second aborted export in the audit chain to verify aborted export merging.
        env.AuditStore.Append(
            startRes.LocalSessionId!,
            new AuditEntryInput(
                EventType: AuditEventTypes.Download,
                TimestampMonoMs: env.Clock.MonotonicNowMs,
                TimestampUtcMs: env.Clock.UtcNowUnixMs,
                SessionId: startRes.Code.SessionId,
                RedactedSummary: "status=started;kind=support_bundle;export_id=exp-abort-1;total_bytes=4096;sha256=deadbeef"));
        env.Clock.AdvanceSeconds(2);
        env.AuditStore.Append(
            startRes.LocalSessionId!,
            new AuditEntryInput(
                EventType: AuditEventTypes.Download,
                TimestampMonoMs: env.Clock.MonotonicNowMs,
                TimestampUtcMs: env.Clock.UtcNowUnixMs,
                SessionId: startRes.Code.SessionId,
                RedactedSummary: "status=aborted;kind=support_bundle;export_id=exp-abort-1;total_bytes=4096;sha256=deadbeef;reason=lease_expired"));

        await env.Coordinator.EndSessionByCustomerAsync();
        await env.WaitForEndedAsync();

        // 3. Also create a legacy receipt without consent= or rep_name=, AND a receipt with a >64-char hostile rep_name in audit.
        var legacyStart = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, consentVersion: null);
        Assert.True(legacyStart.Succeeded, legacyStart.FailureReason);
        await env.Coordinator.CancelOfferAsync();
        await env.WaitForEndedAsync();

        var overlongLocalId = Guid.NewGuid().ToString("D");
        var overlongSessionId = Guid.NewGuid().ToString("D");
        var overlongTh = new byte[32];
        overlongTh[0] = 0x55;
        env.AuditStore.StartSession(
            overlongLocalId,
            new AuditEntryInput(
                EventType: AuditEventTypes.OfferCreated,
                TimestampMonoMs: env.Clock.MonotonicNowMs,
                TimestampUtcMs: env.Clock.UtcNowUnixMs,
                SessionId: overlongSessionId,
                RedactedSummary: "brand=ibuypower;locator=ABCD"));
        env.Clock.AdvanceSeconds(1);
        env.AuditStore.Append(
            overlongLocalId,
            new AuditEntryInput(
                EventType: AuditEventTypes.HandshakeComplete,
                TimestampMonoMs: env.Clock.MonotonicNowMs,
                TimestampUtcMs: env.Clock.UtcNowUnixMs,
                SessionId: overlongSessionId,
                TranscriptHash: overlongTh,
                RedactedSummary: "rep=rep-9;epoch=0;rep_name=\u0007\u202E" + new string('Z', 80)));
        env.Clock.AdvanceSeconds(1);
        env.AuditStore.FinalizeSession(
            overlongLocalId,
            env.Clock.MonotonicNowMs,
            env.Clock.UtcNowUnixMs,
            overlongSessionId,
            transcriptHash: overlongTh,
            endReason: "customer_ended");

        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<IAssistClock>();
                services.AddSingleton<IAssistClock>(env.Clock);
                services.RemoveAll<ILocalAuditChainStore>();
                services.AddSingleton<ILocalAuditChainStore>(env.AuditStore);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        using var client = factory.CreateClient();
        var token = await PairDesktopTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using (var resp = await client.GetAsync("/assist/receipts"))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = await resp.Content.ReadAsStringAsync();

            // Negative assertions: no PRS, displayCode, locator4, or key material in receipt summaries.
            Assert.DoesNotContain(displayCode, json, StringComparison.Ordinal);
            Assert.DoesNotContain(prs, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(locator4, json, StringComparison.Ordinal);
            Assert.DoesNotContain("BEGIN PRIVATE KEY", json, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(json);
            var receipts = doc.RootElement.GetProperty("receipts").EnumerateArray().ToList();
            var mainSummary = receipts.Single(r => r.GetProperty("localSessionId").GetString() == startRes.LocalSessionId);

            // Hostile repDisplayName must be sanitized: no control chars, no U+202E, no ';', <= 64 chars, consentVersion intact.
            var repName = mainSummary.GetProperty("repDisplayName").GetString()!;
            Assert.True(repName.Length is > 0 and <= 64, repName);
            Assert.DoesNotContain('\u0007', repName);
            Assert.DoesNotContain('\u202E', repName);
            Assert.DoesNotContain('\n', repName);
            Assert.DoesNotContain(';', repName);
            Assert.Equal("2026-12-15-v1", mainSummary.GetProperty("consentVersion").GetString());
            Assert.Equal("iBUYPOWER", mainSummary.GetProperty("brandName").GetString());

            var exports = mainSummary.GetProperty("exports").EnumerateArray().ToList();
            Assert.Equal(2, exports.Count);
            Assert.Contains(exports, e => e.GetProperty("kind").GetString() == "diagnostics_report" && e.GetProperty("status").GetString() == "completed");
            Assert.Contains(exports, e => e.GetProperty("exportId").GetString() == "exp-abort-1" && e.GetProperty("kind").GetString() == "support_bundle" && e.GetProperty("status").GetString() == "aborted");

            // Legacy receipt has no repDisplayName and no consentVersion.
            var legacySummary = receipts.Single(r => r.GetProperty("localSessionId").GetString() == legacyStart.LocalSessionId);
            Assert.False(legacySummary.TryGetProperty("repDisplayName", out _));
            Assert.False(legacySummary.TryGetProperty("consentVersion", out _));

            // Overlong (>64 chars) hostile rep_name in audit is sanitized and truncated to <= 64 chars on read.
            var overlongSummary = receipts.Single(r => r.GetProperty("localSessionId").GetString() == overlongLocalId);
            var overlongRep = overlongSummary.GetProperty("repDisplayName").GetString()!;
            Assert.Equal(64, overlongRep.Length);
            Assert.DoesNotContain('\u0007', overlongRep);
            Assert.DoesNotContain('\u202E', overlongRep);
        }

        // Advance clock past directory expiry -> brandName omitted/null.
        env.Clock.AdvanceSeconds(100_000);
        using (var respExpired = await client.GetAsync("/assist/receipts"))
        {
            Assert.Equal(HttpStatusCode.OK, respExpired.StatusCode);
            using var docExpired = JsonDocument.Parse(await respExpired.Content.ReadAsStringAsync());
            var summary = docExpired.RootElement.GetProperty("receipts").EnumerateArray()
                .Single(r => r.GetProperty("localSessionId").GetString() == startRes.LocalSessionId);
            Assert.False(summary.TryGetProperty("brandName", out _));
        }
    }

    [Fact]
    public async Task HostElement_ExtensionPending_FullLifecycle_PromptTimeout_ApproveCommitNoGap_4xx_5xx_AndSessionEnd()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        // Part 1: Prompt timeout immediately clears extensionPending (even before deadline tick),
        // then 5xx/4xx API failures clear extensionPending, then approve -> in-flight -> commit has ZERO gap.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

            // 1a. Request extension -> extensionPending == true; advance past 60s prompt deadline -> immediately false!
            Assert.True(env.Coordinator.RequestSessionExtensionApproval().Succeeded);
            Assert.True(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);
            env.Clock.AdvanceSeconds(65);
            Assert.False(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);

            // 1b. Request again -> approve with 5xx failure -> extensionPending returns to false, PENDING_COMMIT kept (canExtend still true)
            env.Api.OnExtendSessionAsync = (_, _, _) => throw new AssistApiException(503, "Transient 503");
            Assert.True(env.Coordinator.RequestSessionExtensionApproval().Succeeded);
            var id5xx = env.NativeApproval.LastExtensionPrompt!.ApprovalId;
            var res5xx = await env.Coordinator.SubmitExtensionDecisionAsync(id5xx, allowed: true);
            Assert.False(res5xx.Succeeded);
            var snap5xx = env.Coordinator.GetHostStatusSnapshot();
            Assert.False(snap5xx.ExtensionPending);
            Assert.False(snap5xx.Extended);
            Assert.True(snap5xx.CanExtend);

            // 1c. Request again -> approve with 4xx rejection -> extensionPending returns to false, PENDING_COMMIT cleared
            env.Api.OnExtendSessionAsync = (_, _, _) => throw new AssistApiException(409, "Rejected 409");
            Assert.True(env.Coordinator.RequestSessionExtensionApproval().Succeeded);
            var id4xx = env.NativeApproval.LastExtensionPrompt!.ApprovalId;
            var res4xx = await env.Coordinator.SubmitExtensionDecisionAsync(id4xx, allowed: true);
            Assert.False(res4xx.Succeeded);
            var snap4xx = env.Coordinator.GetHostStatusSnapshot();
            Assert.False(snap4xx.ExtensionPending);
            Assert.False(snap4xx.Extended);
            Assert.True(snap4xx.CanExtend);

            // 1d. Request again -> pause /extend in flight -> verify extensionPending == true continuously across
            // approval hand-off, API flight, and commit (NEVER observes extensionPending==false && extended==false).
            var apiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var apiRelease = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Api.OnExtendSessionAsync = async (_, envelopeBytes, _) =>
            {
                var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
                using var doc = JsonDocument.Parse(payload);
                var newMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
                apiEntered.TrySetResult();
                var confirmedMax = await apiRelease.Task;
                return new AssistExtendResponse("extended", confirmedMax == 0 ? newMax : confirmedMax);
            };

            Assert.True(env.Coordinator.RequestSessionExtensionApproval().Succeeded);
            var idCommit = env.NativeApproval.LastExtensionPrompt!.ApprovalId;
            Assert.True(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);

            bool sawFalseGap = false;
            using var pollCts = new CancellationTokenSource();
            var pollTask = Task.Run(() =>
            {
                while (!pollCts.IsCancellationRequested)
                {
                    var s = env.Coordinator.GetHostStatusSnapshot();
                    if (!s.ExtensionPending && !s.Extended)
                    {
                        Volatile.Write(ref sawFalseGap, true);
                    }
                }
            });

            var commitTask = env.Coordinator.SubmitExtensionDecisionAsync(idCommit, allowed: true);
            await apiEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);
            Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);

            apiRelease.TrySetResult(0);
            var commitRes = await commitTask.WaitAsync(TimeSpan.FromSeconds(5));
            pollCts.Cancel();
            await pollTask;

            Assert.True(commitRes.Succeeded, commitRes.FailureReason);
            Assert.False(sawFalseGap, "Observed false gap where extensionPending==false && extended==false during approve->commit!");
            var snapDone = env.Coordinator.GetHostStatusSnapshot();
            Assert.False(snapDone.ExtensionPending);
            Assert.True(snapDone.Extended);
        }

        // Part 2: Session end while an extension prompt is pending clears extensionPending.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            Assert.True(env.Coordinator.RequestSessionExtensionApproval().Succeeded);
            Assert.True(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);

            await env.Coordinator.EndSessionByCustomerAsync();
            await env.WaitForEndedAsync();
            Assert.False(env.Coordinator.GetHostStatusSnapshot().ExtensionPending);
        }
    }

    [Fact]
    public async Task M2_Extension_without_native_approval_refused_and_single_use_approval_id_completes_it()
    {
        // Part 1: FailClosedNativeApprovalService refuses extension request (Windows fail-closed).
        var failClosedExtApproval = new IdentityOnlyFailClosedExtensionApproval();
        await using (var envFailClosed = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: failClosedExtApproval))
        {
            var offerRes = await envFailClosed.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = envFailClosed.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await envFailClosed.WaitForIdentityPromptAsync(() => failClosedExtApproval.LastPrompt is not null);

            var idApproval = failClosedExtApproval.LastPrompt!.ApprovalId;
            Assert.True(await envFailClosed.Coordinator.SubmitIdentityDecisionAsync(idApproval, allowed: true));
            _ = await console.ReadNextSealedJsonAsync();

            var reqRes = envFailClosed.Coordinator.RequestSessionExtensionApproval();
            Assert.False(reqRes.Succeeded);
            Assert.True(reqRes.IsForbidden);
        }

        // Part 2: With INativeApprovalService wired, RequestSessionExtensionApproval returns pending,
        // wrong approval_id is refused, valid approval_id completes extension, and replay is refused.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var reqRes = env.Coordinator.RequestSessionExtensionApproval();
            Assert.True(reqRes.Succeeded);
            Assert.True(reqRes.Pending);
            Assert.NotNull(env.NativeApproval.LastExtensionPrompt);
            Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);

            var approvalId = env.NativeApproval.LastExtensionPrompt!.ApprovalId;

            // Wrong approval_id refused
            var wrongRes = await env.Coordinator.SubmitExtensionDecisionAsync("wrong-id", allowed: true);
            Assert.False(wrongRes.Succeeded);

            // Valid approval_id completes extension
            var okRes = await env.Coordinator.SubmitExtensionDecisionAsync(approvalId, allowed: true);
            Assert.True(okRes.Succeeded, okRes.FailureReason);
            Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);

            // Single-use: replaying the same approval_id is refused
            var replayRes = await env.Coordinator.SubmitExtensionDecisionAsync(approvalId, allowed: true);
            Assert.False(replayRes.Succeeded);
        }
    }

    // =========================================================================
    // M3: CancelOfferAsync races (in-flight StartOfferAsync & post-OfferOpen state)
    // =========================================================================

    [Fact]
    public async Task M3_CancelOfferAsync_cancels_in_flight_StartOfferAsync_and_does_not_tear_down_AwaitingIdentityApproval()
    {
        // Race 1: CancelOfferAsync while StartOfferAsync is in flight aborts offer creation.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Api.OnCreateOfferCancellableAsync = async ct =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };

            var startTask = env.Coordinator.StartOfferAsync("com.ibuypower.control");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await env.Coordinator.CancelOfferAsync();
            release.TrySetResult();

            var startRes = await startTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(startRes.Succeeded);
            Assert.Equal(AssistProtocolState.Off, env.Coordinator.State);
        }

        // Race 2: Once handshake transitioned OfferOpen -> AwaitingIdentityApproval, CancelOfferAsync is a no-op.
        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await env.WaitForIdentityPromptAsync();

            await env.Coordinator.CancelOfferAsync();

            Assert.Equal(AssistProtocolState.AwaitingIdentityApproval, env.Coordinator.State);
            Assert.False(env.Api.CancelOfferCalled);
        }
    }

    // =========================================================================
    // L1 & L2: StopAsync shutdown timeout + DisposeAsync event unsubscribe
    // =========================================================================

    [Fact]
    public async Task L1_StopAsync_bounds_stalled_device_end_with_shutdown_token()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        var (_, _) = await env.StartActiveSessionAsync();

        env.Api.OnRequestDeviceEndChallengeAsync = ct => Task.Delay(Timeout.Infinite, ct);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await env.Coordinator.StopAsync(stopCts.Token);
        sw.Stop();

        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"StopAsync took too long: {sw.Elapsed}");
    }

    [Fact]
    public async Task L2_DisposeAsync_unsubscribes_from_StoreProvenanceStore_CapabilityRevokedOrRemoved()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var provenance = new StoreProvenanceStore(tempRoot);
            provenance.RecordMarketplaceInstall(
                "com.ibuypower.control",
                "1.0.0",
                new string('a', 64),
                "sig",
                new string('b', 64),
                declaredSupportAssist: true,
                explicitUserInstallApproval: true);

            var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
            Assert.Equal(0, provenance.CapabilityRevokedOrRemovedSubscriberCountForTest);
            env.Coordinator.AttachProvenanceStore(provenance);
            Assert.Equal(1, provenance.CapabilityRevokedOrRemovedSubscriberCountForTest);
            await env.DisposeAsync();

            // DisposeAsync MUST actually remove the coordinator's subscription from StoreProvenanceStore.
            Assert.Equal(0, provenance.CapabilityRevokedOrRemovedSubscriberCountForTest);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Untested Rule 1: Query-token caller rejection on /assist/*
    // =========================================================================

    [Fact]
    public async Task UntestedRule1_Query_token_caller_is_rejected_on_assist_routes()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(dirService);
                });
            });

            using var client = factory.CreateClient();
            var desktopToken = await PairDesktopTokenAsync(client);

            // Passing desktop token via ?token= query parameter without Authorization header MUST be rejected (401).
            using var resp = await client.GetAsync($"/assist/status?token={Uri.EscapeDataString(desktopToken)}");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Untested Rule 4: Receipt export negative cases (400, 404, 409)
    // =========================================================================

    [Fact]
    public async Task UntestedRule4_Receipt_export_rejects_invalid_uuid_400_missing_404_and_tampered_409()
    {
        if (!ShouldAssistBeRegisteredInCurrentBuild())
            return;

        var tempRoot = CreateTempDir();
        try
        {
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);

            using var keyProvider = new ProtectedFileDeviceIdentityKeyStore(tempRoot);
            var auditStore = new LocalAuditChainStore(keyProvider, tempRoot);
            var tamperedId = Guid.NewGuid().ToString("D");
            var tamperedSessionId = Guid.NewGuid().ToString("D");
            auditStore.StartSession(tamperedId, new AuditEntryInput(
                EventType: AuditEventTypes.OfferCreated,
                TimestampMonoMs: 1000,
                TimestampUtcMs: 1_780_000_000_000UL,
                SessionId: tamperedSessionId,
                RedactedSummary: "brand=ibuypower"));
            auditStore.FinalizeSession(tamperedId, 2000, 1_780_000_001_000UL, tamperedSessionId, null, "customer_end");

            // Tamper the persisted receipt file on disk so ExportReceiptJson fails verification (409).
            var receiptFile = Directory.GetFiles(tempRoot, $"*{tamperedId}*", SearchOption.AllDirectories).First();
            var original = File.ReadAllText(receiptFile);
            File.WriteAllText(receiptFile, original.Replace("brand=ibuypower", "brand=tampered!", StringComparison.Ordinal));
            var reloadedAuditStore = new LocalAuditChainStore(keyProvider, tempRoot);

            using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IBrandDirectoryService>();
                    services.AddSingleton<IBrandDirectoryService>(dirService);
                    services.RemoveAll<ILocalAuditChainStore>();
                    services.AddSingleton<ILocalAuditChainStore>(reloadedAuditStore);
                });
            });

            using var client = factory.CreateClient();
            var token = await PairDesktopTokenAsync(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. Non-UUID / path traversal -> 400
            using var badUuid = await client.GetAsync("/assist/receipts/not-a-uuid/export");
            Assert.Equal(HttpStatusCode.BadRequest, badUuid.StatusCode);

            // 2. Missing receipt -> 404
            var missingId = Guid.NewGuid().ToString("D");
            using var missing = await client.GetAsync($"/assist/receipts/{missingId}/export");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            // 3. Tampered receipt -> 409
            using var tampered = await client.GetAsync($"/assist/receipts/{tamperedId}/export");
            Assert.Equal(HttpStatusCode.Conflict, tampered.StatusCode);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Untested Rule 6: MarketplaceAppEligibilityChecker edge cases
    // =========================================================================

    [Fact]
    public void UntestedRule6_MarketplaceAppEligibilityChecker_rejects_symlinks_version_mismatch_and_corrupt_provenance()
    {
        var tempRoot = CreateTempDir();
        try
        {
            var userRoot = Path.Combine(tempRoot, "user-apps");
            var externalRoot = Path.Combine(tempRoot, "external");
            Directory.CreateDirectory(userRoot);
            Directory.CreateDirectory(externalRoot);

            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var storeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var storeSpki = Convert.ToBase64String(storeKey.ExportSubjectPublicKeyInfo());
            var clock = new FixedClock(1_780_000_000L);

            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);
            var signedDir = CreateSignedDirectory(dirKey, "dir-1", apiKey, version: 1, now: clock.UtcNowUnixSeconds, entryPointAppId: "com.ibuypower.control");
            Assert.True(dirService.ApplySignedDirectory(signedDir, clock.UtcNowUnixSeconds).IsValid);

            var provenance = new StoreProvenanceStore(tempRoot);
            var registry = new AppRegistry(() => new[] { new AppInstallPaths.Root(userRoot, AppInstallPaths.Source.User) });
            var checker = new MarketplaceAppEligibilityChecker(registry, provenance, dirService, clock, storeSpki);

            // 1. Symlink app directory -> rejected
            var externalApp = WriteTestApp(externalRoot, "com.ibuypower.control", "1.0.0", supportAssist: true);
            var symlinkAppPath = Path.Combine(userRoot, "com.ibuypower.control");
            Directory.CreateSymbolicLink(symlinkAppPath, externalApp);
            var extHash = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(externalApp, "manifest.json"));
            var sha1 = new string('1', 64);
            provenance.RecordMarketplaceInstall("com.ibuypower.control", "1.0.0", sha1, SignStoreArtifact(storeKey, "com.ibuypower.control", "1.0.0", sha1), extHash, declaredSupportAssist: true, explicitUserInstallApproval: true);
            registry.Refresh();
            Assert.False(checker.IsAppEligible("com.ibuypower.control", out var symDirErr));
            Assert.Contains("symlink", symDirErr!, StringComparison.OrdinalIgnoreCase);
            Directory.Delete(symlinkAppPath);

            // 2. Symlink manifest.json -> rejected
            var appDir = WriteTestApp(userRoot, "com.ibuypower.control", "1.0.0", supportAssist: true);
            File.Delete(Path.Combine(appDir, "manifest.json"));
            File.CreateSymbolicLink(Path.Combine(appDir, "manifest.json"), Path.Combine(externalApp, "manifest.json"));
            registry.Refresh();
            Assert.False(checker.IsAppEligible("com.ibuypower.control", out var symManifestErr));
            Assert.Contains("symlink", symManifestErr!, StringComparison.OrdinalIgnoreCase);

            // 3. Version mismatch between manifest.json and provenance -> rejected
            File.Delete(Path.Combine(appDir, "manifest.json"));
            WriteTestApp(userRoot, "com.ibuypower.control", "2.0.0", supportAssist: true);
            registry.Refresh();
            Assert.False(checker.IsAppEligible("com.ibuypower.control", out var verErr));
            Assert.Contains("version", verErr!, StringComparison.OrdinalIgnoreCase);

            // 4. Corrupt store-provenance.json -> fail closed on reload
            var provFile = Path.Combine(tempRoot, "assist", "store-provenance.json");
            File.WriteAllText(provFile, "{ not valid json !!!");
            var reloaded = new StoreProvenanceStore(tempRoot);
            Assert.False(reloaded.TryGet("com.ibuypower.control", out _));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Untested Rule 7: HttpBrandDirectoryFetcher & BrandDirectoryPoller edge cases
    // =========================================================================

    [Fact]
    public async Task UntestedRule7_Directory_fetcher_and_poller_edge_cases()
    {
        var tempRoot = CreateTempDir();
        try
        {
            using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var clock = new FixedClock(1_780_000_000L);
            var pinnedKeys = new PinnedKeySet(new[]
            {
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), 0, long.MaxValue, new[] { AssistKeyPurposes.BrandDirectory }),
            });
            var dirService = new BrandDirectoryService(pinnedKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);

            // 1. HTTP 3xx redirect refused
            using (var http302 = new HttpClient(new StubHttpHandler(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://evil.example/dir.bin");
                return r;
            })))
            using (var fetcher302 = new HttpBrandDirectoryFetcher(dirService, "https://dir.hellonexus.com/brand-directory.bin", clock, http302))
            {
                var res = await fetcher302.FetchAndApplyAsync();
                Assert.False(res.IsValid);
                Assert.Contains("302", res.Error ?? "");
            }

            // 2. >128 KiB response cap refused
            using (var httpBig = new HttpClient(new StubHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[HttpBrandDirectoryFetcher.MaxDirectoryBytes + 1]) })))
            using (var fetcherBig = new HttpBrandDirectoryFetcher(dirService, "https://dir.hellonexus.com/brand-directory.bin", clock, httpBig))
            {
                var res = await fetcherBig.FetchAndApplyAsync();
                Assert.False(res.IsValid);
                Assert.Contains("maximum allowed size", res.Error ?? "", StringComparison.OrdinalIgnoreCase);
            }

            // 3. HTTP 500 error handling
            using (var http500 = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))))
            using (var fetcher500 = new HttpBrandDirectoryFetcher(dirService, "https://dir.hellonexus.com/brand-directory.bin", clock, http500))
            {
                var res = await fetcher500.FetchAndApplyAsync();
                Assert.False(res.IsValid);
                Assert.Contains("500", res.Error ?? "");
            }

            // 4. FocusNetworkGate.IsHeld skips poll
            var countingFetcher = new CountingDirectoryFetcher();
            var poller = new BrandDirectoryPoller(dirService, countingFetcher, () => true);
            FocusNetworkGate.Set(true);
            try
            {
                var polled = await poller.PollOnceAsync();
                Assert.False(polled);
                Assert.Equal(0, countingFetcher.FetchCount);
            }
            finally
            {
                FocusNetworkGate.Set(false);
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Review 2 Fix Pass Tests: M1, M2, M3, L1
    // =========================================================================

    [Fact]
    public async Task Review2_M1_Extension_prompt_timeout_calls_CancelPrompt_outside_gate()
    {
        var probeApproval = new GateDeadlockProbeNativeApprovalService();
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(nativeApprovalOverride: probeApproval);
        probeApproval.Coordinator = env.Coordinator;

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync(() => probeApproval.LastIdentityPrompt is not null);

        Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(probeApproval.LastIdentityPrompt!.ApprovalId, allowed: true));
        _ = await console.ReadNextSealedJsonAsync(); // identity_decision
        var liveness = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // Respond to liveness so advancing clock for extension prompt timeout does not trip liveness first.
        var prevLivenessDeadline = env.Coordinator.LivenessDeadlineMonoSeconds;
        await console.SendSealedAsync(AssistControlMessages.SerializeLivenessResponse(
            liveness.RootElement.GetProperty("epoch").GetUInt32(),
            liveness.RootElement.GetProperty("challenge_id").GetString()!,
            liveness.RootElement.GetProperty("nonce").GetString()!));
        await env.WaitForAsync(() => env.Coordinator.LivenessDeadlineMonoSeconds > prevLivenessDeadline, "liveness_response processed");

        var reqRes = env.Coordinator.RequestSessionExtensionApproval();
        Assert.True(reqRes.Succeeded && reqRes.Pending);
        var extApprovalId = probeApproval.LastExtensionPrompt!.ApprovalId;

        // Advance past the 60s extension prompt timeout (while staying below 180s lease / 600s idle)
        // and drive CheckDeadlinesOnceAsync directly so CancelPrompt runs synchronously in this test.
        env.Clock.AdvanceSeconds(65);
        await env.Coordinator.CheckDeadlinesOnceAsync();

        Assert.True(probeApproval.CancelPromptCalled);
        Assert.Equal(extApprovalId, probeApproval.LastCancelledApprovalId);
        Assert.Equal("extension_prompt_timeout", probeApproval.LastCancelledReason);
        Assert.True(probeApproval.GateWasUnlockedDuringCancelPrompt, "CancelPrompt MUST NOT be invoked while holding _gate.");

        // Late submission of the timed-out approval_id is refused.
        var lateRes = await env.Coordinator.SubmitExtensionDecisionAsync(extApprovalId, allowed: true);
        Assert.False(lateRes.Succeeded);
    }

    [Fact]
    public async Task Review2_M2_CancelOfferAsync_in_StartOfferAsync_commit_window_still_cancels_offer()
    {
        var cancelHookSink = new CancelDuringOfferShownUiSink();
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(uiSinkOverride: cancelHookSink);
        cancelHookSink.OnCodeShown = () => env.Coordinator.CancelOfferAsync();

        // StartOfferAsync commits OfferOpen under _gate, releases _gate, invokes OnOfferCodeShown
        // (which runs CancelOfferAsync BEFORE StartOfferAsync's finally block runs!), and returns.
        var startRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(startRes.Succeeded, startRes.FailureReason);
        Assert.NotNull(cancelHookSink.CancelTask);
        await cancelHookSink.CancelTask!.WaitAsync(TimeSpan.FromSeconds(3));

        // The cancellation MUST NOT be silently dropped: offer is Ended, PRS wiped, API cancel sent.
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
        Assert.True(env.Api.CancelOfferCalled);
    }

    [Fact]
    public async Task Review2_M3_Old_max_lease_minted_during_in_flight_extend_never_clears_PENDING_COMMIT()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync();
        var (offerRes, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        var extendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExtend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long oldMax = 0;
        long expectedNewMax = 0;

        env.Api.OnExtendSessionAsync = async (_, envelopeBytes, _) =>
        {
            var payload = AssistSessionEndToEndTests.FakeAssistApiClient.ExtractSignedEnvelopePayload(envelopeBytes);
            using var doc = JsonDocument.Parse(payload);
            oldMax = doc.RootElement.GetProperty("old_max_session_exp").GetInt64();
            expectedNewMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
            extendEntered.TrySetResult();
            await releaseExtend.Task;
            // Step 3: nexus-api committed max_session_exp = new, but HTTP response was lost.
            throw new TaskCanceledException("Simulated HTTP response loss after server commit.");
        };

        // Step 1 (t = 100): Start /extend (_pendingExtensionIatUnix = estNow ~ 102, _pendingExtensionInFlight = true).
        var extendTask = env.Coordinator.ExtendSessionByCustomerAsync();
        await extendEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Step 2 (t = 103): While /extend is still in flight, console renews and nexus-api mints
        // lease(seq = 2, iat = +3s > _pendingExtensionIatUnix, max_session_exp = old).
        env.Clock.AdvanceSeconds(3);
        var delayedOldMaxLease = env.Api.MintLease(
            offerRes.Code!.SessionId,
            console.ConsoleKeyFpHex,
            seq: 2,
            iat: env.Clock.UtcNowUnixSeconds,
            maxSessionExpOverride: oldMax);

        // Step 3 (t = 105): /extend times out -> _pendingExtensionInFlight = false, PENDING_COMMIT stays staged.
        env.Clock.AdvanceSeconds(2);
        releaseExtend.TrySetResult();
        var extendRes = await extendTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(extendRes.Succeeded);
        Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);

        // Step 4 (t = 106): Delayed old-max lease(seq = 2) arrives. MUST NOT clear PENDING_COMMIT!
        env.Clock.AdvanceSeconds(1);
        await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(delayedOldMaxLease));

        // Step 5 (t = 107): Subsequent lease(seq = 3, max_session_exp = new) arrives -> MUST confirm PENDING_COMMIT!
        env.Clock.AdvanceSeconds(1);
        var confirmingNewMaxLease = env.Api.MintLease(
            offerRes.Code.SessionId,
            console.ConsoleKeyFpHex,
            seq: 3,
            iat: env.Clock.UtcNowUnixSeconds,
            maxSessionExpOverride: expectedNewMax);
        await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(confirmingNewMaxLease));

        await env.WaitForAsync(() => env.Coordinator.GetHostStatusSnapshot().Extended, "extension confirmed after delayed old-max lease");
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
    }

    [Fact]
    public void Review2_L1_StoreProvenanceStore_fires_CapabilityRevokedOrRemoved_when_SaveLocked_throws()
    {
        var tempRoot = CreateTempDir();
        try
        {
            const string appId = "com.ibuypower.control";

            // Case 1: RecordMarketplaceInstall (declaredSupportAssist: true) on an approved app when SaveLocked throws.
            var root1 = Path.Combine(tempRoot, "case1");
            Directory.CreateDirectory(root1);
            var store1 = new StoreProvenanceStore(root1);
            store1.RecordMarketplaceInstall(appId, "1.0.0", new string('a', 64), "sig1", new string('b', 64), declaredSupportAssist: true, explicitUserInstallApproval: true);
            Directory.Delete(Path.Combine(root1, "assist"), recursive: true);
            File.WriteAllText(Path.Combine(root1, "assist"), "blocker-file");

            string? revokedReason1 = null;
            store1.CapabilityRevokedOrRemoved += (id, reason) => { if (id == appId) revokedReason1 = reason; };
            Assert.ThrowsAny<IOException>(() =>
                store1.RecordMarketplaceInstall(appId, "1.1.0", new string('c', 64), "sig2", new string('d', 64), declaredSupportAssist: true));
            Assert.Equal("capability_revoked", revokedReason1);
            Assert.False(store1.TryGet(appId, out _));

            // Case 2: SetSupportAssistApproved(appId, approved: false) on an approved app when SaveLocked throws.
            var root2 = Path.Combine(tempRoot, "case2");
            Directory.CreateDirectory(root2);
            var store2 = new StoreProvenanceStore(root2);
            store2.RecordMarketplaceInstall(appId, "1.0.0", new string('a', 64), "sig1", new string('b', 64), declaredSupportAssist: true, explicitUserInstallApproval: true);
            Directory.Delete(Path.Combine(root2, "assist"), recursive: true);
            File.WriteAllText(Path.Combine(root2, "assist"), "blocker-file");

            string? revokedReason2 = null;
            store2.CapabilityRevokedOrRemoved += (id, reason) => { if (id == appId) revokedReason2 = reason; };
            Assert.ThrowsAny<IOException>(() => store2.SetSupportAssistApproved(appId, approved: false));
            Assert.Equal("capability_revoked", revokedReason2);
            Assert.True(store2.TryGet(appId, out var rec2));
            Assert.False(rec2!.SupportAssistApproved);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    // =========================================================================
    // Untested Rule 8: DEV_TOOLS harness routes
    // =========================================================================

#if MACOS && DEV_TOOLS
    [Fact]
    public async Task UntestedRule8_Dev_harness_routes_expose_pending_approval_and_submit_identity_and_extension_decisions()
    {
        var devApproval = new DevNativeApprovalService();
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(nativeApprovalOverride: devApproval);

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var prs = AssistSessionEndToEndTests.ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync(() => devApproval.PendingPrompt is not null);

        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                services.RemoveAll<IBrandDirectoryService>();
                services.AddSingleton<IBrandDirectoryService>(env.DirectoryService);
                services.RemoveAll<INativeApprovalService>();
                services.AddSingleton<INativeApprovalService>(devApproval);
                services.RemoveAll<AssistSessionCoordinator>();
                services.AddSingleton(env.Coordinator);
            });
        });

        using var client = factory.CreateClient();
        var token = await PairDesktopTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. GET /assist/dev/pending-approval returns pending identity prompt
        using var pendingIdResp = await client.GetAsync("/assist/dev/pending-approval");
        Assert.Equal(HttpStatusCode.OK, pendingIdResp.StatusCode);
        using (var doc = JsonDocument.Parse(await pendingIdResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("pending").GetBoolean());
            Assert.Equal("identity", doc.RootElement.GetProperty("kind").GetString());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("approvalId").GetString()));
        }

        // 2. POST /assist/dev/identity-decision approves and activates session
        using var approveIdResp = await client.PostAsync(
            "/assist/dev/identity-decision",
            new StringContent("{\"allowed\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, approveIdResp.StatusCode);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        _ = await console.ReadNextSealedJsonAsync(); // identity_decision
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // 3. POST /assist/session/extend returns 202 pending -> GET /assist/dev/pending-approval shows extension prompt
        using var extendReqResp = await client.PostAsync("/assist/session/extend", null);
        Assert.Equal(HttpStatusCode.Accepted, extendReqResp.StatusCode);

        using var pendingExtResp = await client.GetAsync("/assist/dev/pending-approval");
        Assert.Equal(HttpStatusCode.OK, pendingExtResp.StatusCode);
        string extApprovalId;
        using (var doc = JsonDocument.Parse(await pendingExtResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("pending").GetBoolean());
            Assert.Equal("extension", doc.RootElement.GetProperty("kind").GetString());
            extApprovalId = doc.RootElement.GetProperty("approvalId").GetString()!;
            Assert.False(string.IsNullOrEmpty(extApprovalId));
        }

        // 4. POST /assist/dev/extension-decision completes the extension
        using var approveExtResp = await client.PostAsync(
            "/assist/dev/extension-decision",
            new StringContent($"{{\"approvalId\":\"{extApprovalId}\",\"allowed\":true}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, approveExtResp.StatusCode);
        Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);
    }
#endif

    // =========================================================================
    // Helpers
    // =========================================================================

    private static bool ShouldAssistBeRegisteredInCurrentBuild()
    {
#if DEV_TOOLS
        return true;
#else
        return Nexus.Service.Common.ClientCredential.IsOfficial;
#endif
    }

    private static async Task<string> PairDesktopTokenAsync(HttpClient client)
    {
        using var resp = await client.GetAsync("/pair");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private static byte[] BuildSignedAppZip(string appId, string version, bool supportAssist)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var capJson = supportAssist ? "{\"support.assist\":true}" : "{}";
            var manifest = $"{{\"schema\":\"nexus.app/1\",\"id\":\"{appId}\",\"name\":\"Test App\",\"version\":\"{version}\",\"runtime\":\"sdk\",\"capabilities\":{capJson}}}";
            var mEntry = zip.CreateEntry("manifest.json");
            using (var w = new StreamWriter(mEntry.Open(), new UTF8Encoding(false)))
                w.Write(manifest);

            var wEntry = zip.CreateEntry("widget.mjs");
            using (var w = new StreamWriter(wEntry.Open(), new UTF8Encoding(false)))
                w.Write("export default {};");
        }
        return ms.ToArray();
    }

    private static string WriteTestApp(string root, string appId, string version, bool supportAssist)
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

    private static byte[] CreateSignedDirectory(
        ECDsa dirKey,
        string dirKid,
        ECDsa apiKey,
        ulong version,
        long now,
        string entryPointAppId)
    {
        var apiSpkiB64 = AssistControlMessages.Base64UrlEncode(apiKey.ExportSubjectPublicKeyInfo());
        var payloadJson = $$"""
        {
          "version": {{version}},
          "issued_at": {{now - 10}},
          "expires_at": {{now + 86400}},
          "global_kill_switch": false,
          "relay_allowlist": ["wss://relay.assist.test:8443/ws/support"],
          "api_keys": [
            {
              "kid": "api-1",
              "spki_der": "{{apiSpkiB64}}",
              "not_before": 0,
              "not_after": {{now + 86400}},
              "purposes": ["rep_cred", "lease", "host_ticket", "revoke"]
            }
          ],
          "revoked_api_kids": [],
          "console_bundles": {
            "min_security_version": 1,
            "allowed_bundles": [
              {
                "web_commit": "0000000000000000000000000000000000000000",
                "security_version": 1,
                "bundle_integrity_digest": "sha384-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
              }
            ],
            "revoked_web_commits": []
          },
          "brands": [
            {
              "brand_id": "ibuypower",
              "brand_name": "iBUYPOWER",
              "status": "active",
              "entry_point_app_ids": ["{{entryPointAppId}}"],
              "pc_proof": { "min_level": 1, "smbios_manufacturers": ["iBUYPOWER"], "attestation_pubkeys": [] },
              "session_policy": { "default_duration_min": 60, "max_duration_min": 120, "allowed_change_groups": ["lighting"] }
            }
          ]
        }
        """;
        return SignedEnvelope.Create(
            AssistDomainSeparators.BrandDirectory,
            dirKid,
            Encoding.UTF8.GetBytes(payloadJson),
            input => dirKey.SignData(input.Span, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-assist-fix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class FixedClock : IAssistClock
    {
        private readonly long _utc;
        public FixedClock(long utc) => _utc = utc;
        public long MonotonicNowSeconds => 1000;
        public ulong MonotonicNowMs => 1_000_000UL;
        public long UtcNowUnixSeconds => _utc;
        public ulong UtcNowUnixMs => (ulong)_utc * 1000UL;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class CountingDirectoryFetcher : IBrandDirectoryFetcher
    {
        public int FetchCount { get; private set; }
        public bool IsConfigured => true;
        public Task<BrandDirectoryUpdateResult> FetchAndApplyAsync(CancellationToken ct = default)
        {
            FetchCount++;
            return Task.FromResult(BrandDirectoryUpdateResult.Fail(BrandDirectoryFailure.MissingDirectory, "stub"));
        }
    }

    private sealed class ToggleEligibilityChecker : IAppEligibilityChecker
    {
        public volatile bool IsEligible = true;
        public bool IsAppEligible(string appId, out string? failureReason)
        {
            if (IsEligible)
            {
                failureReason = null;
                return true;
            }
            failureReason = "Revoked in test.";
            return false;
        }
    }

    private sealed class SwitchablePeerResolver : ILoopbackPeerResolver
    {
        public LoopbackPeerInfo? CurrentPeer { get; set; }
        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            peer = CurrentPeer;
            return peer is not null;
        }
    }

    private sealed class IdentityOnlyFailClosedExtensionApproval : INativeApprovalService
    {
        public NativeIdentityPromptRequest? LastPrompt { get; private set; }
        public void ShowIdentityPrompt(NativeIdentityPromptRequest request) => LastPrompt = request;
        public void CancelPrompt(string approvalId, string reason) { }
        public bool ShowExtensionPrompt(NativeExtensionPromptRequest request) => false;
    }

    private sealed class GateDeadlockProbeNativeApprovalService : INativeApprovalService
    {
        public AssistSessionCoordinator? Coordinator { get; set; }
        public NativeIdentityPromptRequest? LastIdentityPrompt { get; private set; }
        public NativeExtensionPromptRequest? LastExtensionPrompt { get; private set; }
        public bool CancelPromptCalled { get; private set; }
        public string? LastCancelledApprovalId { get; private set; }
        public string? LastCancelledReason { get; private set; }
        public bool GateWasUnlockedDuringCancelPrompt { get; private set; }

        public void ShowIdentityPrompt(NativeIdentityPromptRequest request) => LastIdentityPrompt = request;

        public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
        {
            LastExtensionPrompt = request;
            return true;
        }

        public void CancelPrompt(string approvalId, string reason)
        {
            CancelPromptCalled = true;
            LastCancelledApprovalId = approvalId;
            LastCancelledReason = reason;
            if (Coordinator is not null)
            {
                // Acquiring _gate from another thread MUST succeed without deadlocking.
                GateWasUnlockedDuringCancelPrompt = Task.Run(() => Coordinator.GetHostStatusSnapshot()).Wait(TimeSpan.FromSeconds(2));
            }
        }
    }

    private sealed class CancelDuringOfferShownUiSink : ISupportHostUiSink
    {
        public Func<Task>? OnCodeShown { get; set; }
        public Task? CancelTask { get; private set; }

        public void OnOfferCodeShown(SupportCodeDisplayData code)
        {
            if (OnCodeShown is not null)
            {
                // Synchronously invoke CancelOfferAsync right in the commit window before StartOfferAsync's finally runs.
                CancelTask = OnCodeShown();
            }
        }

        public void OnOfferBurned(string sessionId, string message) { }
        public void OnSessionStateChanged(AssistProtocolState state, string? sessionId) { }
        public void OnSessionEnded(string? sessionId, string reason) { }
    }
}
