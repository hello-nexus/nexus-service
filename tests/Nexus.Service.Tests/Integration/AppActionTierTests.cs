using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// An app on a paired phone may run only what a phone reaches in Nexus itself. Each host action declares the tier of the
/// route it reuses; these tests pin that declaration to the routes' real metadata and the gate to the caller's session.
/// </summary>
public sealed class AppActionTierTests : IClassFixture<NexusAppFactory>
{
    // Every registered action and the route (or socket topic) it reuses. A topic has no route: a phone subscribes to it.
    private static readonly Dictionary<string, (string Method, string Pattern)?> Backing = new()
    {
        ["profiles.list"] = ("GET", "/profiles"),
        ["profiles.switch"] = ("POST", "/profiles/{id}/switch"),
        ["media.nowPlaying"] = ("GET", "/api/media"),
        ["media.transport"] = ("POST", "/api/media/{source}/control"),
        ["media.seek"] = ("POST", "/api/media/{source}/seek"),
        ["media.setVolume"] = ("POST", "/system/volume"),
        ["screentime.today"] = null,
        ["cooling.state"] = ("GET", "/cooling/fans"),
        ["cooling.profiles"] = ("GET", "/cooling/profiles"),
        ["cooling.applyProfile"] = ("POST", "/cooling/profile/{name}"),
        ["cooling.presets"] = ("GET", "/cooling/presets"),
        ["cooling.applyPreset"] = ("POST", "/cooling/presets/{id}/activate"),
        ["cooling.setFanSpeed"] = ("POST", "/cooling/fan/{id}/speed"),
        ["cooling.releaseFan"] = ("POST", "/cooling/fan/{id}/auto"),
        ["system.specs"] = ("GET", "/system/specs"),
        ["system.openUrl"] = ("POST", "/system/open-url"),
        ["lighting.state"] = ("GET", "/lighting/current"),
        ["lighting.brightness"] = ("GET", "/lighting/global-brightness"),
        ["lighting.setBrightness"] = ("POST", "/lighting/global-brightness"),
        ["lighting.setMode"] = ("POST", "/lighting/stop"),
        ["lighting.setColor"] = ("POST", "/lighting/static/headless-start"),
        ["lighting.effects"] = ("GET", "/lighting/animate/defaults"),
        ["lighting.setEffect"] = ("POST", "/lighting/animate/headless-start"),
        ["lighting.presets"] = ("GET", "/devices/lighting-devices/layout-presets"),
        ["lighting.applyPreset"] = ("POST", "/devices/lighting-devices/layout-presets/{id}/activate"),
        ["lighting.devices"] = ("GET", "/devices/lighting-devices/all"),
        ["lighting.setDevicePower"] = ("POST", "/devices/lighting-devices/power"),
        ["lighting.setDeviceBrightness"] = ("POST", "/devices/lighting-devices/brightness"),
        ["devices.list"] = ("GET", "/devices/all"),
        ["displays.list"] = ("GET", "/displays"),
        ["displays.setBrightness"] = ("POST", "/displays/{id}/brightness"),
        ["displays.panelVariant"] = ("GET", "/displays/dev/panel-variant"),
        ["app.install"] = ("POST", "/apps-api/install"),
        ["app.installStatus"] = ("POST", "/apps-api/install"),
        ["audio.volume"] = ("GET", "/system/volume"),
        ["audio.setMute"] = ("POST", "/system/volume/mute"),
        ["audio.mic"] = ("GET", "/system/mic"),
        ["audio.setMicMute"] = ("POST", "/system/mic/mute"),
        ["audio.mixer"] = ("GET", "/system/audio/mixer"),
        ["audio.setAppVolume"] = ("POST", "/system/audio/mixer/volume"),
        ["audio.setAppMute"] = ("POST", "/system/audio/mixer/mute"),
        ["audio.devices"] = ("GET", "/system/audio/devices"),
        ["audio.setDefaultOutput"] = ("POST", "/system/audio/default-output"),
        ["audio.setDefaultInput"] = ("POST", "/system/audio/default-input"),
        ["focus.state"] = ("GET", "/api/focus"),
        ["focus.setActive"] = ("POST", "/api/focus/active"),
        ["fps.current"] = null,
        ["fps.sessions"] = ("GET", "/api/fps/sessions"),
        ["monitoring.history"] = ("GET", "/monitoring/history"),
        ["monitoring.topApps"] = ("GET", "/monitoring/history/apps"),
        ["panel.pages"] = ("GET", "/panel/devices/{id}/presets"),
        ["panel.activatePage"] = ("POST", "/panel/devices/{id}/presets/{presetId}/activate"),
        ["streamdeck.pages"] = ("GET", "/streamdeck/decks"),
        ["streamdeck.setPage"] = ("POST", "/streamdeck/decks/{serial}/nav"),
        ["homeAssistant.entities"] = ("GET", "/home-assistant/entities"),
        ["homeAssistant.setEntity"] = ("POST", "/home-assistant/entity/set"),
        ["obs.status"] = ("GET", "/api/obs/status"),
        ["obs.toggleRecording"] = ("POST", "/api/obs/recording/toggle"),
        ["obs.toggleStreaming"] = ("POST", "/api/obs/streaming/toggle"),
        ["obs.setScene"] = ("POST", "/api/obs/scene"),
        ["system.power"] = ("POST", "/system/power/lock"),
        ["system.shortcuts"] = ("GET", "/shortcuts"),
        ["system.launchShortcut"] = ("POST", "/shortcuts/launch"),
        ["system.launch"] = ("POST", "/system/open-path"),
        ["system.sendKeys"] = ("POST", "/system/input/keys"),
        ["system.sendText"] = ("POST", "/system/input/text"),
        ["notify.show"] = null,
        ["nexus.open"] = null,
    };

