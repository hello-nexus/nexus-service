using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Relay;
using Nexus.Service.Routes;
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

    // Discovery defaults to "always", which arms Wi-Fi pairing; arming tests start from "never" unless they pass null.
    private static PanelPhonePairingService NewPairing(InMemoryConfigStore? store = null, MultiplexHub? hub = null, string? broadcast = "never")
    {
        var pairing = new PanelPhonePairingService(store ?? new InMemoryConfigStore(), hub ?? new MultiplexHub())
        {
            PublicLinkHost = "",
            SpkiFingerprint = "fp-h7-m3-test",
        };
        if (broadcast is not null)
            pairing.SetPairBroadcast(broadcast, 0);
        return pairing;
    }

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
    public void FirewallRulePolicy_KeepsPrivateDomainAndScopesPublicToLocalSubnet()
    {
        Assert.Equal("private,domain", FirewallRulePolicy.PrivateDomainProfiles);
        Assert.Equal("public", FirewallRulePolicy.PublicProfile);
        Assert.Equal("localsubnet", FirewallRulePolicy.PublicRemoteIp);
    }

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|Profile=Public|LPort=9400|Name=NexusService|")]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|LPort=9443|Name=NexusService|")]
    // Windows omits |Profile=| entirely when a rule applies to all profiles (observed live on Windows 11).
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusService|")]
    // Private+Domain only without the LocalSubnet Public rule also needs repair so Public stays reachable on LocalSubnet.
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusService|")]
    public void FirewallRulePolicy_FlagsLegacyOrIncompleteRulesForUpgradeRepair(string legacyRule)
    {
        Assert.True(FirewallRulePolicy.NeedsRepair(new[] { legacyRule }));
    }

    [Fact]
    public void FirewallRulePolicy_AcceptsRepairedTwoRuleLayoutWithoutRepair()
    {
        var rules = new[]
        {
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusService|",
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|RA4=LocalSubnet|RA6=LocalSubnet|LPort=9400|LPort=9443|LPort=9420|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=NexusServicePublic|",
        };
        Assert.False(FirewallRulePolicy.NeedsRepair(rules));
    }

    [Theory]
    // Public rule missing RA6=LocalSubnet or missing LocalSubnet altogether must be repaired.
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|RA4=LocalSubnet|LPort=9400|Name=NexusServicePublic|")]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|LPort=9400|Name=NexusServicePublic|")]
    // Public rule with an extra off-subnet remote address must be repaired.
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|RA4=LocalSubnet|RA6=LocalSubnet|RA4=0.0.0.0-255.255.255.255|Name=NexusServicePublic|")]
    public void FirewallRulePolicy_FlagsUnscopedPublicRuleForRepair(string badPublicRule)
    {
        var rules = new[]
        {
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|LPort=9443|LPort=9420|Name=NexusService|",
            badPublicRule,
        };
        Assert.True(FirewallRulePolicy.NeedsRepair(rules));
    }

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|Name=Some Other App|")]
    [InlineData("")]
    public void FirewallRulePolicy_LeavesForeignAndEmptyRuleSetsAlone(string rule)
    {
        Assert.False(FirewallRulePolicy.NeedsRepair(new[] { rule }));
    }

    [Fact]
    public void FirewallRulePolicy_WhenPublicDisabled_FlagsPublicRuleForRemovalAndAcceptsPrivateDomainOnly()
    {
        var mainOnly = new[]
        {
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|LPort=9443|LPort=9420|Name=NexusService|",
        };
        var bothRules = new[]
        {
            mainOnly[0],
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|RA4=LocalSubnet|RA6=LocalSubnet|LPort=9400|LPort=9443|LPort=9420|Name=NexusServicePublic|",
        };

        Assert.False(FirewallRulePolicy.NeedsRepair(mainOnly, allowPublicLocalSubnet: false));
        Assert.True(FirewallRulePolicy.NeedsRepair(bothRules, allowPublicLocalSubnet: false));
        Assert.False(FirewallRulePolicy.NeedsMainRuleRepair(mainOnly));
        Assert.False(FirewallRulePolicy.NeedsMainRuleRepair(bothRules));
    }

    private const string TcpMain = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Domain|LPort=9400|Name=NexusService|";
    private const string GoveeMain = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Private|Profile=Domain|RA4=LocalSubnet|RA6=LocalSubnet|LPort=4002|Name=NexusGoveeLan|";
    private const string GoveePublic = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Public|RA4=LocalSubnet|RA6=LocalSubnet|LPort=4002|Name=NexusGoveeLanPublic|";

    [Fact]
    public void FirewallRulePolicy_GoveeRules_FollowPublicSetting()
    {
        Assert.False(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, GoveePublic }, true));
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain }, true));
        Assert.False(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain }, false));
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, GoveePublic }, false));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_MissingOrUnscopedMainFlagsRepair()
    {
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain }, false));
        var unscoped = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=4002|Name=NexusGoveeLan|";
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, unscoped }, false));
        Assert.True(FirewallRulePolicy.NeedsGoveeMainRuleRepair(new[] { unscoped }));
        Assert.False(FirewallRulePolicy.NeedsGoveeMainRuleRepair(new[] { GoveeMain }));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_UnscopedPublicFlagsRepair()
    {
        var wide = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Public|LPort=4002|Name=NexusGoveeLanPublic|";
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, wide }, true));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_CompliantRulePlusWideDuplicateFlagsRepair()
    {
        var wideMain = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=4002|Name=NexusGoveeLan|";
        var widePublic = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Public|LPort=4002|Name=NexusGoveeLanPublic|";
        Assert.True(FirewallRulePolicy.NeedsGoveeMainRuleRepair(new[] { GoveeMain, wideMain }));
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, wideMain }, false));
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, GoveePublic, widePublic }, true));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_LegacyWorkaroundFlagsRepair()
    {
        var legacy = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=4002|RA4=LocalSubnet|RA6=LocalSubnet|App=C:\\Program Files\\Nexus\\Nexus.exe|Name=Nexus Govee LAN|";
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, GoveePublic, legacy }, true));
        Assert.True(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, legacy }, false));
        Assert.True(FirewallRulePolicy.IsNexusRule(legacy, FirewallRulePolicy.LegacyGoveeWorkaroundRuleName));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_IgnoreBlockInactiveAndOutbound()
    {
        var blockPublic = GoveePublic.Replace("Action=Allow", "Action=Block");
        var inactivePublic = GoveePublic.Replace("Active=TRUE", "Active=FALSE");
        var outboundPublic = GoveePublic.Replace("Dir=In", "Dir=Out");
        var outboundLegacy = "v2.33|Action=Allow|Active=TRUE|Dir=Out|Protocol=17|LPort=4002|Name=Nexus Govee LAN|";
        foreach (var r in new[] { blockPublic, inactivePublic, outboundPublic, outboundLegacy })
            Assert.False(FirewallRulePolicy.NeedsGoveeRepair(new[] { TcpMain, GoveeMain, r }, false));
        var outboundMain = GoveeMain.Replace("Dir=In", "Dir=Out");
        Assert.True(FirewallRulePolicy.NeedsGoveeMainRuleRepair(new[] { outboundMain }));
    }

    [Fact]
    public void FirewallRulePolicy_GoveeRules_NoInstallNoRepair()
    {
        Assert.False(FirewallRulePolicy.NeedsGoveeRepair(new[] { GoveeMain }, true));
        Assert.False(FirewallRulePolicy.NeedsGoveeRepair(System.Array.Empty<string>(), true));
        var legacy = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=4002|Name=Nexus Govee LAN|";
        Assert.False(FirewallRulePolicy.NeedsGoveeRepair(new[] { legacy }, false));
    }

    [Fact]
    public void FirewallRulePolicy_IgnoresOutboundRules()
    {
        var outboundOnly = new[]
        {
            "v2.33|Action=Allow|Active=TRUE|Dir=Out|Protocol=6|Profile=Public|LPort=9400|Name=NexusService|",
        };
        Assert.False(FirewallRulePolicy.NeedsRepair(outboundOnly, allowPublicLocalSubnet: true));
        Assert.True(FirewallRulePolicy.NeedsMainRuleRepair(outboundOnly));
    }

    [Fact]
    public void PublicNetworkSetting_OffWindowsWithoutSeam_FailsClosedWithoutMutatingSettings()
    {
        if (OperatingSystem.IsWindows())
            return;

        var pairing = NewPairing();
        Assert.True(pairing.GetPublicNetworkAllowed());

        var res = pairing.UpdatePublicNetworkAllowed(false);
        Assert.False(res.Applied);
        Assert.False(res.Supported);
        Assert.Equal("unsupported", res.Error);
        Assert.True(pairing.GetPublicNetworkAllowed());
    }

    [Fact]
    public void PublicNetworkSetting_DefaultsOn_AppliesLiveAndRollsBackOnFirewallFailure()
    {
        var pairing = NewPairing();
        var calls = new List<bool>();
        pairing.ApplyPublicNetworkFirewall = allow =>
        {
            calls.Add(allow);
            return true;
        };

        // Default ON for fresh and upgraded installs.
        Assert.True(pairing.GetPublicNetworkAllowed());

        // Turn OFF -> firewall applier runs immediately and setting persists.
        var off = pairing.UpdatePublicNetworkAllowed(false);
        Assert.True(off.Applied);
        Assert.False(off.Enabled);
        Assert.False(pairing.GetPublicNetworkAllowed());
        Assert.Equal(new[] { false }, calls);

        // Simulated firewall failure when turning back ON -> setting stays OFF.
        pairing.ApplyPublicNetworkFirewall = _ => false;
        var failed = pairing.UpdatePublicNetworkAllowed(true);
        Assert.False(failed.Applied);
        Assert.False(failed.Enabled);
        Assert.Equal("firewall-update-failed", failed.Error);
        Assert.False(pairing.GetPublicNetworkAllowed());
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

    [Theory]
    [InlineData("hytey70.lan", "192.168.1.212", true)]           // router domain
    [InlineData("hytey70.tail1234.ts.net", "100.101.1.2", true)] // Tailscale MagicDNS, v4 + v6 records
    [InlineData("pc.example.com.", "192.168.1.212", true)]       // public FQDN matching the PTR of the arrival address
    [InlineData("rebind-loopback.attacker.net", "127.0.0.1", false)]
    [InlineData("rebind-lan.attacker.net", "192.168.1.212", false)] // attacker domain rebound to the LAN IP: public, no PTR match
    [InlineData("mixed.lan", "192.168.1.212", false)]            // one foreign record
    [InlineData("hytey70.lan", "100.101.1.2", false)]            // arrived on an address the name does not resolve to
    [InlineData("unknown.lan", "192.168.1.212", false)]          // resolution fails
    public async Task HostAllowlist_DnsNameMustResolveOnlyToThisMachine(string name, string local, bool allowed)
    {
        var records = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hytey70.lan"] = [IPAddress.Parse("192.168.1.212")],
            ["hytey70.tail1234.ts.net"] = [IPAddress.Parse("100.101.1.2"), IPAddress.Parse("fd7a:115c:a1e0::1")],
            ["pc.example.com"] = [IPAddress.Parse("192.168.1.212")],
            ["rebind-loopback.attacker.net"] = [IPAddress.Loopback],
            ["rebind-lan.attacker.net"] = [IPAddress.Parse("192.168.1.212")],
            ["mixed.lan"] = [IPAddress.Parse("192.168.1.212"), IPAddress.Parse("203.0.113.5")],
        };
        await WithHostNameSeams(records, async _ =>
        {
            var ctx = MakeCtx("192.168.1.88", $"{name}:9400", isHttps: false);
            ctx.Connection.LocalIpAddress = IPAddress.Parse(local);
            Assert.Equal(allowed, await AuthRequestPolicy.IsAllowedHostHeaderAsync(ctx));
        });
    }

    [Fact]
    public async Task HostAllowlist_DnsLookupsAreCachedForTheTtl()
    {
        var records = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hytey70.lan"] = [IPAddress.Parse("192.168.1.212")],
        };
        await WithHostNameSeams(records, async lookups =>
        {
            var local = IPAddress.Parse("::ffff:192.168.1.212");
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await HostNameOwnership.NamesThisMachineAsync("hytey70.lan", local));
                Assert.False(await HostNameOwnership.NamesThisMachineAsync("missing.lan", local));
                Assert.False(await HostNameOwnership.NamesThisMachineAsync($"random{i}.attacker.net", local));
            }
            // One forward lookup per private name and one PTR for the arrival address; public names never resolve forward.
            Assert.Equal(["hytey70.lan", "missing.lan", "ptr:192.168.1.212"], lookups.Order().ToArray());
        });
    }

    [Fact]
    public async Task HostAllowlist_FloodOfUnknownNamesNeverLocksOutAKnownName()
    {
        var records = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hytey70.lan"] = [IPAddress.Parse("192.168.1.212")],
            ["pc2.lan"] = [IPAddress.Parse("192.168.1.212")],
        };
        await WithHostNameSeams(records, async _ =>
        {
            var local = IPAddress.Parse("192.168.1.212");
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("hytey70.lan", local));
            for (var i = 0; i < 200; i++)
                Assert.False(await HostNameOwnership.NamesThisMachineAsync($"flood{i}.lan", local));
            Assert.Equal(0, HostNameOwnership.LookupsInFlight); // answered lookups free their slots before returning
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("hytey70.lan", local));
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("pc2.lan", local));
        });
    }

    [Fact]
    public async Task HostAllowlist_HungLookupsHoldTheirSlotsAndKnownNamesKeepTheirLastAnswer()
    {
        var records = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hytey70.lan"] = [IPAddress.Parse("192.168.1.212")],
            ["pc2.lan"] = [IPAddress.Parse("192.168.1.212")],
        };
        var now = DateTime.UtcNow;
        await WithHostNameSeams(records, async _ =>
        {
            HostNameOwnership.UtcNow = () => now;
            var local = IPAddress.Parse("192.168.1.212");
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("hytey70.lan", local));

            var hung = new TaskCompletionSource<IPAddress[]>();
            var resolve = HostNameOwnership.Resolve;
            HostNameOwnership.Resolve = (n, ct) => n.StartsWith("hang", StringComparison.Ordinal) ? hung.Task : resolve(n, ct);
            var hangs = Enumerable.Range(0, 4).Select(i => HostNameOwnership.NamesThisMachineAsync($"hang{i}.lan", local).AsTask()).ToArray();
            Assert.All(await Task.WhenAll(hangs), Assert.False);

            // All four slots stay held by the unfinished lookups: a new name fails closed, a known one keeps its answer past its TTL.
            Assert.False(await HostNameOwnership.NamesThisMachineAsync("pc2.lan", local));
            now += HostNameOwnership.Ttl + TimeSpan.FromSeconds(1);
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("hytey70.lan", local));

            hung.SetResult([]);
            Assert.True(SpinWait.SpinUntil(() => HostNameOwnership.LookupsInFlight == 0, TimeSpan.FromSeconds(5)));
            Assert.True(await HostNameOwnership.NamesThisMachineAsync("pc2.lan", local));
        });
    }

    [Theory]
    [InlineData(null, "192.168.1.212:9400", false, true)]                           // native client, no Origin
    [InlineData("http://192.168.1.212:9400", "192.168.1.212:9400", false, true)]  // listed service origin
    [InlineData("http://hytey70.lan:9400", "hytey70.lan:9400", false, true)]      // page's own origin, private suffix
    [InlineData("https://hytey70.tail1234.ts.net:9443", "hytey70.tail1234.ts.net:9443", true, true)]
    [InlineData("http://rebind-lan.attacker.net:9400", "rebind-lan.attacker.net:9400", false, false)] // own origin, Host rule fails
    [InlineData("http://hytey70.lan:9400", "192.168.1.212:9400", false, false)]   // cross-origin, not listed
    [InlineData("https://hytey70.lan:9400", "hytey70.lan:9400", false, false)]    // scheme differs
    [InlineData("http://hytey70.lan:9401", "hytey70.lan:9400", false, false)]     // port differs
    [InlineData("http://evil.example.com", "hytey70.lan:9400", false, false)]
    public async Task WebSocketOrigin_FollowsTheHostRule(string? origin, string host, bool isHttps, bool allowed)
    {
        var records = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hytey70.lan"] = [IPAddress.Parse("192.168.1.212")],
            ["hytey70.tail1234.ts.net"] = [IPAddress.Parse("192.168.1.212")],
            ["rebind-lan.attacker.net"] = [IPAddress.Parse("192.168.1.212")],
        };
        var listed = new HashSet<string>(["http://192.168.1.212:9400"], StringComparer.OrdinalIgnoreCase);
        await WithHostNameSeams(records, async _ =>
        {
            var ctx = MakeCtx("192.168.1.88", host, isHttps);
            ctx.Connection.LocalIpAddress = IPAddress.Parse("192.168.1.212");
            if (origin is not null)
                ctx.Request.Headers.Origin = origin;
            Assert.Equal(allowed, await AuthRequestPolicy.IsAllowedWebSocketOriginAsync(ctx, listed));
        });
    }

    private static async Task WithHostNameSeams(Dictionary<string, IPAddress[]> records, Func<List<string>, Task> body)
    {
        var lookups = new List<string>();
        var (resolve, reverse, own, clock) = (HostNameOwnership.Resolve, HostNameOwnership.ResolveReverse, HostNameOwnership.OwnAddresses, HostNameOwnership.UtcNow);
        HostNameOwnership.ResetForTests();
        HostNameOwnership.Resolve = (n, _) =>
        {
            lock (lookups) lookups.Add(n);
            return records.TryGetValue(n, out var a) ? Task.FromResult(a) : Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException(11001));
        };
        HostNameOwnership.ResolveReverse = (a, _) =>
        {
            lock (lookups) lookups.Add($"ptr:{a}");
            return a.Equals(IPAddress.Parse("192.168.1.212")) ? Task.FromResult("pc.example.com") : Task.FromResult(a.ToString());
        };
        HostNameOwnership.OwnAddresses = () => [IPAddress.Parse("192.168.1.212"), IPAddress.Parse("100.101.1.2"), IPAddress.Parse("fd7a:115c:a1e0::1")];
        try
        {
            await body(lookups);
        }
        finally
        {
            (HostNameOwnership.Resolve, HostNameOwnership.ResolveReverse, HostNameOwnership.OwnAddresses, HostNameOwnership.UtcNow) = (resolve, reverse, own, clock);
            HostNameOwnership.ResetForTests();
        }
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
        var ep = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(AllowPublicAccess.LoopbackOrHttps), "pair-broadcast");

        var lanHttp = MakeCtx("192.168.1.50", "192.168.1.10:9400", isHttps: false, path: "/panel/phone/pair-broadcast");
        lanHttp.SetEndpoint(ep);
        Assert.False(PathAuthMiddleware.IsPublicEndpoint(lanHttp, "/panel/phone/pair-broadcast"));

        var lanHttps = MakeCtx("192.168.1.50", "192.168.1.10:9443", isHttps: true, path: "/panel/phone/pair-broadcast");
        lanHttps.SetEndpoint(ep);
        Assert.True(PathAuthMiddleware.IsPublicEndpoint(lanHttps, "/panel/phone/pair-broadcast"));

        var loopback = MakeCtx("127.0.0.1", "localhost:9400", isHttps: false, path: "/panel/phone/pair-broadcast");
        loopback.SetEndpoint(ep);
        Assert.True(PathAuthMiddleware.IsPublicEndpoint(loopback, "/panel/phone/pair-broadcast"));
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
    public void InitiatePairWifi_DefaultAlwaysBroadcast_IsArmedAndStillSingleFlight()
    {
        var pairing = NewPairing(broadcast: null);
        Assert.Equal("always", pairing.GetPairBroadcast().Mode);
        Assert.True(pairing.IsWifiPairingArmed());

        var phone = MakeCtx("192.168.1.98", "192.168.1.10:9443", isHttps: true);
        var ok = pairing.InitiatePairWifi("User iPhone", phone);
        Assert.True(ok.Accepted);
        Assert.False(string.IsNullOrEmpty(ok.RequestId));

        // A second LAN host cannot raise another prompt while the first is pending.
        var other = MakeCtx("192.168.1.97", "192.168.1.10:9443", isHttps: true);
        Assert.Equal("code-in-use", pairing.InitiatePairWifi("Other", other).Error);

        pairing.HostDecisionPairCode(ok.RequestId!, false);
        pairing.SetPairBroadcast("never", 0);
        Assert.False(pairing.IsWifiPairingArmed());
        Assert.Equal("pairing-not-armed", pairing.InitiatePairWifi("User iPhone", phone).Error);
    }

    [Fact]
    public void InitiatePairWifi_UnarmedSpam_HitsRateLimit()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;
        var lanHttps = MakeCtx("192.168.1.101", "192.168.1.10:9443", isHttps: true);

        for (var i = 0; i < PanelPhonePairingService.UnarmedWifiMaxRequests; i++)
        {
            var r = pairing.InitiatePairWifi("Scanner", lanHttps);
            Assert.False(r.Accepted);
            Assert.Equal("pairing-not-armed", r.Error);
        }

        var flooded = pairing.InitiatePairWifi("Scanner", lanHttps);
        Assert.False(flooded.Accepted);
        Assert.Equal("rate-limited", flooded.Error);
        Assert.True(flooded.RetryAfterSeconds > 0);

        // Once the flood window expires, the IP is unthrottled again.
        now += PanelPhonePairingService.UnarmedWifiWindowMs + 1;
        var afterWindow = pairing.InitiatePairWifi("Scanner", lanHttps);
        Assert.False(afterWindow.Accepted);
        Assert.Equal("pairing-not-armed", afterWindow.Error);
    }

    private sealed class FixedRemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, inner) =>
            {
                ctx.Connection.RemoteIpAddress = remoteIp;
                return inner();
            });
            next(app);
        };
    }

    [Fact]
    public async Task InitiatePairWifiRoute_ClosedPairing_Returns403WithSentenceAndErrorCode_AndFiveTapsDoNotLockOut()
    {
        using var baseFactory = new Nexus.Service.Tests.Integration.NexusAppFactory();
        using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton<IStartupFilter>(new FixedRemoteIpStartupFilter(IPAddress.Parse("192.168.1.66")))));
        var pairing = factory.Services.GetRequiredService<PanelPhonePairingService>();
        pairing.SpkiFingerprint = "fp-route-test";
        pairing.SetPairBroadcast("never", 0);
        using var client = factory.CreateClient();

        async Task<(HttpStatusCode Status, JsonElement Body)> PostWifiInitiate()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://192.168.1.10:9443/panel/phone/pair-wifi/initiate")
            {
                Content = new StringContent("{\"deviceName\":\"User iPhone\"}", Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", PhoneUa);
            using var resp = await client.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            return (resp.StatusCode, doc.RootElement.Clone());
        }

        // Five taps while Pair remote is closed each return HTTP 403 with the plain-English
        // sentence and machine-readable errorCode, without tripping the 5-attempt lockout.
        for (var i = 0; i < 5; i++)
        {
            var (status, body) = await PostWifiInitiate();
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.False(body.GetProperty("accepted").GetBoolean());
            Assert.Equal(PanelRoutes.PairingNotArmedUserMessage, body.GetProperty("error").GetString());
            Assert.Contains("Pair remote", body.GetProperty("error").GetString());
            Assert.Equal("pairing-not-armed", body.GetProperty("errorCode").GetString());
        }

        // Opening Pair remote on the PC lets the same phone connect right away.
        pairing.ArmWifiPairing();
        var (okStatus, okBody) = await PostWifiInitiate();
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.True(okBody.GetProperty("accepted").GetBoolean());
        Assert.False(string.IsNullOrEmpty(okBody.GetProperty("requestId").GetString()));
        Assert.False(okBody.TryGetProperty("errorCode", out _));
    }

    [Theory]
    [InlineData("de-DE,de;q=0.9,en;q=0.8", "Fernbedienung koppeln")]
    [InlineData("pt-BR", "Parear remoto")]
    [InlineData("pt-PT,pt;q=0.9", "Emparelhar remoto")]
    [InlineData("zh-Hant-TW", "配對遙控器")]
    [InlineData("zh-Hans-CN", "配对遥控器")]
    [InlineData("sv-SE, fr;q=0.5", "Associer la télécommande")]
    [InlineData("en;q=0.2, ja;q=0.9", "リモコンをペアリング")]
    [InlineData("sv-SE", "Pair remote")]
    [InlineData("", "Pair remote")]
    [InlineData(null, "Pair remote")]
    public void PairingNotArmedMessage_FollowsAcceptLanguage(string? acceptLanguage, string pairRemoteLabel)
        => Assert.Contains(pairRemoteLabel, PanelRoutes.PairingNotArmedMessageFor(acceptLanguage));

    [Fact]
    public void SubmitPairCode_WrongCodesWhileOpen_StillLockOutAfterFiveAttempts()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;
        var started = pairing.StartPairCode();
        Assert.Equal(6, started.Code.Length);

        var wrongCode = started.Code == "000000" ? "111111" : "000000";
        var lanHttps = MakeCtx("192.168.1.102", "192.168.1.10:9443", isHttps: true);

        for (var i = 0; i < 5; i++)
        {
            var r = pairing.SubmitPairCode(wrongCode, lanHttps);
            Assert.False(r.Accepted);
            Assert.Equal("invalid-code", r.Error);
        }

        // Sixth attempt (even with the real code) is locked out for 5 minutes.
        var locked = pairing.SubmitPairCode(started.Code, lanHttps);
        Assert.False(locked.Accepted);
        Assert.Equal("rate-limited", locked.Error);
        Assert.True(locked.RetryAfterSeconds > 0);

        // The same locked-out IP is also blocked from Wi-Fi initiate until lockout expires.
        var wifiLocked = pairing.InitiatePairWifi("Attacker", lanHttps);
        Assert.False(wifiLocked.Accepted);
        Assert.Equal("rate-limited", wifiLocked.Error);
    }

    [Fact]
    public async Task InitiatePairWifiRoute_FloodingWhileClosed_Returns429()
    {
        using var baseFactory = new Nexus.Service.Tests.Integration.NexusAppFactory();
        using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton<IStartupFilter>(new FixedRemoteIpStartupFilter(IPAddress.Parse("192.168.1.103")))));
        var pairing = factory.Services.GetRequiredService<PanelPhonePairingService>();
        pairing.SpkiFingerprint = "fp-flood-test";
        pairing.SetPairBroadcast("never", 0);
        using var client = factory.CreateClient();

        async Task<(HttpStatusCode Status, JsonElement Body)> PostClosed()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://192.168.1.10:9443/panel/phone/pair-wifi/initiate")
            {
                Content = new StringContent("{\"deviceName\":\"Flooder\"}", Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", PhoneUa);
            using var resp = await client.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            return (resp.StatusCode, doc.RootElement.Clone());
        }

        for (var i = 0; i < PanelPhonePairingService.UnarmedWifiMaxRequests; i++)
        {
            var (status, _) = await PostClosed();
            Assert.Equal(HttpStatusCode.Forbidden, status);
        }

        var (throttledStatus, throttledBody) = await PostClosed();
        Assert.Equal(HttpStatusCode.TooManyRequests, throttledStatus);
        Assert.Equal("rate-limited", throttledBody.GetProperty("error").GetString());
        Assert.True(throttledBody.GetProperty("retryAfterSeconds").GetInt32() > 0);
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

    [Fact]
    public void WifiPairingHolds_ClosingOneDialogKeepsPairingArmedForTheOthers()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;

        _ = pairing.CreatePairQr("desktop");
        _ = pairing.StartPairCode("panel");
        pairing.ReleaseWifiPairingHold("desktop");
        Assert.True(pairing.IsWifiPairingArmed());

        pairing.ReleaseWifiPairingHold("panel");
        Assert.False(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public void WifiPairingHolds_AQrRequestLandingAfterTheCloseDoesNotReArm()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;

        _ = pairing.CreatePairQr("desktop");
        pairing.ReleaseWifiPairingHold("desktop");
        var lateQr = pairing.CreatePairQr("desktop");
        var lateCode = pairing.StartPairCode("desktop");
        Assert.False(pairing.IsWifiPairingArmed());
        Assert.False(pairing.ArmWifiPairing(holdId: "desktop").Armed);
        Assert.Contains("pair=", lateQr.Url);
        Assert.Matches("^[0-9]{6}$", lateCode.Code);

        _ = pairing.CreatePairQr("reopened");
        Assert.True(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public void WifiPairingHolds_ReleasingADialogKeepsATimedBroadcastArmed()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;

        pairing.SetPairBroadcast("until", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
        _ = pairing.CreatePairQr("desktop");
        pairing.ReleaseWifiPairingHold("desktop");
        Assert.True(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public void WifiPairingHolds_ExpireWithoutARefreshAndAllEndOnDisarm()
    {
        var pairing = NewPairing();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pairing.ClockMs = () => now;

        _ = pairing.CreatePairQr("desktop");
        now += (PanelPhonePairingService.PairArmWindowSeconds + 5) * 1000L;
        Assert.False(pairing.IsWifiPairingArmed());

        _ = pairing.CreatePairQr("desktop");
        _ = pairing.CreatePairQr("panel");
        pairing.DisarmWifiPairing();
        Assert.False(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public void WifiPairingHolds_AMalformedIdArmsTheSharedWindowAndCannotReleaseIt()
    {
        var pairing = NewPairing();

        _ = pairing.CreatePairQr("not a valid id!");
        pairing.ReleaseWifiPairingHold("not a valid id!");
        Assert.True(pairing.IsWifiPairingArmed());
    }

    [Fact]
    public async Task PairArmRoute_ReleasesOnlyTheNamedHold()
    {
        using var factory = new Nexus.Service.Tests.Integration.NexusAppFactory();
        var pairing = factory.Services.GetRequiredService<PanelPhonePairingService>();
        pairing.SetPairBroadcast("never", 0);
        var token = factory.Services.GetRequiredService<TokenService>().Token;
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using (var qr = await client.GetAsync("/panel/phone/pair-qr?hold=desktop"))
            Assert.Equal(HttpStatusCode.OK, qr.StatusCode);
        using (var code = await client.PostAsync("/panel/phone/pair-code/start?hold=panel", null))
            Assert.Equal(HttpStatusCode.OK, code.StatusCode);

        using (var release = await client.DeleteAsync("/panel/phone/pair-arm?hold=desktop"))
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        Assert.True(pairing.IsWifiPairingArmed());

        using (var release = await client.DeleteAsync("/panel/phone/pair-arm?hold=panel"))
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        Assert.False(pairing.IsWifiPairingArmed());
    }

    // ── M3: Per-device Power & ScreenCapture permissions ────────────────

    [Fact]
    public void NewPairedSession_DefaultsPowerAndScreenCaptureOn_AndSupportsPerDeviceRevocation()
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
        // Owner decision: newly paired phones keep power & screen capture ON by default.
        Assert.True(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.Power));
        Assert.True(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));

        var dto = Assert.Single(pairing.GetSessions(0).Sessions);
        Assert.True(dto.AllowPower);
        Assert.True(dto.AllowScreenCapture);

        // Revoking Power only denies Power while keeping ScreenCapture enabled.
        Assert.True(pairing.SetSessionPermissions(sessionId, allowPower: false, allowScreenCapture: null));
        Assert.False(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.Power));
        Assert.True(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));

        // Revoking ScreenCapture too.
        Assert.True(pairing.SetSessionPermissions(sessionId, allowPower: null, allowScreenCapture: false));
        Assert.False(pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture));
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

        // Allowed by default over both LAN and relay.
        Assert.Equal(200, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: false));
        Assert.Equal(200, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: true));
        Assert.Equal(200, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: false));
        Assert.Equal(200, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: true));

        // Revoked per device -> 403 Forbidden.
        pairing.SetSessionPermissions(sessionId, allowPower: false, allowScreenCapture: false);
        Assert.Equal(403, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: false));
        Assert.Equal(403, await Invoke("/system/power/lock", PhoneSessionPermission.Power, viaRelay: true));
        Assert.Equal(403, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: false));
        Assert.Equal(403, await Invoke("/system/screen-capture", PhoneSessionPermission.ScreenCapture, viaRelay: true));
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
        Assert.Equal(expectedRepair, FirewallRulePolicy.NeedsRepair(new[] { rule }));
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

        // Pair attacker device and explicitly restrict its permissions (AllowPower=false, AllowScreenCapture=false).
        var attackerTokenQr = ExtractPairToken(pairing.CreatePairQr().Url);
        var attackerCtx = MakeCtx("192.168.1.60", "192.168.1.10:9443", isHttps: true);
        var ac = pairing.Claim(attackerTokenQr, "attacker-dev", "Attacker", attackerCtx, supportsSasApproval: true);
        pairing.HostDecisionPairCode(ac.RequestId!, true);
        var aDone = pairing.ConfirmPairCode(ac.RequestId!, true, attackerCtx);
        var attackerSessionToken = aDone.Token!;
        Assert.True(pairing.TryValidateSessionToken(attackerSessionToken, attackerCtx, out var attackerSessionId));
        pairing.SetSessionPermissions(attackerSessionId, allowPower: false, allowScreenCapture: false);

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
