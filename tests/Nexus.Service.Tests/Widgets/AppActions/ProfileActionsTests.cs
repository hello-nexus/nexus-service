using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>Real ProfileManager over a temp directory: the switch is the one POST /profiles/{id}/switch runs.</summary>
public sealed class ProfileActionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-profile-actions-" + Guid.NewGuid().ToString("n"));
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly MultiplexHub _hub = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;
    private readonly ProfileSwitcher _switcher;
    private readonly AppDispatchFollowUp _followUp = new();
    private readonly string _first;
    private readonly string _second;

    public ProfileActionsTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _profiles = new ProfileManager(_store);
        _profiles.Initialize();
        _profiles.CreateProfile("Work");
        // Creating a profile can move the active one, so the two ids are read after both exist.
        var manifest = _profiles.GetManifest();
        _first = manifest.ActiveProfileId;
        _second = manifest.Profiles.First(p => p.Id != _first).Id;
        ProfileActions.RegisterAll(_registry);
        _switcher = new ProfileSwitcher(_profiles, _hub);
        _services = new ServiceCollection().AddSingleton(_profiles).AddSingleton(_hub).AddSingleton(_switcher).AddSingleton(_followUp).BuildServiceProvider();
    }

    public void Dispose()
    {
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task List_returns_every_profile_and_the_active_one()
    {
        var result = await Call(_registry, _services, "profiles.list");

        Assert.Equal(_first, result!.Value.GetProperty("activeId").GetString());
        var ids = result.Value.GetProperty("profiles").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray();
        Assert.Contains(_first, ids);
        Assert.Contains(_second, ids);
        Assert.All(result.Value.GetProperty("profiles").EnumerateArray(), p => Assert.False(string.IsNullOrEmpty(p.GetProperty("name").GetString())));
    }

    [Fact]
    public async Task Switch_replies_first_and_switches_only_when_the_follow_up_runs_announcing_prefs_lighting_and_cooling()
    {
        var topics = new System.Collections.Concurrent.ConcurrentBag<string>();
        _hub.OnBroadcastForTest += (topic, _) => topics.Add(topic);
        using var prefs = _hub.AddTestSubscription(PanelTopics.Prefs);
        using var lighting = _hub.AddTestSubscription(PanelTopics.Lighting);
        using var cooling = _hub.AddTestSubscription(PanelTopics.Cooling);

        var result = await Call(_registry, _services, "profiles.switch", $"{{\"id\":\"{_second}\",\"__appId\":\"app\"}}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(_second, result.Value.GetProperty("applied").GetString());
        // The reply exists and nothing has switched: the route runs the follow-up once the reply is written.
        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
        Assert.Empty(topics);

        await _followUp.RunAsync();
        await _switcher.Idle;

        Assert.Equal(_second, _profiles.GetManifest().ActiveProfileId);
        Assert.Contains(PanelTopics.Prefs, topics);
        Assert.Contains(PanelTopics.Lighting, topics);
        Assert.Contains(PanelTopics.Cooling, topics);
        Assert.Null(_switcher.LastErrorFor("app"));
    }

    [Theory]
    [InlineData("{\"id\":\"nope\"}", "unknown profile")]
    [InlineData("{}", "missing id")]
    [InlineData("{\"id\":4}", "missing id")]
    public async Task Switch_rejects_a_bad_id_and_queues_nothing(string args, string message)
    {
        var result = await Call(_registry, _services, "profiles.switch", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        await _followUp.RunAsync();
        await _switcher.Idle;
        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
    }

    [Fact]
    public async Task Overlapping_requests_run_one_at_a_time_and_the_last_wins()
    {
        var third = _profiles.CreateProfile("Third").Id;
        // CreateProfile can move the active profile; start from a known one.
        _profiles.SwitchProfile(_first);

        Task last = Task.CompletedTask;
        foreach (var id in new[] { _second, third, _first, _second, third })
        {
            last = _switcher.Request("app", id);
        }
        await last;
        await _switcher.Idle;

        Assert.Equal(third, _profiles.GetManifest().ActiveProfileId);
        Assert.Null(_switcher.LastErrorFor("app"));
    }

    [Fact]
    public async Task A_switch_that_fails_after_the_reply_is_announced_and_reported_to_the_app_that_asked()
    {
        var pings = 0;
        _hub.OnBroadcastForTest += (topic, _) => { if (topic == PanelTopics.Prefs) pings++; };
        using var sub = _hub.AddTestSubscription(PanelTopics.Prefs);

        await _switcher.Request("app", "deleted-meanwhile");

        Assert.Equal(1, pings);
        var mine = await Call(_registry, _services, "profiles.list", "{\"__appId\":\"app\"}");
        var other = await Call(_registry, _services, "profiles.list", "{\"__appId\":\"other\"}");
        Assert.Equal("unknown profile", mine!.Value.GetProperty("switchError").GetString());
        Assert.Equal(_first, mine.Value.GetProperty("activeId").GetString());
        Assert.False(other!.Value.TryGetProperty("switchError", out _));
    }

    [Fact]
    public async Task Any_later_change_of_the_active_profile_clears_the_error()
    {
        await _switcher.Request("app", "deleted-meanwhile");
        Assert.NotNull(_switcher.LastErrorFor("app"));

        // The UI route's switch goes through the manager directly.
        _profiles.SwitchProfile(_second);

        Assert.Null(_switcher.LastErrorFor("app"));
        var list = await Call(_registry, _services, "profiles.list", "{\"__appId\":\"app\"}");
        Assert.False(list!.Value.TryGetProperty("switchError", out _));
        Assert.Equal(_second, list.Value.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task A_successful_switch_to_the_profile_already_active_clears_that_apps_error()
    {
        await _switcher.Request("app", "deleted-meanwhile");
        Assert.NotNull(_switcher.LastErrorFor("app"));

        // No change of profile happens, so no change event does either.
        await _switcher.Request("app", _first);

        Assert.Null(_switcher.LastErrorFor("app"));
    }

    private sealed class OtherUserSource : IActiveSessionUserSource
    {
        public bool Supported => true;
        public SessionUser? Current { get; } = new("S-1-5-21-1-1002", "other", false);
        public event Action<SessionUser?>? Changed { add { } remove { } }
        public void Refresh() { }
    }

    private ProfileSwitchGuard GuardWithSecondAssignedToSomeoneElse()
    {
        _store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = _second, DisplayName = "std" }));
        return new ProfileSwitchGuard(_store, new OtherUserSource());
    }

    [Fact]
    public async Task Switch_to_a_profile_assigned_to_another_user_is_refused_in_the_reply_and_queues_nothing()
    {
        var guard = GuardWithSecondAssignedToSomeoneElse();
        var services = new ServiceCollection().AddSingleton(_profiles).AddSingleton(_hub)
            .AddSingleton(new ProfileSwitcher(_profiles, _hub, guard)).AddSingleton(_followUp).AddSingleton(guard).BuildServiceProvider();

        var result = await Call(_registry, services, "profiles.switch", $"{{\"id\":\"{_second}\",\"__appId\":\"app\"}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("that profile belongs to another user", result.Value.GetProperty("message").GetString());
        await _followUp.RunAsync();
        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
    }

    [Fact]
    public async Task A_switch_whose_profile_became_assigned_to_another_user_after_the_reply_fails_for_the_app_that_asked()
    {
        var switcher = new ProfileSwitcher(_profiles, _hub, GuardWithSecondAssignedToSomeoneElse());

        await switcher.Request("app", _second);

        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
        Assert.Equal("that profile belongs to another user", switcher.LastErrorFor("app"));
    }
}
