using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Integration;

public sealed class RemoteAssistRepFactory : NexusAppFactory
{
    public const string AppId = "com.test.repdispatch";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-repassist-" + Guid.NewGuid().ToString("N"));

    public RemoteAssistRepFactory()
    {
        var dir = Path.Combine(_root, AppId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            "{\"schema\":\"nexus.app/1\",\"id\":\"" + AppId + "\",\"name\":\"x\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"surfaces\":[\"dashboard\"],\"sizes\":[\"2x2\"],\"capabilities\":{\"dispatch\":[\"system.openUrl\",\"system.specs\",\"app.install\",\"media.transport\"]}}");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppRegistry>();
            services.AddSingleton(new AppRegistry(() => new List<AppInstallPaths.Root> { new(_root, AppInstallPaths.Source.User) }));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }
}

/// <summary>Rep-marked requests through the real pipeline: refused on denylisted routes and OS-touching saves whether or not a session is active, after authentication only.</summary>
public sealed class RemoteAssistRepEnforcementTests : IClassFixture<RemoteAssistRepFactory>, IDisposable
{
    private const string SessionId = "11111111-1111-1111-1111-111111111111";

    private readonly RemoteAssistRepFactory _factory;
    private readonly SupportSessionManager _session;

    public RemoteAssistRepEnforcementTests(RemoteAssistRepFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
        _session = _factory.Services.GetRequiredService<SupportSessionManager>();
        _session.ResetToOff();
    }

    public void Dispose() => _session.ResetToOff();

    private HttpClient Client(bool rep)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        if (rep)
            client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Dispatch(string action, string extra) =>
        "{\"appId\":\"" + RemoteAssistRepFactory.AppId + "\",\"action\":\"" + action + "\"" + extra + "}";

    private static string Hotkey(string id, string actionJson) =>
        "{\"id\":\"" + id + "\",\"combo\":\"ctrl+alt+k\",\"enabled\":true,\"target\":{\"kind\":\"action\",\"action\":" + actionJson + "}}";

