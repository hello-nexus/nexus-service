using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Peripherals.Keeb;
using Nexus.Service.Platform.Clipboard;
using Nexus.Service.Platform.Power;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Tests.Integration;

/// <summary>One app of each origin the standing grant has to tell apart: side-loaded, written by Wingman, from the Marketplace.</summary>
public sealed class AppStandingFactory : NexusAppFactory
{
    public const string SideLoadId = "com.test.sideload";
    public const string WingmanId = "local.wingman.keys";
    public const string MarketId = "com.test.market";
    public const string WideWingmanId = "local.wingman.wide";
    public const string BusySideLoadId = "com.test.busy";
    public const string OutsideCeilingAction = "test.outsideCeiling";

    private const string Dispatch = "\"system.power\",\"system.sendKeys\",\"system.sendText\",\"system.launch\"";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-standing-" + Guid.NewGuid().ToString("N"));

    public CountingPower Power { get; } = new();
    public RecordingInputter Inputter { get; } = new();
    public RecordingClipboard Clipboard { get; } = new();

    public AppStandingFactory()
    {
        Write("local", SideLoadId, Dispatch);
        Write("local", BusySideLoadId, Dispatch);
        Write("wingman", WingmanId, Dispatch);
        Write("user", MarketId, Dispatch);
        Write("wingman", WideWingmanId, $"\"{OutsideCeilingAction}\"");
    }

    private void Write(string root, string id, string dispatch)
    {
        var dir = Path.Combine(_root, root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            $$$"""{"schema":"nexus.app/1","id":"{{{id}}}","name":"Keys","version":"1.0.0","runtime":"sdk","surfaces":["dashboard"],"sizes":["2x2"],"capabilities":{"dispatch":[{{{dispatch}}}]}}""");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppRegistry>();
            services.AddSingleton(new AppRegistry(() => new List<AppInstallPaths.Root>
            {
                new(Path.Combine(_root, "local"), AppInstallPaths.Source.Local),
                new(Path.Combine(_root, "wingman"), AppInstallPaths.Source.Wingman),
                new(Path.Combine(_root, "user"), AppInstallPaths.Source.User),
            }));
            services.RemoveAll<ISystemPowerProvider>();
            services.AddSingleton<ISystemPowerProvider>(Power);
            services.RemoveAll<IInputterProvider>();
            services.AddSingleton<IInputterProvider>(Inputter);
            services.RemoveAll<IClipboardProvider>();
            services.AddSingleton<IClipboardProvider>(Clipboard);
            services.RemoveAll<Nexus.Service.Platform.IShellLauncher>();
            services.AddSingleton<Nexus.Service.Platform.IShellLauncher>(new FakeShellLauncher());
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

/// <summary>
/// The owner's rule for key presses and typed text: a local app is asked once and can be allowed for good, a Marketplace
/// app is asked every time, power and launching are always asked, and a render capture or a phone never uses a grant.
/// Everything runs through the real request pipeline with the input providers faked.
/// </summary>
public sealed class AppStandingInputGrantRouteTests : IClassFixture<AppStandingFactory>
{
    private readonly AppStandingFactory _factory;

    public AppStandingInputGrantRouteTests(AppStandingFactory factory)
    {
        _factory = factory;
        _factory.Power.Reset();
        _factory.Inputter.Last = null;
        _factory.Clipboard.Last = null;
        var approvals = factory.Services.GetRequiredService<WingmanWidgetApprovals>();
        var registry = factory.Services.GetRequiredService<AppRegistry>();
        foreach (var id in new[] { AppStandingFactory.SideLoadId, AppStandingFactory.WingmanId, AppStandingFactory.MarketId })
        {
            approvals.RevokeInput(id);
        }
        registry.TryGet(AppStandingFactory.SideLoadId, out var sideLoad);
        Assert.True(factory.Services.GetRequiredService<AppSideLoadConsent>().Approve(sideLoad, AppSideLoadConsent.Requested(sideLoad)));
        registry.TryGet(AppStandingFactory.WingmanId, out var wingman);
        approvals.Approve(wingman, null, all: false);
    }

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Read(HttpResponseMessage res) =>
        (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>());

    private static Task<HttpResponseMessage> Confirm(HttpClient client, string appId, string action, object args, bool remember = false) =>
        client.PostAsJsonAsync("/apps-api/confirm", new { appId, action, args, remember });

    private static Task<HttpResponseMessage> Check(HttpClient client, string appId, string action, object args) =>
        client.PostAsJsonAsync("/apps-api/confirm/check", new { appId, action, args });

    private static Task<HttpResponseMessage> Dispatch(HttpClient client, string appId, string action, object args, string? token = null, string? renderCapture = null) =>
        client.PostAsJsonAsync("/apps-api/dispatch", new { appId, action, args, confirmToken = token, renderCapture });

    private static readonly object Keys = new { keys = "Ctrl+K" };

    /// <summary>The dialog's "always allow": a confirmation carrying remember, then the call it confirmed.</summary>
    private async Task AlwaysAllow(HttpClient client, string appId)
    {
        var (status, body) = await Read(await Confirm(client, appId, "system.sendKeys", Keys, remember: true));
        Assert.Equal(HttpStatusCode.OK, status);
        var ran = await Read(await Dispatch(client, appId, "system.sendKeys", Keys, body.GetProperty("token").GetString()));
        Assert.True(ran.Body.GetProperty("result").GetProperty("ok").GetBoolean());
        _factory.Inputter.Last = null;
    }

    [Theory]
    [InlineData(AppStandingFactory.SideLoadId)]
    [InlineData(AppStandingFactory.WingmanId)]
    public async Task A_local_app_asked_once_with_always_allow_runs_keys_and_text_without_a_dialog_afterwards(string appId)
    {
        var client = Desktop();
        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, appId, "system.sendKeys", Keys)).StatusCode);

