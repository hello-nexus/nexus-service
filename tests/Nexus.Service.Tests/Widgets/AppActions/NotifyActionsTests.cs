using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Diagnostics;
using Nexus.Service.Persistence;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>notify.show raises the notice the diagnostics alerts raise, which the platform shells turn into a toast through the notification gate.</summary>
public sealed class NotifyActionsTests : IDisposable
{
    // Unique per test: the notice limiter is process-wide and keyed by app id.
    private readonly string _appId = "com.test.notifier." + Guid.NewGuid().ToString("N")[..8];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-notify-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly InMemoryConfigStore _store = new();
    private readonly List<DiagnosticsAlertNotice> _shown = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public NotifyActionsTests()
    {
        var dir = Path.Combine(_root, _appId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            $$"""{"schema":"nexus.app/1","id":"{{_appId}}","name":"Notifier","version":"1.0.0","runtime":"sdk","surfaces":["dashboard"],"sizes":["2x2"]}""");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");

        NotifyActions.RegisterAll(_registry);
        var alerts = new DiagnosticsAlertService(null!, _store);
        alerts.AlertNeedsAttention += _shown.Add;
        _services = new ServiceCollection()
            .AddSingleton(alerts)
            .AddSingleton(new AppRegistry(() => new List<AppInstallPaths.Root> { new(_root, AppInstallPaths.Source.User) }))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private Task<System.Text.Json.JsonElement?> Show(string args) =>
        Call(_registry, _services, "notify.show", $"{{\"__appId\":\"{_appId}\",{args}}}");

    [Fact]
    public async Task A_notice_carries_the_apps_name_so_it_cannot_pass_as_nexus()
    {
        var result = await Show("\"title\":\"Done\",\"body\":\"Render finished\"");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        var notice = Assert.Single(_shown);
        Assert.Equal("App Notifier: Done", notice.Title);
        Assert.Equal("Render finished", notice.Text);
        Assert.False(notice.Urgent);
        Assert.Null(DiagnosticsAlertService.AlertPath(notice.Kind));
    }

    [Fact]
    public async Task Wingmans_notice_reads_Wingman_not_App_wingman_and_keeps_the_rate_limit()
    {
        var first = await Call(_registry, _services, "notify.show", "{\"__appId\":\"wingman\",\"title\":\"Done\"}");
        Assert.True(first!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("Wingman: Done", Assert.Single(_shown).Title);

        await Call(_registry, _services, "notify.show", "{\"__appId\":\"wingman\",\"title\":\"Two\"}");
        await Call(_registry, _services, "notify.show", "{\"__appId\":\"wingman\",\"title\":\"Three\"}");
        var fourth = await Call(_registry, _services, "notify.show", "{\"__appId\":\"wingman\",\"title\":\"Four\"}");

        Assert.False(fourth!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(3, _shown.Count);
    }

    [Theory]
    [InlineData("\"title\":\"Do\\u202Ene\"")]
    [InlineData("\"title\":\"Done\",\"body\":\"a\\u200Bb\"")]
    public async Task Invisible_format_characters_in_the_title_or_body_are_refused(string args)
    {
        var result = await Show(args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task A_hostile_app_name_is_cleaned_and_capped_and_the_toast_still_starts_with_the_fixed_word()
    {
        var id = "com.test.named." + Guid.NewGuid().ToString("N")[..8];
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(dir);
        var name = "Nexus\\u202E  Sys\\u200Btem " + new string('x', 200);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            $$"""{"schema":"nexus.app/1","id":"{{id}}","name":"{{name}}","version":"1.0.0","runtime":"sdk","surfaces":["dashboard"],"sizes":["2x2"]}""");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");

        await Call(_registry, _services, "notify.show", $"{{\"__appId\":\"{id}\",\"title\":\"Done\"}}");

        var title = Assert.Single(_shown).Title;
        Assert.StartsWith("App Nexus System ", title);
        Assert.DoesNotContain('\u202E', title);
        Assert.DoesNotContain('\u200B', title);
        Assert.True(title.Length <= "App ".Length + NotifyActions.MaxNameLength + "...: Done".Length);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void A_name_is_cut_on_code_points_so_a_surrogate_pair_is_never_split(int maxLength)
    {
        var cut = AppActionHelpers.DisplayName("ab" + string.Concat(Enumerable.Repeat("\U0001F600", 6)), maxLength);

        Assert.EndsWith("...", cut);
        var body = cut[..^3];
        Assert.True(body.Length <= maxLength);
        Assert.All(body.EnumerateRunes(), r => Assert.NotEqual(System.Text.Rune.ReplacementChar, r));
    }

    [Fact]
    public async Task It_is_not_silenced_by_the_diagnostics_notifications_switch_and_is_never_urgent_so_a_focus_mode_holds_it()
    {
        _store.Update(s => s.Diagnostics.Notifications.Enabled = false);

        await Show("\"title\":\"Hello\"");

        Assert.False(Assert.Single(_shown).Urgent);
    }

    [Fact]
    public void It_is_desktop_only()
    {
        Assert.Equal(AppActionTier.DesktopOnly, _registry.TierOf("notify.show"));
        Assert.False(_registry.RequiresConfirmation("notify.show"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"title\":\"\"")]
    [InlineData("\"title\":\"  \"")]
    [InlineData("\"title\":3")]
    [InlineData("\"title\":\"two\\nlines\"")]
    [InlineData("\"title\":\"ok\",\"body\":7")]
    [InlineData("\"title\":\"ok\",\"body\":\"bell\\u0007\"")]
    [InlineData("\"title\":\"Nexus\\u200B update\"")]
    [InlineData("\"title\":\"abc\\u202Edef\"")]
    [InlineData("\"title\":\"ok\",\"body\":\"a\\u2028b\"")]
    public async Task A_bad_title_or_body_shows_nothing(string args)
    {
        var result = await Call(_registry, _services, "notify.show", $"{{\"__appId\":\"{_appId}\"{(args.Length > 0 ? "," + args : "")}}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task Overlong_text_is_refused()
    {
        var longTitle = await Show($"\"title\":\"{new string('t', NotifyActions.MaxTitleLength + 1)}\"");
        var longBody = await Show($"\"title\":\"ok\",\"body\":\"{new string('b', NotifyActions.MaxBodyLength + 1)}\"");

        Assert.False(longTitle!.Value.GetProperty("ok").GetBoolean());
        Assert.False(longBody!.Value.GetProperty("ok").GetBoolean());
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task A_body_may_be_left_out_and_may_have_line_breaks()
    {
        Assert.True((await Show("\"title\":\"A\""))!.Value.GetProperty("ok").GetBoolean());
        Assert.True((await Show("\"title\":\"B\",\"body\":\"one\\ntwo\""))!.Value.GetProperty("ok").GetBoolean());

        Assert.Equal(new[] { "", "one\ntwo" }, _shown.Select(n => n.Text));
    }

    [Fact]
    public async Task An_app_gets_a_few_notices_a_minute_and_the_rest_are_refused()
    {
        var results = new List<bool>();
        for (var i = 0; i < 4; i++)
        {
            var r = await Call(_registry, _services, "notify.show", $"{{\"__appId\":\"{_appId}\",\"title\":\"x\"}}");
            results.Add(r!.Value.GetProperty("ok").GetBoolean());
        }

        Assert.Equal(new[] { true, true, true, false }, results);
        Assert.Equal(3, _shown.Count);
    }
}