    // Actions with no route behind them: notify.show raises a diagnostics notice, nexus.open only validates and answers.
    // A new capability never reaches a phone by omission, so both are desktop only by design.
    private static readonly HashSet<string> DesktopOnlyNoRoute = new() { "notify.show", "nexus.open" };

    private readonly NexusAppFactory _factory;

    public AppActionTierTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void Every_registered_action_is_in_the_table_and_its_tier_is_its_routes_tier()
    {
        var actions = _factory.Services.GetRequiredService<AppActionRegistry>();
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();

        Assert.Empty(actions.RegisteredActions.Except(Backing.Keys).OrderBy(a => a));
        var wrong = new List<string>();
        foreach (var (action, backing) in Backing)
        {
            var tier = actions.TierOf(action);
            if (backing is null && DesktopOnlyNoRoute.Contains(action))
            {
                if (tier != AppActionTier.DesktopOnly) wrong.Add($"{action}: no route, declared {tier}");
                continue;
            }
            if (backing is null)
            {
                // A socket topic: phones subscribe to it, so the action is phone-reachable.
                if (tier != AppActionTier.Phone) wrong.Add($"{action}: topic-backed, declared {tier}");
                continue;
            }
            var (method, pattern) = backing.Value;
            if (action == "displays.panelVariant")
            {
                // Its route is loopback only and mapped in dev-tools builds alone, so this host has none to read.
                if (tier != AppActionTier.DesktopOnly) wrong.Add($"{action}: loopback-only route, declared {tier}");
                continue;
            }
            var endpoint = endpoints.FirstOrDefault(e => e.RoutePattern.RawText == pattern
                && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) ?? false));
            Assert.True(endpoint is not null, $"{action}: no route {method} {pattern}");
            var phoneReachable = endpoint!.Metadata.GetMetadata<AllowPanelAccess>() is not null
                && endpoint.Metadata.GetMetadata<LocalhostOnlyAccess>() is null;
            var expected = phoneReachable ? AppActionTier.Phone : AppActionTier.DesktopOnly;
            if (tier != expected) wrong.Add($"{action}: route {method} {pattern} is {expected}, declared {tier}");
        }
        Assert.Empty(wrong);
    }

    private static Task<HttpResponseMessage> Dispatch(HttpClient client, string action) =>
        client.PostAsJsonAsync("/apps-api/dispatch", new { appId = "local.example.not-installed", action, args = new { } });

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    [Theory]
    [InlineData("homeAssistant.setEntity")]
    [InlineData("focus.setActive")]
    [InlineData("panel.activatePage")]
    [InlineData("streamdeck.setPage")]
    [InlineData("cooling.setFanSpeed")]
    [InlineData("profiles.switch")]
    public async Task A_phone_session_is_refused_a_desktop_only_action_before_anything_else_is_checked(string action)
    {
        var res = await Dispatch(TestPhoneSession.CreateClient(_factory), action);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Contains("requires the desktop app", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("lighting.state")]
    [InlineData("obs.toggleRecording")]
    [InlineData("audio.setMute")]
    public async Task A_phone_session_passes_the_gate_for_a_phone_action(string action)
    {
        var res = await Dispatch(TestPhoneSession.CreateClient(_factory), action);

        // Past the tier gate it reaches the installed-app check, which the made-up app fails.
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("widget not installed", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_desktop_passes_the_gate_for_a_desktop_only_action()
    {
        var res = await Dispatch(Desktop(), "homeAssistant.setEntity");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
