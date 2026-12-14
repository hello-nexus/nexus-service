using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Relay;
using Nexus.Service.Security;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for security audit findings H7 (plain-HTTP LAN surface,
/// firewall Public profile, Host header allowlist) and M3 (unsolicited Wi-Fi
/// pairing prompts, source address in attention notices, per-device power and
/// screen-capture permissions). Every security assertion here fails without the
/// H7/M3 fixes.
/// </summary>
public class H7M3NetworkAndPairingTests
{
    private const string PhoneUa = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148";

    private static PanelPhonePairingService NewPairing(InMemoryConfigStore? store = null, MultiplexHub? hub = null) =>
        new(store ?? new InMemoryConfigStore(), hub ?? new MultiplexHub())
        {
            PublicLinkHost = "",
            SpkiFingerprint = "fp-h7-m3-test",
        };

    private static DefaultHttpContext MakeCtx(
        string remoteIp,
        string host,
        bool isHttps,
        string method = "GET",
        string path = "/ping",
        string? bearer = null,
        string? userAgent = PhoneUa)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        ctx.Request.Host = new HostString(host);
        ctx.Request.Scheme = isHttps ? "https" : "http";
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (!string.IsNullOrEmpty(userAgent))
            ctx.Request.Headers["User-Agent"] = userAgent;
        if (!string.IsNullOrEmpty(bearer))
            ctx.Request.Headers.Authorization = "Bearer " + bearer;
        return ctx;
    }

    // ── H7: Firewall profile policy & upgrade repair ────────────────────

    [Fact]
    public void FirewallRulePolicy_DropsPublicProfile()
    {
        Assert.Equal("private,domain", FirewallRulePolicy.AllowedProfiles);
        Assert.DoesNotContain("public", FirewallRulePolicy.AllowedProfiles, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|Profile=Public|LPort=9400|Name=NexusService|")]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|LPort=9443|Name=NexusService|")]
    // Windows omits |Profile=| entirely when a rule applies to all profiles (observed live on Windows 11).
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusService|")]
    public void FirewallRulePolicy_FlagsLegacyPublicRulesForUpgradeRepair(string legacyRule)
    {
        Assert.True(FirewallRulePolicy.NeedsProfileRepair(legacyRule));
    }

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusService|")]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|LPort=9443|Name=NexusService|")]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|Name=Some Other App|")]
    [InlineData("")]
    public void FirewallRulePolicy_LeavesRepairedAndForeignRulesAlone(string rule)
    {
        Assert.False(FirewallRulePolicy.NeedsProfileRepair(rule));
    }

    // ── H7: Host header allowlist (DNS-rebinding defense) ───────────────

    [Theory]
    [InlineData("localhost:9400")]
    [InlineData("127.0.0.1:9400")]     // desktop, kiosks, AND Android PanelLoopbackProxy over :9443
    [InlineData("[::1]:9400")]
    [InlineData("192.168.1.50:9443")]  // iOS / Android LAN HTTPS
    [InlineData("192.168.1.50:9400")]  // LAN web remote browser
    [InlineData("10.0.0.7:9443")]
    [InlineData("my-gaming-pc.local:9443")]
    [InlineData("my-gaming-pc.local.:9443")]
    public void HostAllowlist_AcceptsLegitimateLocalAndLanHosts(string host)
    {
        var ctx = MakeCtx("192.168.1.88", host, isHttps: true);
        Assert.True(AuthRequestPolicy.IsAllowedHostHeader(ctx));
    }

    [Fact]
    public void HostAllowlist_AcceptsMachineName()
    {
        var ctx = MakeCtx("192.168.1.88", $"{Environment.MachineName}:9443", isHttps: true);
        Assert.True(AuthRequestPolicy.IsAllowedHostHeader(ctx));
    }

    [Theory]
    [InlineData("evil.example.com:9400")]
    [InlineData("rebind.attacker.net:9443")]
    [InlineData("sub.host.local:9443")]
    [InlineData("-bad.local:9443")]
    [InlineData(".local:9443")]
    public void HostAllowlist_RejectsExternalDnsRebindingHosts(string host)
    {
        var ctx = MakeCtx("127.0.0.1", host, isHttps: false);
        Assert.False(AuthRequestPolicy.IsAllowedHostHeader(ctx));
    }

    [Fact]
    public void HostAllowlist_RejectsMissingHostHeader()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.False(AuthRequestPolicy.IsAllowedHostHeader(ctx));
    }

    // ── H7: Plain-HTTP LAN restrictions & HTTPS session downgrade guard ─

    [Fact]
    public void PairBroadcastPublicGet_RequiresLoopbackOrHttps()
    {
        Assert.False(PathAuthMiddleware.IsPublicEndpoint(
            MakeCtx("192.168.1.50", "192.168.1.10:9400", isHttps: false, path: "/panel/phone/pair-broadcast"),
            "/panel/phone/pair-broadcast"));
        Assert.True(PathAuthMiddleware.IsPublicEndpoint(
            MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true, path: "/panel/phone/pair-broadcast"),
            "/panel/phone/pair-broadcast"));
        Assert.True(PathAuthMiddleware.IsPublicEndpoint(
            MakeCtx("127.0.0.1", "localhost:9400", isHttps: false, path: "/panel/phone/pair-broadcast"),
            "/panel/phone/pair-broadcast"));
    }

    [Fact]
    public void HttpsClaimedSession_RejectedOverCleartextLan_AllowedOverHttpsAndUsbTunnel()
    {
        var pairing = NewPairing();
        pairing.ArmWifiPairing();
        var initCtx = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true);
        var init = pairing.InitiatePairWifi("iPhone", initCtx);
        Assert.True(init.Accepted);
        Assert.Equal("approved", pairing.HostDecisionPairCode(init.RequestId!, true).Status);
        var confirmed = pairing.ConfirmPairCode(init.RequestId!, true, initCtx);
        Assert.Equal("approved", confirmed.Status);
        var token = confirmed.Token!;

        // Cleartext LAN (:9400) must reject an HTTPS-claimed session token.
        var lanHttp = MakeCtx("192.168.1.50", "192.168.1.10:9400", isHttps: false, bearer: token);
        Assert.False(pairing.TryValidateSessionToken(token, lanHttp, out _));

        // LAN HTTPS (:9443) accepts it.
        var lanHttps = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true, bearer: token);
        Assert.True(pairing.TryValidateSessionToken(token, lanHttps, out _));

        // Wired USB ADB tunnel (PhoneTunnelPorts) accepts it.
        var usbTunnel = MakeCtx(PhoneTunnelPorts.PhoneRemote.ToString(), "127.0.0.1:9400", isHttps: false, bearer: token);
        usbTunnel.Items[PhoneTunnelPorts.ItemKey] = true;
        Assert.True(pairing.TryValidateSessionToken(token, usbTunnel, out _));
    }

    [Fact]
    public void HttpClaimedWebRemoteSession_ContinuesWorkingOverLanHttp()
    {
        var pairing = NewPairing();
        var qrUrl = new Uri(pairing.CreatePairQr().Url);
        var pairToken = Uri.UnescapeDataString(
            qrUrl.Query.TrimStart('?').Split('&')
                .Select(p => p.Split('=', 2))
                .First(p => p[0] == "pair")[1]);

        var webRemote = MakeCtx("192.168.1.60", "192.168.1.10:9400", isHttps: false);
        var claim = pairing.Claim(pairToken, "web-dev-1", "Safari", webRemote, supportsSasApproval: true);
        Assert.True(claim.NeedsApproval);
        Assert.Equal("approved", pairing.HostDecisionPairCode(claim.RequestId!, true).Status);
        var confirmed = pairing.ConfirmPairCode(claim.RequestId!, true, webRemote);
        Assert.Equal("approved", confirmed.Status);

        Assert.True(pairing.TryValidateSessionToken(confirmed.Token, webRemote, out _));
    }

    // ── M3: Wi-Fi pairing arming & source address in prompt ─────────────

    [Fact]
    public void InitiatePairWifi_WhenNotArmed_RefusesAndRaisesNoPrompt()
    {
        var hub = new MultiplexHub();
        var pairing = NewPairing(hub: hub);
        var attentionRaised = false;
        var createdRaised = false;
        pairing.PairRequestNeedsAttention += _ => attentionRaised = true;
        pairing.PairRequestCreated += () => createdRaised = true;

        var lanHttps = MakeCtx("192.168.1.99", "192.168.1.10:9443", isHttps: true);
        var res = pairing.InitiatePairWifi("Rogue Phone", lanHttps);

        Assert.False(res.Accepted);
        Assert.Equal("pairing-not-armed", res.Error);
        Assert.True(string.IsNullOrEmpty(res.RequestId));
        Assert.False(attentionRaised);
        Assert.False(createdRaised);
    }

    [Fact]
    public void InitiatePairWifi_UnarmedSpam_HitsRateLimit()
    {
        var pairing = NewPairing();
        var lanHttps = MakeCtx("192.168.1.101", "192.168.1.10:9443", isHttps: true);

        for (var i = 0; i < 5; i++)
        {
            var r = pairing.InitiatePairWifi("Scanner", lanHttps);
            Assert.False(r.Accepted);
            Assert.Equal("pairing-not-armed", r.Error);
        }

        var sixth = pairing.InitiatePairWifi("Scanner", lanHttps);
        Assert.False(sixth.Accepted);
        Assert.Equal("rate-limited", sixth.Error);
    }

    [Fact]
    public void InitiatePairWifi_ArmedByQrOrCodeOrExplicitArm_SucceedsAndIncludesSourceIpInNotice()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;

        PanelPhonePairingService.PairAttentionNotice? receivedNotice = null;
        pairing.PairRequestNeedsAttention += n => receivedNotice = n;

        // Opening QR dialog arms Wi-Fi pairing.
        _ = pairing.CreatePairQr();
        Assert.True(pairing.IsWifiPairingArmed());

        var lanHttps = MakeCtx("192.168.1.77", "192.168.1.10:9443", isHttps: true);
        var ok = pairing.InitiatePairWifi("User iPhone", lanHttps);
        Assert.True(ok.Accepted);
        Assert.NotNull(receivedNotice);
        Assert.Equal("192.168.1.77", receivedNotice!.RemoteAddress);
        Assert.Equal("User iPhone (192.168.1.77)", receivedNotice.FormatDisplayLabel());

        // Advancing clock past arm window disarms automatically.
        pairing.HostDecisionPairCode(ok.RequestId!, false);
        now += (PanelPhonePairingService.PairArmWindowSeconds + 5) * 1000L;
        Assert.False(pairing.IsWifiPairingArmed());

        var afterExpiry = pairing.InitiatePairWifi("Late Phone", lanHttps);
        Assert.False(afterExpiry.Accepted);
        Assert.Equal("pairing-not-armed", afterExpiry.Error);

        // StartPairCode re-arms; SetPairBroadcast("never", 0) disarms.
        _ = pairing.StartPairCode();
        Assert.True(pairing.IsWifiPairingArmed());
        pairing.SetPairBroadcast("never", 0);
        Assert.False(pairing.IsWifiPairingArmed());
    }

    // ── M3: Per-device Power & ScreenCapture permissions ────────────────

    [Fact]
    public void NewPairedSession_StartsWithoutPowerOrScreenCapture_UntilEnabledPerDevice()
    {
        var pairing = NewPairing();
        pairing.ArmWifiPairing();
        var lanHttps = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true);
        var init = pairing.InitiatePairWifi("New iPhone", lanHttps);
        Assert.True(init.Accepted);
        Assert.Equal("approved", pairing.HostDecisionPairCode(init.RequestId!, true).Status);
        var confirmed = pairing.ConfirmPairCode(init.RequestId!, true, lanHttps);
        Assert.Equal("approved", confirmed.Status);

        Assert.True(pairing.TryValidateSessionToken(confirmed.Token, lanHttps, out var sessionId));
        Assert.False(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.Power));
        Assert.False(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));

        var dto = Assert.Single(pairing.GetSessions(0).Sessions);
        Assert.False(dto.AllowPower);
        Assert.False(dto.AllowScreenCapture);

        // Enable Power only: Power allowed, ScreenCapture still denied.
        Assert.True(pairing.SetSessionPermissions(sessionId, allowPower: true, allowScreenCapture: null));
        Assert.True(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.Power));
        Assert.False(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));

        // Enable ScreenCapture too.
        Assert.True(pairing.SetSessionPermissions(sessionId, allowPower: null, allowScreenCapture: true));
        Assert.True(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));
    }

    [Fact]
    public void LegacyPreUpgradeSession_WithNullPermissionFields_KeepsPowerAndScreenCaptureAllowed()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PanelPhoneSessions.Add(new PanelPhoneSessionToken
            {
                Id = "legacy-sess-1",
                Hash = "unused-hash",
                Name = "Existing Phone",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ClaimedOverHttps = true,
                AllowPower = null,
                AllowScreenCapture = null,
            });
        });

        var pairing = NewPairing(store);
        Assert.True(pairing.HasSessionPermission("legacy-sess-1", PhoneSessionPermission.Power));
        Assert.True(pairing.HasSessionPermission("legacy-sess-1", PhoneSessionPermission.ScreenCapture));

        var dto = Assert.Single(pairing.GetSessions(0).Sessions);
        Assert.True(dto.AllowPower);
        Assert.True(dto.AllowScreenCapture);
    }

    [Fact]
    public async Task PathAuthMiddleware_BlocksNewPhoneSessionFromPowerAndScreenCapture_AllowsAfterGrant()
    {
        var store = new InMemoryConfigStore();
        var hub = new MultiplexHub();
        var pairing = NewPairing(store, hub);
        var tokens = new TokenService(store);

        pairing.ArmWifiPairing();
        var lanHttps = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true);
        var init = pairing.InitiatePairWifi("New iPhone", lanHttps);
        pairing.HostDecisionPairCode(init.RequestId!, true);
        var confirmed = pairing.ConfirmPairCode(init.RequestId!, true, lanHttps);
        var phoneToken = confirmed.Token!;
        Assert.True(pairing.TryValidateSessionToken(phoneToken, lanHttps, out var sessionId));

        var services = new ServiceCollection()
            .AddSingleton(pairing)
            .AddSingleton(tokens)
            .BuildServiceProvider();

        var app = new ApplicationBuilder(services);
        app.UseNexusPathAuth();
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        var pipeline = app.Build();

        async Task<int> Invoke(string path, PhoneSessionPermission perm, bool viaRelay)
        {
            var ctx = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true, method: "POST", path: path, bearer: viaRelay ? null : phoneToken);
            ctx.RequestServices = services;
            ctx.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(AllowPanelAccess.Instance, new RequirePhonePermission(perm)),
                path));
            if (viaRelay)
            {
                ctx.Items[RelayHttpDispatcher.TrustedRelayDispatchKey] = RelayHttpDispatcher.TrustedMarker;
                ctx.Items[PathAuthMiddleware.PhoneSessionIdItem] = sessionId;
            }
            await pipeline(ctx);
            return ctx.Response.StatusCode;
        }

        // Denied by default over both LAN and relay.
        Assert.Equal(403, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: false));
        Assert.Equal(403, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: true));
        Assert.Equal(403, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: false));
        Assert.Equal(403, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: true));

        // Granted per device -> 200 OK.
        pairing.SetSessionPermissions(sessionId, allowPower: true, allowScreenCapture: true);
        Assert.Equal(200, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: false));
        Assert.Equal(200, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: true));
        Assert.Equal(200, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: false));
        Assert.Equal(200, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: true));
    }

    [Fact]
    public async Task LivePipeline_HostAllowlist_RejectsExternalDomain_AllowsLocalAndMdns()
    {
        using var factory = new Nexus.Service.Tests.Integration.NexusAppFactory();
        using var client = factory.CreateClient();

        using (var evil = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            evil.Headers.Host = "evil.example.com:9400";
            using var resp = await client.SendAsync(evil);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        using (var androidProxyHost = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            androidProxyHost.Headers.Host = "127.0.0.1:9400";
            using var resp = await client.SendAsync(androidProxyHost);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var mdnsHost = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            mdnsHost.Headers.Host = "my-rig.local:9443";
            using var resp = await client.SendAsync(mdnsHost);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    // ── Review-finding regressions ──────────────────────────────────────

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|Name=NexusService", true)]
    [InlineData("v2.33|Action=Block|Active=TRUE|Dir=In|Protocol=6|Profile=Public|Name=NexusService|", false)]
    [InlineData("v2.33|Action=Allow|Active=FALSE|Dir=In|Protocol=6|Profile=Public|Name=NexusService|", false)]
    public void FirewallRulePolicy_TokenParsing_HandlesMissingTrailingPipeAndPreservesBlockRules(string rule, bool expectedRepair)
    {
        Assert.Equal(expectedRepair, FirewallRulePolicy.NeedsProfileRepair(rule));
    }

    [Fact]
    public void InitiatePairWifi_WiredUsbTunnel_ExemptFromArmingGate()
    {
        var pairing = NewPairing();
        Assert.False(pairing.IsWifiPairingArmed());

        // Real USB ADB tunnel request (server-marked on PhoneTunnelPorts) succeeds unarmed.
        var usbCtx = MakeCtx(PhoneTunnelPorts.PhoneRemote.ToString(), "127.0.0.1:9443", isHttps: true);
        usbCtx.Items[PhoneTunnelPorts.ItemKey] = true;
        var ok = pairing.InitiatePairWifi("Pixel 9", usbCtx);
        Assert.True(ok.Accepted);

        // A LAN caller without the server-side tunnel marker is still refused.
        pairing.HostDecisionPairCode(ok.RequestId!, false);
        var spoofCtx = MakeCtx("192.168.1.88", "192.168.1.10:9443", isHttps: true);
        var refused = pairing.InitiatePairWifi("Rogue", spoofCtx);
        Assert.False(refused.Accepted);
        Assert.Equal("pairing-not-armed", refused.Error);
    }

    [Fact]
    public async Task SetRemoteControlDisabled_DisarmsWifiPairing()
    {
        var pairing = NewPairing();
        pairing.ArmWifiPairing(300);
        Assert.True(pairing.IsWifiPairingArmed());

        await pairing.SetRemoteControlEnabledAsync(false);
        Assert.False(pairing.IsWifiPairingArmed());

        await pairing.SetRemoteControlEnabledAsync(true);
        Assert.False(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public void DeviceLabel_StripsNewlinesAndControlChars_PreventingPromptSpoofing()
    {
        var pairing = NewPairing();
        pairing.ArmWifiPairing();
        PanelPhonePairingService.PairAttentionNotice? notice = null;
        pairing.PairRequestNeedsAttention += n => notice = n;

        var ctx = MakeCtx("192.168.1.77", "192.168.1.10:9443", isHttps: true);
        var res = pairing.InitiatePairWifi("Trusted\r\n(127.0.0.1)\tPhone", ctx);
        Assert.True(res.Accepted);
        Assert.NotNull(notice);
        var formatted = notice!.FormatDisplayLabel();
        Assert.DoesNotContain("\r", formatted);
        Assert.DoesNotContain("\n", formatted);
        Assert.DoesNotContain("\t", formatted);
        Assert.EndsWith("(192.168.1.77)", formatted);
    }

    [Fact]
    public void Claim_WithUnprivilegedSession_CannotInheritOrTakeOverAnotherDevicesPermissions()
    {
        var pairing = NewPairing();

        // Pair victim device and grant Power + ScreenCapture.
        var victimTokenQr = ExtractPairToken(pairing.CreatePairQr().Url);
        var victimCtx = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true);
        var vc = pairing.Claim(victimTokenQr, "victim-dev", "Victim", victimCtx, supportsSasApproval: true);
        pairing.HostDecisionPairCode(vc.RequestId!, true);
        var vDone = pairing.ConfirmPairCode(vc.RequestId!, true, victimCtx);
        Assert.True(pairing.TryValidateSessionToken(vDone.Token, victimCtx, out var victimSessionId));
        pairing.SetSessionPermissions(victimSessionId, allowPower: true, allowScreenCapture: true);

        // Pair attacker device (unprivileged: AllowPower=false, AllowScreenCapture=false).
        var attackerTokenQr = ExtractPairToken(pairing.CreatePairQr().Url);
        var attackerCtx = MakeCtx("192.168.1.60", "192.168.1.10:9443", isHttps: true);
        var ac = pairing.Claim(attackerTokenQr, "attacker-dev", "Attacker", attackerCtx, supportsSasApproval: true);
        pairing.HostDecisionPairCode(ac.RequestId!, true);
        var aDone = pairing.ConfirmPairCode(ac.RequestId!, true, attackerCtx);
        var attackerSessionToken = aDone.Token!;

        // Attacker attempts to claim a fresh QR while presenting its own valid
        // session token AND supplying victim's deviceId.
        var nextQr = ExtractPairToken(pairing.CreatePairQr().Url);
        var hijackCtx = MakeCtx("192.168.1.60", "192.168.1.10:9443", isHttps: true, bearer: attackerSessionToken);
        var hijack = pairing.Claim(nextQr, "victim-dev", "Spoof", hijackCtx, supportsSasApproval: true);
        Assert.True(hijack.Paired);
        Assert.True(pairing.TryValidateSessionToken(hijack.Token, hijackCtx, out var newAttackerId));

        // Attacker must NOT inherit victim's permissions, and victim's session must survive.
        Assert.False(pairing.HasSessionPermission(newAttackerId, PhoneSessionPermission.Power));
        Assert.False(pairing.HasSessionPermission(newAttackerId, PhoneSessionPermission.ScreenCapture));
        Assert.True(pairing.TryValidateSessionToken(vDone.Token, victimCtx, out var stillVictimId));
        Assert.Equal(victimSessionId, stillVictimId);
    }

    [Fact]
    public void DeckDispatchPermissionInspector_DetectsDirectAndNestedPowerAndScreenCapture()
    {
        var power = new Nexus.Service.Deck.DeckAction { Type = "power", PowerAction = "shutdown" };
        Assert.Equal((true, false), Nexus.Service.Routes.PanelDeckRoutes.InspectRequiredPhonePermissions(power));

        var shot = new Nexus.Service.Deck.DeckAction
        {
            Type = "system",
            SystemAction = new Nexus.Service.Deck.DeckSystemAction { Op = "screenshot" },
        };
        Assert.Equal((false, true), Nexus.Service.Routes.PanelDeckRoutes.InspectRequiredPhonePermissions(shot));

        var nestedSeq = new Nexus.Service.Deck.DeckAction
        {
            Type = "sequence",
            Steps = new List<Nexus.Service.Deck.DeckSequenceStep>
            {
                new() { Action = power },
                new() { Action = shot },
            },
        };
        Assert.Equal((true, true), Nexus.Service.Routes.PanelDeckRoutes.InspectRequiredPhonePermissions(nestedSeq));

        var nestedToggle = new Nexus.Service.Deck.DeckAction
        {
            Type = "toggle",
            On = new Nexus.Service.Deck.DeckAction { Type = "openUrl", Url = "https://example.com" },
            Off = power,
        };
        Assert.Equal((true, false), Nexus.Service.Routes.PanelDeckRoutes.InspectRequiredPhonePermissions(nestedToggle));

        var benign = new Nexus.Service.Deck.DeckAction { Type = "openUrl", Url = "https://example.com" };
        Assert.Equal((false, false), Nexus.Service.Routes.PanelDeckRoutes.InspectRequiredPhonePermissions(benign));
    }

    private static string ExtractPairToken(string url)
    {
        var query = new Uri(url).Query.TrimStart('?');
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length == 2 && pieces[0] == "pair")
                return Uri.UnescapeDataString(pieces[1]);
        }
        throw new InvalidOperationException("no pair token");
    }
}
