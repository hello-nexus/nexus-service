using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting.Rgb;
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
    public void Collect_extracts_identity_only_and_never_leaks_serials_paths_or_ips()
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
            MakeDevice(
                name: "WLED Strip",
                type: 4,
                location: "IP: 192.168.1.42:21324",
                serial: "AA:BB:CC:DD:EE:FF",
                zoneCount: 1,
                ledCount: 60),
        };

        var detectors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Razer Basilisk V3"] = "Razer",
            ["ASUS Aura Motherboard"] = "ASUS Aura Motherboard", // matches Name -> omitted
        };

        var collected = FleetOpenRgbCollector.Collect(devices, n => detectors.TryGetValue(n, out var d) ? d : null);

        Assert.Equal(3, collected.Count);

        // Sorted deterministically by Name
        var asus = collected[0];
        Assert.Equal("ASUS Aura Motherboard", asus.Name);
        Assert.Null(asus.Detector); // omitted when equal to Name
        Assert.Equal(0, asus.Type);
        Assert.Null(asus.VidPid); // I2C location has no USB VID:PID
        Assert.Equal(3, asus.Zones);
        Assert.Equal(24, asus.Leds);

        var razer = collected[1];
        Assert.Equal("Razer Basilisk V3", razer.Name);
        Assert.Equal("Razer", razer.Detector);
        Assert.Equal(6, razer.Type);
        Assert.Equal("1532:0099", razer.VidPid);
        Assert.Equal(2, razer.Zones);
        Assert.Equal(11, razer.Leds);

        var wled = collected[2];
        Assert.Equal("WLED Strip", wled.Name);
        Assert.Null(wled.Detector);
        Assert.Equal(4, wled.Type);
        Assert.Null(wled.VidPid); // IP address must never be copied
        Assert.Equal(1, wled.Zones);
        Assert.Equal(60, wled.Leds);
    }

    [Fact]
    public void Collect_deduplicates_identical_controllers_and_sorts_deterministically()
    {
        var ram1 = MakeDevice("Corsair Vengeance RGB", type: 1, location: "I2C: /dev/i2c-1, address 0x58", zoneCount: 1, ledCount: 10);
        var ram2 = MakeDevice("Corsair Vengeance RGB", type: 1, location: "I2C: /dev/i2c-1, address 0x59", zoneCount: 1, ledCount: 10);
        var kb = MakeDevice("Keychron Q1", type: 5, location: @"HID: \\?\hid#VID_3434&PID_0100", zoneCount: 1, ledCount: 82);

        var a = FleetOpenRgbCollector.Collect(new[] { kb, ram1, ram2 }, _ => null);
        var b = FleetOpenRgbCollector.Collect(new[] { ram2, kb, ram1 }, _ => null);

        Assert.Equal(2, a.Count);
        Assert.Equal(FleetOpenRgbCollector.Signature(a), FleetOpenRgbCollector.Signature(b));
        Assert.Equal("Corsair Vengeance RGB", a[0].Name);
        Assert.Equal("Keychron Q1", a[1].Name);
        Assert.Equal("3434:0100", a[1].VidPid);
    }

    [Fact]
    public void Collect_skips_blank_names_truncates_long_strings_and_caps_at_max()
    {
        var devices = new List<RgbDevice> { MakeDevice("   ") };
        for (var i = 0; i < FleetEventOpenRgbController.MaxControllers + 5; i++)
        {
            devices.Add(MakeDevice($"Controller-{i:D2}-" + new string('X', 80)));
        }

        var collected = FleetOpenRgbCollector.Collect(devices, _ => new string('D', 80));

        Assert.Equal(FleetEventOpenRgbController.MaxControllers, collected.Count);
        Assert.All(collected, c =>
        {
            Assert.True(c.Name.Length <= FleetEventOpenRgbController.MaxNameLength);
            Assert.True((c.Detector ?? "").Length <= FleetEventOpenRgbController.MaxNameLength);
        });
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
