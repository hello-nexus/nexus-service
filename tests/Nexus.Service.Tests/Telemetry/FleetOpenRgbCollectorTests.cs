using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Serialization;
using Nexus.Service.Telemetry;
using Xunit;

namespace Nexus.Service.Tests.Telemetry;

public class FleetOpenRgbCollectorTests
{
    private static RgbDevice MakeDevice(
        string name,
        uint type = 0,
        string location = "",
        string serial = "SN-SECRET-99999",
        int zoneCount = 2,
        int ledCount = 12) => new()
    {
        Name = name,
        Type = type,
        Location = location,
        Serial = serial,
        LedCount = ledCount,
        Zones = Enumerable.Range(0, zoneCount)
            .Select(i => new RgbZone { Name = $"Zone {i}", LedCount = 6 })
            .ToList(),
    };

    [Fact]
    public void Collect_emits_only_static_detector_identity_and_never_leaks_custom_names_ips_serials_or_paths()
    {
        var devices = new List<RgbDevice>
        {
            MakeDevice(
                name: "Razer Basilisk V3",
                type: 6,
                location: @"HID: \\?\hid#vid_1532&pid_0099&mi_00#7&1a2b3c4d&0&0000#{4d1e55b2}",
                serial: "PM2345H01234567",
                zoneCount: 2,
                ledCount: 11),
            MakeDevice(
                name: "ASUS Aura Motherboard",
                type: 0,
                location: "I2C: /dev/i2c-0, address 0x4E",
                serial: "MB-SERIAL-1234",
                zoneCount: 3,
                ledCount: 24),
            // Network controller whose runtime RgbDevice.Name embeds a user-typed name and LAN IP
            MakeDevice(
                name: "Alice's Bedroom WLED (192.168.1.42)",
                type: 4,
                location: "IP: 192.168.1.42:21324",
                serial: "AA:BB:CC:DD:EE:FF",
                zoneCount: 1,
                ledCount: 60),
            // Unmapped controller with custom name and IP (no entry in detector-map.json) -> skipped entirely
            MakeDevice(
                name: "John's Office Strip (10.0.0.5)",
                type: 4,
                location: "IP: 10.0.0.5:5568",
                serial: "CUSTOM-SN",
                zoneCount: 1,
                ledCount: 30),
        };

        var detectors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Razer Basilisk V3"] = "Razer",
            ["ASUS Aura Motherboard"] = "ASUS Aura Motherboard",
            ["Alice's Bedroom WLED (192.168.1.42)"] = "E1.31",
        };

        var collected = FleetOpenRgbCollector.Collect(devices, n => detectors.TryGetValue(n, out var d) ? d : null);

        Assert.Equal(3, collected.Count);

        // Sorted deterministically by Detector
        var asus = collected[0];
        Assert.Equal("ASUS Aura Motherboard", asus.Detector);
        Assert.Equal(0, asus.Type);
        Assert.Null(asus.VidPid);
        Assert.Equal(3, asus.Zones);
        Assert.Equal(24, asus.Leds);

        var e131 = collected[1];
        Assert.Equal("E1.31", e131.Detector);
        Assert.Equal(4, e131.Type);
        Assert.Null(e131.VidPid);
        Assert.Equal(1, e131.Zones);
        Assert.Equal(60, e131.Leds);

        var razer = collected[2];
        Assert.Equal("Razer", razer.Detector);
        Assert.Equal(6, razer.Type);
        Assert.Equal("1532:0099", razer.VidPid);
        Assert.Equal(2, razer.Zones);
        Assert.Equal(11, razer.Leds);

