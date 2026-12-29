using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Routes;

public sealed class FlashActiveRouteTests
{
    private const string Path = "/service/flash-active";

    private static DefaultHttpContext Ctx(string? remote, string host)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Request.Method = "GET";
        ctx.Request.Path = Path;
        ctx.Request.Host = new HostString(host);
        ctx.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static async Task<(int status, string body)> Run(HttpContext ctx, FlashGate gate)
    {
        var result = PingRoutes.FlashActive(ctx, gate);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
        return (ctx.Response.StatusCode, body);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1:9400")]
    [InlineData("127.0.0.1", "localhost:9400")]
    [InlineData("::1", "[::1]:9400")]
    public async Task Loopback_WithLocalHost_AnswersWithoutToken(string remote, string host)
    {
        var gate = new FlashGate();

        var idle = await Run(Ctx(remote, host), gate);
        Assert.Equal(200, idle.status);
        Assert.Contains("\"active\":false", idle.body);

        Assert.True(gate.TryAcquire(out _));
        var busy = await Run(Ctx(remote, host), gate);
        Assert.Equal(200, busy.status);
        Assert.Contains("\"active\":true", busy.body);
    }

    [Theory]
    [InlineData("192.168.1.50", "localhost:9400")]
    [InlineData("127.0.0.1", "rebound.example.com:9400")]
    [InlineData(null, "localhost:9400")]
    public async Task NonLoopbackReboundHostOrRelay_Gets404(string? remote, string host)
    {
        var gate = new FlashGate();

        var (status, body) = await Run(Ctx(remote, host), gate);

        Assert.Equal(404, status);
        Assert.DoesNotContain("active", body);
    }

    [Fact]
    public void Path_IsPublicSoTheInstallerNeedsNoToken()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        var app = builder.Build();
        app.MapPingEndpoints();
        var endpoint = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .FirstOrDefault(e => string.Equals(e.RoutePattern.RawText, Path, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(endpoint);
        var ctx = Ctx("127.0.0.1", "localhost:9400");
        ctx.SetEndpoint(endpoint);
        Assert.True(PathAuthMiddleware.IsPublicEndpoint(ctx, Path));
    }
}
