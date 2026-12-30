using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hyte.Keeb;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.DependencyInjection;
using Xunit;

namespace Nexus.Service.Tests.Devices;

public class DeviceBrandTests
{
    // "streamdeck" is one row for both Elgato and Corsair decks, so its name carries no brand.
    private static readonly HashSet<string> Unbranded = new() { "streamdeck" };

    [Fact]
    public void Every_handler_with_a_catalog_row_is_named_with_the_rows_vendor()
    {
        var sp = NexusServiceCollectionExtensionsTests.Build();
        var offenders = new List<string>();
        var matched = 0;
        foreach (var handler in sp.GetServices<IDeviceHandler>())
        {
            var vendors = AllSupportedDevices.All
                .Where(row => handler.Identifiers.Any(id => Hex(row.VendorId) == id.VendorId && Hex(row.ProductId) == id.ProductId))
                .Select(row => row.Vendor)
                .Distinct()
                .ToList();
            if (vendors.Count == 0 || Unbranded.Contains(handler.Id))
            {
                continue;
            }
            matched++;
            if (!vendors.Any(v => handler.Name.StartsWith(v, StringComparison.OrdinalIgnoreCase)))
            {
                offenders.Add($"{handler.Id}: \"{handler.Name}\" (catalog: {string.Join(", ", vendors)})");
            }
        }
        Assert.True(matched > 0);
        Assert.True(offenders.Count == 0, string.Join("; ", offenders));
    }

    [Fact]
    public void ZMatrices_models_carry_their_brand()
    {
        Assert.Equal("iBUYPOWER LMK100", ZMatricesModel.Lmk100.Name);
        Assert.Equal("ZMatrices Arc", ZMatricesModel.Arc.Name);
    }

    [Theory]
    [InlineData("Micro-Star International Co., Ltd.", "MSI MPG X670E", "MSI")]
    [InlineData("Sonix Technology Co., Ltd.", "Generic Keyboard", null)]
    [InlineData("Cooler Master Technology Inc.", "MK850", "Cooler Master")]
    [InlineData("CoolerMaster", "MK850", "Cooler Master")]
    [InlineData("Corsair", "Corsair Vengeance", "Corsair")]
    [InlineData(" Corsair ", "Vengeance", "Corsair")]
    [InlineData("Holtek", "Keyboard", null)]
    [InlineData("SINO WEALTH", "Keyboard", null)]
    [InlineData("Unknown", "USB Optical Mouse", null)]
    [InlineData("Acme Widgets", "Gaming Mouse", null)]
    [InlineData("", "Gaming Mouse", null)]
    [InlineData("Holtek", "Cooler Master MK850", "Cooler Master")]
    [InlineData("MSI", "MSIX Board", "MSI")]
    [InlineData("Asus", "Asus ROG Spatha X", "ASUS")]
    [InlineData("Pulsar", "X2 Mini", "Pulsar")]
    [InlineData("Obinslab", "Anne Pro 2", "Obinslab")]
    [InlineData("", "Fractal Design Scape", "Fractal Design")]
    [InlineData("SRGBmods.net", "Pico LED Controller", "SRGBmods")]
    [InlineData("", "SRGBMods LED Controller v1", "SRGBmods")]
    public void OpenRgb_card_brand_comes_from_the_catalog(string vendor, string name, string? expected)
    {
        var device = Mouse(vendor);
        device.Name = name;

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(new[] { device }, new NexusSettings(), isInit: true).Devices);

        Assert.Equal(expected, card.Brand);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Corsair", null, "Corsair")]
    [InlineData(null, "Corsair Vengeance", "Corsair")]
    public void Brand_lookup_accepts_a_null_vendor_or_name(string? vendor, string? name, string? expected)
    {
        Assert.Equal(expected, OpenRgbZoneSupport.BrandOf(vendor, name));
    }

    [Fact]
    public void Excluded_device_snapshot_without_a_name_still_lists()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbDetectorExclusions["openrgb-s-MS02"] =
            new OpenRgbDetectorExclusion { DeviceName = null!, DetectorName = null!, Vendor = "Corsair" };

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: true).Devices);

        Assert.Equal("Corsair", card.Brand);
    }

    [Fact]
    public void Keeb_cards_are_branded_hyte()
    {
        var cards = KeebLightingDeviceProvider.BuildCards("keeb", KeebKeyMap.Ansi, new NexusSettings());

        Assert.NotEmpty(cards);
        Assert.All(cards, card => Assert.Equal("HYTE", card.Brand));
    }

    // Web titles are brand plus card name, so the host brand stays right only while every zone name leads with its host.
    [Fact]
    public void Chained_product_zone_is_still_named_under_its_host()
    {
        var settings = new NexusSettings();
        var structure = MiniHubLightingDeviceProvider.BuildLedPortStructure(settings, "minihub", 3, 0);
        var product = HyteChainArtifacts.All[0];
        Assert.True(PortChainWriter.WireProduct(settings, structure.DeviceId, product.Key, 1000));

        var zone = Assert.Single(MiniHubLightingDeviceProvider.ResolveLedPortZones(settings, "minihub", 3, 0));

        Assert.False(zone.IsDefault);
        Assert.Equal($"{structure.Name} - {product.Name}", zone.Name);
        Assert.StartsWith("iBUYPOWER ", zone.Name);
    }

    [Fact]
    public void User_named_zone_is_still_named_under_its_host_and_keeps_the_host_brand()
    {
        var settings = new NexusSettings();
        settings.Devices.ZonePartitions["openrgb-s-MS01"] = new List<ZoneDef>
        {
            new() { Name = "Desk strip", Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = 4 } } },
        };

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(new[] { Mouse("Corsair") }, settings, isInit: true).Devices);

        Assert.Equal("Gaming Mouse - Desk strip", card.Name);
        Assert.Equal("Corsair", card.Brand);
    }

    [Fact]
    public void Renaming_a_card_keeps_its_brand()
    {
        var cards = OpenRgbZoneSupport.BuildCards(new[] { Mouse("Corsair") }, new NexusSettings(), isInit: true).Devices;

        LightingDeviceNames.Apply(cards, new Dictionary<string, string> { [cards[0].Id] = "Desk mouse" });

        Assert.Equal("Desk mouse", cards[0].Name);
        Assert.Equal("Corsair", cards[0].Brand);
    }

    private static RgbDevice Mouse(string vendor) => new()
    {
        Index = 0,
        Name = "Gaming Mouse",
        Vendor = vendor,
        Type = 6,
        LedCount = 4,
        Serial = "MS01",
        Zones = new() { new RgbZone { Name = "All", ZoneType = 0, LedCount = 4 } },
    };

    private static int? Hex(string value) =>
        int.TryParse(value.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
}
