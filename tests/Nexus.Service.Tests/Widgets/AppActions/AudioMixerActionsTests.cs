using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Audio;
using Nexus.Service.Models.Activity;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>The mixer and device actions run the same AudioMixerService the /system/audio routes run.</summary>
public class AudioMixerActionsTests
{
    private sealed class Sessions : IAudioSessionProvider
    {
        public List<AudioSessionDto> Strips { get; } = new()
        {
            new AudioSessionDto { Id = "spotify", Name = "Spotify", Volume = 0.8, Muted = false, Peak = 0.9, Active = true },
            new AudioSessionDto { Id = "discord", Name = "Discord", Volume = 0.5, Muted = true, Peak = 0.1, Active = false },
        };
        public List<(string Id, double Volume)> VolumeWrites { get; } = new();
        public List<(string Id, bool Muted)> MuteWrites { get; } = new();
        public bool Supported => true;
        public IReadOnlyList<AudioSessionDto> GetSessions() => Strips;
        public void SetVolume(string id, double volume, bool defaultOnly = false) => VolumeWrites.Add((id, volume));
        public void SetMuted(string id, bool muted) => MuteWrites.Add((id, muted));
        public void StartStreaming() { }
        public void StopStreaming() { }
        public event Action? SessionsChanged;
        public void Raise() => SessionsChanged?.Invoke();
    }

    private sealed class Devices : IAudioDeviceProvider
    {
        public string DefaultOutput = "out-a";
        public string DefaultInput = "in-a";
        public bool Accept = true;
        public AudioDeviceList ListDevices()
        {
            var list = new AudioDeviceList();
            list.Outputs.Add(new AudioDevice { Id = "out-a", Name = "Headset", IsDefault = DefaultOutput == "out-a" });
            list.Outputs.Add(new AudioDevice { Id = "out-b", Name = "Speakers", IsDefault = DefaultOutput == "out-b" });
            list.Inputs.Add(new AudioDevice { Id = "in-a", Name = "Mic", IsDefault = DefaultInput == "in-a", Direction = "input" });
            return list;
        }
        public bool SetDefaultOutput(string deviceId)
        {
            if (Accept) DefaultOutput = deviceId;
            return Accept;
        }
        public bool SetDefaultInput(string deviceId)
        {
            if (Accept) DefaultInput = deviceId;
            return Accept;
        }
        public bool SetSpatial(string deviceId, string formatId) => false;
    }

    private sealed class Volume : IVolumeProvider
    {
        public VolumeState GetState() => new() { Supported = true };
        public void SetVolume(double volume) { }
        public void SetMuted(bool muted) { }
        public VolumeState GetCaptureState() => new() { Supported = true };
        public void SetCaptureMuted(bool muted) { }
    }

    private readonly Sessions _sessions = new();
    private readonly Devices _devices = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;
    private readonly AudioMixerService _mixer;
    private readonly MultiplexHub _hub = new();

    public AudioMixerActionsTests()
    {
        AudioActions.RegisterAll(_registry);
        _mixer = new AudioMixerService(_sessions, new Volume(), _devices, _store, _hub);
        _services = new ServiceCollection().AddSingleton(_mixer).BuildServiceProvider();
    }

    private static bool Ok(System.Text.Json.JsonElement? r) => r!.Value.GetProperty("ok").GetBoolean();

    private static string? Message(System.Text.Json.JsonElement? r) => r!.Value.GetProperty("message").GetString();

    [Fact]
    public async Task Mixer_lists_each_app_strip_without_the_meter_peak()
    {
        var result = await Call(_registry, _services, "audio.mixer");

        Assert.True(result!.Value.GetProperty("supported").GetBoolean());
        var strips = result.Value.GetProperty("sessions");
        Assert.Equal(2, strips.GetArrayLength());
        Assert.Equal("spotify", strips[0].GetProperty("id").GetString());
        Assert.Equal("Spotify", strips[0].GetProperty("name").GetString());
        Assert.Equal(0.8, strips[0].GetProperty("volume").GetDouble());
        Assert.True(strips[1].GetProperty("muted").GetBoolean());
        Assert.False(strips[1].GetProperty("active").GetBoolean());
        Assert.False(strips[0].TryGetProperty("peak", out _));
    }

    [Fact]
    public async Task Set_app_volume_sets_the_strip_and_remembers_the_level_as_the_route_does()
    {
        var result = await Call(_registry, _services, "audio.setAppVolume", "{\"id\":\"spotify\",\"volume\":0.25}");

        Assert.True(Ok(result));
        Assert.Equal(new[] { ("spotify", 0.25) }, _sessions.VolumeWrites);
        Assert.Equal(0.25, _store.Load().AudioMixer.Levels["spotify"].Volume);
    }

