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
            "{\"schema\":\"nexus.app/1\",\"id\":\"" + AppId + "\",\"name\":\"x\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"surfaces\":[\"dashboard\"],\"sizes\":[\"2x2\"],\"capabilities\":{\"dispatch\":[\"system.openUrl\",\"system.specs\"]}}");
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

/// <summary>Rep-marked requests through the real pipeline: refused on denylisted routes and OS-touching saves while a session is active, ignored otherwise.</summary>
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
    [InlineData("POST", "/assist/session/end")]
    [InlineData("POST", "/apps-api/install")]
    [InlineData("POST", "/diagnostics/open-logs")]
    [InlineData("DELETE", "/cloud/account")]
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
    public async Task The_rep_header_is_ignored_when_no_session_is_active()
    {
        using var client = Client(rep: true);

        var res = await client.PostAsync("/system/open-url", Json("{\"url\":\"not a url\"}"));

        Assert.NotEqual(HttpStatusCode.Forbidden, res.StatusCode);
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
}
