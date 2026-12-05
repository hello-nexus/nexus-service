using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Integrations.HomeAssistant;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>The real hub over a stub Home Assistant: the actions reach it exactly as the route does, and nothing here leaves the process.</summary>
public sealed class HomeAssistantActionsTests : IDisposable
{
    private sealed class Ha : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<(string Method, string Path, string Body)> Calls = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            var json = request.Method == HttpMethod.Get
                ? """{"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk","brightness":128,"supported_color_modes":["rgb"]}}"""
                : "[]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private readonly InMemoryConfigStore _store = new();
    private readonly MultiplexHub _mux = new();
    private readonly Ha _ha = new();
    private readonly HomeAssistantHub _hub;
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public HomeAssistantActionsTests()
    {
        _hub = new HomeAssistantHub(_store, new HomeAssistantClient(_ha), _mux, NullLogger<HomeAssistantHub>.Instance);
        HomeAssistantActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton(_hub).BuildServiceProvider();
    }

    public void Dispose() => _hub.Dispose();

    private void Configure() => _store.Update(s =>
    {
        s.HomeAssistant.Url = "http://ha.test:8123";
        s.HomeAssistant.Token = "token";
    });

    private static HaEntityDto Entity(string id, string domain, bool codeRequired = false) =>
        new() { Id = id, Name = id, Domain = domain, State = "off", Reachable = true, CodeRequired = codeRequired };

    private async Task<(bool Ok, string? Message)> Set(string args)
    {
        var result = await Call(_registry, _services, "homeAssistant.setEntity", args);
        return (result!.Value.GetProperty("ok").GetBoolean(), result.Value.TryGetProperty("message", out var m) ? m.GetString() : null);
    }

    [Fact]
    public async Task Entities_is_the_route_answer_with_the_connection_state()
    {
        Configure();
        _hub.SeedForTests(connected: true, new[] { Entity("light.desk", "light") });

        var result = await Call(_registry, _services, "homeAssistant.entities");

        Assert.True(result!.Value.GetProperty("configured").GetBoolean());
        Assert.True(result.Value.GetProperty("connected").GetBoolean());
        Assert.Equal("light.desk", Assert.Single(result.Value.GetProperty("entities").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Entities_when_not_set_up_says_so_instead_of_failing()
    {
        var result = await Call(_registry, _services, "homeAssistant.entities");

        Assert.False(result!.Value.GetProperty("configured").GetBoolean());
        Assert.Empty(result.Value.GetProperty("entities").EnumerateArray());
    }

    [Fact]
    public async Task SetEntity_when_not_set_up_is_a_clear_refusal_and_calls_nothing()
    {
        var (ok, message) = await Set("{\"id\":\"light.desk\",\"on\":true}");

        Assert.False(ok);
        Assert.Equal("Home Assistant is not set up in Nexus", message);
        Assert.Empty(_ha.Calls);
    }

    [Fact]
    public async Task SetEntity_while_disconnected_is_a_clear_refusal()
    {
        Configure();
        _hub.SeedForTests(connected: false, new[] { Entity("light.desk", "light") });

        var (ok, message) = await Set("{\"id\":\"light.desk\",\"on\":true}");

        Assert.False(ok);
        Assert.Equal("Home Assistant is not connected", message);
        Assert.Empty(_ha.Calls);
    }

    [Fact]
    public async Task SetEntity_turns_a_light_on_through_the_hub_and_returns_the_state_it_read_back()
    {
        Configure();
        _hub.SeedForTests(connected: true, new[] { Entity("light.desk", "light") });
        using var topic = _mux.AddTestSubscription(PanelTopics.HomeAssistant);

        var result = await Call(_registry, _services, "homeAssistant.setEntity", "{\"id\":\"light.desk\",\"on\":true,\"brightnessPct\":50.4,\"rgb\":[255,0,10]}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("light.desk", result.Value.GetProperty("entity").GetProperty("id").GetString());
        var post = Assert.Single(_ha.Calls, c => c.Method == "POST");
        Assert.Equal("/api/services/light/turn_on", post.Path);
        Assert.Contains("\"brightness_pct\":50", post.Body);
        Assert.Contains("\"rgb_color\":[255,0,10]", post.Body);
    }

    [Theory]
    [InlineData("{\"id\":\"nope.x\",\"on\":true}", "unknown entity")]
    [InlineData("{\"id\":\"scene.movie\",\"on\":true}", "that command does not apply to a scene")]
    [InlineData("{\"id\":\"cover.blind\",\"on\":true}", "that command does not apply to a cover")]
    [InlineData("{\"id\":\"lock.front\",\"action\":\"unlock\"}", "this lock needs a code, which Nexus cannot supply")]
    public async Task SetEntity_names_why_a_command_cannot_run(string args, string message)
    {
        Configure();
        _hub.SeedForTests(connected: true, new[]
        {
            Entity("light.desk", "light"), Entity("scene.movie", "scene"), Entity("cover.blind", "cover"), Entity("lock.front", "lock", codeRequired: true),
        });

        var (ok, text) = await Set(args);

        Assert.False(ok);
        Assert.Equal(message, text);
        Assert.Empty(_ha.Calls);
    }

    [Theory]
    [InlineData("{}", "missing id")]
    [InlineData("{\"id\":\"light.desk\",\"on\":\"yes\"}", "on must be true or false")]
    [InlineData("{\"id\":\"light.desk\",\"brightnessPct\":101}", "brightnessPct must be a number from 0 to 100")]
    [InlineData("{\"id\":\"light.desk\",\"brightnessPct\":-1}", "brightnessPct must be a number from 0 to 100")]
    [InlineData("{\"id\":\"light.desk\",\"brightnessPct\":\"5\"}", "brightnessPct must be a number from 0 to 100")]
    [InlineData("{\"id\":\"light.desk\",\"brightnessPct\":1e999}", "brightnessPct must be a number from 0 to 100")]
    [InlineData("{\"id\":\"light.desk\",\"colorTempK\":999}", "colorTempK must be a number from 1000 to 10000")]
    [InlineData("{\"id\":\"light.desk\",\"colorTempK\":10001}", "colorTempK must be a number from 1000 to 10000")]
    [InlineData("{\"id\":\"light.desk\",\"rgb\":[1,2]}", "rgb must be three whole numbers from 0 to 255")]
    [InlineData("{\"id\":\"light.desk\",\"rgb\":[1,2,256]}", "rgb must be three whole numbers from 0 to 255")]
    [InlineData("{\"id\":\"light.desk\",\"rgb\":[1,2,0.5]}", "rgb must be three whole numbers from 0 to 255")]
    [InlineData("{\"id\":\"light.desk\",\"rgb\":\"red\"}", "rgb must be three whole numbers from 0 to 255")]
    [InlineData("{\"id\":\"light.desk\",\"action\":\"explode\"}", "action must be one of run, open, close, stop, lock, unlock")]
    public async Task SetEntity_rejects_wrong_types_and_out_of_range_values_before_touching_home_assistant(string args, string message)
    {
        Configure();
        _hub.SeedForTests(connected: true, new[] { Entity("light.desk", "light") });

        var (ok, text) = await Set(args);

        Assert.False(ok);
        Assert.Equal(message, text);
        Assert.Empty(_ha.Calls);
    }
}
