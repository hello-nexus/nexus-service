using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Cooling;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Peripherals.Ibp.MiniHub;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.MiniHub;

/// <summary>
/// Pins the MiniHub ids, settings keys and firmware identity that saved
/// settings and profiles depend on: the ids the providers build must match
/// the keys an existing settings file holds.
/// </summary>
public class MiniHubSettingsCompatTests
{
    private const string Serial = "ABC123";

    // Shape the service writes for a MiniHub with serial ABC123: fan names
    // keyed by channel and hub id, LED counts keyed by zone id.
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
    public void Provider_ids_match_the_saved_keys()
    {
        var hub = new MiniHubHub(new FakeDiscovery(), _ => new FakeTransport());
        Assert.True(hub.EnsureConnected());
        hub.State.Port1Fans = 1;
        hub.State.Port2Fans = 3;
        Assert.Equal("minihub:ABC123", hub.DeviceId);

        var fanIds = new MiniHubCoolingProvider(hub).GetFanChannels().Select(c => c.Id).ToList();
        Assert.Equal(new[] { "minihub:ABC123:port1", "minihub:ABC123:port2" }, fanIds);

        using var dir = new TempDir();
        var store = new TestableConfigStore(dir.At("settings.json"));
        var lightingIds = new MiniHubLightingDeviceProvider(hub, store, new Np50IdentifyTracker())
            .GetAll().Devices.Select(d => d.Id).ToList();
        foreach (var port in new[] { "port1", "port2", "port3", "port4" })
            Assert.Contains($"minihub:ABC123:{port}", lightingIds);
    }

    [Fact]
    public void Device_identity_strings_are_unchanged()
    {
        Assert.Equal("iBUYPOWER MiniHub", MiniHubHub.ProductName);
        Assert.Equal(0x0900, MiniHubProtocol.ProductId);

        var handler = new FanHubHandler(null!);
        Assert.Equal("fan-hub", handler.Id);
        Assert.Equal("iBUYPOWER MiniHub", handler.Name);

        Assert.Equal(new DfuDeviceIdentity("fan-hub", "fan-hub", "iBUYPOWER MiniHub", "hub"),
            DfuProductKey.IdentityForProductId(MiniHubProtocol.ProductId));
    }

    private sealed class FakeDiscovery : INp50PortDiscovery
    {
        public IReadOnlyList<Np50PortInfo> Discover()
            => new[] { new Np50PortInfo { PortName = "COM_TEST", Serial = Serial } };
    }

    private sealed class FakeTransport : INp50Transport
    {
        public bool IsOpen => true;
        public string Serial => MiniHubSettingsCompatTests.Serial;
        public void DiscardInput() { }
        public void Write(ReadOnlySpan<byte> data) { }
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
    }
}
