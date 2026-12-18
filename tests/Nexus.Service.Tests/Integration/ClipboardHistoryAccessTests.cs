using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// Clipboard history is desktop dashboard only: a LAN caller or a paired phone
/// session never reaches /clipboard/history*.
/// </summary>
public sealed class ClipboardHistoryAccessTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public ClipboardHistoryAccessTests(NexusAppFactory factory) => _factory = factory;

    private string Token => _factory.Services.GetRequiredService<TokenService>().Token;

    [Theory]
    [InlineData("GET", "/clipboard/history")]
    [InlineData("GET", "/clipboard/history/abc/thumbnail")]
    [InlineData("POST", "/clipboard/history/abc/copy")]
    [InlineData("DELETE", "/clipboard/history/abc")]
    [InlineData("DELETE", "/clipboard/history")]
    [InlineData("PUT", "/clipboard/history/paused")]
    public async Task A_lan_caller_with_the_desktop_token_gets_404(string method, string path)
    {
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            c.Request.Headers.Authorization = "Bearer " + Token;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.50");
        });

        Assert.Equal(StatusCodes.Status404NotFound, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/clipboard/history")]
    [InlineData("GET", "/clipboard/history/abc/thumbnail")]
    [InlineData("POST", "/clipboard/history/abc/copy")]
    [InlineData("DELETE", "/clipboard/history/abc")]
    [InlineData("DELETE", "/clipboard/history")]
    [InlineData("PUT", "/clipboard/history/paused")]
    public async Task A_paired_phone_session_is_refused(string method, string path)
    {
        using var phone = TestPhoneSession.CreateClient(_factory);
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "PUT")
        {
            req.Content = new StringContent("""{"paused":true}""", System.Text.Encoding.UTF8, "application/json");
        }

        var res = await phone.SendAsync(req);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task The_desktop_dashboard_on_loopback_still_reads_the_history()
    {
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/clipboard/history";
            c.Request.Headers.Authorization = "Bearer " + Token;
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
        });

        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
    }
}
