using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Lifecycle;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for audit finding H3:
///   - GET /pair must authenticate the caller via OS identity, never hand out the
///     shared settings.json token to arbitrary loopback processes.
///   - Desktop tokens are bound to the caller's OS user/session (no cross-user replay).
///   - Machine-level routes require an OS-verified administrator.
///   - POST /start ignores caller-supplied path and arguments.
///   - Linux WrapSpawnAsSessionUser fails closed when running as root with no session.
/// </summary>
public sealed class H3CallerIdentityTests
{
    private sealed class StubPeerResolver : ILoopbackPeerResolver
    {
        public LoopbackPeerInfo? NextPeer { get; set; }
        public bool ShouldResolve { get; set; } = true;

        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            if (ShouldResolve && NextPeer is not null)
            {
                peer = NextPeer;
                return true;
            }
            peer = null;
            return false;
        }
    }

    private sealed class RecordingStartupProvider : IStartupProvider
    {
        public bool Enabled { get; private set; }
        public string? LastPath { get; private set; }
        public string? LastArguments { get; private set; }

        public bool IsEnabled() => Enabled;

        public bool SetEnabled(bool enabled, string path, string arguments)
        {
            Enabled = enabled;
            LastPath = path;
            LastArguments = arguments;
            return true;
        }
    }

    [Fact]
    public async Task OsLoopbackPeerResolver_ResolvesLiveLoopbackSocketToCurrentProcess()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var client = new TcpClient();
        var connectTask = client.ConnectAsync(IPAddress.Loopback, serverPort);
        using var serverSocket = await listener.AcceptTcpClientAsync();
        await connectTask;

        var remoteEp = (IPEndPoint)serverSocket.Client.RemoteEndPoint!;
        var localEp = (IPEndPoint)serverSocket.Client.LocalEndPoint!;

        var ok = OsLoopbackPeerResolver.TryResolveEndpoint(
            remoteEp.Address, remoteEp.Port,
            localEp.Address, localEp.Port,
            out var peer);

        Assert.True(ok, "OS loopback peer resolver must identify a live local TCP socket.");
        Assert.NotNull(peer);
        Assert.Equal(Environment.ProcessId, peer!.Pid);
        Assert.True(peer.IsServiceUser);
        Assert.False(string.IsNullOrWhiteSpace(peer.UserId));
    }

    // Kestrel's ListenAnyIP is a dual-mode [::] socket; HttpClient and new TcpClient() connect from dual-mode sockets.
    [Theory]
    [InlineData(false, "ipv4")]
    [InlineData(false, "dual-mode")]
    [InlineData(true, "ipv4")]
    [InlineData(true, "dual-mode")]
    [InlineData(true, "ipv6")]
    public async Task OsLoopbackPeerResolver_ResolvesEveryLoopbackSocketFamily(bool dualModeListener, string client)
    {
        using var listener = dualModeListener
            ? new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true }
            : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(dualModeListener ? IPAddress.IPv6Any : IPAddress.Loopback, 0));
        listener.Listen();
        var serverPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var clientSocket = client switch
        {
            "ipv4" => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp),
            "dual-mode" => new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true },
            _ => new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp),
        };
        var connectTask = clientSocket.ConnectAsync(client == "ipv6" ? IPAddress.IPv6Loopback : IPAddress.Loopback, serverPort);
        using var serverSocket = await listener.AcceptAsync();
        await connectTask;

        var remoteEp = (IPEndPoint)serverSocket.RemoteEndPoint!;
        var localEp = (IPEndPoint)serverSocket.LocalEndPoint!;
        var ok = OsLoopbackPeerResolver.TryResolveEndpoint(remoteEp.Address, remoteEp.Port, localEp.Address, localEp.Port, out var peer);

        Assert.True(ok, $"resolver missed a {client} client on a {(dualModeListener ? "dual-mode" : "IPv4")} listener (peer {remoteEp})");
        Assert.Equal(Environment.ProcessId, peer!.Pid);
        Assert.True(peer.IsServiceUser);
    }

