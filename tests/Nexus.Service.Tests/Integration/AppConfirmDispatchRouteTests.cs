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
using Nexus.Service.Models.Peripherals.Keeb;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// The confirmation gate through the real request pipeline, with the power, input and clipboard providers swapped for
/// fakes so no call here locks, sleeps, shuts down or types on the machine running the tests.
/// </summary>
public sealed class CountingPower : ISystemPowerProvider
{
    public string? Called;
    public int Calls;
    public bool Lock() => Note("lock");
    public bool Sleep() => Note("sleep");
    public bool Shutdown() => Note("shutdown");
    public bool Restart() => Note("restart");
    public bool Logout() => Note("logout");
    public void Reset() { Called = null; Calls = 0; }
    private bool Note(string name) { Called = name; Calls++; return true; }
}

public sealed class RecordingInputter : IInputterProvider
{
    public InputterBody? Last;
    public void Send(InputterBody body) => Last = body;
}

public sealed class RecordingClipboard : IClipboardProvider
{
    public string? Last;
    public bool SetText(string text) { Last = text; return true; }
}

public sealed class AppConfirmFactory : NexusAppFactory
{
    public const string AppId = "com.test.confirm";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-confirm-" + Guid.NewGuid().ToString("N"));

    public CountingPower Power { get; } = new();
    public RecordingInputter Inputter { get; } = new();
    public RecordingClipboard Clipboard { get; } = new();
    public int PowerCalls => Power.Calls;

