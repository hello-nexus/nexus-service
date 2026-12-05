using System.Net;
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
        });
    }
}

/// <summary>A 404 for a gone panel record names the Q-series surface only when it came over the tunnel listener.</summary>
public sealed class PanelTunnelSurfaceHeaderTests : IClassFixture<TunnelMonitorAppFactory>
{
    private readonly TunnelMonitorAppFactory _factory;

    public PanelTunnelSurfaceHeaderTests(TunnelMonitorAppFactory factory) => _factory = factory;

    private async Task<HttpContext> GetMissingRecordAsync(int localPort) =>
        await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/panel/devices/gone-record";
            c.Request.Headers.Authorization = "Bearer " + _factory.Services.GetRequiredService<TokenService>().Token;
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Connection.LocalPort = localPort;
        });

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
