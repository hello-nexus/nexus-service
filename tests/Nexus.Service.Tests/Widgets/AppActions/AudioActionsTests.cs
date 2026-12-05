using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public class AudioActionsTests
{
    private sealed class FakeVolume : IVolumeProvider
    {
        public VolumeState Output = new() { Supported = true, Volume = 0.4, Muted = false };
        public VolumeState Capture = new() { Supported = true, Volume = 0.7, Muted = false };
        public VolumeState GetState() => Output;
        public void SetVolume(double volume) => Output.Volume = volume;
        public void SetMuted(bool muted) => Output.Muted = muted;
        public VolumeState GetCaptureState() => Capture;
        public void SetCaptureMuted(bool muted) => Capture.Muted = muted;
    }

    private readonly FakeVolume _volume = new();
    private readonly MultiplexHub _hub = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public AudioActionsTests()
    {
        AudioActions.RegisterAll(_registry);
        MediaActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton<IVolumeProvider>(_volume).AddSingleton(_hub).BuildServiceProvider();
    }

    [Fact]
    public async Task Volume_reads_the_output_level_and_mute()
    {
        var result = await Call(_registry, _services, "audio.volume");

        Assert.Equal(0.4, result!.Value.GetProperty("volume").GetDouble());
        Assert.False(result.Value.GetProperty("muted").GetBoolean());
        Assert.True(result.Value.GetProperty("supported").GetBoolean());
    }

    [Fact]
    public async Task Set_mute_mutes_the_output_through_the_provider_and_announces_the_volume_topic()
    {
        var announced = 0;
        _hub.OnBroadcastForTest += (topic, _) => { if (topic == PanelTopics.Volume) announced++; };
        using var sub = _hub.AddTestSubscription(PanelTopics.Volume);

        var result = await Call(_registry, _services, "audio.setMute", "{\"muted\":true}");

        Assert.True(_volume.Output.Muted);
        Assert.True(result!.Value.GetProperty("muted").GetBoolean());
        Assert.Equal(1, announced);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"muted\":\"true\"}")]
    [InlineData("{\"muted\":1}")]
    public async Task Set_mute_rejects_a_value_that_is_not_a_boolean_and_changes_nothing(string args)
    {
        var result = await Call(_registry, _services, "audio.setMute", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.False(_volume.Output.Muted);
    }

    [Fact]
    public async Task Mic_reads_the_capture_state_and_set_mic_mute_writes_only_the_capture_side()
    {
        var read = await Call(_registry, _services, "audio.mic");
        Assert.Equal(0.7, read!.Value.GetProperty("volume").GetDouble());

        var set = await Call(_registry, _services, "audio.setMicMute", "{\"muted\":true}");

        Assert.True(_volume.Capture.Muted);
        Assert.False(_volume.Output.Muted);
        Assert.True(set!.Value.GetProperty("muted").GetBoolean());
    }

    [Fact]
    public async Task Set_mic_mute_rejects_a_non_boolean()
    {
        var result = await Call(_registry, _services, "audio.setMicMute", "{\"muted\":\"yes\"}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.False(_volume.Capture.Muted);
    }

    [Fact]
    public async Task Media_set_volume_announces_the_volume_topic()
    {
        var announced = 0;
        _hub.OnBroadcastForTest += (topic, _) => { if (topic == PanelTopics.Volume) announced++; };
        using var sub = _hub.AddTestSubscription(PanelTopics.Volume);

        await Call(_registry, _services, "media.setVolume", "{\"value\":0.25}");

        Assert.Equal(0.25, _volume.Output.Volume);
        Assert.Equal(1, announced);
    }
}