    public AppConfirmFactory()
    {
        var dir = Path.Combine(_root, AppId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            $$$"""{"schema":"nexus.app/1","id":"{{{AppId}}}","name":"Confirmer","version":"1.0.0","runtime":"sdk","surfaces":["dashboard"],"sizes":["2x2"],"capabilities":{"dispatch":["system.power","system.sendKeys","system.sendText","system.launch","system.shortcuts","audio.volume"]}}""");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppRegistry>();
            services.AddSingleton(new AppRegistry(() => new List<AppInstallPaths.Root> { new(_root, AppInstallPaths.Source.User) }));
            services.RemoveAll<ISystemPowerProvider>();
            services.AddSingleton<ISystemPowerProvider>(Power);
            services.RemoveAll<IInputterProvider>();
            services.AddSingleton<IInputterProvider>(Inputter);
            services.RemoveAll<IClipboardProvider>();
            services.AddSingleton<IClipboardProvider>(Clipboard);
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

public sealed class AppConfirmDispatchRouteTests : IClassFixture<AppConfirmFactory>
{
    private const string AppId = AppConfirmFactory.AppId;
    private readonly AppConfirmFactory _factory;

    public AppConfirmDispatchRouteTests(AppConfirmFactory factory)
    {
        _factory = factory;
        _factory.Power.Reset();
    }

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Read(HttpResponseMessage res) =>
        (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>());

    private static Task<HttpResponseMessage> Confirm(HttpClient client, string action, object args, string appId = AppId) =>
        client.PostAsJsonAsync("/apps-api/confirm", new { appId, action, args });

    private static Task<HttpResponseMessage> Dispatch(HttpClient client, string action, object args, string? token = null, string? renderCapture = null) =>
        client.PostAsJsonAsync("/apps-api/dispatch", new { appId = AppId, action, args, confirmToken = token, renderCapture });

    private static async Task<string> Mint(HttpClient client, string action, object args)
    {
        var (status, body) = await Read(await Confirm(client, action, args));
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Dispatch_without_a_token_is_refused_and_runs_nothing()
    {
        var (status, body) = await Read(await Dispatch(Desktop(), "system.power", new { action = "shutdown" }));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("this action needs the user's confirmation", body.GetProperty("error").GetString());
        Assert.Equal(0, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_confirmed_call_runs_once()
    {
        var client = Desktop();
        var token = await Mint(client, "system.power", new { action = "lock" });

        var (status, body) = await Read(await Dispatch(client, "system.power", new { action = "lock" }, token));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.Equal("lock", _factory.Power.Called);
        Assert.Equal(1, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_token_cannot_be_replayed()
    {
        var client = Desktop();
        var token = await Mint(client, "system.power", new { action = "lock" });
        await Dispatch(client, "system.power", new { action = "lock" }, token);

        var (status, _) = await Read(await Dispatch(client, "system.power", new { action = "lock" }, token));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(1, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_token_for_different_arguments_is_refused_and_the_dangerous_call_does_not_run()
    {
        var client = Desktop();
        var token = await Mint(client, "system.power", new { action = "lock" });

        var (status, _) = await Read(await Dispatch(client, "system.power", new { action = "shutdown" }, token));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(0, _factory.PowerCalls);
        // The guess spent it.
        Assert.Equal(HttpStatusCode.Forbidden, (await Dispatch(client, "system.power", new { action = "lock" }, token)).StatusCode);
        Assert.Equal(0, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_token_for_a_different_action_is_refused()
    {
        var client = Desktop();
        var token = await Mint(client, "system.power", new { action = "lock" });

        var (status, _) = await Read(await Dispatch(client, "system.sendText", new { text = "x" }, token));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Null(_factory.Inputter.Last);
        Assert.Null(_factory.Clipboard.Last);
    }

    [Fact]
    public async Task A_garbage_token_is_refused()
    {
        var (status, _) = await Read(await Dispatch(Desktop(), "system.power", new { action = "lock" }, "not-a-token"));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(0, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_confirmation_is_not_issued_for_a_call_dispatch_would_refuse()
    {
        var client = Desktop();

        var notAllowlisted = await Read(await Confirm(client, "system.launchShortcut", new { id = "x" }));
        var needsNone = await Read(await Confirm(client, "audio.volume", new { }));
        var unknownApp = await Read(await Confirm(client, "system.power", new { action = "lock" }, "com.test.missing"));
        var unknownAction = await Read(await Confirm(client, "system.nope", new { }));

        Assert.Equal(HttpStatusCode.Forbidden, notAllowlisted.Status);
        Assert.Equal(HttpStatusCode.BadRequest, needsNone.Status);
        Assert.Equal(HttpStatusCode.NotFound, unknownApp.Status);
        Assert.Equal(HttpStatusCode.NotFound, unknownAction.Status);
    }

    [Fact]
    public async Task An_action_that_needs_no_confirmation_ignores_the_token_field()
    {
        var (status, body) = await Read(await Dispatch(Desktop(), "system.shortcuts", new { }));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("system.power", "{\"action\":\"shutdown\"}")]
    [InlineData("system.sendKeys", "{\"keys\":\"Ctrl+C\"}")]
    [InlineData("system.sendText", "{\"text\":\"x\"}")]
    [InlineData("system.launch", "{\"target\":\"https://example.com\"}")]
    public async Task A_render_capture_never_runs_these_even_with_a_valid_token_for_the_call(string action, string argsJson)
    {
        var client = Desktop();
        var args = JsonSerializer.Deserialize<JsonElement>(argsJson);
        var token = await Mint(client, action, args);

        var (status, body) = await Read(await Dispatch(client, action, args, token, renderCapture: "capture-xyz"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("result").GetProperty("preview").GetBoolean());
        Assert.Equal(0, _factory.PowerCalls);
        Assert.Null(_factory.Inputter.Last);
        Assert.Null(_factory.Clipboard.Last);
    }

    [Fact]
    public async Task A_render_capture_does_not_spend_the_confirmation()
    {
        var client = Desktop();
        var token = await Mint(client, "system.power", new { action = "lock" });

        await Dispatch(client, "system.power", new { action = "lock" }, token, renderCapture: "capture-xyz");
        Assert.Equal(0, _factory.PowerCalls);
        var (status, _) = await Read(await Dispatch(client, "system.power", new { action = "lock" }, token));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, _factory.PowerCalls);
    }

    [Fact]
    public async Task A_render_capture_reads_sample_shortcuts_never_the_users_programs()
    {
        var (status, body) = await Read(await Dispatch(Desktop(), "system.shortcuts", new { }, renderCapture: "capture-xyz"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Sample Editor", body.GetRawText());
    }

    [Fact]
    public async Task A_render_capture_shows_a_notification_as_a_preview_and_raises_none()
    {
        var (status, body) = await Read(await Dispatch(Desktop(), "notify.show", new { title = "x" }, renderCapture: "capture-xyz"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("result").GetProperty("preview").GetBoolean());
    }

    [Fact]
    public void No_confirmation_action_is_on_the_renders_live_list()
    {
        var actions = _factory.Services.GetRequiredService<AppActionRegistry>();
        var live = WingmanWidgetLimits.Current.Render.LiveActions;

        Assert.DoesNotContain(live, a => actions.RequiresConfirmation(a));
        Assert.DoesNotContain(WingmanWidgetLimits.Current.Render.StandIns.Keys, a => actions.RequiresConfirmation(a));
    }

    [Fact]
    public async Task A_phone_session_can_neither_get_a_confirmation_nor_run_a_desktop_only_confirmed_action()
    {
        var phone = TestPhoneSession.CreateClient(_factory);

        var minted = await Confirm(phone, "system.sendKeys", new { keys = "Ctrl+C" });
        var dispatched = await Read(await Dispatch(phone, "system.sendKeys", new { keys = "Ctrl+C" }, "anything"));

        // The dialog lives in the desktop window, so the confirm door is the desktop token's alone.
        Assert.False(minted.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, dispatched.Status);
        Assert.Contains("requires the desktop app", dispatched.Body.GetProperty("error").GetString());
        Assert.Null(_factory.Inputter.Last);
    }

    [Fact]
    public async Task A_phone_session_cannot_mint_for_a_phone_tier_power_action_either()
    {
        var phone = TestPhoneSession.CreateClient(_factory);

        var minted = await Confirm(phone, "system.power", new { action = "shutdown" });

        Assert.False(minted.IsSuccessStatusCode);
        Assert.Equal(0, _factory.PowerCalls);
    }

    [Fact]
    public async Task Without_credentials_neither_door_opens()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirm(anonymous, "system.power", new { action = "lock" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Dispatch(anonymous, "system.power", new { action = "lock" }, "x")).StatusCode);
        Assert.Equal(0, _factory.PowerCalls);
    }
}
