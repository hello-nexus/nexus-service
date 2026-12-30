using System.Linq;
using Nexus.Service.Activity;
using Nexus.Service.Platform.Linux;

namespace Nexus.Service.Tests.Activity;

public class PulseAudioGraphTests
{
    private const string Info = """
        Server String: /run/user/1000/pulse/native
        Server Name: PulseAudio (on PipeWire 1.2.7)
        Default Sample Specification: float32le 2ch 48000Hz
        Default Sink: alsa_output.usb-headset.analog-stereo
        Default Source: alsa_input.pci-0000_0c_00.4.analog-stereo
        Cookie: 1b2e:7d6a
        """;

    private const string Sinks = "Sink #52\n"
        + "\tState: SUSPENDED\n"
        + "\tName: alsa_output.pci-0000_0c_00.4.analog-stereo\n"
        + "\tDescription: Speakers: Analog Stereo\n"
        + "\tMonitor Source: alsa_output.pci-0000_0c_00.4.analog-stereo.monitor\n"
        + "\tProperties:\n"
        + "\t\tdevice.description = \"Speakers\"\n"
        + "\t\tnode.name = \"alsa_output.pci-0000_0c_00.4.analog-stereo\"\n"
        + "\tPorts:\n"
        + "\t\tanalog-output-lineout: Line Out (type: Line, priority: 9000)\n"
        + "\n"
        + "Sink #77\n"
        + "\tState: RUNNING\n"
        + "\tName: alsa_output.usb-headset.analog-stereo\n"
        + "\tDescription: Arctis Nova Pro\n"
        + "\tMonitor Source: alsa_output.usb-headset.analog-stereo.monitor\n";

    private const string Sources = "Source #53\n"
        + "\tName: alsa_output.pci-0000_0c_00.4.analog-stereo.monitor\n"
        + "\tDescription: Monitor of Speakers: Analog Stereo\n"
        + "\tMonitor of Sink: alsa_output.pci-0000_0c_00.4.analog-stereo\n"
        + "\n"
        + "Source #54\n"
        + "\tName: alsa_input.pci-0000_0c_00.4.analog-stereo\n"
        + "\tDescription: Yeti Nano\n"
        + "\tMonitor of Sink: n/a\n"
        + "\n"
        + "Source #78\n"
        + "\tName: alsa_output.usb-headset.analog-stereo.monitor\n"
        + "\tDescription: Monitor of Arctis Nova Pro\n"
        + "\tMonitor of Sink: alsa_output.usb-headset.analog-stereo\n";

    private static (string? Sink, string? Source) Defaults => PulseAudioGraph.ParseInfo(Info);

    [Fact]
    public void ParseInfo_ReadsDefaults()
    {
        Assert.Equal(("alsa_output.usb-headset.analog-stereo", "alsa_input.pci-0000_0c_00.4.analog-stereo"), Defaults);
    }

    [Fact]
    public void ParseInfo_WithoutDefaults_IsNull()
    {
        Assert.Equal((null, null), PulseAudioGraph.ParseInfo("Server Name: pulseaudio\nDefault Sink: \nDefault Source: n/a\n"));
    }

    [Fact]
    public void ParseList_ReadsNameDescriptionAndMonitorFields()
    {
        var sinks = PulseAudioGraph.ParseList(Sinks);
        Assert.Equal(2, sinks.Count);
        Assert.Equal(new PulseNode("alsa_output.pci-0000_0c_00.4.analog-stereo", "Speakers: Analog Stereo",
            "alsa_output.pci-0000_0c_00.4.analog-stereo.monitor", null), sinks[0]);

        var sources = PulseAudioGraph.ParseList(Sources);
        Assert.Equal(3, sources.Count);
        Assert.Equal("alsa_output.pci-0000_0c_00.4.analog-stereo", sources[0].MonitorOfSink);
        Assert.Null(sources[1].MonitorOfSink);
    }

    [Fact]
    public void ParseList_EmptyOrGarbage_IsEmpty()
    {
        Assert.Empty(PulseAudioGraph.ParseList(""));
        Assert.Empty(PulseAudioGraph.ParseList("Connection failure: Connection refused\n"));
    }

