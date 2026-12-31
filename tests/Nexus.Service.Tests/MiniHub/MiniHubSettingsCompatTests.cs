using System.Text.Json;
using Xunit;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Peripherals.Ibp.MiniHub;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.MiniHub;

/// <summary>
/// Pins every MiniHub id and key that reaches settings, profiles or the
/// firmware path, so moving the MiniHub types between namespaces can never
/// orphan what an earlier build saved.
/// </summary>
public class MiniHubSettingsCompatTests
{
    // Shape an earlier build writes for a MiniHub with serial ABC123: fan
    // names keyed by channel and hub id, LED counts keyed by zone id.
    private const string SavedSettings = """
        {
          "cooling": {
            "fanNames": { "minihub:ABC123:port1": "Rear", "minihub:ABC123": "Hub" }
          },
          "devices": {
            "zoneLedCounts": { "minihub:ABC123:port3": 24, "minihub:ABC123:port4": 60 }
          }
        }
        """;

    [Fact]
    public void Saved_minihub_settings_load_and_save_unchanged()
    {
        var settings = JsonSerializer.Deserialize(SavedSettings, PersistenceJsonContext.Default.NexusSettings)!;

        Assert.Equal("Rear", settings.Cooling.FanNames["minihub:ABC123:port1"]);
        Assert.Equal("Hub", settings.Cooling.FanNames["minihub:ABC123"]);
        Assert.Equal(24, settings.Devices.ZoneLedCounts["minihub:ABC123:port3"]);
        Assert.Equal(60, settings.Devices.ZoneLedCounts["minihub:ABC123:port4"]);

        var json = JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings);
        var back = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal(settings.Cooling.FanNames, back.Cooling.FanNames);
        Assert.Equal(settings.Devices.ZoneLedCounts, back.Devices.ZoneLedCounts);
    }

    [Fact]
    public void Device_identity_strings_are_unchanged()
    {
        Assert.Equal("iBUYPOWER MiniHub", MiniHubHub.ProductName);
        Assert.Equal(0x0900, MiniHubProtocol.ProductId);

        var handler = new FanHubHandler(null!);
        Assert.Equal("fan-hub", handler.Id);
        Assert.Equal("iBUYPOWER MiniHub", handler.Name);

        var identity = DfuProductKey.IdentityForProductId(MiniHubProtocol.ProductId);
        Assert.NotNull(identity);
        Assert.Equal(new DfuDeviceIdentity("fan-hub", "fan-hub", "iBUYPOWER MiniHub", "hub"), identity);
    }
}
