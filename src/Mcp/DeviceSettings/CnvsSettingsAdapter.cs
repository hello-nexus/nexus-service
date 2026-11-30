using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Models.Devices;
using Nexus.Service.Models.Mcp;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>HYTE CNVS animation toggles through IDeviceProvider.GetCnvs/SetCnvs, the calls /devices/cnvs makes.
/// Listed while the CNVS handler reports the device connected, the same signal the device list uses, and
/// only when the firmware supports the settings (the page disables the toggles otherwise). Device consent.</summary>
public sealed class CnvsSettingsAdapter : IDeviceSettingsAdapter
{
    public const string DeviceId = "cnvs";

    private readonly IDeviceProvider _provider;
    private readonly Func<bool> _isConnected;
    private readonly object _writeLock = new();

    public CnvsSettingsAdapter(IDeviceProvider provider, Func<bool> isConnected)
    {
        _provider = provider;
        _isConnected = isConnected;
    }

    public string Family => "cnvs";

    public bool Owns(string deviceId) => deviceId == DeviceId;

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (!_isConnected())
        {
            return Array.Empty<McpDeviceSettingsDevice>();
        }

        var s = _provider.GetCnvs();
        if (!s.SettingsSupported)
        {
            return Array.Empty<McpDeviceSettingsDevice>();
        }

        return new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = DeviceId,
                Name = "HYTE CNVS",
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField { Name = "disable_connection_animation", Type = "bool", Value = s.PlayAnimation ? "true" : "false", Capability = McpCapability.Devices, Description = "True turns off the animation the CNVS plays when it connects." },
                    new McpDeviceSettingField { Name = "play_when_pc_off", Type = "bool", Value = s.PlayWhenPCOff ? "true" : "false", Capability = McpCapability.Devices, Description = "Keep the LEDs on while the PC is off." },
                },
            },
        };
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        // The route writes both toggles at once, so the untouched one is carried over. The provider has no
        // partial update, so the lock only orders concurrent AI calls; a dashboard write landing between the
        // read and the write can still be overwritten with its older value.
        lock (_writeLock)
        {
            var current = _provider.GetCnvs();
            var body = new SetCnvsSettingsBody { PlayAnimation = current.PlayAnimation, PlayWhenPCOff = current.PlayWhenPCOff };
            switch (field)
            {
                case "disable_connection_animation": body.PlayAnimation = value == "true"; break;
                case "play_when_pc_off": body.PlayWhenPCOff = value == "true"; break;
                default: return Task.FromResult<string?>($"Unknown field '{field}'.");
            }

            _provider.SetCnvs(body);
        }

        return Task.FromResult<string?>(null);
    }
}
