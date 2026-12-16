using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Actions;
using Nexus.Service.Activity;
using Nexus.Service.Deck;
using Nexus.Service.Models.Activity;
using Nexus.Service.Tests.StreamDeck;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>
/// The power, launch, key and text actions against fake providers: nothing here locks, sleeps, launches or types on the
/// machine running the tests. The success path of launching a path or URI is not driven, since it hands the target to the
/// machine's real shell; only its refusals are.
/// </summary>
public sealed class SystemControlActionsTests
{
    private sealed class ListedShortcuts : IShortcutsProvider
    {
        public string? Launched;
        public bool Known = true;
        public IReadOnlyList<Shortcut> GetAll() => new[] { new Shortcut { Id = "app-1", Name = "Editor", Path = "/secret/path/editor", ProcessName = "editor" } };
        public Shortcut? GetById(string targetId) => null;
        public byte[] GetIcon(string targetId) => Array.Empty<byte>();
        public bool Launch(string targetId) { Launched = targetId; return Known; }
        public string ResolveProcessName(string targetId) => "";
    }

    private readonly AppActionRegistry _registry = new();
    private readonly FakeSystemPowerProvider _power = new();
    private readonly FakeInputterProvider _inputter = new();
    private readonly FakeClipboardProvider _clipboard = new();
    private readonly ListedShortcuts _shortcuts = new();
    private readonly IServiceProvider _services;

    public SystemControlActionsTests()
    {
        SystemControlActions.RegisterAll(_registry);
        var system = new SystemActions(_inputter, _clipboard, _power, new FakeAudioDeviceProvider(), new FakeVolumeProvider(), _shortcuts, new ServiceCollection().BuildServiceProvider(), new FakeShellLauncher());
        _services = new ServiceCollection().AddSingleton(system).AddSingleton<IShortcutsProvider>(_shortcuts).BuildServiceProvider();
    }

    [Fact]
    public void The_actions_that_act_on_the_machine_all_need_a_confirmation_and_the_read_does_not()
    {
        foreach (var action in new[] { "system.power", "system.launchShortcut", "system.launch", "system.sendKeys", "system.sendText" })
        {
            Assert.True(_registry.RequiresConfirmation(action), action);
        }
        Assert.False(_registry.RequiresConfirmation("system.shortcuts"));
    }

    [Fact]
    public void Tiers_follow_the_routes_the_actions_reuse()
    {
        Assert.Equal(AppActionTier.Phone, _registry.TierOf("system.power"));
        Assert.Equal(AppActionTier.Phone, _registry.TierOf("system.shortcuts"));
        Assert.Equal(AppActionTier.Phone, _registry.TierOf("system.launchShortcut"));
        Assert.Equal(AppActionTier.DesktopOnly, _registry.TierOf("system.launch"));
        Assert.Equal(AppActionTier.DesktopOnly, _registry.TierOf("system.sendKeys"));
        Assert.Equal(AppActionTier.DesktopOnly, _registry.TierOf("system.sendText"));
    }

