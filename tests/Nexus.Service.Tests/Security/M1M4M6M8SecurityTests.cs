using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Auth;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Security;
using Nexus.Service.Sockets;
using Xunit;
#if WINDOWS
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Nexus.Service.Helper;
#endif

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for security batch 6 (M1, M4, M6, M8):
///   - M1: Helper pipe drops CreateNewInstance for INTERACTIVE, uses FirstPipeInstance,
///         connects at Identification level, and verifies the server is LocalSystem NexusService.
///   - M4: OpenRGB SDK server requires per-launch secret via NEXUS_OPENRGB_AUTH_TOKEN before
///         any SDK request and rotates the token per launch.
///   - M6: hellonexus.com and www.hellonexus.com are excluded from local CORS and PNA allowlists.
///   - M8: Static-suffix auth bypass is removed; public routes opt in via AllowPublicAccess metadata.
/// </summary>
public sealed class M1M4M6M8SecurityTests
{
    private sealed class InMemoryConfigStore : IConfigStore
    {
        private NexusSettings _settings = new();
        public string SettingsPath => "";
        public event Action? OnChanged;
        public NexusSettings Load() => _settings;
        public void Save(NexusSettings settings) { _settings = settings; OnChanged?.Invoke(); }
        public void Update(Action<NexusSettings> mutate) { mutate(_settings); OnChanged?.Invoke(); }
        public void FlushNow() { }
        public void Reload() { }
    }

    // ── M1: Helper pipe ──────────────────────────────────────────────────────

#if WINDOWS
    [Fact]
    public void M1_HelperPipeDacl_GrantsInteractiveReadWriteWithoutCreateNewInstance()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sec = HelperPipeServer.BuildSecurity(ownedBySystem: true);
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);

        var sysRule = Assert.Single(rules, r => r.IdentityReference.Equals(systemSid));
        Assert.Equal(AccessControlType.Allow, sysRule.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, sysRule.PipeAccessRights);

        var intRule = Assert.Single(rules, r => r.IdentityReference.Equals(interactiveSid));
        Assert.Equal(AccessControlType.Allow, intRule.AccessControlType);
        Assert.True(intRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.False(intRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance),
            "INTERACTIVE must not hold CreateNewInstance on the helper pipe");
    }

    [Fact]
    public void M1_HelperPipeOwner_IsLocalSystemOnlyWhenOwnedBySystem()
    {
        if (!OperatingSystem.IsWindows()) return;

        var systemOwned = HelperPipeServer.BuildSecurity(ownedBySystem: true).GetOwner(typeof(SecurityIdentifier));
        var defaultOwned = HelperPipeServer.BuildSecurity(ownedBySystem: false).GetOwner(typeof(SecurityIdentifier));

        Assert.Equal(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), systemOwned);
        Assert.Null(defaultOwned);
    }

    [Fact]
    public void M1_HelperPipeOptions_UsesFirstPipeInstanceOnlyForInitialInstance()
    {
        if (!OperatingSystem.IsWindows()) return;

        var first = HelperPipeServer.BuildPipeOptions(isFirstInstance: true);
        Assert.True(first.HasFlag(PipeOptions.Asynchronous));
        Assert.True(first.HasFlag(PipeOptions.FirstPipeInstance));

        var subsequent = HelperPipeServer.BuildPipeOptions(isFirstInstance: false);
        Assert.True(subsequent.HasFlag(PipeOptions.Asynchronous));
        Assert.False(subsequent.HasFlag(PipeOptions.FirstPipeInstance));
    }

    [Theory]
    [InlineData(1234u, "S-1-5-18", 1234u, true)]
    [InlineData(1234u, "s-1-5-18", 1234u, true)]
    [InlineData(1234u, "S-1-5-21-1000-2000-3000-1001", 1234u, false)]
    [InlineData(1234u, null, 1234u, false)]
    [InlineData(1234u, "S-1-5-18", 5678u, false)]
    [InlineData(0u, "S-1-5-18", 0u, false)]
    public void M1_IsTrustedServerIdentity_RequiresLocalSystemAndMatchingServicePid(
        uint serverPid, string? ownerSid, uint servicePid, bool expected)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(expected, HelperClientLoop.IsTrustedServerIdentity(serverPid, ownerSid, servicePid));
    }

    [Fact]
    public async Task M1_HelperClientLoop_DisconnectsWithoutHelloWhenServerVerificationFails()
    {
        if (!OperatingSystem.IsWindows()) return;

        var pipeName = "Nexus.Helper.Test." + Guid.NewGuid().ToString("N");
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedBytes = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(cts.Token);
            connected.TrySetResult(true);
            var buf = new byte[64];
            var n = await server.ReadAsync(buf, cts.Token);
            receivedBytes.TrySetResult(n);
        }, cts.Token);

        var registry = new HelperHandlerRegistry();
        var outbound = new HelperOutbound();
        var onConnectedFired = false;
        var loop = new HelperClientLoop(
            registry,
            outbound,
            onDisconnected: null,
            onConnected: () => onConnectedFired = true,
            pipeName: pipeName,
            verifyServer: _ => false);

        var clientTask = loop.RunAsync(cts.Token);

        Assert.True(await connected.Task);
        var bytesRead = await receivedBytes.Task;
        Assert.Equal(0, bytesRead); // closed before sending hello
        Assert.False(onConnectedFired);

        cts.Cancel();
        try { await Task.WhenAll(serverTask, clientTask); } catch { }
    }
