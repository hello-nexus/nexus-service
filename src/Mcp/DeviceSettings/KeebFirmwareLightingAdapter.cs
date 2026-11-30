using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Models.Peripherals.Keeb;
using Nexus.Service.Peripherals.Keeb;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>The keyboard's own (firmware) lighting page: effect, speed, direction and brightness, written
/// through the same IKeebProvider.SetFirmwareLighting call POST /keeb/firmware/lighting makes.
/// Key remapping, macros, rotary and game mode are not exposed.</summary>
public sealed class KeebFirmwareLightingAdapter : IDeviceSettingsAdapter
{
    public const string DeviceId = "keeb";

    private static readonly string[] Effects = { "Static", "Breathe", "Rainbow", "Wave", "Flow", "PingPong" };
    private static readonly string[] Speeds = { "Rapid", "Energetic", "Standard", "Laidback", "Slow" };
    private static readonly string[] Directions = { "LeftToRight", "RightToLeft", "TopToBottom", "BottomToTop" };

    private const string BrightnessDescription =
        "The keyboard's built-in effect brightness. While Nexus is driving the keyboard's lighting, the " +
        "brightness of its zones in the lighting-device family is the one that changes what the user sees.";

    private readonly IKeebProvider _keeb;
    private readonly object _writeLock = new();

    public KeebFirmwareLightingAdapter(IKeebProvider keeb) { _keeb = keeb; }

    public string Family => "keeb";

    public bool Owns(string deviceId) => deviceId == DeviceId;

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (!_keeb.GetState(0).IsConnected)
        {
            return System.Array.Empty<McpDeviceSettingsDevice>();
        }

        var s = _keeb.GetSettings();
        return new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = DeviceId,
                Name = "Keyboard",
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField { Capability = McpCapability.Lighting, Name = "brightness", Type = "int", Value = s.Brightness.ToString(System.Globalization.CultureInfo.InvariantCulture), Min = 0, Max = 100, Unit = "percent", Description = BrightnessDescription },
                    new McpDeviceSettingField { Capability = McpCapability.Lighting, Name = "effect", Type = "enum", Value = s.AnimationMode, Options = new List<string>(Effects) },
                    new McpDeviceSettingField { Capability = McpCapability.Lighting, Name = "speed", Type = "enum", Value = s.Speed, Options = new List<string>(Speeds) },
                    new McpDeviceSettingField { Capability = McpCapability.Lighting, Name = "direction", Type = "enum", Value = s.Direction, Options = new List<string>(Directions) },
                },
            },
        };
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        // The provider takes all four fields at once and has no partial update, so the lock only orders
        // concurrent AI calls; a dashboard write between the read and the write can still be overwritten.
        lock (_writeLock)
        {
            var s = _keeb.GetSettings();
            var body = new SetFirmwareLightingBody
            {
                AnimationMode = s.AnimationMode,
                Speed = s.Speed,
                Direction = s.Direction,
                Brightness = s.Brightness,
            };
            switch (field)
            {
                case "brightness": body.Brightness = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "effect": body.AnimationMode = value; break;
                case "speed": body.Speed = value; break;
                case "direction": body.Direction = value; break;
                default: return Task.FromResult<string?>($"Unknown field '{field}'.");
            }

            _keeb.SetFirmwareLighting(body);
        }

        return Task.FromResult<string?>(null);
    }
}