    [Fact]
    public void Resolve_DefaultOutput_TapsTheDefaultSinkMonitor()
    {
        var t = Resolve(false, "");
        Assert.Equal("alsa_output.usb-headset.analog-stereo.monitor", t.Source);
        Assert.False(t.Input);
        Assert.Equal("Arctis Nova Pro", t.Label);
        Assert.Null(t.FallbackReason);
    }

    [Fact]
    public void Resolve_DefaultOutput_FollowsANewDefaultSink()
    {
        var sinks = PulseAudioGraph.ParseList(Sinks);
        var t = PulseAudioGraph.Resolve(false, "", "alsa_output.pci-0000_0c_00.4.analog-stereo", null, sinks, []);
        Assert.Equal("alsa_output.pci-0000_0c_00.4.analog-stereo.monitor", t.Source);
    }

    [Fact]
    public void Resolve_PickedOutput_TapsThatSink()
    {
        var t = Resolve(false, "alsa_output.pci-0000_0c_00.4.analog-stereo");
        Assert.Equal("alsa_output.pci-0000_0c_00.4.analog-stereo.monitor", t.Source);
        Assert.Null(t.FallbackReason);
    }

    [Fact]
    public void Resolve_UnpluggedOutputPick_FallsBackToTheDefaultAndSaysSo()
    {
        var t = Resolve(false, "bluez_output.gone");
        Assert.Equal("alsa_output.usb-headset.analog-stereo.monitor", t.Source);
        Assert.Contains("bluez_output.gone", t.FallbackReason);
    }

    [Fact]
    public void Resolve_SinkWithoutMonitorField_UsesTheMonitorSuffix()
    {
        var t = PulseAudioGraph.Resolve(false, "", "s", null, [new PulseNode("s", "S", null, null)], []);
        Assert.Equal("s.monitor", t.Source);
    }

    [Fact]
    public void Resolve_NoSinks_UsesTheServerDefaultMonitorAlias()
    {
        Assert.Equal(PulseAudioGraph.DefaultMonitor, PulseAudioGraph.Resolve(false, "", null, null, [], []).Source);
    }

    [Fact]
    public void Resolve_PickedInput_RecordsThatSource()
    {
        var t = Resolve(true, "alsa_input.pci-0000_0c_00.4.analog-stereo");
        Assert.Equal("alsa_input.pci-0000_0c_00.4.analog-stereo", t.Source);
        Assert.True(t.Input);
        Assert.Equal("Yeti Nano", t.Label);
    }

    [Fact]
    public void Resolve_DefaultInput_RecordsTheDefaultSource()
    {
        Assert.Equal("alsa_input.pci-0000_0c_00.4.analog-stereo", Resolve(true, "").Source);
    }

    [Fact]
    public void Resolve_UnpluggedInputPick_FallsBackToTheDefaultInput()
    {
        var t = Resolve(true, "usb-mic.gone");
        Assert.Equal("alsa_input.pci-0000_0c_00.4.analog-stereo", t.Source);
        Assert.True(t.Input);
        Assert.Contains("usb-mic.gone", t.FallbackReason);
    }

    [Fact]
    public void Resolve_InputWithNoDefault_TakesARealInputNotAMonitor()
    {
        var t = PulseAudioGraph.Resolve(true, "", null, null, PulseAudioGraph.ParseList(Sinks), PulseAudioGraph.ParseList(Sources));
        Assert.Equal("alsa_input.pci-0000_0c_00.4.analog-stereo", t.Source);
    }

    [Fact]
    public void Resolve_InputWithNoSources_FallsBackToTheDefaultOutput()
    {
        var sinks = PulseAudioGraph.ParseList(Sinks);
        var t = PulseAudioGraph.Resolve(true, "", "alsa_output.usb-headset.analog-stereo", null, sinks, []);
        Assert.Equal("alsa_output.usb-headset.analog-stereo.monitor", t.Source);
        Assert.False(t.Input);
        Assert.NotNull(t.FallbackReason);
    }