#if LINUX
    [Fact]
    public void LinuxPeerSocket_FindsDualModeIpv4ClientInTcp6AsMappedAddress()
    {
        var dir = Directory.CreateTempSubdirectory("nexus-proc-net-");
        try
        {
            const string header = "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";
            var tcp = Path.Combine(dir.FullName, "tcp");
            var tcp6 = Path.Combine(dir.FullName, "tcp6");
            File.WriteAllText(tcp, header + "\n   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 111 1 0000000000000000 100 0 0 10 0\n"
                + "   1: 0100007F:A636 0100007F:1F90 06 00000000:00000000 03:00000F9A 00000000     0        0 0 3 0000000000000000\n"); // stale TIME_WAIT row for the same endpoints
            File.WriteAllText(tcp6, header + "\n   0: 0000000000000000FFFF00000100007F:A636 0000000000000000FFFF00000100007F:1F90 01 00000000:00000000 00:00000000 00000000  1000        0 123456 1 0000000000000000 20 4 30 10 -1\n");

            Assert.True(OsLoopbackPeerResolver.TryFindLinuxPeerSocket(tcp, tcp6, IPAddress.Loopback, 0xA636, IPAddress.Loopback, 0x1F90, out var uid, out var inode));
            Assert.Equal(1000u, uid);
            Assert.Equal("123456", inode);
            Assert.False(OsLoopbackPeerResolver.TryFindLinuxPeerSocket(tcp, tcp6, IPAddress.Loopback, 0xA637, IPAddress.Loopback, 0x1F90, out _, out _));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
#endif

    [Fact]
    public async Task Pair_DeniesUnverifiedLoopbackCaller_AndNeverExposesStaticToken()
    {
        var resolver = new StubPeerResolver { ShouldResolve = false };
        using var factory = new NexusAppFactory();
        using var custom = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ILoopbackPeerResolver>();
            s.AddSingleton<ILoopbackPeerResolver>(resolver);
        }));

        using var client = custom.CreateClient();
        var res = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        // Now resolve as a verified caller and prove the minted token is NOT TokenService.Token.
        resolver.ShouldResolve = true;
        resolver.NextPeer = new LoopbackPeerInfo(
            Environment.ProcessId,
            OperatingSystem.IsWindows() ? "S-1-5-18" : "501",
            OperatingSystem.IsWindows() ? 0 : -1,
            IsAdmin: true,
            IsServiceUser: true,
            ExecutablePath: Environment.ProcessPath);

        var okRes = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        var json = await okRes.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var pairedToken = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrEmpty(pairedToken));

        var staticToken = custom.Services.GetRequiredService<TokenService>().Token;
        Assert.NotEqual(staticToken, pairedToken);
    }

    [Fact]
    public void WindowsPolicy_BlocksNonInteractiveSession0_AndBlocksOtherUserSession_AndPreventsTokenReplay()
    {
        using var factory = new NexusAppFactory();
        var tokens = factory.Services.GetRequiredService<TokenService>();
        var resolver = new StubPeerResolver();
        var authority = new DesktopCallerAuthority(tokens, resolver, factory.Services)
        {
            IsWindowsOverride = () => true,
            IsMacOsOverride = () => false,
            IsLinuxOverride = () => false,
            ActiveConsoleSessionOverride = () => 1,
            HasVerifiedHelperOverride = (sid, session) => sid == "S-1-5-21-1001" && session == 1,
            IsUserInteractiveOverride = () => false,
            IsOwnBinaryOverride = p => p is not null && p.StartsWith(@"C:\Program Files\Nexus\", StringComparison.OrdinalIgnoreCase),
        };

        // 1. Non-interactive Session 0 process belonging to User B -> refused.
        resolver.NextPeer = new LoopbackPeerInfo(200, "S-1-5-21-1002", SessionId: 0, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe");
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _));
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _, out var session0Unverified));
        Assert.False(session0Unverified);

        // 2. User B in Session 2 (not active console, no verified helper) -> refused.
        resolver.NextPeer = new LoopbackPeerInfo(201, "S-1-5-21-1002", SessionId: 2, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe");
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _));

        // 3. Unverified process (curl.exe, python.exe, temp-dir spoofed msedge.exe) even on console Session 1 -> refused!
        resolver.NextPeer = new LoopbackPeerInfo(202, "S-1-5-21-1001", SessionId: 1, IsAdmin: true, IsServiceUser: false, ExecutablePath: @"C:\Windows\System32\curl.exe");
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _));
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _, out var curlUnverified));
        Assert.True(curlUnverified);
        resolver.NextPeer = new LoopbackPeerInfo(203, "S-1-5-21-1001", SessionId: 1, IsAdmin: true, IsServiceUser: false, ExecutablePath: @"C:\Users\Alice\AppData\Local\Temp\msedge.exe");
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _));
        Assert.False(authority.TryPair(MakeLoopbackContext(), out _, out _, out var tempUnverified));
        Assert.False(tempUnverified);

        // 4. User A (UAC-filtered admin) in Session 1 via nexus-overlay.exe -> paired with machine control.
        resolver.NextPeer = new LoopbackPeerInfo(100, "S-1-5-21-1001", SessionId: 1, IsAdmin: true, IsServiceUser: false, ExecutablePath: @"C:\Program Files\Nexus\overlay\nexus-overlay.exe");
        Assert.True(authority.TryPair(MakeLoopbackContext(), out var tokenA, out _));
        Assert.False(string.IsNullOrEmpty(tokenA));
        Assert.True(authority.TryAuthenticate(MakeLoopbackContext(), tokenA, out var callerAdmin, out var scopeAdmin, out var canControlAdmin));
        Assert.Equal("S-1-5-21-1001", callerAdmin!.UserId);
        Assert.Equal(DesktopTokenScope.Desktop, scopeAdmin);
        Assert.True(canControlAdmin);

        // 5. Standard (non-admin) interactive console user in Session 1 via msedgewebview2.exe -> paired WITH machine control!
        resolver.NextPeer = new LoopbackPeerInfo(105, "S-1-5-21-1005", SessionId: 1, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe");
        Assert.True(authority.TryPair(MakeLoopbackContext(), out var tokenStd, out _));
        Assert.True(authority.TryAuthenticate(MakeLoopbackContext(), tokenStd, out var callerStd, out var scopeStd, out var canControlStd));
        Assert.Equal("S-1-5-21-1005", callerStd!.UserId);
        Assert.Equal(DesktopTokenScope.Desktop, scopeStd);
        Assert.True(canControlStd);

        // 6. User B tries to replay User A's token -> rejected!
        resolver.NextPeer = new LoopbackPeerInfo(204, "S-1-5-21-1002", SessionId: 2, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe");
        Assert.False(authority.TryAuthenticate(MakeLoopbackContext(), tokenA, out _, out _));

        // 7. Same console user running curl.exe tries to replay User A's token -> rejected!
        resolver.NextPeer = new LoopbackPeerInfo(205, "S-1-5-21-1001", SessionId: 1, IsAdmin: true, IsServiceUser: false, ExecutablePath: @"C:\Windows\System32\curl.exe");
        Assert.False(authority.TryAuthenticate(MakeLoopbackContext(), tokenA, out _, out _));
    }

    [Fact]
    public void MacAndLinuxPolicies_BlockOtherLocalUsers_AndLinuxRootDaemonWithoutSession()
    {
        using var factory = new NexusAppFactory();
        var tokens = factory.Services.GetRequiredService<TokenService>();
        var resolver = new StubPeerResolver();

        // macOS: different local user (IsServiceUser == false) or unverified tool (curl) is refused.
        var macAuth = new DesktopCallerAuthority(tokens, resolver, factory.Services)
        {
            IsWindowsOverride = () => false,
            IsMacOsOverride = () => true,
            IsLinuxOverride = () => false,
            IsOwnBinaryOverride = p => p == "/Applications/Nexus.app/Contents/MacOS/Nexus",
        };
        resolver.NextPeer = new LoopbackPeerInfo(300, "502", -1, IsAdmin: false, IsServiceUser: false, ExecutablePath: "/Applications/Safari.app/Contents/MacOS/Safari");
        Assert.False(macAuth.TryPair(MakeLoopbackContext(), out _, out _));

        resolver.NextPeer = new LoopbackPeerInfo(302, "501", -1, IsAdmin: true, IsServiceUser: true, ExecutablePath: "/usr/bin/curl");
        Assert.False(macAuth.TryPair(MakeLoopbackContext(), out _, out _));

        resolver.NextPeer = new LoopbackPeerInfo(301, "501", -1, IsAdmin: true, IsServiceUser: true, ExecutablePath: "/Applications/Nexus.app/Contents/MacOS/Nexus");
        Assert.True(macAuth.TryPair(MakeLoopbackContext(), out _, out _));

        resolver.NextPeer = new LoopbackPeerInfo(303, "501", -1, IsAdmin: false, IsServiceUser: true, ExecutablePath: "/System/Library/Frameworks/WebKit.framework/Versions/A/XPCServices/com.apple.WebKit.Networking.xpc/Contents/MacOS/com.apple.WebKit.Networking");
        Assert.True(macAuth.TryPair(MakeLoopbackContext(), out _, out _));

        // Linux root daemon with NO adopted session: non-root user is refused.
        uint? adoptedUid = null;
        var linuxAuth = new DesktopCallerAuthority(tokens, resolver, factory.Services)
        {
            IsWindowsOverride = () => false,
            IsMacOsOverride = () => false,
            IsLinuxOverride = () => true,
            LinuxIsRootDaemonOverride = () => true,
            LinuxSessionUidOverride = () => adoptedUid,
        };
        resolver.NextPeer = new LoopbackPeerInfo(400, "1000", -1, IsAdmin: true, IsServiceUser: false, ExecutablePath: "/usr/bin/chromium");
        Assert.False(linuxAuth.TryPair(MakeLoopbackContext(), out _, out _));

        // Once session UID 1000 is adopted: UID 1001 is still refused, UID 1000 succeeds.
        adoptedUid = 1000;
        resolver.NextPeer = new LoopbackPeerInfo(401, "1001", -1, IsAdmin: false, IsServiceUser: false, ExecutablePath: "/usr/bin/curl");
        Assert.False(linuxAuth.TryPair(MakeLoopbackContext(), out _, out _));

        resolver.NextPeer = new LoopbackPeerInfo(402, "1000", -1, IsAdmin: true, IsServiceUser: false, ExecutablePath: "/usr/bin/chromium");
        Assert.True(linuxAuth.TryPair(MakeLoopbackContext(), out _, out _));
    }

    [Fact]
    public void QSeriesTunnelPort_GrantsPanelOnlyScopeToAdb_AndRejectsOtherProcesses()
    {
        using var factory = new NexusAppFactory();
        var tokens = factory.Services.GetRequiredService<TokenService>();
        var resolver = new StubPeerResolver();
        var authority = new DesktopCallerAuthority(tokens, resolver, factory.Services)
        {
            IsWindowsOverride = () => true,
            QSeriesTunnelPortOverride = () => 9401,
        };

        var tunnelCtx = MakeLoopbackContext(localPort: 9401);

        // Non-adb process on 9401 -> refused.
        resolver.NextPeer = new LoopbackPeerInfo(500, "S-1-5-18", 0, IsAdmin: true, IsServiceUser: true, ExecutablePath: @"C:\Windows\System32\curl.exe");
        Assert.False(authority.TryPair(tunnelCtx, out _, out _));

        // Non-service user running adb.exe on 9401 -> refused.
        resolver.NextPeer = new LoopbackPeerInfo(501, "S-1-5-21-1002", 1, IsAdmin: false, IsServiceUser: false, ExecutablePath: @"C:\Temp\adb.exe");
        Assert.False(authority.TryPair(tunnelCtx, out _, out _));

        // Service's own adb.exe on 9401 -> PanelOnly scope, never admin.
        resolver.NextPeer = new LoopbackPeerInfo(502, "S-1-5-18", 0, IsAdmin: true, IsServiceUser: true, ExecutablePath: @"C:\ProgramData\Nexus\tools\adb.exe");
        Assert.True(authority.TryPair(tunnelCtx, out var qToken, out _));
        Assert.True(authority.TryAuthenticate(tunnelCtx, qToken, out var caller, out var scope));
        Assert.Equal(DesktopTokenScope.PanelOnly, scope);
        Assert.False(caller!.IsAdmin);

        // Service's own adb.exe even on main port 9400 -> STILL PanelOnly, never Desktop or Admin.
        var mainCtx = MakeLoopbackContext(localPort: 9400);
        Assert.True(authority.TryPair(mainCtx, out var qMainToken, out _));
        Assert.True(authority.TryAuthenticate(mainCtx, qMainToken, out var mainCaller, out var mainScope));
        Assert.Equal(DesktopTokenScope.PanelOnly, mainScope);
        Assert.False(mainCaller!.IsAdmin);
    }

    [Theory]
    [InlineData("/service/stop")]
    [InlineData("/service/factory-reset")]
    [InlineData("/service/restart")]
    [InlineData("/service/startup-mode")]
    [InlineData("/update/start")]
    [InlineData("/update/switch-channel")]
    [InlineData("/pawnio/fix")]
    [InlineData("/start")]
    public async Task MachineLevelRoutes_RejectOtherLocalAccountWith403(string route)
    {
        // User B in secondary Session 2 (not the active console Session 1), non-admin,
        // with their own helper connected: can pair for their own session, MUST get 403
        // on machine-level control routes.
        var resolver = new StubPeerResolver
        {
            NextPeer = new LoopbackPeerInfo(
                9001,
                "S-1-5-21-9999",
                SessionId: 2,
                IsAdmin: false,
                IsServiceUser: false,
                ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe"),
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
                IsWindowsOverride = () => true,
                IsMacOsOverride = () => false,
                IsLinuxOverride = () => false,
                ActiveConsoleSessionOverride = () => 1,
                HasVerifiedHelperOverride = (sid, session) => sid == "S-1-5-21-9999" && session == 2,
                IsUserInteractiveOverride = () => false,
            });
        }));

        using var client = custom.CreateClient();
        var pairRes = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.OK, pairRes.StatusCode);
        using var pairDoc = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
        var token = pairDoc.RootElement.GetProperty("token").GetString()!;

        using var req = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Theory]
    [InlineData(true)]  // UAC-filtered admin on console session
    [InlineData(false)] // Standard non-admin user on console session
    public async Task MachineLevelRoutes_AllowConsoleUserThroughVerifiedDesktopApp(bool isUacAdmin)
    {
        var startup = new RecordingStartupProvider();
        var resolver = new StubPeerResolver
        {
            NextPeer = new LoopbackPeerInfo(
                9002,
                isUacAdmin ? "S-1-5-21-1001" : "S-1-5-21-1005",
                SessionId: 1,
                IsAdmin: isUacAdmin,
                IsServiceUser: false,
                ExecutablePath: @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe"),
        };

        using var factory = new NexusAppFactory();
        using var custom = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IStartupProvider>();
            s.AddSingleton<IStartupProvider>(startup);
            s.RemoveAll<ILoopbackPeerResolver>();
            s.AddSingleton<ILoopbackPeerResolver>(resolver);
            s.RemoveAll<DesktopCallerAuthority>();
            s.AddSingleton(sp => new DesktopCallerAuthority(
                sp.GetRequiredService<TokenService>(),
                resolver,
                sp)
            {
                IsWindowsOverride = () => true,
                IsMacOsOverride = () => false,
                IsLinuxOverride = () => false,
                ActiveConsoleSessionOverride = () => 1,
                HasVerifiedHelperOverride = (_, _) => true,
                IsUserInteractiveOverride = () => false,
            });
        }));

        using var client = custom.CreateClient();
        var pairRes = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.OK, pairRes.StatusCode);
        using var pairDoc = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
        var token = pairDoc.RootElement.GetProperty("token").GetString()!;

        // Verify /start, /update/start, and /update/switch-channel pass the auth gate (never 401/403).
        foreach (var route in new[] { "/start", "/update/start", "/update/switch-channel" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, route)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var res = await client.SendAsync(req);
            Assert.NotEqual(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, res.StatusCode);
        }
    }

    [Fact]
    public async Task PostStart_IgnoresCallerSuppliedPathAndArguments()
    {
        var startup = new RecordingStartupProvider();
        using var factory = new NexusAppFactory();
        using var custom = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IStartupProvider>();
            s.AddSingleton<IStartupProvider>(startup);
        }));

        using var client = custom.CreateClient();
        var pairRes = await client.GetAsync("/pair");
        pairRes.EnsureSuccessStatusCode();
        using var pairDoc = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
        var token = pairDoc.RootElement.GetProperty("token").GetString()!;

        using var req = new HttpRequestMessage(HttpMethod.Post, "/start")
        {
            Content = JsonContent.Create(new SetWillStartParams
            {
                Enabled = true,
                Path = "/tmp/attacker-payload.sh",
                Arguments = "-c id",
            }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(startup.Enabled);
        Assert.NotEqual("/tmp/attacker-payload.sh", startup.LastPath);
        Assert.Equal(string.Empty, startup.LastArguments);
    }

    [Fact]
    public void LinuxWrapSpawnAsSessionUser_FailsClosedWhenRootWithoutAdoptedSession()
    {
        // Root daemon with no adopted graphical session MUST throw instead of passing through as root.
        Assert.Throws<InvalidOperationException>(() =>
            LinuxSession.WrapSpawnAsSessionUserCore("xdg-open", new List<string> { "/tmp/a" }, runningAsRoot: true, sessionUid: null, sessionGid: null));

        // Non-root user run passes through cleanly.
        var (file, args) = LinuxSession.WrapSpawnAsSessionUserCore("xdg-open", new List<string> { "/tmp/a" }, runningAsRoot: false, sessionUid: null, sessionGid: null);
        Assert.Equal("xdg-open", file);
        Assert.Single(args);

        // Root daemon WITH adopted session wraps with setpriv.
        var (wrappedFile, wrappedArgs) = LinuxSession.WrapSpawnAsSessionUserCore("xdg-open", new List<string> { "/tmp/a" }, runningAsRoot: true, sessionUid: 1000, sessionGid: 1000);
        Assert.Equal("setpriv", wrappedFile);
        Assert.Contains("--reuid", wrappedArgs);
        Assert.Contains("1000", wrappedArgs);
    }

    private static DefaultHttpContext MakeLoopbackContext(int localPort = 9400)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Connection.RemotePort = 54321;
        ctx.Connection.LocalIpAddress = IPAddress.Loopback;
        ctx.Connection.LocalPort = localPort;
        ctx.Request.Host = new HostString("127.0.0.1", localPort);
        return ctx;
    }
}
