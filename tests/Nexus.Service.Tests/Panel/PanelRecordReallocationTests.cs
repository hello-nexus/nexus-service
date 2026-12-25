using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.Panel;

public class PanelRecordReallocationTests
{
    private static PanelDeviceCapabilities Q60Native() => new()
    {
        Surface = PanelSurfaces.Q60,
        Grid = "2x4",
        Touch = false,
        Orientation = "portrait",
        CssWidth = 720,
        CssHeight = 1280,
        Dpr = 1.5,
    };

    [Fact]
    public void A_q60_allocate_that_names_only_its_surface_keeps_the_stored_capabilities()
    {
        var registry = new PanelDeviceRegistry(new InMemoryConfigStore());
        var first = registry.Allocate(null, Q60Native());

        var again = registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.Q60 });

        Assert.Equal(first.Id, again.Id);
        Assert.Equal("2x4", again.Capabilities!.Grid);
        Assert.Equal(720, again.Capabilities.CssWidth);
        Assert.Equal(1280, again.Capabilities.CssHeight);
        Assert.Equal(1.5, again.Capabilities.Dpr);
    }

    [Fact]
    public void A_q60_allocate_with_new_values_still_updates_them()
    {
        var registry = new PanelDeviceRegistry(new InMemoryConfigStore());
        registry.Allocate(null, Q60Native());

        var again = registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.Q60, CssWidth = 480, CssHeight = 853, Dpr = 1.5 });

        Assert.Equal(480, again.Capabilities!.CssWidth);
        Assert.Equal("2x4", again.Capabilities.Grid);
    }

    private static (HttpContext Ctx, IServiceProvider Sp) Request(int localPort, int? tunnelPort)
    {
        var services = new ServiceCollection();
        if (tunnelPort is { } port) services.AddSingleton(new PanelTunnelMonitor(port));
        var sp = services.BuildServiceProvider();
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = localPort;
        return (ctx, sp);
    }

    [Fact]
    public void A_missing_record_over_the_tunnel_listener_is_reported_as_a_tunnel_request()
    {
        var (ctx, sp) = Request(9401, 9401);
        Assert.True(QSeriesPortWatcher.NotifyTunnelRecordMissing(ctx, sp, "gone"));
    }

    [Theory]
    [InlineData(9400, 9401)]
    [InlineData(9400, null)]
    public void A_missing_record_anywhere_else_is_not(int localPort, int? tunnelPort)
    {
        var (ctx, sp) = Request(localPort, tunnelPort);
        Assert.False(QSeriesPortWatcher.NotifyTunnelRecordMissing(ctx, sp, "gone"));
    }

    [Fact]
    public void The_surface_header_names_q60_for_the_web_page_to_read()
    {
        Assert.Equal("X-Nexus-Panel-Surface", PanelSurfaces.SurfaceHeader);
        Assert.Equal("q60", PanelSurfaces.Q60);
    }
}
