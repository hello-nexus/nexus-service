using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Panel.Streams;

namespace Nexus.Service.Tests.Integration;

/// <summary>The routes a render host and a render page call that exist in every build, through the real route table and auth. The page's ready route is dev-tools only and covered by WidgetCaptureSignalTests.</summary>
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

    private async Task<System.Text.Json.JsonElement> Dispatch(string action, string? capture)
    {
        var res = await Authed().PostAsJsonAsync("/apps-api/dispatch", new { appId = "local.wingman.not-installed", action, args = new { }, renderCapture = capture });
        return await res.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
    }

    [Theory]
    [InlineData("lighting.setColor")]
    [InlineData("lighting.setMode")]
    [InlineData("media.transport")]
    [InlineData("media.setVolume")]
    [InlineData("media.seek")]
    [InlineData("audio.setMute")]
    [InlineData("audio.setMicMute")]
    [InlineData("lighting.setEffect")]
    [InlineData("lighting.applyPreset")]
    [InlineData("displays.setBrightness")]
    [InlineData("cooling.setFanSpeed")]
    [InlineData("cooling.releaseFan")]
    [InlineData("cooling.applyProfile")]
    [InlineData("cooling.applyPreset")]
    [InlineData("profiles.switch")]
    [InlineData("audio.setAppVolume")]
    [InlineData("audio.setAppMute")]
    [InlineData("audio.setDefaultOutput")]
    [InlineData("audio.setDefaultInput")]
    [InlineData("some.future.write")]
    public async Task A_tagged_write_never_runs_even_when_its_capture_is_no_longer_registered(string action)
    {
        var body = await Dispatch(action, "a-capture-that-ended");

        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("result").GetProperty("preview").GetBoolean());
    }

    [Fact]
    public async Task A_tagged_personal_data_read_answers_with_sample_data()
    {
        var media = await Dispatch("media.nowPlaying", "a-capture-that-ended");
        var specs = await Dispatch("system.specs", "a-capture-that-ended");
        var mixer = await Dispatch("audio.mixer", "a-capture-that-ended");
        var presets = await Dispatch("cooling.presets", "a-capture-that-ended");
        var profiles = await Dispatch("profiles.list", "a-capture-that-ended");
        var devices = await Dispatch("audio.devices", "a-capture-that-ended");

        Assert.Equal("Sample Song", media.GetProperty("result").GetProperty("song").GetProperty("title").GetString());
        Assert.StartsWith("data:image/png;base64,", media.GetProperty("result").GetProperty("albumArt").GetString());
        Assert.Equal("SAMPLE-0000", specs.GetProperty("result").GetProperty("serial").GetString());
        Assert.Equal("Sample Music", mixer.GetProperty("result").GetProperty("sessions")[0].GetProperty("name").GetString());
        Assert.Equal("Sample Quiet", presets.GetProperty("result").GetProperty("presets")[0].GetProperty("name").GetString());
        Assert.Equal("Sample Main", profiles.GetProperty("result").GetProperty("profiles")[0].GetProperty("name").GetString());
        Assert.Equal("Sample Speakers", devices.GetProperty("result").GetProperty("outputs")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("lighting.state")]
    [InlineData("audio.volume")]
    [InlineData("audio.mic")]
    [InlineData("lighting.effects")]
    [InlineData("lighting.presets")]
    [InlineData("cooling.profiles")]
    public async Task A_tagged_harmless_read_goes_on_to_the_normal_checks(string action)
    {
        var body = await Dispatch(action, "a-capture-that-ended");

        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal("widget not installed", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_untagged_write_is_not_intercepted()
    {
        var body = await Dispatch("lighting.setColor", null);

        Assert.Equal("widget not installed", body.GetProperty("error").GetString());
    }
}
