using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;

namespace Nexus.Service.Tests.Integration;

public sealed class TunnelMonitorAppFactory : NexusAppFactory
{
    public const int TunnelPort = 9401;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<PanelTunnelMonitor>();
            services.AddSingleton(new PanelTunnelMonitor(TunnelPort));

            // A real Q60 reaches TunnelPort through the service-owned adb reverse tunnel,
            // so the OS loopback peer on TunnelPort is adb (receiving a PanelOnly token via /pair),
            // while requests on the main port arrive from a normal desktop client process.
            services.RemoveAll<ILoopbackPeerResolver>();
            services.AddSingleton<ILoopbackPeerResolver>(new TunnelAwarePeerResolver());
        });
    }

    private sealed class TunnelAwarePeerResolver : ILoopbackPeerResolver
    {
        private static readonly LoopbackPeerInfo DesktopPeer = new(
            Pid: Environment.ProcessId,
            UserId: OperatingSystem.IsWindows() ? "S-1-5-18" : "0",
            SessionId: OperatingSystem.IsWindows() ? 0 : -1,
            IsAdmin: true,
            IsServiceUser: true,
            ExecutablePath: Environment.ProcessPath);

        private static readonly LoopbackPeerInfo AdbTunnelPeer = new(
            Pid: Environment.ProcessId + 1,
            UserId: OperatingSystem.IsWindows() ? "S-1-5-18" : "0",
            SessionId: OperatingSystem.IsWindows() ? 0 : -1,
            IsAdmin: false,
            IsServiceUser: true,
            ExecutablePath: OperatingSystem.IsWindows()
                ? @"C:\ProgramData\Nexus\tools\adb.exe"
                : "/usr/local/bin/adb");

        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote is not null && IPAddress.IsLoopback(remote))
            {
                peer = ctx.Connection.LocalPort == TunnelPort ? AdbTunnelPeer : DesktopPeer;
                return true;
            }
            peer = null;
            return false;
        }
    }
}

/// <summary>A 404 for a gone panel record names the Q-series surface only when it came over the tunnel listener.</summary>
public sealed class PanelTunnelSurfaceHeaderTests : IClassFixture<TunnelMonitorAppFactory>
{
    private readonly TunnelMonitorAppFactory _factory;

    public PanelTunnelSurfaceHeaderTests(TunnelMonitorAppFactory factory) => _factory = factory;

    private async Task<string> PairOverPortAsync(int localPort)
    {
        var pairCtx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/pair";
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Connection.LocalPort = localPort;
        });
        Assert.Equal(StatusCodes.Status200OK, pairCtx.Response.StatusCode);
        using var doc = await JsonDocument.ParseAsync(pairCtx.Response.Body);
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        return token!;
    }

    private async Task<HttpContext> GetMissingRecordAsync(int localPort)
    {
        var bearerToken = localPort == TunnelMonitorAppFactory.TunnelPort
            ? await PairOverPortAsync(localPort)
            : _factory.Services.GetRequiredService<TokenService>().Token;

        return await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/panel/devices/gone-record";
            c.Request.Headers.Authorization = "Bearer " + bearerToken;
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Connection.LocalPort = localPort;
        });
    }

    [Fact]
    public async Task A_404_over_the_tunnel_listener_carries_the_q60_surface()
    {
        var ctx = await GetMissingRecordAsync(TunnelMonitorAppFactory.TunnelPort);

        Assert.Equal(StatusCodes.Status404NotFound, ctx.Response.StatusCode);
        Assert.Equal(PanelSurfaces.Q60, ctx.Response.Headers[PanelSurfaces.SurfaceHeader].ToString());
    }

    [Fact]
    public async Task A_404_on_the_main_port_carries_no_surface()
    {
        var ctx = await GetMissingRecordAsync(9400);

        Assert.Equal(StatusCodes.Status404NotFound, ctx.Response.StatusCode);
        Assert.False(ctx.Response.Headers.ContainsKey(PanelSurfaces.SurfaceHeader));
    }
}