        await AlwaysAllow(client, appId);

        var keys = await Read(await Dispatch(client, appId, "system.sendKeys", new { keys = "Ctrl+Shift+M" }));
        var text = await Read(await Dispatch(client, appId, "system.sendText", new { text = "hello" }));
        Assert.True(keys.Body.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.True(text.Body.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.NotNull(_factory.Inputter.Last);
        Assert.Equal("hello", _factory.Clipboard.Last);
    }

    [Fact]
    public async Task The_listing_says_whether_a_Wingman_widget_draws_sample_data_and_says_nothing_for_other_apps()
    {
        var (status, body) = await Read(await Desktop().GetAsync("/apps-api/installed"));
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement Find(string id) => body.GetProperty("apps").EnumerateArray().First(a => a.GetProperty("id").GetString() == id);
        // The fixture's source never calls usePreview().
        Assert.False(Find(AppStandingFactory.WingmanId).GetProperty("samplePreview").GetBoolean());
        Assert.False(Find(AppStandingFactory.MarketId).TryGetProperty("samplePreview", out var other) && other.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task A_granted_app_is_capped_on_keys_and_text()
    {
        var client = Desktop();
        var registry = _factory.Services.GetRequiredService<AppRegistry>();
        registry.TryGet(AppStandingFactory.BusySideLoadId, out var busy);
        Assert.True(_factory.Services.GetRequiredService<AppSideLoadConsent>().Approve(busy, AppSideLoadConsent.Requested(busy)));
        await AlwaysAllow(client, AppStandingFactory.BusySideLoadId);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < Nexus.Service.Routes.AppRoutes.GrantedInputPerWindow + 5; i++)
        {
            statuses.Add((await Dispatch(client, AppStandingFactory.BusySideLoadId, "system.sendKeys", Keys)).StatusCode);
        }

        // AlwaysAllow's own call already ran on the grant and used one slot; the cap is below the shared dispatch rate, so it is what answers.
        var cap = Nexus.Service.Routes.AppRoutes.GrantedInputPerWindow - 1;
        Assert.All(statuses.Take(cap), s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.All(statuses.Skip(cap), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
    }

    [Fact]
    public async Task A_confirmation_without_always_allow_grants_nothing()
    {
        var client = Desktop();
        var (_, body) = await Read(await Confirm(client, AppStandingFactory.SideLoadId, "system.sendKeys", Keys));
        await Dispatch(client, AppStandingFactory.SideLoadId, "system.sendKeys", Keys, body.GetProperty("token").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, AppStandingFactory.SideLoadId, "system.sendKeys", Keys)).StatusCode);
    }

    [Fact]
    public async Task A_marketplace_app_cannot_be_allowed_for_good_and_still_needs_a_token_every_press()
    {
        var client = Desktop();
        var (_, minted) = await Read(await Confirm(client, AppStandingFactory.MarketId, "system.sendKeys", Keys, remember: true));
        Assert.True(minted.GetProperty("ok").GetBoolean());
        await Dispatch(client, AppStandingFactory.MarketId, "system.sendKeys", Keys, minted.GetProperty("token").GetString());
        _factory.Inputter.Last = null;

        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, AppStandingFactory.MarketId, "system.sendKeys", Keys)).StatusCode);
        Assert.Null(_factory.Inputter.Last);
        var check = await Read(await Check(client, AppStandingFactory.MarketId, "system.sendKeys", Keys));
        Assert.False(check.Body.GetProperty("canRemember").GetBoolean());
        Assert.False(check.Body.GetProperty("standing").GetBoolean());
    }

    [Theory]
    [InlineData("system.power", "{\"action\":\"lock\"}")]
    [InlineData("system.launch", "{\"target\":\"https://example.com\"}")]
    public async Task Power_and_launch_ask_every_time_even_for_an_app_with_a_key_grant(string action, string argsJson)
    {
        var client = Desktop();
        await AlwaysAllow(client, AppStandingFactory.SideLoadId);
        var args = JsonSerializer.Deserialize<JsonElement>(argsJson);

        var (_, minted) = await Read(await Confirm(client, AppStandingFactory.SideLoadId, action, args, remember: true));
        await Dispatch(client, AppStandingFactory.SideLoadId, action, args, minted.GetProperty("token").GetString());
        _factory.Power.Reset();

        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, AppStandingFactory.SideLoadId, action, args)).StatusCode);
        Assert.Equal(0, _factory.Power.Calls);
        var check = await Read(await Check(client, AppStandingFactory.SideLoadId, action, args));
        Assert.False(check.Body.GetProperty("standing").GetBoolean());
        Assert.False(check.Body.GetProperty("canRemember").GetBoolean());
    }

    [Fact]
    public async Task A_grant_is_per_app()
    {
        var client = Desktop();
        await AlwaysAllow(client, AppStandingFactory.SideLoadId);

        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, AppStandingFactory.WingmanId, "system.sendKeys", Keys)).StatusCode);
        Assert.Null(_factory.Inputter.Last);
    }

    [Fact]
    public async Task A_render_capture_never_uses_a_grant()
    {
        var client = Desktop();
        await AlwaysAllow(client, AppStandingFactory.SideLoadId);

        var keys = await Read(await Dispatch(client, AppStandingFactory.SideLoadId, "system.sendKeys", Keys, renderCapture: "capture-xyz"));
        var text = await Read(await Dispatch(client, AppStandingFactory.SideLoadId, "system.sendText", new { text = "x" }, renderCapture: "capture-xyz"));

        Assert.True(keys.Body.GetProperty("result").GetProperty("preview").GetBoolean());
        Assert.True(text.Body.GetProperty("result").GetProperty("preview").GetBoolean());
        Assert.Null(_factory.Inputter.Last);
        Assert.Null(_factory.Clipboard.Last);
    }

    [Fact]
    public async Task A_phone_session_never_uses_a_grant()
    {
        await AlwaysAllow(Desktop(), AppStandingFactory.SideLoadId);
        var phone = TestPhoneSession.CreateClient(_factory);

        var dispatched = await Read(await Dispatch(phone, AppStandingFactory.SideLoadId, "system.sendKeys", Keys));
        var checked_ = await Read(await Check(phone, AppStandingFactory.SideLoadId, "system.sendKeys", Keys));

        Assert.Equal(HttpStatusCode.Forbidden, dispatched.Status);
        Assert.Contains("requires the desktop app", dispatched.Body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, checked_.Status);
        Assert.Null(_factory.Inputter.Last);
    }

    [Fact]
    public async Task A_phone_session_cannot_grant()
    {
        var phone = TestPhoneSession.CreateClient(_factory);

        var minted = await Confirm(phone, AppStandingFactory.SideLoadId, "system.sendKeys", Keys, remember: true);

        Assert.False(minted.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(Desktop(), AppStandingFactory.SideLoadId, "system.sendKeys", Keys)).StatusCode);
    }

    [Fact]
    public async Task Revoking_the_grant_asks_again_and_the_listing_follows()
    {
        var client = Desktop();
        await AlwaysAllow(client, AppStandingFactory.SideLoadId);
        var granted = await Read(await client.GetAsync($"/apps-api/installed/{AppStandingFactory.SideLoadId}"));
        Assert.True(granted.Body.GetProperty("inputGranted").GetBoolean());

        var revoked = await client.DeleteAsync($"/apps-api/input-grant/{AppStandingFactory.SideLoadId}");

        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, AppStandingFactory.SideLoadId, "system.sendKeys", Keys)).StatusCode);
        var after = await Read(await client.GetAsync($"/apps-api/installed/{AppStandingFactory.SideLoadId}"));
        Assert.False(after.Body.GetProperty("inputGranted").GetBoolean());
    }

    [Fact]
    public async Task A_phone_session_cannot_revoke()
    {
        await AlwaysAllow(Desktop(), AppStandingFactory.SideLoadId);

        var denied = await TestPhoneSession.CreateClient(_factory).DeleteAsync($"/apps-api/input-grant/{AppStandingFactory.SideLoadId}");

        Assert.False(denied.IsSuccessStatusCode);
        var check = await Read(await Check(Desktop(), AppStandingFactory.SideLoadId, "system.sendKeys", Keys));
        Assert.True(check.Body.GetProperty("standing").GetBoolean());
    }

    [Fact]
    public async Task The_check_reports_whether_a_grant_covers_the_call_and_whether_the_dialog_may_offer_one()
    {
        var client = Desktop();

        var before = await Read(await Check(client, AppStandingFactory.WingmanId, "system.sendText", new { text = "x" }));
        await AlwaysAllow(client, AppStandingFactory.WingmanId);
        var after = await Read(await Check(client, AppStandingFactory.WingmanId, "system.sendText", new { text = "x" }));

        Assert.True(before.Body.GetProperty("ok").GetBoolean());
        Assert.False(before.Body.GetProperty("standing").GetBoolean());
        Assert.True(before.Body.GetProperty("canRemember").GetBoolean());
        Assert.True(after.Body.GetProperty("standing").GetBoolean());
    }

    [Theory]
    [InlineData("system.sendKeys", "{\"keys\":\"Ctrl+Shift\"}")]
    [InlineData("system.sendKeys", "{\"keys\":\"Ctrl+A+B\"}")]
    [InlineData("system.sendKeys", "{\"keys\":\"A\\u200BB\"}")]
    [InlineData("system.sendText", "{\"text\":\"a\\u202Eb\"}")]
    [InlineData("system.sendText", "{\"text\":\"a\\u2028b\"}")]
    [InlineData("system.launch", "{\"target\":\"%SystemRoot%\\\\notepad.exe\"}")]
    [InlineData("system.launch", "{\"target\":\"\\\"C:\\\\x.exe\\\"\"}")]
    [InlineData("system.launch", "{\"target\":\"https://exa\\u200Bmple.com\"}")]
    public async Task A_call_the_handler_would_refuse_gets_no_confirmation_and_no_check_pass(string action, string argsJson)
    {
        var client = Desktop();
        var args = JsonSerializer.Deserialize<JsonElement>(argsJson);

        var minted = await Read(await Confirm(client, AppStandingFactory.SideLoadId, action, args));
        var check = await Read(await Check(client, AppStandingFactory.SideLoadId, action, args));

        Assert.Equal(HttpStatusCode.BadRequest, minted.Status);
        Assert.False(minted.Body.GetProperty("ok").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, check.Status);
    }

    [Fact]
    public async Task Confirm_words_an_action_outside_the_wingman_ceiling_the_way_dispatch_does()
    {
        var client = Desktop();
        _factory.Services.GetRequiredService<AppActionRegistry>().Register(
            AppStandingFactory.OutsideCeilingAction, (_, _, _) => Task.FromResult<JsonElement?>(null), confirm: true);

        var confirmed = await Read(await Confirm(client, AppStandingFactory.WideWingmanId, AppStandingFactory.OutsideCeilingAction, new { }));
        var dispatched = await Read(await Dispatch(client, AppStandingFactory.WideWingmanId, AppStandingFactory.OutsideCeilingAction, new { }));

        Assert.Equal(HttpStatusCode.Forbidden, confirmed.Status);
        Assert.Equal($"action '{AppStandingFactory.OutsideCeilingAction}' not in manifest allowlist", confirmed.Body.GetProperty("error").GetString());
        Assert.Equal(confirmed.Body.GetProperty("error").GetString(), dispatched.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Confirm_words_a_missing_manifest_entry_the_way_dispatch_does()
    {
        var client = Desktop();

        var missing = await Read(await Confirm(client, AppStandingFactory.MarketId, "system.launchShortcut", new { id = "x" }));

        Assert.Equal("action 'system.launchShortcut' not in manifest allowlist", missing.Body.GetProperty("error").GetString());
    }
}