        // Verify serialized wire payload contains zero trace of user names, IPs, serials, or paths.
        var wireJson = JsonSerializer.Serialize(
            new FleetEventPayload { Type = TelemetryEvents.Specs, Specs = new FleetEventSpecs { OpenRgbControllers = collected } },
            AppJsonContext.Default.FleetEventPayload);
        Assert.DoesNotContain("Alice", wireJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bedroom", wireJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("192.168.1.42", wireJson, StringComparison.Ordinal);
        Assert.DoesNotContain("John", wireJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.0.0.5", wireJson, StringComparison.Ordinal);
        Assert.DoesNotContain("PM2345H01234567", wireJson, StringComparison.Ordinal);
        Assert.DoesNotContain("/dev/i2c", wireJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Collect_deduplicates_identical_controllers_and_sorts_deterministically()
    {
        var ram1 = MakeDevice("Corsair Vengeance RGB 1", type: 1, location: "I2C: /dev/i2c-1, address 0x58", zoneCount: 1, ledCount: 10);
        var ram2 = MakeDevice("Corsair Vengeance RGB 2", type: 1, location: "I2C: /dev/i2c-1, address 0x59", zoneCount: 1, ledCount: 10);
        var kb = MakeDevice("Keychron Q1", type: 5, location: @"HID: \\?\hid#VID_3434&PID_0100", zoneCount: 1, ledCount: 82);

        string? Lookup(string n) => n.StartsWith("Corsair", StringComparison.Ordinal) ? "Corsair Vengeance RGB" : "QMK OpenRGB";

        var a = FleetOpenRgbCollector.Collect(new[] { kb, ram1, ram2 }, Lookup);
        var b = FleetOpenRgbCollector.Collect(new[] { ram2, kb, ram1 }, Lookup);

        Assert.Equal(2, a.Count);
        Assert.Equal(FleetOpenRgbCollector.Signature(a), FleetOpenRgbCollector.Signature(b));
        Assert.Equal("Corsair Vengeance RGB", a[0].Detector);
        Assert.Equal("QMK OpenRGB", a[1].Detector);
        Assert.Equal("3434:0100", a[1].VidPid);
    }

    [Fact]
    public void Collect_clamps_type_zones_and_leds_to_server_dto_ceilings()
    {
        var devices = new List<RgbDevice>
        {
            MakeDevice("OverCeiling", type: 999, zoneCount: 300, ledCount: 100_000),
            MakeDevice("NegativeLeds", type: 2, zoneCount: 0, ledCount: -5),
        };

        var collected = FleetOpenRgbCollector.Collect(devices, n => $"Detector-{n}");

        Assert.Equal(2, collected.Count);

        var neg = collected[0];
        Assert.Equal("Detector-NegativeLeds", neg.Detector);
        Assert.Equal(2, neg.Type);
        Assert.Equal(0, neg.Zones);
        Assert.Equal(0, neg.Leds);

        var over = collected[1];
        Assert.Equal("Detector-OverCeiling", over.Detector);
        Assert.Equal(FleetEventOpenRgbController.MaxType, over.Type);
        Assert.Equal(FleetEventOpenRgbController.MaxZones, over.Zones);
        Assert.Equal(FleetEventOpenRgbController.MaxLeds, over.Leds);
    }

    [Fact]
    public void Collect_skips_blank_or_unmapped_devices_truncates_detector_and_caps_at_max()
    {
        var devices = new List<RgbDevice> { MakeDevice("   "), MakeDevice("Unmapped") };
        for (var i = 0; i < FleetEventOpenRgbController.MaxControllers + 5; i++)
        {
            devices.Add(MakeDevice($"Dev-{i:D2}"));
        }

        var collected = FleetOpenRgbCollector.Collect(devices, n =>
            n.StartsWith("Dev-", StringComparison.Ordinal) ? $"{n}-" + new string('D', 80) : null);

        Assert.Equal(FleetEventOpenRgbController.MaxControllers, collected.Count);
        Assert.All(collected, c => Assert.True(c.Detector.Length <= FleetEventOpenRgbController.MaxDetectorLength));
    }

    [Theory]
    [InlineData(@"HID: \\?\hid#vid_1b1c&pid_1b4f&mi_01", "1b1c:1b4f")]
    [InlineData(@"HID: \\?\hid#VID_0B05&PID_18F3", "0b05:18f3")]
    [InlineData("HID: \\\\?\\hid#vid_0000&pid_1234", null)]
    [InlineData("I2C: /dev/i2c-0, address 0x70", null)]
    [InlineData("IP: 10.0.0.5:6742", null)]
    [InlineData("", null)]
    public void TryExtractVidPid_only_returns_valid_non_zero_hex_pairs(string location, string? expected)
    {
        Assert.Equal(expected, FleetOpenRgbCollector.TryExtractVidPid(location));
    }
}