    [Theory]
    [InlineData("POST", "/system/open-url")]
    [InlineData("POST", "/system/open-path")]
    [InlineData("POST", "/shortcuts/launch")]
    [InlineData("POST", "/system/power/shutdown")]
    [InlineData("POST", "/cloud/logout")]
    [InlineData("POST", "/panel/phone/pair-code/start")]
    [InlineData("POST", "/update/start")]
    [InlineData("POST", "/service/restart")]
    [InlineData("POST", "/assist/session/extend")]
    [InlineData("POST", "/assist/offers/cancel")]
    [InlineData("POST", "/apps-api/install")]
    [InlineData("POST", "/diagnostics/open-logs")]
    [InlineData("DELETE", "/cloud/account")]
    [InlineData("POST", "/home-assistant/entity/set")]
    [InlineData("POST", "/api/obs/recording/toggle")]
    [InlineData("POST", "/api/obs/streaming/toggle")]
    [InlineData("POST", "/api/obs/scene")]
    [InlineData("POST", "/api/discord/voice/mute")]
    [InlineData("POST", "/api/discord/voice/deaf")]
    [InlineData("POST", "/api/discord/voice/disconnect")]
    [InlineData("POST", "/api/discord/presence")]
    [InlineData("POST", "/system/audio/play")]
    [InlineData("POST", "/system/soundpad/play")]
    [InlineData("POST", "/system/soundpad/stop")]
    [InlineData("POST", "/api/media/spotify/control")]
    [InlineData("POST", "/displays/touch-mapping/setup-wizard")]
    [InlineData("POST", "/displays/touch-mapping/repair")]
    [InlineData("POST", "/conflicts/autostart/disable")]
    [InlineData("POST", "/conflicts/dynamic-lighting")]
    [InlineData("POST", "/panel/phone/remote-control")]
    [InlineData("POST", "/panel/phone/relay")]
    [InlineData("POST", "/panel/phone/pair-broadcast")]
    [InlineData("POST", "/system/power/lock")]
    [InlineData("POST", "/system/power/sleep")]
    [InlineData("POST", "/diagnostics/events/open-viewer")]
    [InlineData("POST", "/diagnostics/devices/open-manager")]
    [InlineData("POST", "/cloud/sync/now")]
    [InlineData("POST", "/keeb/macro/0")]
    [InlineData("PUT", "/keeb/macro/0")]
    [InlineData("POST", "/keeb/layer/0/key")]
    [InlineData("POST", "/profiles/import")]
    [InlineData("POST", "/profiles/import/inspect")]
    [InlineData("POST", "/api/obs/config")]
    [InlineData("POST", "/api/obs/connect")]
    [InlineData("POST", "/home-assistant/config")]
    [InlineData("POST", "/api/calendar/probe")]
    [InlineData("POST", "/api/calendar/calendars")]
    [InlineData("PATCH", "/api/calendar/calendars/one")]
    [InlineData("POST", "/smart-lights/pair")]
    [InlineData("POST", "/devices/openrgb/manual-devices/e131")]
    [InlineData("POST", "/devices/openrgb/manual-devices/import")]
    [InlineData("POST", "/streamdeck/elgato/profiles/one/import")]
    [InlineData("POST", "/panel/devices/one/factory-reset")]
    [InlineData("POST", "/panel/devices/one/reset-hardware")]
    [InlineData("POST", "/lighting/effect-market")]
    [InlineData("PUT", "/lighting/effect-market/11111111-1111-1111-1111-111111111111")]
    [InlineData("DELETE", "/lighting/effect-market/11111111-1111-1111-1111-111111111111")]
    [InlineData("POST", "/devices/lighting-devices/one/mappings/publish")]
    public async Task Rep_marked_write_to_a_denylisted_route_is_refused_during_a_session(string method, string path)
    {
        _session.Activate(SessionId);
        using var client = Client(rep: true);

        var res = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = Json("{}") });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Theory]
    [InlineData("/System/Open-Url")]
    [InlineData("/system/open-url/")]
    [InlineData("/system/./open-url")]
    [InlineData("/system/%6Fpen-url")]
    [InlineData("/system//open-url")]
    public async Task Rep_marked_write_with_an_obfuscated_path_is_refused(string path)
    {
        _session.Activate(SessionId);
        using var client = Client(rep: true);

        var res = await client.PostAsync(path, Json("{}"));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Unmarked_write_to_a_denylisted_route_is_not_refused_by_the_rep_gate()
    {
        _session.Activate(SessionId);
        using var client = Client(rep: false);

        var res = await client.PostAsync("/system/open-url", Json("{\"url\":\"not a url\"}"));

        Assert.NotEqual(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task A_rep_marked_denylisted_write_is_refused_with_no_session_and_after_a_session_ended()
    {
        using var client = Client(rep: true);
        var body = Json("{\"url\":\"not a url\"}");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/system/open-url", body)).StatusCode);

        _session.Activate(SessionId);
        _session.ResetToOff();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/system/open-url", Json("{\"url\":\"not a url\"}"))).StatusCode);
    }

    [Fact]
    public async Task A_rep_marked_OS_touching_save_is_refused_with_no_session()
    {
        using var rep = Client(rep: true);

        var res = await rep.PutAsync("/hotkeys/rep-nosession", Json(Hotkey("rep-nosession", """{"type":"launchApp","appId":"notepad"}""")));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task An_unauthenticated_caller_with_the_rep_header_gets_the_normal_auth_response()
    {
        _session.Activate(SessionId);
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);

        var res = await client.PostAsync("/system/open-url", Json("{}"));

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task A_rep_marked_write_to_a_public_denylisted_route_is_refused_with_or_without_a_token()
    {
        _session.Activate(SessionId);
        const string path = "/panel/phone/pair-code/submit";

        using var anonymous = _factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.PostAsync(path, Json("{\"code\":\"000000\"}"))).StatusCode);

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync(path, Json("{\"code\":\"000000\"}"))).StatusCode);

        using var unmarked = _factory.CreateClient();
        Assert.NotEqual(HttpStatusCode.Forbidden, (await unmarked.PostAsync(path, Json("{\"code\":\"000000\"}"))).StatusCode);
    }

    [Fact]
    public async Task Rep_marked_reads_pass_during_a_session()
    {
        _session.Activate(SessionId);
        using var client = Client(rep: true);

        var res = await client.GetAsync("/hotkeys");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_hotkey_save_that_adds_launchApp_is_refused_and_an_unmarked_one_saves()
    {
        _session.Activate(SessionId);
        const string launch = """{"type":"launchApp","appId":"notepad"}""";

        using var rep = Client(rep: true);
        var refused = await rep.PutAsync("/hotkeys/rep-1", Json(Hotkey("rep-1", launch)));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        using var customer = Client(rep: false);
        var saved = await customer.PutAsync("/hotkeys/rep-1", Json(Hotkey("rep-1", launch)));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_hotkey_save_that_adds_a_sequence_with_a_nested_openUrl_is_refused()
    {
        _session.Activate(SessionId);
        const string sequence = """{"type":"sequence","steps":[{"action":{"type":"toggle","on":{"type":"openUrl","url":"https://example.com"},"off":{"type":"deckSleep"}}}]}""";

        using var rep = Client(rep: true);
        var res = await rep.PutAsync("/hotkeys/rep-2", Json(Hotkey("rep-2", sequence)));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_hotkey_save_of_an_unchanged_stored_action_and_of_a_Nexus_action_passes()
    {
        const string launch = """{"type":"launchApp","appId":"notepad"}""";
        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PutAsync("/hotkeys/rep-3", Json(Hotkey("rep-3", launch)))).StatusCode);

        _session.Activate(SessionId);
        using var rep = Client(rep: true);
        var relabeled = Hotkey("rep-3", launch).Replace("ctrl+alt+k", "ctrl+alt+j");
        Assert.Equal(HttpStatusCode.OK, (await rep.PutAsync("/hotkeys/rep-3", Json(relabeled))).StatusCode);

        var nexusOnly = Hotkey("rep-4", """{"type":"deckSleep"}""");
        Assert.Equal(HttpStatusCode.OK, (await rep.PutAsync("/hotkeys/rep-4", Json(nexusOnly))).StatusCode);
    }

    [Fact]
    public async Task Rep_marked_hotkey_save_that_changes_a_stored_action_to_an_OS_one_is_refused()
    {
        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PutAsync("/hotkeys/rep-5", Json(Hotkey("rep-5", """{"type":"launchApp","appId":"notepad"}""")))).StatusCode);

        _session.Activate(SessionId);
        using var rep = Client(rep: true);
        var changed = await rep.PutAsync("/hotkeys/rep-5", Json(Hotkey("rep-5", """{"type":"launchApp","appId":"calc"}""")));

        Assert.Equal(HttpStatusCode.Forbidden, changed.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_deck_preset_save_that_adds_an_OS_action_is_refused()
    {
        _session.Activate(SessionId);
        const string deck = """{"pages":[{"slots":[{"action":{"type":"openFolder","path":"C:\\"}}]}]}""";

        using var rep = Client(rep: true);
        var res = await rep.PostAsync("/deck/presets", Json("{\"name\":\"Rep\",\"deck\":" + deck + "}"));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_dispatch_of_system_openUrl_is_refused_and_other_actions_and_unmarked_calls_are_not()
    {
        _session.Activate(SessionId);
        var body = Json(Dispatch("system.openUrl", ",\"args\":{\"url\":\"not a url\"}"));

        using var rep = Client(rep: true);
        var refused = await rep.PostAsync("/apps-api/dispatch", body);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var other = await rep.PostAsync("/apps-api/dispatch", Json(Dispatch("system.specs", "")));
        Assert.NotEqual(HttpStatusCode.Forbidden, other.StatusCode);

        using var customer = Client(rep: false);
        var unmarked = await customer.PostAsync("/apps-api/dispatch", Json(Dispatch("system.openUrl", ",\"args\":{\"url\":\"not a url\"}")));
        Assert.NotEqual(HttpStatusCode.Forbidden, unmarked.StatusCode);
    }

    [Theory]
    [InlineData("app.install")]
    [InlineData("media.transport")]
    public async Task Rep_marked_dispatch_of_an_action_that_launches_or_drives_another_app_is_refused(string action)
    {
        _session.Activate(SessionId);
        using var rep = Client(rep: true);

        var res = await rep.PostAsync("/apps-api/dispatch", Json(Dispatch(action, "")));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_app_proxy_write_is_refused_and_a_read_is_not()
    {
        _session.Activate(SessionId);
        using var rep = Client(rep: true);
        string Proxy(string method) => "{\"appId\":\"" + RemoteAssistRepFactory.AppId + "\",\"url\":\"https://example.com/x\",\"method\":\"" + method + "\"}";

        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/apps-api/proxy", Json(Proxy("POST")))).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await rep.PostAsync("/apps-api/proxy", Json(Proxy("GET")))).StatusCode);
    }

    [Theory]
    [InlineData("/clipboard/history")]
    [InlineData("/streamdeck/elgato/profiles")]
    [InlineData("/webcam/status")]
    [InlineData("/deck/site-icon?url=https://example.com")]
    public async Task Rep_marked_read_that_reaches_outside_Nexus_is_refused(string path)
    {
        using var rep = Client(rep: true);

        Assert.Equal(HttpStatusCode.Forbidden, (await rep.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task A_new_site_icon_is_not_fetched_for_anyone_during_a_session()
    {
        var resolver = new CountingSiteIconResolver();
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<Nexus.Service.Deck.ISiteIconResolver>();
            services.AddSingleton<Nexus.Service.Deck.ISiteIconResolver>(resolver);
        }));
        using var customer = factory.CreateClient();
        customer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        var session = factory.Services.GetRequiredService<SupportSessionManager>();

        session.Activate(SessionId);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.GetAsync("/deck/site-icon?url=https://example.com")).StatusCode);
        Assert.Equal(0, resolver.Calls);

        session.EndSession(SessionId);
        Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync("/deck/site-icon?url=https://example.com")).StatusCode);
        Assert.Equal(1, resolver.Calls);
    }

    private sealed class CountingSiteIconResolver : Nexus.Service.Deck.ISiteIconResolver
    {
        public int Calls;

        public Task<(byte[] Bytes, string ContentType)> ResolveAsync(string url, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult((new byte[] { 1 }, "image/png"));
        }
    }

    [Fact]
    public async Task Rep_marked_fresh_deck_preset_with_OS_actions_is_refused_and_nothing_is_stored()
    {
        const string body = "{\"name\":\"Starter\",\"cols\":5,\"rows\":3,\"fresh\":true}";
        var store = _factory.Services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/deck/presets", Json(body))).StatusCode);
        Assert.DoesNotContain(store.Load().StreamDeck.Presets, p => p.Name == "Starter");

        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/deck/presets", Json(body))).StatusCode);
    }

    [Fact]
    public async Task Rep_marked_deck_preset_with_a_dial_press_that_opens_task_manager_is_refused()
    {
        const string deck = """{"pages":[{"slots":[],"dials":[{"action":{"type":"monitoring","press":"taskManager"}}]}]}""";

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/deck/presets", Json("{\"name\":\"Dial\",\"deck\":" + deck + "}"))).StatusCode);
    }

    [Theory]
    [InlineData("autoKillConflictsAtStartup")]
    [InlineData("endConflictsOnLaunch")]
    public async Task Rep_marked_change_of_a_setting_that_ends_other_programs_is_refused(string setting)
    {
        using var customer = Client(rep: false);
        using var rep = Client(rep: true);
        foreach (var stored in new[] { "true", "false" })
        {
            Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/preferences", Json($"{{\"ui\":{{\"{setting}\":{stored}}}}}"))).StatusCode);

            var other = stored == "true" ? "false" : "true";
            Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json($"{{\"ui\":{{\"{setting}\":{other}}}}}"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await rep.PostAsync("/preferences", Json($"{{\"ui\":{{\"{setting}\":{stored}}}}}"))).StatusCode);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Support_bundle_uses_the_session_redaction_for_a_rep_or_an_open_session(bool repMarked, bool sessionOpen)
    {
        var dir = Nexus.Service.Platform.ServiceLog.LogsDirectory;
        Directory.CreateDirectory(dir);
        var log = Path.Combine(dir, $"nexus-bundletest-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(log, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} INF [cooling] before «r1:app|PrivateGameName» after\n");
        try
        {
            if (sessionOpen)
                _session.Activate(SessionId);
            using var client = Client(repMarked);

            using var res = await client.GetAsync("/diagnostics/support-bundle/download");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
            using var reader = new StreamReader(Assert.Single(zip.Entries, e => e.Name == Path.GetFileName(log)).Open());
            var text = await reader.ReadToEndAsync();

            Assert.Contains("[cooling] before", text);
            Assert.Equal(!(repMarked || sessionOpen), text.Contains("PrivateGameName"));
        }
        finally
        {
            File.Delete(log);
        }
    }

    private const string DeckWidgetLayout =
        """{"pages":[{"id":"p1","widgets":[{"id":"w1","type":"deck","size":"2x2","config":{"deck":{"pages":[{"slots":[{"action":{"type":"launchApp","appId":"notepad"}}]}]}}}]}]}""";

    [Fact]
    public async Task Rep_marked_preferences_save_of_a_dashboard_deck_widget_with_an_OS_action_is_refused_and_an_unmarked_one_saves()
    {
        _session.Activate(SessionId);
        var body = "{\"panel\":{\"dashboardLayout\":" + DeckWidgetLayout + "}}";

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json(body))).StatusCode);

        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/preferences", Json(body))).StatusCode);

        var unchanged = await rep.PostAsync("/preferences", Json(body));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
    }

    [Fact]
    public async Task Rep_marked_preferences_save_that_adds_a_web_view_address_or_media_permission_is_refused_and_other_changes_save()
    {
        _session.Activate(SessionId);
        static string Body(string url, int zoom, bool media = false) =>
            "{\"panel\":{\"dashboardLayout\":{\"pages\":[{\"id\":\"p1\",\"widgets\":[{\"id\":\"w1\",\"type\":\"web-view\",\"size\":\"4x4\",\"config\":{\"url\":\""
            + url + "\",\"zoom\":" + zoom + ",\"allowMedia\":" + (media ? "true" : "false") + "}}]}]}}}";

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json(Body("https://one.example/", 1)))).StatusCode);

        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/preferences", Json(Body("https://one.example/", 1)))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json(Body("https://two.example/", 1)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rep.PostAsync("/preferences", Json(Body("https://one.example/", 2)))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json(Body("https://one.example/", 2, media: true)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/preferences", Json(Body("https://one.example/", 2, media: true)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rep.PostAsync("/preferences", Json(Body("https://one.example/", 3, media: true)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rep.PostAsync("/preferences", Json(Body("https://one.example/", 3)))).StatusCode);
    }

    [Fact]
    public async Task Rep_marked_dashboard_preset_seed_with_an_OS_action_is_refused()
    {
        _session.Activate(SessionId);
        var body = "{\"presets\":[{\"id\":\"s1\",\"name\":\"Seed\",\"layout\":" + DeckWidgetLayout + "}]}";

        using var rep = Client(rep: true);
        var res = await rep.PostAsync("/dashboard/presets/seed", Json(body));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Theory]
    [InlineData("{\"update\":{\"updateMode\":\"always\"}}")]
    [InlineData("{\"update\":{\"updateChannel\":\"beta\"}}")]
    public async Task Rep_marked_update_mode_or_channel_save_is_refused_and_an_unmarked_one_is_not(string body)
    {
        _session.Activate(SessionId);

        using var rep = Client(rep: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await rep.PostAsync("/preferences", Json(body))).StatusCode);

        using var customer = Client(rep: false);
        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsync("/preferences", Json(body))).StatusCode);
    }
}