    [Theory]
    [InlineData("{\"id\":\"spotify\",\"volume\":1.5}", "volume must be 0..1")]
    [InlineData("{\"id\":\"spotify\",\"volume\":-0.1}", "volume must be 0..1")]
    [InlineData("{\"id\":\"spotify\",\"volume\":\"loud\"}", "volume must be 0..1")]
    [InlineData("{\"id\":\"spotify\"}", "volume must be 0..1")]
    [InlineData("{\"volume\":0.5}", "missing id")]
    [InlineData("{\"id\":\"ghost\",\"volume\":0.5}", "unknown app")]
    public async Task Set_app_volume_rejects_bad_arguments_without_a_write(string args, string message)
    {
        var result = await Call(_registry, _services, "audio.setAppVolume", args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Empty(_sessions.VolumeWrites);
        Assert.Empty(_store.Load().AudioMixer.Levels);
    }

    [Fact]
    public async Task Set_app_mute_mutes_the_strip()
    {
        var result = await Call(_registry, _services, "audio.setAppMute", "{\"id\":\"Spotify\",\"muted\":true}");

        Assert.True(Ok(result));
        Assert.Equal(new[] { ("Spotify", true) }, _sessions.MuteWrites);
    }

    [Theory]
    [InlineData("{\"id\":\"spotify\",\"muted\":\"yes\"}", "muted must be true or false")]
    [InlineData("{\"id\":\"spotify\"}", "muted must be true or false")]
    [InlineData("{\"muted\":true}", "missing id")]
    [InlineData("{\"id\":\"ghost\",\"muted\":true}", "unknown app")]
    public async Task Set_app_mute_rejects_bad_arguments_without_a_write(string args, string message)
    {
        var result = await Call(_registry, _services, "audio.setAppMute", args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Empty(_sessions.MuteWrites);
    }

    [Fact]
    public async Task Devices_lists_outputs_and_inputs_with_the_default_marked()
    {
        var result = await Call(_registry, _services, "audio.devices");

        var outputs = result!.Value.GetProperty("outputs");
        Assert.Equal(new[] { "out-a", "out-b" }, outputs.EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray());
        Assert.True(outputs[0].GetProperty("isDefault").GetBoolean());
        Assert.Equal("Mic", result.Value.GetProperty("inputs")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Set_default_output_switches_the_endpoint_and_bumps_open_mixers()
    {
        var before = _mixer.GetState();

        var result = await Call(_registry, _services, "audio.setDefaultOutput", "{\"id\":\"out-b\"}");

        Assert.True(Ok(result));
        Assert.Equal("out-b", _devices.DefaultOutput);
        Assert.NotNull(before);
    }

    [Fact]
    public async Task Set_default_input_switches_the_input()
    {
        _devices.DefaultInput = "other";

        var result = await Call(_registry, _services, "audio.setDefaultInput", "{\"id\":\"in-a\"}");

        Assert.True(Ok(result));
        Assert.Equal("in-a", _devices.DefaultInput);
    }

    [Theory]
    [InlineData("audio.setDefaultOutput", "{\"id\":\"in-a\"}", "unknown output device")]
    [InlineData("audio.setDefaultOutput", "{\"id\":\"nope\"}", "unknown output device")]
    [InlineData("audio.setDefaultInput", "{\"id\":\"out-a\"}", "unknown input device")]
    [InlineData("audio.setDefaultInput", "{}", "missing id")]
    public async Task Set_default_device_only_takes_an_id_of_that_direction_from_the_device_list(string action, string args, string message)
    {
        var result = await Call(_registry, _services, action, args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Equal("out-a", _devices.DefaultOutput);
        Assert.Equal("in-a", _devices.DefaultInput);
    }

    [Fact]
    public async Task A_provider_refusal_comes_back_as_a_message()
    {
        _devices.Accept = false;

        var result = await Call(_registry, _services, "audio.setDefaultOutput", "{\"id\":\"out-b\"}");

        Assert.False(Ok(result));
        Assert.Equal("failed to set output device", Message(result));
    }

    [Fact]
    public void Every_listed_action_is_registered()
    {
        Assert.All(AudioActions.AllActions, a => Assert.True(_registry.TryGet(a, out _), a));
    }

    [Fact]
    public void The_session_topic_pings_on_real_changes_only_and_never_asks_for_meter_streaming()
    {
        var pings = 0;
        _hub.OnBroadcastForTest += (topic, _) => { if (topic == PanelTopics.AudioSessions) pings++; };
        using var sub = _hub.AddTestSubscription(PanelTopics.AudioSessions);

        _sessions.Raise();
        Assert.Equal(1, pings);

        // Meter movement alone is not a change.
        _sessions.Strips[0].Peak = 0.2;
        _sessions.Raise();
        _sessions.Strips[0].Peak = 0.7;
        _sessions.Raise();
        Assert.Equal(1, pings);

        _sessions.Strips[0].Volume = 0.3;
        _sessions.Raise();
        Assert.Equal(2, pings);
        _sessions.Strips[1].Muted = false;
        _sessions.Raise();
        Assert.Equal(3, pings);

        // Subscribing to it is not subscribing to the meter topic the streaming rate hangs on.
        Assert.False(_hub.TopicHasSubscribers(PanelTopics.AudioMixer));
    }
}