    [Fact]
    public void Unlisted_UsesServerAliases()
    {
        Assert.Equal("@DEFAULT_MONITOR@", PulseAudioGraph.Unlisted(false).Source);
        Assert.Equal("@DEFAULT_SOURCE@", PulseAudioGraph.Unlisted(true).Source);
    }

    [Theory]
    [InlineData("Event 'change' on server #4294967295", true)]
    [InlineData("Event 'new' on sink #77", true)]
    [InlineData("Event 'remove' on source #78", true)]
    [InlineData("Event 'change' on sink #52", false)]
    [InlineData("Event 'new' on source-output #99", false)]
    [InlineData("Event 'remove' on sink-input #12", false)]
    [InlineData("Event 'change' on card #40", false)]
    [InlineData("", false)]
    public void IsGraphEvent_OnlyDefaultAndDeviceSetChanges(string line, bool expected)
    {
        Assert.Equal(expected, PulseAudioGraph.IsGraphEvent(line));
    }

    [Fact]
    public void DeviceList_LeavesMonitorsOutOfInputsAndMarksDefaults()
    {
        var list = LinuxAudioDeviceProvider.Build(Defaults.Sink, Defaults.Source,
            PulseAudioGraph.ParseList(Sinks), PulseAudioGraph.ParseList(Sources));

        Assert.Equal(["Speakers: Analog Stereo", "Arctis Nova Pro"], list.Outputs.Select(d => d.Name));
        Assert.Equal([false, true], list.Outputs.Select(d => d.IsDefault));
        var input = Assert.Single(list.Inputs);
        Assert.Equal("alsa_input.pci-0000_0c_00.4.analog-stereo", input.Id);
        Assert.True(input.IsDefault);
        Assert.Equal("input", input.Direction);
    }

    private static PulseCaptureTarget Resolve(bool input, string id)
        => PulseAudioGraph.Resolve(input, id, Defaults.Sink, Defaults.Source,
            PulseAudioGraph.ParseList(Sinks), PulseAudioGraph.ParseList(Sources));
}

public class LinuxBeatsCaptureTests
{
    [Fact]
    public void FfmpegArgs_RecordTheSourceThroughPulseAsFloatStereo()
    {
        var args = BeatsProvider.FfmpegArgs("alsa_output.x.monitor");
        var i = args.IndexOf("-i");
        Assert.Equal("alsa_output.x.monitor", args[i + 1]);
        Assert.Equal("pulse", args[args.IndexOf("-f") + 1]);
        Assert.Equal("f32le", args[args.LastIndexOf("-f") + 1]);
        Assert.Equal("-", args[^1]);
        Assert.Contains("-nostdin", args);
    }

    [Fact]
    public void AudioClient_RootDaemonWithSession_RunsAsTheSessionUser()
    {
        var r = LinuxSession.TryWrapSessionAudioClientCore("pactl", ["info"], isRootDaemon: true, 1000, 1001);
        Assert.NotNull(r);
        Assert.Equal("setpriv", r.Value.File);
        Assert.Equal(["--reuid", "1000", "--regid", "1001", "--init-groups", "--", "pactl", "info"], r.Value.Args);
    }

    [Fact]
    public void AudioClient_RootDaemonWithoutSession_IsSkipped()
    {
        Assert.Null(LinuxSession.TryWrapSessionAudioClientCore("ffmpeg", ["-f", "pulse"], isRootDaemon: true, null, null));
    }

    [Fact]
    public void AudioClient_NotTheRootDaemon_PassesThrough()
    {
        var r = LinuxSession.TryWrapSessionAudioClientCore("wpctl", ["get-volume"], isRootDaemon: false, null, null);
        Assert.NotNull(r);
        Assert.Equal("wpctl", r.Value.File);
        Assert.Equal(["get-volume"], r.Value.Args);
    }

    [Theory]
    [InlineData(127, true)]
    [InlineData(126, true)]
    [InlineData(1, false)]
    public void ExecFailure_IsReadAsNotInstalled(int code, bool expected)
    {
        Assert.Equal(expected, SessionAudioCli.IsExecFailure(code));
    }
}
