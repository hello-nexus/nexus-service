using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for macOS nexus-overlay-helper authentication and
/// signature-based caller verification.
/// </summary>
public sealed class MacOverlayHelperAuthTests
{
    private sealed class StubPeerResolver : ILoopbackPeerResolver
    {
        public LoopbackPeerInfo? NextPeer { get; set; }

        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            peer = NextPeer;
            return peer is not null;
        }
    }

    private static string RepoRoot([CallerFilePath] string file = "")
    {
        // tests/Nexus.Service.Tests/Security/MacOverlayHelperAuthTests.cs -> repo root is 3 levels up.
        var dir = Path.GetDirectoryName(file)!;
        return Path.GetFullPath(Path.Combine(dir, "..", "..", ".."));
    }

    [Fact]
    public void OverlayHelperSwiftSources_UseBearerHeaderAndNeverQueryTokenOnServiceApiRoutes()
    {
        var root = RepoRoot();
        var mainSwift = File.ReadAllText(Path.Combine(root, "Bundled", "macos", "overlay-helper", "main.swift"));
        var streamhostSwift = File.ReadAllText(Path.Combine(root, "Bundled", "macos", "overlay-helper", "streamhost.swift"));

        Assert.Contains("Bearer \\(token)", mainSwift);
        Assert.Contains("forHTTPHeaderField: \"Authorization\"", mainSwift);

        // Extract the block around each of the four service API routes and confirm
        // it uses makeServiceRequest (Bearer header) and never attaches ?token=.
        AssertRouteUsesBearerNotQueryToken(mainSwift, "private func fetchAssignments(", "/displays/assignments");
        AssertRouteUsesBearerNotQueryToken(mainSwift, "private func reportTouchRouting(", "/displays/touch-routing");
        AssertRouteUsesBearerNotQueryToken(streamhostSwift, "private func fetchAssignments(", "/panel/streams/assignments");
        AssertRouteUsesBearerNotQueryToken(streamhostSwift, "final class TouchConnection", "/panel/streams/\\(sessionId)/touch");
    }

    private static void AssertRouteUsesBearerNotQueryToken(string source, string anchor, string expectedPath)
    {
        var start = source.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {anchor}");
        var slice = source.Substring(start, Math.Min(2000, source.Length - start));
        Assert.Contains(expectedPath, slice);
        Assert.Contains("makeServiceRequest(", slice);
        Assert.DoesNotContain("URLQueryItem(name: \"token\"", slice);
    }

    [Fact]
    public void IsInstalledNexusBinary_DoesNotTrustOverlayHelperByFilenameAlone()
    {
        var helperPath = Path.Combine(AppContext.BaseDirectory, "nexus-overlay-helper");
        Assert.False(DesktopCallerAuthority.IsInstalledNexusBinary(helperPath));
    }

    [Fact]
    public void MacCodeSignaturePolicy_RequiresValidSignatureIdentifierTeamAndCdHash()
    {
        const string helperPath = "/Applications/Nexus.app/Contents/MacOS/nexus-overlay-helper";
        const string team = "8ZFCKY2SQ9";
        const string hash = "3cde4beef6ecf277737881cf70e6ac27370737d3";

        var signedSelf = new MacCodeSignatureIdentity(
            IsValid: true,
            Identifier: MacCodeSignatureVerifier.ServiceBundleIdentifier,
            TeamIdentifier: team,
            IsAdHoc: false,
            IsAppleSigned: true,
            CdHashHex: "f19340a76beccf1a0587ea3a473a967ea4af99ec");

        var signedHelper = new MacCodeSignatureIdentity(
            IsValid: true,
            Identifier: MacCodeSignatureVerifier.OverlayHelperBundleIdentifier,
            TeamIdentifier: team,
            IsAdHoc: false,
            IsAppleSigned: true,
            CdHashHex: hash);

        // Signed release / Apple Development bundle: matching signature, team, identifier, path, CDHash -> allowed.
        Assert.True(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper, signedSelf, signedHelper, helperPath, helperPath));

        // Invalid signature -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper with { IsValid = false }, signedSelf, signedHelper, helperPath, helperPath));

        // Foreign identifier (e.g. copied /usr/bin/curl renamed to nexus-overlay-helper) -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper with { Identifier = "com.apple.curl" }, signedSelf, signedHelper, helperPath, helperPath));

        // Ad-hoc helper impersonating the identifier against a signed Nexus service -> denied.
        var adHocHelper = new MacCodeSignatureIdentity(
            IsValid: true,
            Identifier: MacCodeSignatureVerifier.OverlayHelperBundleIdentifier,
            TeamIdentifier: null,
            IsAdHoc: true,
            IsAppleSigned: false,
            CdHashHex: hash);
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            adHocHelper, signedSelf, adHocHelper, helperPath, helperPath));

        // Different Apple Team ID -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper with { TeamIdentifier = "OTHERTEAM1" }, signedSelf, signedHelper, helperPath, helperPath));

        // Self-signed (not Apple-chained) certificate claiming the same Team ID -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper with { IsAppleSigned = false }, signedSelf, signedHelper, helperPath, helperPath));

        // Mismatched CDHash -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper with { CdHashHex = "0000000000000000000000000000000000000000" }, signedSelf, signedHelper, helperPath, helperPath));

        // Wrong path (e.g. /tmp/nexus-overlay-helper even with matching signature) -> denied.
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            signedHelper, signedSelf, signedHelper, "/private/tmp/nexus-overlay-helper", helperPath));

        // Local ad-hoc dev build (both Nexus and helper ad-hoc): allowed only when CDHash + path + identifier match.
        var adHocSelf = new MacCodeSignatureIdentity(
            IsValid: true,
            Identifier: "Nexus",
            TeamIdentifier: null,
            IsAdHoc: true,
            IsAppleSigned: false,
            CdHashHex: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Assert.True(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            adHocHelper, adHocSelf, adHocHelper, helperPath, helperPath));
        Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
            adHocHelper with { CdHashHex = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }, adHocSelf, adHocHelper, helperPath, helperPath));
    }

    [Theory]
    [InlineData("GET", "/displays/assignments", HttpStatusCode.OK)]
    [InlineData("POST", "/displays/touch-routing", HttpStatusCode.OK)]
    [InlineData("GET", "/panel/streams/assignments", HttpStatusCode.OK)]
    [InlineData("GET", "/panel/streams/nonexistent-session/touch", HttpStatusCode.NotFound)]
    public async Task FourOverlayHelperRoutes_AcceptSignedBearer_RejectQueryTokenAndUnsignedSpoof(
        string method,
        string path,
        HttpStatusCode expectedAuthorizedStatus)
    {
        var signatureVerified = true;
        var resolver = new StubPeerResolver
        {
            NextPeer = new LoopbackPeerInfo(
                Pid: 4242,
                UserId: "501",
                SessionId: -1,
                IsAdmin: true,
                IsServiceUser: true,
                ExecutablePath: "/Applications/Nexus.app/Contents/MacOS/nexus-overlay-helper"),
        };

        using var factory = new NexusAppFactory();
        using var custom = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ILoopbackPeerResolver>();
            s.AddSingleton<ILoopbackPeerResolver>(resolver);
            s.RemoveAll<DesktopCallerAuthority>();
            s.AddSingleton(sp => new DesktopCallerAuthority(
                sp.GetRequiredService<TokenService>(),
                resolver,
                sp)
            {
                IsWindowsOverride = () => false,
                IsMacOsOverride = () => true,
                IsLinuxOverride = () => false,
                IsVerifiedMacOverlayHelperOverride = _ => signatureVerified,
            });
        }));

        var token = custom.Services.GetRequiredService<TokenService>().Token;
        using var client = custom.CreateClient();

        HttpRequestMessage MakeRequest(string url, bool withBearer)
        {
            var req = new HttpRequestMessage(new HttpMethod(method), url);
            if (withBearer)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (method == "POST")
                req.Content = new StringContent("{\"displayId\":\"display-1\",\"state\":\"active\"}", Encoding.UTF8, "application/json");
            return req;
        }

        // 1. Verified signature + Authorization: Bearer -> authorized (never 401/403).
        using (var res = await client.SendAsync(MakeRequest(path, withBearer: true)))
        {
            Assert.Equal(expectedAuthorizedStatus, res.StatusCode);
        }

        // 2. Query ?token= without Authorization: Bearer -> 401 Unauthorized.
        using (var res = await client.SendAsync(MakeRequest($"{path}?token={Uri.EscapeDataString(token)}", withBearer: false)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        // 3. Same filename + Bearer token, but signature verification fails -> 401 Unauthorized.
        signatureVerified = false;
        using (var res = await client.SendAsync(MakeRequest(path, withBearer: true)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
    }

#if MACOS
    [Fact]
    public void MacSecurityFramework_InspectsLiveProcessesAndRejectsForeignSignedBinary()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var self = MacCodeSignatureVerifier.InspectSelf();
        Assert.NotNull(self);
        Assert.True(self!.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(self.Identifier));
        Assert.False(string.IsNullOrWhiteSpace(self.CdHashHex));

        var byPid = MacCodeSignatureVerifier.InspectProcess(Environment.ProcessId);
        Assert.NotNull(byPid);
        Assert.True(byPid!.IsValid);
        Assert.Equal(self.Identifier, byPid.Identifier);
        Assert.Equal(self.CdHashHex, byPid.CdHashHex);

        // Verify Security.framework inspects a separate child process (not self) and
        // our policy rejects an Apple-signed non-Nexus binary even if its path matches.
        using var sleep = Process.Start(new ProcessStartInfo("/bin/sleep", "10")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(sleep);
        try
        {
            var childSig = MacCodeSignatureVerifier.InspectProcess(sleep!.Id);
            Assert.NotNull(childSig);
            Assert.True(childSig!.IsValid);
            Assert.Equal("com.apple.sleep", childSig.Identifier);
            Assert.True(childSig.IsAppleSigned);
            Assert.False(MacCodeSignatureVerifier.IsAuthorizedOverlayHelper(
                childSig, self, childSig, "/bin/sleep", "/bin/sleep"));
        }
        finally
        {
            try { if (!sleep!.HasExited) sleep.Kill(); } catch { }
        }
    }
#endif
}
