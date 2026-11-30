using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;
using Nexus.Service.Persistence;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>What the adapter needs from the Q-series hub; the production binding is <see cref="QSeriesHubSettingsPort"/>.</summary>
public interface IQSeriesSettingsPort
{
    bool Connected { get; }
    string DeviceId { get; }
    string ProductName { get; }
    int ControlMode { get; }
    bool TurboOn { get; }
    bool SetControlMode(byte mode);
    bool SetTurbo(bool on);
}

/// <summary>Same hub calls (and hand-back record) the /devices/qseries/control-mode and /turbo routes make.</summary>
public sealed class QSeriesHubSettingsPort : IQSeriesSettingsPort
{
    private readonly QSeriesCoolerHub _hub;
    private readonly IConfigStore _store;

    public QSeriesHubSettingsPort(QSeriesCoolerHub hub, IConfigStore store)
    {
        _hub = hub;
        _store = store;
    }

    public bool Connected => _hub.IsConnected;
    public string DeviceId => _hub.DeviceId;
    public string ProductName => _hub.ProductName;
    public int ControlMode => _hub.State.ControlMode;
    public bool TurboOn => _hub.State.TurboOn;

    public bool SetControlMode(byte mode)
    {
        if (!_hub.SetControlMode(mode))
        {
            return false;
        }

        Nexus.Service.Cooling.QSeriesCoolerCoolingProvider.RecordHandBackChoice(_store, _hub.DeviceId, mode);
        return true;
    }

    public bool SetTurbo(bool on) => _hub.SetTurbo(on);
}

/// <summary>HYTE Q-series cooler hub: control mode (who drives the pump) and turbo (full pump range). Device consent.</summary>
public sealed class QSeriesCoolerSettingsAdapter : IDeviceSettingsAdapter
{
    private static readonly string[] Modes = { "Software", "Motherboard", "Firmware", "Mix" };

    private readonly IQSeriesSettingsPort _port;

    public QSeriesCoolerSettingsAdapter(IQSeriesSettingsPort port) { _port = port; }

    public string Family => "qseries";

    public bool Owns(string deviceId) => _port.Connected && deviceId == _port.DeviceId;

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (!_port.Connected || string.IsNullOrEmpty(_port.DeviceId))
        {
            return System.Array.Empty<McpDeviceSettingsDevice>();
        }

        var mode = _port.ControlMode is >= 1 and <= 4 ? Modes[_port.ControlMode - 1] : Modes[0];
        return new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = _port.DeviceId,
                Name = _port.ProductName,
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField { Name = "control_mode", Type = "enum", Value = mode, Options = new List<string>(Modes), Capability = McpCapability.Devices, AlsoRequires = McpCapability.Cooling, Description = "Who drives the pump: Software (Nexus), Motherboard (PWM), Firmware (onboard curve) or Mix." },
                    new McpDeviceSettingField { Name = "turbo", Type = "bool", Value = _port.TurboOn ? "true" : "false", Capability = McpCapability.Devices, AlsoRequires = McpCapability.Cooling, Description = "Unlocks the pump's full speed range." },
                },
            },
        };
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        string? error = null;
        switch (field)
        {
            case "control_mode":
                if (!_port.SetControlMode((byte)(System.Array.IndexOf(Modes, value) + 1))) error = "The cooler did not take the control mode.";
                break;
            case "turbo":
                if (!_port.SetTurbo(value == "true")) error = "The cooler did not take the turbo change.";
                break;
            default:
                error = $"Unknown field '{field}'.";
                break;
        }

        return Task.FromResult(error);
    }
}
