using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models;
using Nexus.Service.Models.Obs;
using Nexus.Service.Obs;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public sealed class ObsActionsTests
{
    private sealed class Obs : IObsProvider
    {
        public ObsStatusResponse Status = new()
        {
            Connected = true,
            Host = "192.168.1.9",
            Port = 4455,
            ActiveScene = "Game",
            Scenes = { new ObsScene { Name = "Game" }, new ObsScene { Name = "Chat" } },
        };
        public readonly List<string> Calls = new();

        public ObsConfigResponse GetConfig() => new();
        public void SetConfig(ObsConfigBody body) { }
        public Task<ObsStatusResponse> GetStatusAsync(CancellationToken ct) { Calls.Add("status"); return Task.FromResult(Status); }
        public Task<ObsStatusResponse> ToggleRecordingAsync(CancellationToken ct)
        {
            Calls.Add("record");
            if (Status.Connected) Status.Recording = !Status.Recording;
            return Task.FromResult(Status);
        }
        public Task<ObsStatusResponse> ToggleStreamingAsync(CancellationToken ct)
        {
            Calls.Add("stream");
            if (Status.Connected) Status.Streaming = !Status.Streaming;
            return Task.FromResult(Status);
        }
        public Task<ObsStatusResponse> SetSceneAsync(string sceneName, CancellationToken ct)
        {
            Calls.Add("scene:" + sceneName);
            Status.ActiveScene = sceneName;
            return Task.FromResult(Status);
        }
        public ApiResponse Launch() => ApiResponse.Ok();
    }

    private readonly Obs _obs = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public ObsActionsTests()
    {
        ObsActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton<IObsProvider>(_obs).BuildServiceProvider();
    }

    [Fact]
    public async Task Status_lists_scene_names_and_leaves_host_and_port_out()
    {
        var result = await Call(_registry, _services, "obs.status");

        Assert.True(result!.Value.GetProperty("connected").GetBoolean());
        Assert.Equal("Game", result.Value.GetProperty("activeScene").GetString());
        Assert.Equal(new[] { "Game", "Chat" }, result.Value.GetProperty("scenes").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain("192.168.1.9", result.Value.GetRawText());
        Assert.False(result.Value.TryGetProperty("reason", out _));
    }

    [Theory]
    [InlineData("offline", "OBS is not running, or its WebSocket server is turned off")]
    [InlineData("auth", "OBS needs its WebSocket password, set in Nexus's OBS settings")]
    [InlineData("error", "boom")]
    public async Task When_obs_is_not_reachable_every_action_answers_connected_false_with_a_reason(string reason, string message)
    {
        _obs.Status = new ObsStatusResponse { Connected = false, Reason = reason, Msg = "boom", Error = true };

        var status = await Call(_registry, _services, "obs.status");
        var record = await Call(_registry, _services, "obs.toggleRecording");
        var stream = await Call(_registry, _services, "obs.toggleStreaming");
        var scene = await Call(_registry, _services, "obs.setScene", "{\"name\":\"Game\"}");

        Assert.False(status!.Value.GetProperty("connected").GetBoolean());
        Assert.Equal(reason, status.Value.GetProperty("reason").GetString());
        foreach (var write in new[] { record, stream, scene })
        {
            Assert.False(write!.Value.GetProperty("ok").GetBoolean());
            Assert.Equal(message, write.Value.GetProperty("message").GetString());
            Assert.False(write.Value.GetProperty("status").GetProperty("connected").GetBoolean());
        }
        Assert.DoesNotContain(_obs.Calls, c => c.StartsWith("scene:"));
    }

    [Fact]
    public async Task Toggles_report_the_state_that_resulted()
    {
        var start = await Call(_registry, _services, "obs.toggleRecording");
        var live = await Call(_registry, _services, "obs.toggleStreaming");
        var stop = await Call(_registry, _services, "obs.toggleRecording");

        Assert.True(start!.Value.GetProperty("ok").GetBoolean());
        Assert.True(start.Value.GetProperty("status").GetProperty("recording").GetBoolean());
        Assert.True(live!.Value.GetProperty("status").GetProperty("streaming").GetBoolean());
        Assert.False(stop!.Value.GetProperty("status").GetProperty("recording").GetBoolean());
    }

    [Fact]
    public async Task SetScene_switches_to_a_scene_that_exists()
    {
        var result = await Call(_registry, _services, "obs.setScene", "{\"name\":\" Chat \"}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("Chat", result.Value.GetProperty("status").GetProperty("activeScene").GetString());
        Assert.Contains("scene:Chat", _obs.Calls);
    }

    [Theory]
    [InlineData("{}", "missing name")]
    [InlineData("{\"name\":\"  \"}", "missing name")]
    [InlineData("{\"name\":4}", "missing name")]
    [InlineData("{\"name\":\"Nope\"}", "unknown scene")]
    public async Task SetScene_refuses_a_bad_or_unknown_scene_without_asking_obs_to_switch(string args, string message)
    {
        var result = await Call(_registry, _services, "obs.setScene", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        Assert.DoesNotContain(_obs.Calls, c => c.StartsWith("scene:"));
    }

    [Fact]
    public async Task SetScene_refuses_an_overlong_name()
    {
        var result = await Call(_registry, _services, "obs.setScene", $"{{\"name\":\"{new string('x', 257)}\"}}");

        Assert.Equal("name must be at most 256 characters", result!.Value.GetProperty("message").GetString());
        Assert.Empty(_obs.Calls);
    }
}