    [Fact]
    public void Every_listed_action_is_registered()
    {
        Assert.All(SystemControlActions.AllActions, a => Assert.True(_registry.TryGet(a, out _), a));
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("shutdown")]
    [InlineData("restart")]
    [InlineData("logout")]
    public async Task Power_runs_the_named_power_action_once(string action)
    {
        var result = await Call(_registry, _services, "system.power", $"{{\"action\":\"{action}\"}}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(action, result.Value.GetProperty("applied").GetString());
        Assert.Equal(action, _power.Called);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"action\":\"hibernate\"}")]
    [InlineData("{\"action\":\"LOCK\"}")]
    [InlineData("{\"action\":4}")]
    [InlineData("{\"action\":null}")]
    public async Task Power_rejects_anything_else_and_runs_nothing(string args)
    {
        var result = await Call(_registry, _services, "system.power", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("action must be lock, sleep, shutdown, restart or logout", result.Value.GetProperty("message").GetString());
        Assert.Null(_power.Called);
    }

    [Fact]
    public async Task Shortcuts_lists_ids_and_names_without_the_target_path()
    {
        var result = await Call(_registry, _services, "system.shortcuts");

        var list = result!.Value.GetProperty("shortcuts").EnumerateArray().ToArray();
        Assert.Single(list);
        Assert.Equal("app-1", list[0].GetProperty("id").GetString());
        Assert.Equal("Editor", list[0].GetProperty("name").GetString());
        Assert.DoesNotContain("secret", result.Value.GetRawText());
    }

    [Fact]
    public async Task LaunchShortcut_launches_the_shortcut_the_provider_knows()
    {
        var result = await Call(_registry, _services, "system.launchShortcut", "{\"id\":\"app-1\"}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("app-1", _shortcuts.Launched);
    }

    [Fact]
    public async Task LaunchShortcut_reports_a_shortcut_that_is_not_there()
    {
        _shortcuts.Known = false;

        var result = await Call(_registry, _services, "system.launchShortcut", "{\"id\":\"gone\"}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("shortcut not found", result.Value.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":\"\"}")]
    [InlineData("{\"id\":\"  \"}")]
    [InlineData("{\"id\":3}")]
    public async Task LaunchShortcut_rejects_a_missing_id(string args)
    {
        var result = await Call(_registry, _services, "system.launchShortcut", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_shortcuts.Launched);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"target\":\"\"}")]
    [InlineData("{\"target\":7}")]
    [InlineData("{\"target\":\"a\\nb\"}")]
    public async Task Launch_rejects_a_missing_or_malformed_target(string args)
    {
        var result = await Call(_registry, _services, "system.launch", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("target must be a local path or an http, https or steam game URI", result.Value.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("calc")]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///etc/passwd")]
    [InlineData("steam://rungameid/12/extra")]
    [InlineData("javascript:alert(1)")]
    public async Task Launch_refuses_what_the_deck_launch_key_refuses_and_starts_nothing(string target)
    {
        var result = await Call(_registry, _services, "system.launch", $"{{\"target\":\"{target}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Launch_refuses_an_overlong_target()
    {
        var result = await Call(_registry, _services, "system.launch", $"{{\"target\":\"{new string('a', SystemControlActions.MaxTargetLength + 1)}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
    }

    [InteractiveSessionFact]
    public async Task SendKeys_sends_the_chord_the_deck_hotkey_would()
    {
        var result = await Call(_registry, _services, "system.sendKeys", "{\"keys\":\"Ctrl+Shift+K\"}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        var strokes = _inputter.Last!.Strokes;
        Assert.Equal(new[] { "keydown", "keyup" }, strokes.Select(s => s.Type));
        Assert.All(strokes, s => { Assert.Equal("KeyK", s.Key); Assert.True(s.Ctrl); Assert.True(s.Shift); Assert.False(s.Alt); Assert.False(s.Meta); });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"keys\":\"\"}")]
    [InlineData("{\"keys\":\"Ctrl+\"}")]
    [InlineData("{\"keys\":42}")]
    public async Task SendKeys_rejects_keys_that_name_no_key_and_sends_nothing(string args)
    {
        var result = await Call(_registry, _services, "system.sendKeys", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_inputter.Last);
    }

    [Fact]
    public async Task SendKeys_refuses_an_overlong_value()
    {
        var result = await Call(_registry, _services, "system.sendKeys", $"{{\"keys\":\"{new string('a', SystemControlActions.MaxKeysLength + 1)}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_inputter.Last);
    }

    [InteractiveSessionFact]
    public async Task SendText_pastes_the_text_through_the_clipboard_the_way_the_deck_text_key_does()
    {
        var result = await Call(_registry, _services, "system.sendText", "{\"text\":\"hello\"}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("hello", _clipboard.Last);
        Assert.NotNull(_inputter.Last);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"text\":\"\"}")]
    [InlineData("{\"text\":5}")]
    public async Task SendText_rejects_empty_text_and_types_nothing(string args)
    {
        var result = await Call(_registry, _services, "system.sendText", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_clipboard.Last);
        Assert.Null(_inputter.Last);
    }

    [Fact]
    public async Task SendText_refuses_overlong_text()
    {
        var result = await Call(_registry, _services, "system.sendText", $"{{\"text\":\"{new string('a', SystemControlActions.MaxTextLength + 1)}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_clipboard.Last);
    }

    [Theory]
    [InlineData("{\"keys\":\"Ctrl+A+B\"}")]
    [InlineData("{\"keys\":\"A+B\"}")]
    [InlineData("{\"keys\":\"Ctrl+Shift\"}")]
    [InlineData("{\"keys\":\"A\\u200B\"}")]
    [InlineData("{\"keys\":\"\\u202EA\"}")]
    public async Task SendKeys_refuses_a_combination_of_several_keys_and_invisible_characters(string args)
    {
        var result = await Call(_registry, _services, "system.sendKeys", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_inputter.Last);
    }

    [Fact]
    public void Every_token_read_as_a_modifier_parses_as_one_and_names_no_key()
    {
        foreach (var token in DeckActionExecutor.ModifierTokens)
        {
            Assert.Equal(0, DeckActionExecutor.KeyTokenCount(token));
            Assert.Null(DeckActionExecutor.ParseHotkey(token));
        }
        Assert.Equal(1, DeckActionExecutor.KeyTokenCount("Ctrl+Shift+K"));
        Assert.Equal(2, DeckActionExecutor.KeyTokenCount("K+L"));
    }

    [Theory]
    [InlineData("a\\u200Bb")]
    [InlineData("a\\u202Eb")]
    [InlineData("a\\u2028b")]
    [InlineData("a\\u2029b")]
    [InlineData("bell\\u0007")]
    public async Task SendText_refuses_invisible_formatting_and_control_characters(string text)
    {
        var result = await Call(_registry, _services, "system.sendText", $"{{\"text\":\"{text}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_clipboard.Last);
    }

    [Theory]
    [InlineData("%SystemRoot%\\\\notepad.exe")]
    [InlineData("\\\"C:\\\\x.exe\\\"")]
    [InlineData(" C:\\\\x.exe")]
    [InlineData("{905E63B6-C1BF-494E-B29C-65B732D3D21A}\\\\x.exe")]
    [InlineData("https://exa\\u200Bmple.com")]
    public async Task Launch_refuses_a_target_the_resolver_would_change_so_the_dialog_shows_what_runs(string target)
    {
        var result = await Call(_registry, _services, "system.launch", $"{{\"target\":\"{target}\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("system.sendKeys", "{\"keys\":\"Ctrl+K\"}", true)]
    [InlineData("system.sendKeys", "{\"keys\":\"Ctrl+K+L\"}", false)]
    [InlineData("system.sendText", "{\"text\":\"ok\\nok\"}", true)]
    [InlineData("system.launch", "{\"target\":\"https://example.com/a\"}", true)]
    [InlineData("system.launch", "{\"target\":\"%TEMP%\\\\a\"}", false)]
    [InlineData("system.power", "{\"action\":\"lock\"}", true)]
    [InlineData("system.power", "{\"action\":\"x\"}", false)]
    public void Precheck_gives_the_refusal_the_handler_would(string action, string args, bool accepted)
    {
        var parsed = new Dictionary<string, System.Text.Json.JsonElement>();
        foreach (var p in System.Text.Json.JsonDocument.Parse(args).RootElement.EnumerateObject()) parsed[p.Name] = p.Value.Clone();

        Assert.Equal(accepted, SystemControlActions.Precheck(action, parsed) is null);
    }

    [Theory]
    [InlineData("system.sendKeys", true)]
    [InlineData("system.sendText", true)]
    [InlineData("system.power", false)]
    [InlineData("system.launch", false)]
    [InlineData("system.launchShortcut", false)]
    public void Only_key_presses_and_typed_text_can_be_allowed_for_good(string action, bool eligible)
    {
        Assert.Equal(eligible, SystemControlActions.IsStandingEligible(action));
    }
}
