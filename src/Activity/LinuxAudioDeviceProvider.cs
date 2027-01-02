using System;
using System.Collections.Generic;
using Nexus.Service.Models.Activity;

namespace Nexus.Service.Activity;

/// <summary>
/// Linux audio device enumeration + default switching via PulseAudio/PipeWire
/// <c>pactl</c>, run in the user's session. Device id is the sink/source name;
/// friendly name comes from the block "Description".
/// </summary>
public sealed class LinuxAudioDeviceProvider : IAudioDeviceProvider
{
    private const int TimeoutMs = 3000;

    public AudioDeviceList ListDevices()
    {
        if (!OperatingSystem.IsLinux()) return new AudioDeviceList();
        var info = SessionAudioCli.Run("pactl", TimeoutMs, "info");
        if (!info.Ok)
        {
            return new AudioDeviceList();
        }
        var sinks = SessionAudioCli.Run("pactl", TimeoutMs, "list", "sinks");
        var sources = SessionAudioCli.Run("pactl", TimeoutMs, "list", "sources");
        var (defaultSink, defaultSource) = PulseAudioGraph.ParseInfo(info.Stdout);
        return Build(defaultSink, defaultSource, PulseAudioGraph.ParseList(sinks.Stdout), PulseAudioGraph.ParseList(sources.Stdout));
    }

    /// <summary>Monitor sources are left out of the inputs: the output entries already stand for them.</summary>
    internal static AudioDeviceList Build(string? defaultSink, string? defaultSource, IReadOnlyList<PulseNode> sinks, IReadOnlyList<PulseNode> sources)
    {
        var list = new AudioDeviceList();
        foreach (var n in sinks)
        {
            list.Outputs.Add(new AudioDevice { Id = n.Name, Name = n.Description, IsDefault = n.Name == defaultSink, Direction = "output" });
        }
        foreach (var n in sources)
        {
            if (n.MonitorOfSink is null)
            {
                list.Inputs.Add(new AudioDevice { Id = n.Name, Name = n.Description, IsDefault = n.Name == defaultSource, Direction = "input" });
            }
        }
        return list;
    }

    public bool SetDefaultOutput(string deviceId) => Set("set-default-sink", deviceId);
    public bool SetDefaultInput(string deviceId) => Set("set-default-source", deviceId);
    public bool SetSpatial(string deviceId, string formatId) => false;

    private static bool Set(string verb, string id)
        => OperatingSystem.IsLinux() && !string.IsNullOrEmpty(id) && SessionAudioCli.Run("pactl", TimeoutMs, verb, id).Ok;
}

public sealed class StubAudioDeviceProvider : IAudioDeviceProvider
{
    public AudioDeviceList ListDevices() => new();
    public bool SetDefaultOutput(string deviceId) => false;
    public bool SetDefaultInput(string deviceId) => false;
    public bool SetSpatial(string deviceId, string formatId) => false;
}