#endif

    // ── M4: OpenRGB SDK per-launch secret ────────────────────────────────────

    [Fact]
    public void M4_GenerateAuthToken_Produces64HexCharsAndRotates()
    {
        var t1 = OpenRgbProcessManager.GenerateAuthToken();
        var t2 = OpenRgbProcessManager.GenerateAuthToken();

        Assert.Equal(64, t1.Length);
        Assert.Equal(64, t2.Length);
        Assert.NotEqual(t1, t2);
        Assert.All(t1, c => Assert.True((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')));
    }

    [Fact]
    public async Task M4_OpenRgbController_SendsAuthPacketFirstAndSucceedsOnValidToken()
    {
        const string expectedToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        var receivedPackets = new List<OpenRgbProtocol.PacketId>();
        string? receivedToken = null;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            var hdr = new byte[OpenRgbProtocol.HeaderSize];

            while (!cts.IsCancellationRequested)
            {
                try { await ReadExactAsync(stream, hdr, cts.Token); }
                catch (EndOfStreamException) { break; }

                var (devId, pktId, size) = OpenRgbProtocol.ReadHeader(hdr);
                var body = size > 0 ? new byte[size] : Array.Empty<byte>();
                if (size > 0) await ReadExactAsync(stream, body, cts.Token);
                receivedPackets.Add(pktId);

                if (pktId == OpenRgbProtocol.PacketId.NexusAuth)
                {
                    receivedToken = Encoding.UTF8.GetString(body);
                    var ok = string.Equals(receivedToken, expectedToken, StringComparison.Ordinal);
                    if (!ok) return;
                    await WriteAckAsync(stream, devId, pktId, OpenRgbProtocol.StatusOk, cts.Token);
                }
                else if (pktId == OpenRgbProtocol.PacketId.RequestProtocolVersion)
                {
                    await WritePacketAsync(stream, 0, OpenRgbProtocol.PacketId.RequestProtocolVersion,
                        OpenRgbProtocol.BuildProtocolVersionBody(6), cts.Token);
                }
                else if (pktId == OpenRgbProtocol.PacketId.SetClientName)
                {
                    await WriteAckAsync(stream, devId, pktId, OpenRgbProtocol.StatusOk, cts.Token);
                }
                else if (pktId == OpenRgbProtocol.PacketId.SetClientFlags)
                {
                    var flags = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(flags, OpenRgbProtocol.ServerFlagLocalClient);
                    await WritePacketAsync(stream, 0, OpenRgbProtocol.PacketId.SetServerFlags, flags, cts.Token);
                    await WriteAckAsync(stream, devId, pktId, OpenRgbProtocol.StatusOk, cts.Token);
                    break;
                }
            }
        }, cts.Token);

        await using var controller = new OpenRgbController("127.0.0.1", port, () => expectedToken);
        var connected = await controller.TryConnectAsync(cts.Token);
        Assert.True(connected);
        Assert.Equal(expectedToken, receivedToken);
        Assert.NotEmpty(receivedPackets);
        Assert.Equal(OpenRgbProtocol.PacketId.NexusAuth, receivedPackets[0]);
        Assert.Contains(OpenRgbProtocol.PacketId.RequestProtocolVersion, receivedPackets);

        cts.Cancel();
        try { await serverTask; } catch { }
    }

    [Fact]
    public async Task M4_OpenRgbController_FailsClosedWhenServerRejectsAuth()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            var hdr = new byte[OpenRgbProtocol.HeaderSize];
            await ReadExactAsync(stream, hdr, cts.Token);
            var (_, _, size) = OpenRgbProtocol.ReadHeader(hdr);
            if (size > 0)
            {
                var body = new byte[size];
                await ReadExactAsync(stream, body, cts.Token);
            }
            // Drop the connection immediately on bad token (matches NetworkServer.cpp).
        }, cts.Token);

        await using var controller = new OpenRgbController("127.0.0.1", port, () => "wrong-token");
        var connected = await controller.TryConnectAsync(cts.Token);
        Assert.False(connected);
        Assert.False(controller.IsConnected);

        await serverTask;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buf, CancellationToken ct)
    {
        var off = 0;
        while (off < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(off, buf.Length - off), ct);
            if (n == 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private static async Task WritePacketAsync(Stream stream, uint devId, OpenRgbProtocol.PacketId pktId, byte[] body, CancellationToken ct)
    {
        var hdr = new byte[OpenRgbProtocol.HeaderSize];
        OpenRgbProtocol.WriteHeader(hdr, devId, pktId, (uint)body.Length);
        await stream.WriteAsync(hdr, ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
    }

    private static Task WriteAckAsync(Stream stream, uint devId, OpenRgbProtocol.PacketId acked, uint status, CancellationToken ct)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), (uint)acked);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), status);
        return WritePacketAsync(stream, devId, OpenRgbProtocol.PacketId.Ack, body, ct);
    }

    // ── M6 & M8: CORS + Route-metadata auth pipeline ─────────────────────────

    private static async Task<(WebApplication app, HttpClient client, string token)> BuildAuthTestHostAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var store = new InMemoryConfigStore();
        var tokens = new TokenService(store);
        var pairing = new PanelPhonePairingService(store, new MultiplexHub());
        var allowedOrigins = CorsConfig.BuildAllowedOrigins(9400, 9443);

        builder.Services.AddSingleton<IConfigStore>(store);
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton(pairing);
        builder.Services.AddNexusCors(allowedOrigins, debugLoopbackWildcard: false);

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Connection.RemoteIpAddress ??= IPAddress.Loopback;
            if (string.IsNullOrEmpty(ctx.Request.Host.Value))
                ctx.Request.Host = new HostString("localhost", 9400);
            await next(ctx);
        });
        app.UseRouting();
        app.UseCors();
        app.UseNexusPathAuth();

        app.MapGet("/ping", () => Results.Ok("pong")).AllowPublic();
        app.MapGet("/pair", () => Results.Ok("pair-ok")).AllowPublic();
        app.MapGet("/apps-api/code/{sessionId}/{**path}", () => Results.Ok("code-ok")).AllowPublic();
        app.MapGet("/apps-api/installed/{id}/asset/{**path}", () => Results.Ok("asset-ok")).AllowPanel().AllowQueryToken();
        app.MapGet("/apps-api/store/media/{**path}", () => Results.Ok("media-ok")).AllowPanel().AllowQueryToken();
        app.MapGet("/apps-api/store/local-media/{appId}/{**path}", () => Results.Ok("local-media-ok")).AllowPanel().AllowQueryToken();
        app.MapGet("/api/screentime/app/{name}", () => Results.Ok("screentime-ok"));
        app.MapGet("/apps-api/data/{appId}/{key}", () => Results.Ok("data-ok"));
        app.MapGet("/panel/phone/pair-broadcast", () => Results.Ok("broadcast-ok")).AllowPublic(requireLoopbackOrHttps: true);

        await app.StartAsync();
        return (app, app.GetTestClient(), tokens.Token);
    }

    [Theory]
    [InlineData("https://hellonexus.com", false)]
    [InlineData("https://www.hellonexus.com", false)]
    [InlineData("https://my.hellonexus.com", true)]
    [InlineData("http://localhost:9400", true)]
    public async Task M6_CorsOnPair_ExcludesMarketingSiteOrigins(string origin, bool expectAllowed)
    {
        var (app, client, _) = await BuildAuthTestHostAsync();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/pair");
            req.Headers.Add("Origin", origin);
            using var res = await client.SendAsync(req);

            var hasAcao = res.Headers.TryGetValues("Access-Control-Allow-Origin", out var values);
            if (expectAllowed)
            {
                Assert.True(hasAcao);
                Assert.Contains(origin, values!);
            }
            else
            {
                Assert.False(hasAcao, $"Origin {origin} must not receive Access-Control-Allow-Origin");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/apps-api/installed/com.example.app/asset/icon.png")]
    [InlineData("/apps-api/installed/com.example.app/asset/mark.svg")]
    [InlineData("/apps-api/store/media/com.example.app/media/one.png")]
    [InlineData("/apps-api/store/local-media/com.example.app/icon.svg")]
    [InlineData("/api/screentime/app/node.js")]
    [InlineData("/apps-api/data/com.example.app/settings.json")]
    public async Task M8_StaticSuffixRoutes_RequireAuthWithoutToken(string path)
    {
        var (app, client, _) = await BuildAuthTestHostAsync();
        try
        {
            using var res = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/apps-api/installed/com.example.app/asset/icon.png")]
    [InlineData("/apps-api/store/media/com.example.app/media/one.png")]
    [InlineData("/apps-api/store/local-media/com.example.app/icon.svg")]
    public async Task M8_MediaRoutes_SucceedWithQueryToken(string path)
    {
        var (app, client, token) = await BuildAuthTestHostAsync();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{path}?token={Uri.EscapeDataString(token)}");
            req.Headers.Add("Sec-Fetch-Dest", "image");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/api/screentime/app/node.js")]
    [InlineData("/apps-api/data/com.example.app/settings.json")]
    public async Task M8_JsonRoutesWithSuffixParams_SucceedWithBearerToken(string path)
    {
        var (app, client, token) = await BuildAuthTestHostAsync();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("Authorization", $"Bearer {token}");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/ping")]
    [InlineData("/pair")]
    [InlineData("/apps-api/code/abc123/widget.mjs")]
    public async Task M8_ExplicitAllowPublicRoutes_WorkWithoutToken(string path)
    {
        var (app, client, _) = await BuildAuthTestHostAsync();
        try
        {
            using var res = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void M8_RealRouteRegistrations_CarryExpectedAllowPublicAndAllowQueryTokenMetadata()
    {
        var builder = WebApplication.CreateBuilder();
        var app = builder.Build();
        app.MapPingEndpoints();
        app.MapAuthEndpoints();
        app.MapPanelEndpoints();
        app.MapAppEndpoints();
        app.MapWebSocketEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        RouteEndpoint Find(string method, string pattern)
        {
            var match = endpoints.FirstOrDefault(e =>
                string.Equals(e.RoutePattern.RawText, pattern, StringComparison.OrdinalIgnoreCase)
                && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase) ?? true));
            Assert.True(match is not null, $"Missing route {method} {pattern}");
            return match!;
        }

        // Public endpoints must carry AllowPublicAccess metadata
        Assert.NotNull(Find("GET", "/ping").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/pair").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/ready").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/hardware/profile").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/service/flash-active").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/service/pending-update").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/secure-tunnel").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("POST", "/panel/phone/claim").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/panel/phone/remote-control").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/panel/phone/relay").Metadata.GetMetadata<AllowPublicAccess>());
        var pairBroadcast = Find("GET", "/panel/phone/pair-broadcast").Metadata.GetMetadata<AllowPublicAccess>();
        Assert.NotNull(pairBroadcast);
        Assert.True(pairBroadcast!.RequireLoopbackOrHttps);
        Assert.NotNull(Find("POST", "/panel/phone/pair-code/submit").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("POST", "/panel/phone/pair-code/confirm").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("POST", "/panel/phone/pair-wifi/initiate").Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(Find("GET", "/apps-api/code/{sessionId}/{**path}").Metadata.GetMetadata<AllowPublicAccess>());

        // Store and installed media routes must NOT be public and MUST allow ?token=
        var installedAsset = Find("GET", "/apps-api/installed/{id}/asset/{**path}");
        Assert.Null(installedAsset.Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(installedAsset.Metadata.GetMetadata<AllowQueryTokenAccess>());

        var storeMedia = Find("GET", "/apps-api/store/media/{**path}");
        Assert.Null(storeMedia.Metadata.GetMetadata<AllowPublicAccess>());
        Assert.NotNull(storeMedia.Metadata.GetMetadata<AllowQueryTokenAccess>());
    }
}
