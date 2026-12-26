using System.Collections.Generic;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Xunit;

namespace Nexus.Service.Tests.Audio;

public sealed class LinuxAudioSessionProviderTests
{
    private static readonly Dictionary<uint, string> Sinks = new() { [1] = "speakers", [2] = "headset" };

    private static string Stream(int index, string app, string binary, int volume = 65536, int sink = 1,
        string mute = "false", string corked = "false", string extra = "")
        => $$$"""{"index":{{{index}}},"sink":{{{sink}}},"corked":{{{corked}}},"mute":{{{mute}}},"volume":{"front-left":{"value":{{{volume}}}},"front-right":{"value":{{{volume}}}}},"properties":{"application.name":"{{{app}}}","application.process.binary":"{{{binary}}}"{{{extra}}}}}""";

    private static List<AudioSessionDto> Strips(params string[] streams)
        => LinuxAudioSessionProvider.Group(LinuxAudioSessionProvider.ParseInputs($"[{string.Join(',', streams)}]", Sinks, "speakers"));

    [Fact]
    public void StreamsOfOneAppShareAStrip()
    {
        var strip = Assert.Single(Strips(
            Stream(5, "Zen", "zen", 32768, corked: "true"),
            Stream(6, "Zen", "zen", 16384, sink: 2, mute: "true")));
        Assert.Equal("zen", strip.Id);
        Assert.Equal("Zen", strip.Name);
        Assert.Equal(0.5, strip.Volume);
        Assert.False(strip.Muted);
        Assert.True(strip.Active);
        Assert.True(strip.OnDefault);
        Assert.Equal(new[] { "headset", "speakers" }, strip.DeviceIds);
    }

    [Fact]
    public void DefaultVolumeIgnoresStreamsOnOtherOutputs()
    {
        var strip = Assert.Single(Strips(Stream(5, "mpv", "mpv", 16384), Stream(6, "mpv", "mpv", 65536, sink: 2)));
        Assert.Equal(1, strip.Volume);
        Assert.Equal(0.25, strip.DefaultVolume);
    }

    [Fact]
    public void AppOnAnotherOutputIsNotOnDefault()
    {
        var strip = Assert.Single(Strips(Stream(5, "mpv", "mpv", sink: 2)));
        Assert.False(strip.OnDefault);
        Assert.Null(strip.DefaultVolume);
    }

    [Fact]
    public void WineGamesStaySeparate()
    {
        var strips = Strips(Stream(1, "Morrowind.exe", "wine64-preloader"), Stream(2, "Skyrim.exe", "wine64-preloader"));
        Assert.Equal(new[] { "morrowind", "skyrim" }, strips.ConvertAll(s => s.Id));
    }

    [Fact]
    public void GenericElectronNamesFallBackToTheBinary()
    {
        var strip = Assert.Single(Strips(Stream(1, "Chromium", "vesktop.bin"), Stream(2, "WEBRTC VoiceEngine", "vesktop.bin")));
        Assert.Equal("vesktop", strip.Id);
        Assert.Equal("Vesktop", strip.Name);
    }

    [Fact]
    public void PlaceholderAndModuleStreamsAreDropped()
        => Assert.Empty(Strips(Stream(1, "speech-dispatcher-dummy", "sd_dummy"), """{"index":2,"sink":1,"properties":{}}"""));

    [Fact]
    public void EventSoundsBecomeSystemSounds()
        => Assert.Equal(AudioMixerIds.SystemSounds,
            Assert.Single(Strips(Stream(1, "plasmashell", "plasmashell", extra: ",\"media.role\":\"event\""))).Id);

    [Theory]
    [InlineData("Event 'new' on sink-input #12", true)]
    [InlineData("Event 'change' on server", true)]
    [InlineData("Event 'new' on client #12", false)]
    [InlineData("Event 'change' on sink #1", false)]
    public void OnlyStreamAndServerEventsRefresh(string line, bool relevant)
        => Assert.Equal(relevant, LinuxAudioSessionProvider.IsRelevantEvent(line));
}
