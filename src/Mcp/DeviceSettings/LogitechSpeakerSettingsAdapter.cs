using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Peripherals.LogitechAudio;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Logitech speaker acoustics (Windows only; the service is absent elsewhere): subwoofer level, EQ on/off and
/// surround on/off, through the same LogitechSpeakerService calls the /devices/logitech-speaker routes make.
/// EQ band values, presets and channel gains are not exposed. Device consent.</summary>
public sealed class LogitechSpeakerSettingsAdapter : IDeviceSettingsAdapter
{
    public const string DeviceId = "logitech-speaker";

    private readonly Func<LogitechSpeakerService?> _speaker;

    public LogitechSpeakerSettingsAdapter(Func<LogitechSpeakerService?> speaker) { _speaker = speaker; }

    public string Family => "logitech-speaker";

    public bool Owns(string deviceId) => deviceId == DeviceId;

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (_speaker() is not { } speaker)
        {
            return Array.Empty<McpDeviceSettingsDevice>();
        }

        var s = speaker.GetState();
        if (!s.Present)
        {
            return Array.Empty<McpDeviceSettingsDevice>();
        }

        var device = new McpDeviceSettingsDevice { Id = DeviceId, Name = s.Name ?? "Logitech speaker", Family = Family };
        if (s.SubwooferLevel is { } sub)
        {
            device.Fields.Add(new McpDeviceSettingField { Name = "subwoofer", Type = "int", Value = sub.ToString(CultureInfo.InvariantCulture), Min = 0, Max = 100, Unit = "percent", Capability = McpCapability.Devices });
        }

        device.Fields.Add(new McpDeviceSettingField { Name = "eq", Type = "bool", Value = s.EqEnabled ? "true" : "false", Capability = McpCapability.Devices, Description = "The ten-band equalizer on or off; band values are not changed." });
        device.Fields.Add(new McpDeviceSettingField { Name = "surround", Type = "bool", Value = s.SurroundEnabled ? "true" : "false", Capability = McpCapability.Devices });
        return new[] { device };
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        if (_speaker() is not { } speaker)
        {
            return Task.FromResult<string?>("No Logitech speaker support on this platform.");
        }

        SpeakerResult result;
        switch (field)
        {
            case "subwoofer": result = speaker.SetSubwoofer(int.Parse(value, CultureInfo.InvariantCulture)); break;
            case "eq": result = speaker.SetEq(value == "true", null, null); break;
            case "surround": result = speaker.SetSurround(value == "true", null); break;
            default: return Task.FromResult<string?>($"Unknown field '{field}'.");
        }

        return Task.FromResult<string?>(result.Ok ? null : $"The speaker did not take the change ({result.Status}).");
    }
}
