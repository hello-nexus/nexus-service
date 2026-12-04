using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.Integration;

/// <summary>The real SPA fallback mapping over a small host with an index.html, since the full test host ships no web root.</summary>
public sealed class SpaFallbackRoutesTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-spa-" + Guid.NewGuid().ToString("N"));
    private readonly WidgetCaptureSignals _signals = new(new HashSet<string>(), new Dictionary<string, System.Text.Json.JsonElement>());
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "index.html"), "<html>shell</html>");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = _root, ContentRootPath = _root });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_signals);
        _app = builder.Build();
        _app.UseWidgetRenderPageWatch();
        _app.UseStaticFiles();
        _app.MapGet("/panel/status", () => "status");
        _app.MapSpaFallbacks();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("/panel/desktop")]
    [InlineData("/panel/widget-render~local.wingman.load-tabs~2x2~abc123")]
    [InlineData("/panel/widget-render~local.wingman.a.b.c~4x2~Ab-_09")]
    [InlineData("/store/com.hellonexus.aquarium")]
    [InlineData("/system/device/x.y")]
    public async Task A_page_route_is_answered_with_the_shell(string path)
    {
        var res = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("shell", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/panel/foo.js")]
    [InlineData("/panel/local.wingman.x")]
    [InlineData("/panel/bg/missing.png")]
    [InlineData("/panel/widget-render-other.x")]
    public async Task A_missing_asset_or_other_dotted_panel_path_still_404s(string path)
    {
        var res = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task An_explicit_panel_endpoint_still_wins_over_the_fallbacks()
    {
        var res = await _client.GetAsync("/panel/status");

        Assert.Equal("status", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_refused_render_page_ends_its_capture_with_the_status()
    {
        // The shape of the failure seen on a build whose fallback did not map the page: no route answers it.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = _root, ContentRootPath = _root });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_signals);
        await using var bare = builder.Build();
        bare.UseWidgetRenderPageWatch();
        await bare.StartAsync();
        var capture = _signals.Start();

        var res = await bare.GetTestClient().GetAsync($"/panel/widget-render~local.wingman.x~2x2~{capture.CaptureId}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("HTTP 404", capture.Refusal);
    }

    [Fact]
    public async Task A_served_render_page_does_not_refuse_its_capture()
    {
        var capture = _signals.Start();

        var res = await _client.GetAsync($"/panel/widget-render~local.wingman.x~2x2~{capture.CaptureId}");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(capture.Refusal);
    }

    [Fact]
    public void A_page_answer_for_an_unknown_or_malformed_capture_changes_nothing()
    {
        var capture = _signals.Start();

        _signals.NotePageResponse("/panel/widget-render~a.b~2x2~other", 404);
        _signals.NotePageResponse("/panel/widget-render~a.b~2x2", 404);
        _signals.NotePageResponse("/panel/widget-render%ZZ", 404);

        Assert.Null(capture.Refusal);
    }
}
