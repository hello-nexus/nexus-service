#if DEV_TOOLS
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;

namespace Nexus.Service.Tests.Integration;

public sealed class FlashLocalRouteIntegrationTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public FlashLocalRouteIntegrationTests(NexusAppFactory factory) => _factory = factory;

    private async Task<int> PostAsync(IPAddress remote, bool withToken, string json)
    {
        if (IPAddress.IsLoopback(remote))
        {
            var client = _factory.CreateClient();
            if (withToken)
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
            }
            var res = await client.PostAsync("/devices/firmware/flash-local",
                new StringContent(json, Encoding.UTF8, "application/json"));
            return (int)res.StatusCode;
        }
        // The TestServer client cannot spoof a LAN address, so this path sends the request directly.
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/devices/firmware/flash-local";
            c.Request.Headers.Authorization = "Bearer " + _factory.Services.GetRequiredService<TokenService>().Token;
            c.Connection.RemoteIpAddress = remote;
        });
        return ctx.Response.StatusCode;
    }

    [Fact]
    public async Task FromLan_Is404EvenWithToken()
        => Assert.Equal(StatusCodes.Status404NotFound,
            await PostAsync(IPAddress.Parse("192.168.1.50"), withToken: true, """{"path":"/tmp/x.apk"}"""));

    [Fact]
    public async Task FromLoopbackWithoutToken_Is401()
        => Assert.Equal(StatusCodes.Status401Unauthorized,
            await PostAsync(IPAddress.Loopback, withToken: false, """{"path":"/tmp/x.apk"}"""));

    [Theory]
    [InlineData("""{"path":"x.apk"}""")]
    [InlineData("""{"path":"/tmp/definitely-missing-qshell.apk"}""")]
    [InlineData("""{"path":"/tmp/qshell.zip"}""")]
    [InlineData("""{"path":"/tmp/a\"b.apk"}""")]
    public async Task InvalidPath_Is400(string json)
        => Assert.Equal(StatusCodes.Status400BadRequest, await PostAsync(IPAddress.Loopback, withToken: true, json));

    [Fact]
    public async Task ValidPathWithNoPanel_Is409()
    {
        var apk = Path.Combine(Path.GetTempPath(), "flash-local-" + Guid.NewGuid().ToString("N") + ".apk");
        File.WriteAllBytes(apk, new byte[] { 1 });
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = apk });
            Assert.Equal(StatusCodes.Status409Conflict, await PostAsync(IPAddress.Loopback, withToken: true, json));
        }
        finally
        {
            File.Delete(apk);
        }
    }
}
#endif
