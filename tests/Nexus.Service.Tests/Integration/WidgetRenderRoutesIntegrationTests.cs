using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Panel.Streams;

namespace Nexus.Service.Tests.Integration;

/// <summary>The route a render host calls, through the real route table and auth. The page's ready route is dev-tools only and covered by WidgetCaptureSignalTests.</summary>
public sealed class WidgetRenderRoutesIntegrationTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public WidgetRenderRoutesIntegrationTests(NexusAppFactory factory) => _factory = factory;

    private string Token => _factory.Services.GetRequiredService<TokenService>().Token;

    private WidgetCaptureSignal StartCapture() => _factory.Services.GetRequiredService<WidgetCaptureSignals>().Start();

    private System.Net.Http.HttpClient Authed()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    [Fact]
    public async Task A_render_hosts_fault_report_reaches_the_capture_with_the_service_token()
    {
        var capture = StartCapture();

        var res = await _factory.CreateClient().PostAsJsonAsync($"/panel/streams/{capture.CaptureId}/fault?token={Uri.EscapeDataString(Token)}",
            new { reason = "Screen Recording permission is not granted to Nexus." });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("Screen Recording permission is not granted to Nexus.", capture.Refusal);
    }

    [Fact]
    public async Task A_fault_report_without_the_token_or_for_an_unknown_session_changes_nothing()
    {
        var capture = StartCapture();

        var anonymous = await _factory.CreateClient().PostAsJsonAsync($"/panel/streams/{capture.CaptureId}/fault", new { reason = "x" });
        var unknown = await _factory.CreateClient().PostAsJsonAsync($"/panel/streams/nope/fault?token={Uri.EscapeDataString(Token)}", new { reason = "x" });

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Null(capture.Refusal);
    }
}
