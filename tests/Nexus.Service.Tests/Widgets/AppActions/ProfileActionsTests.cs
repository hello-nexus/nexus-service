using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>Real ProfileManager over a temp directory: the switch is the one POST /profiles/{id}/switch runs.</summary>
[Collection("ProfileActionsStatics")]
public sealed class ProfileActionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-profile-actions-" + Guid.NewGuid().ToString("n"));
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly MultiplexHub _hub = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;
    private readonly TimeSpan _delay = ProfileActions.SwitchDelay;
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
        ProfileActions.SwitchDelay = TimeSpan.Zero;
        ProfileActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton(_profiles).AddSingleton(_hub).BuildServiceProvider();
    }

    public void Dispose()
    {
        ProfileActions.SwitchDelay = _delay;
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
    public async Task Switch_acknowledges_first_and_switches_afterwards_announcing_prefs_lighting_and_cooling()
    {
        var topics = new System.Collections.Concurrent.ConcurrentBag<string>();
        _hub.OnBroadcastForTest += (topic, _) => topics.Add(topic);
        using var prefs = _hub.AddTestSubscription(PanelTopics.Prefs);
        using var lighting = _hub.AddTestSubscription(PanelTopics.Lighting);
        using var cooling = _hub.AddTestSubscription(PanelTopics.Cooling);
        // A long delay shows the reply does not wait for the switch.
        ProfileActions.SwitchDelay = TimeSpan.FromMilliseconds(400);

        var result = await Call(_registry, _services, "profiles.switch", $"{{\"id\":\"{_second}\"}}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(_second, result.Value.GetProperty("applied").GetString());
        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
        await ProfileActions.PendingSwitch;
        Assert.Equal(_second, _profiles.GetManifest().ActiveProfileId);
        Assert.Contains(PanelTopics.Prefs, topics);
        Assert.Contains(PanelTopics.Lighting, topics);
        Assert.Contains(PanelTopics.Cooling, topics);
    }

    [Theory]
    [InlineData("{\"id\":\"nope\"}", "unknown profile")]
    [InlineData("{}", "missing id")]
    [InlineData("{\"id\":4}", "missing id")]
    public async Task Switch_rejects_a_bad_id_and_schedules_nothing(string args, string message)
    {
        ProfileActions.PendingSwitch = Task.CompletedTask;

        var result = await Call(_registry, _services, "profiles.switch", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        Assert.True(ProfileActions.PendingSwitch.IsCompleted);
        await ProfileActions.PendingSwitch;
        Assert.Equal(_first, _profiles.GetManifest().ActiveProfileId);
    }
}
