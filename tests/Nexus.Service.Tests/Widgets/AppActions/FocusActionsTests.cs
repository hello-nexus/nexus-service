using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.FocusModes;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>The focus actions run the same state and manual on/off the focus routes do, against a real FocusModeState.</summary>
public sealed class FocusActionsTests
{
    private readonly InMemoryConfigStore _store = new();
    private readonly MultiplexHub _hub = new();
    private readonly AppActionRegistry _registry = new();
    private readonly FocusModeState _state;
    private readonly IServiceProvider _services;

    public FocusActionsTests()
    {
        _state = new FocusModeState(_store, TimeSpan.Zero, _ => true);
        FocusActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton(_state).AddSingleton<IConfigStore>(_store).AddSingleton(_hub).BuildServiceProvider();
    }

    [Fact]
    public async Task State_lists_the_modes_without_the_games_and_reports_nothing_active()
    {
        _state.NoteGameStarted("steam:1", "Secret Game", 4242);

        var result = await Call(_registry, _services, "focus.state");

        var modes = result!.Value.GetProperty("modes").EnumerateArray().ToArray();
        Assert.Equal(_store.Load().Focus.Modes.Select(m => m.Id), modes.Select(m => m.GetProperty("id").GetString()));
        Assert.All(modes, m => Assert.True(m.TryGetProperty("trigger", out _)));
        Assert.False(result.Value.TryGetProperty("activeId", out _));
        Assert.DoesNotContain("Secret Game", result.Value.GetRawText());
    }

    [Fact]
    public async Task SetActive_turns_a_mode_on_then_off_and_announces_each_on_the_focus_topic()
    {
        var topics = new ConcurrentBag<string>();
        _hub.OnBroadcastForTest += (topic, _) => topics.Add(topic);
        using var focus = _hub.AddTestSubscription(PanelTopics.Focus);
        var id = _store.Load().Focus.Modes.First().Id;

        var on = await Call(_registry, _services, "focus.setActive", $"{{\"id\":\"{id}\"}}");

        Assert.True(on!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(id, on.Value.GetProperty("applied").GetString());
        Assert.Equal(id, _state.ActiveModeId);
        Assert.Equal(id, (await Call(_registry, _services, "focus.state"))!.Value.GetProperty("activeId").GetString());

        var off = await Call(_registry, _services, "focus.setActive", "{\"id\":null}");

        Assert.True(off!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("off", off.Value.GetProperty("applied").GetString());
        Assert.Null(_state.ActiveModeId);
        Assert.Equal(2, topics.Count(t => t == PanelTopics.Focus));
    }

    [Theory]
    [InlineData("{\"id\":\"nope\"}", "unknown mode")]
    [InlineData("{}", "id must be a mode id, or null to turn focus off")]
    [InlineData("{\"id\":\"\"}", "id must be a mode id, or null to turn focus off")]
    [InlineData("{\"id\":4}", "id must be a mode id, or null to turn focus off")]
    public async Task SetActive_rejects_a_bad_id_and_changes_nothing(string args, string message)
    {
        var result = await Call(_registry, _services, "focus.setActive", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        Assert.Null(_state.ActiveModeId);
    }
}
