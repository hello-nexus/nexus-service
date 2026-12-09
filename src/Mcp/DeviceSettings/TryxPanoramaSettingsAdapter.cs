using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.Tryx.Panorama;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>What the adapter needs from the Tryx panel; the production binding is <see cref="TryxHubSettingsPort"/>.</summary>
public interface ITryxSettingsPort
{
    bool Connected { get; }
    int Brightness { get; }
    bool ScreenEnabled { get; }
    int Rotation { get; }
    bool SleepWhenLocked { get; }
    bool SetBrightness(int value);
    bool SetEnabled(bool on);
    bool SetRotation(int degrees);
    void SetSleepWhenLocked(bool on);
}

/// <summary>Calls the same hub methods and store write the /tryx/brightness, /enable, /rotation and /sleep-when-locked routes make.</summary>
public sealed class TryxHubSettingsPort : ITryxSettingsPort
{
    private readonly TryxPanoramaHub _hub;
    private readonly IConfigStore _store;
    private readonly Nexus.Service.Devices.DeviceControlGate? _gate;

    public TryxHubSettingsPort(TryxPanoramaHub hub, IConfigStore store, Nexus.Service.Devices.DeviceControlGate? gate = null)
    {
        _hub = hub;
        _store = store;
        _gate = gate;
    }

    // The panel drops and re-enumerates its USB link on its own, and every write reopens it. A device that is merely
    // between links is still present, so this reopens too, unless Nexus Control has the device switched off.
    public bool Connected => _hub.IsConnected || (_gate?.IsEnabled("tryx") != false && _hub.EnsureConnected());
    public int Brightness => _hub.State.Brightness;
    public bool ScreenEnabled => _hub.State.ScreenEnabled;
    public int Rotation => _hub.State.Rotation;
    public bool SleepWhenLocked => _hub.SleepWhenLocked;
    public bool SetBrightness(int value) => _hub.SetBrightness(value);
    public bool SetEnabled(bool on) => _hub.SetEnabled(on);
    public bool SetRotation(int degrees) => _hub.SetRotation(degrees);
    public void SetSleepWhenLocked(bool on) => _store.Update(s => s.Tryx.SleepWhenLocked = on);
}

/// <summary>Tryx Panorama pump-head screen: brightness (lighting consent), screen on/off, rotation and sleep-when-locked (device consent).</summary>
public sealed class TryxPanoramaSettingsAdapter : IDeviceSettingsAdapter
{
    public const string DeviceId = "tryx";
    private static readonly string[] Rotations = { "0", "90", "180", "270" };

    private readonly ITryxSettingsPort _port;

    public TryxPanoramaSettingsAdapter(ITryxSettingsPort port) { _port = port; }

    public string Family => "tryx";

    public bool Owns(string deviceId) => deviceId == DeviceId;

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (!_port.Connected)
        {
            return System.Array.Empty<McpDeviceSettingsDevice>();
        }

        return new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = DeviceId,
                Name = "Tryx Panorama",
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField(McpCapability.Lighting) { Name = "brightness", Type = "int", Value = _port.Brightness.ToString(CultureInfo.InvariantCulture), Min = 0, Max = 100, Unit = "percent", Description = "Screen brightness." },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "screen", Type = "bool", Value = _port.ScreenEnabled ? "true" : "false", Description = "Screen on or off." },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "rotation", Type = "enum", Value = _port.Rotation.ToString(CultureInfo.InvariantCulture), Options = new List<string>(Rotations), Unit = "degrees", Description = "Clockwise degrees Nexus turns the overlay and new uploads for a rotated mount." },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "sleep_when_locked", Type = "bool", Value = _port.SleepWhenLocked ? "true" : "false", Description = "Dim the screen while the PC is locked." },
                },
            },
        };
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        string? error = null;
        switch (field)
        {
            case "brightness":
                if (!_port.SetBrightness(int.Parse(value, CultureInfo.InvariantCulture))) error = "The panel did not take the brightness change.";
                break;
            case "screen":
                if (!_port.SetEnabled(value == "true")) error = "The panel did not take the screen change.";
                break;
            case "rotation":
                if (!_port.SetRotation(int.Parse(value, CultureInfo.InvariantCulture))) error = "The panel did not take the rotation change.";
                break;
            case "sleep_when_locked":
                _port.SetSleepWhenLocked(value == "true");
                break;
            default:
                error = $"Unknown field '{field}'.";
                break;
        }

        return Task.FromResult(error);
    }
}
