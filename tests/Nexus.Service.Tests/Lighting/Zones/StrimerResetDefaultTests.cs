using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.Lighting.Zones;

/// <summary>
/// A Lian Li wireless Strimer whose applied catalog mapping was dropped (zone
/// reset or save) still resets to the product grid, and the defaults preview
/// agrees with the post-reset result.
/// </summary>
public class StrimerResetDefaultTests : IDisposable
{
    private const string DeviceId = "lianli-wireless:4ED271E566E1";
    private const string CardId = DeviceId + ":strimer";
    private const string ProductKey = "product:lianli-lian-li-strimer-wireless-gpu-3x8";
    private const int LedCount = 174;

    private readonly TempDir _dir = new();
    private readonly LightingEngine _engine = new();

    private sealed class FakeStructureSource : IDeviceStructureSource
    {
        public IReadOnlyList<DeviceStructure> GetStructures() => new[] { RealStructure(3) };
    }

    private static DeviceStructure RealStructure(int devType)
    {
        var fan = new Nexus.Service.Peripherals.LianLiWireless.Slv3FanInfo { Mac = "4ED271E566E1", DevType = devType };
        return Slv3LightingDeviceProvider.BuildStrimerStructure(fan, Slv3LightingDeviceProvider.StrimerLedCountFor((byte)devType));
    }

    private ZoneTopology Topology() => new(
        new IDeviceStructureSource[] { new FakeStructureSource() },
        new TestableConfigStore(_dir.At("settings.json")),
        _engine,
        new ContributorFrameLayouts());

    public void Dispose()
    {
        _engine.Dispose();
        _dir.Dispose();
    }

    private static MappingZone CatalogZone() => BuiltInMappingsCatalog.Find(ProductKey)!.Zones[0];

    private static void AssertCatalogGrid(ResolvedLedLayout layout)
    {
        var zone = CatalogZone();
        Assert.Equal(LedCount, layout.LedCount);
        foreach (var led in zone.Leds)
        {
            Assert.Equal(led.U, layout.U[led.I]);
            Assert.Equal(led.V, layout.V[led.I]);
        }
        // A grid, not one linear row.
        Assert.Equal(zone.Leds.Select(l => l.V).Distinct().Count(), layout.V.Distinct().Count());
        Assert.True(layout.V.Distinct().Count() > 1);
        Assert.Equal(zone.AspectRatio!.Value, layout.AspectRatio);
    }

    [Fact]
    public void Dropped_applied_mapping_plus_reset_lands_on_the_catalog_grid()
    {
        var settings = new NexusSettings();
        settings.Devices.ZoneLedCounts[DeviceId] = LedCount;
        settings.Devices.DeviceAspectRatios[DeviceId] = 2f;
        settings.Devices.DeviceLedOverrides[DeviceId] = new()
        {
            new SegmentLedOverride { Segment = 0, LedIndex = 3, U = 0.9f, V = 0.9f },
        };

        DevicesRoutes.ClearDeviceMapState(settings, DeviceId);

        AssertCatalogGrid(Topology().ResolveCard(CardId, settings)!.Layout);
    }

    [Fact]
    public void Defaults_preview_matches_the_result_after_reset()
    {
        var settings = new NexusSettings();
        settings.Devices.DeviceAspectRatios[DeviceId] = 2f;
        settings.Devices.DeviceLedOverrides[DeviceId] = new()
        {
            new SegmentLedOverride { Segment = 0, LedIndex = 3, U = 0.9f, V = 0.9f },
        };
        var topology = Topology();

        var preview = topology.ResolveCard(CardId, DevicesRoutes.DeviceMapDefaultsFacade(settings))!.Layout;
        DevicesRoutes.ClearDeviceMapState(settings, DeviceId);
        var result = topology.ResolveCard(CardId, settings)!.Layout;

        Assert.Equal(preview.U, result.U);
        Assert.Equal(preview.V, result.V);
        AssertCatalogGrid(result);
    }

    private static MappingArtifact DistinctMapping()
    {
        // A blank device key keeps Current() on the embedded copy instead of the live catalog entry.
        var clone = new MappingArtifact { Name = "distinct" };
        var zone = new MappingZone { ZoneIndex = 0, LedCount = LedCount, AspectRatio = 1.25f };
        for (var i = 0; i < LedCount; i++)
            zone.Leds.Add(new MappingLed { I = i, U = 0.5f, V = 0.5f });
        clone.Zones.Add(zone);
        return clone;
    }

    [Fact]
    public void Applied_mapping_wins_over_the_catalog_default()
    {
        var settings = new NexusSettings();
        settings.Devices.AppliedMappings[CardId] = PortChainWriter.AppliedRef(DistinctMapping());

        var layout = Topology().ResolveCard(CardId, settings)!.Layout;

        Assert.All(layout.U, u => Assert.Equal(0.5f, u));
        Assert.Equal(1.25f, layout.AspectRatio);
    }

    [Fact]
    public void Saved_aspect_ratio_beats_the_catalog_seed()
    {
        var settings = new NexusSettings();
        settings.Devices.DeviceAspectRatios[DeviceId] = 2f;

        Assert.Equal(2f, Topology().ResolveCard(CardId, settings)!.Layout.AspectRatio);
    }

    [Fact]
    public void Wired_one_zone_partition_with_the_mapping_dropped_resolves_to_the_catalog_grid()
    {
        var settings = new NexusSettings();
        settings.Devices.ZoneLedCounts[DeviceId] = LedCount;
        settings.Devices.ZonePartitions[DeviceId] = new List<ZoneDef>
        {
            new() { Name = "Strimer", Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = LedCount } } },
        };
        var zoneId = ZoneResolution.CustomZoneId(DeviceId, 0);

        AssertCatalogGrid(Topology().ResolveCard(zoneId, settings)!.Layout);
    }

    [Fact]
    public void Device_map_reports_the_catalog_aspect_after_reset_and_in_the_preview()
    {
        var settings = new NexusSettings();
        settings.Devices.DeviceAspectRatios[DeviceId] = 2f;
        var topology = Topology();
        var structure = topology.FindStructure(DeviceId)!;

        var saved = DevicesRoutes.BuildDeviceMapResponse(structure, settings, topology, reportDefaultAspect: true);
        var preview = DevicesRoutes.BuildDeviceMapResponse(structure, DevicesRoutes.DeviceMapDefaultsFacade(settings), topology, reportDefaultAspect: true);
        DevicesRoutes.ClearDeviceMapState(settings, DeviceId);
        var result = DevicesRoutes.BuildDeviceMapResponse(structure, settings, topology, reportDefaultAspect: true);

        Assert.Equal(2f, saved.AspectRatio);
        Assert.Equal(CatalogZone().AspectRatio!.Value, result.AspectRatio);
        Assert.Equal(result.AspectRatio, preview.AspectRatio);
    }

    [Theory]
    [InlineData(1, 116, 7.25f)]
    [InlineData(2, 132, 3.6667f)]
    [InlineData(3, 174, 4.8333f)]
    [InlineData(4, 88, 5.5f)]
    public void Built_strimer_structure_carries_the_catalog_defaults(int devType, int leds, float aspect)
    {
        var segment = RealStructure(devType).Segments[0];

        Assert.Equal(leds, segment.LedCount);
        Assert.Equal(leds, segment.DefaultU!.Length);
        Assert.Equal(leds, segment.DefaultV!.Length);
        Assert.Equal(aspect, segment.DefaultAspectRatio!.Value, 3);
    }

    [Fact]
    public void Count_mismatch_leaves_the_segment_without_defaults()
    {
        var segment = new StructureSegment { Index = 0, LedCount = 10, FrameLedCount = 10 };
        Slv3LightingDeviceProvider.ApplyCatalogDefaults(segment, ProductKey, 10);
        Assert.Null(segment.DefaultU);
        Assert.Null(segment.DefaultAspectRatio);
    }
}

/// <summary>
/// The device-map aspect fallback is device-agnostic: a lone zone reports its
/// applied mapping's aspect, a multi-zone partition reports none, and the
/// chain preview never reports a default (the editor would post it back as a
/// user ratio).
/// </summary>
public class DeviceMapDefaultAspectTests : IDisposable
{
    private const string DeviceId = "test:dev1";
    private const string ZoneId = DeviceId + ":main";

    private readonly TempDir _dir = new();
    private readonly LightingEngine _engine = new();

    private sealed class Source : IDeviceStructureSource
    {
        public IReadOnlyList<DeviceStructure> GetStructures()
        {
            var structure = new DeviceStructure { DeviceId = DeviceId, Name = "Dev", DeviceKey = "k" };
            structure.Segments.Add(new StructureSegment
            {
                Index = 0, Name = "Seg", LedCount = 8, FrameLedCount = 8, MaxLedCount = 8,
            });
            structure.DefaultZones.Add(new DefaultZoneDef
            {
                Id = ZoneId, Name = "Main", RawName = "Main", DeviceKey = "k", LegacyZoneIndex = -1,
                Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = 8 } },
            });
            return new[] { structure };
        }
    }

    private ZoneTopology Topology() => new(
        new IDeviceStructureSource[] { new Source() },
        new TestableConfigStore(_dir.At("settings.json")),
        _engine,
        new ContributorFrameLayouts());

    public void Dispose()
    {
        _engine.Dispose();
        _dir.Dispose();
    }

    private static NexusSettings WithMapping()
    {
        var zone = new MappingZone { ZoneIndex = 0, LedCount = 8, AspectRatio = 2.5f };
        for (var i = 0; i < 8; i++)
            zone.Leds.Add(new MappingLed { I = i, U = i / 7f, V = 0.5f });
        var artifact = new MappingArtifact { Name = "m" };
        artifact.Zones.Add(zone);
        var settings = new NexusSettings();
        settings.Devices.AppliedMappings[ZoneId] = PortChainWriter.AppliedRef(artifact);
        return settings;
    }

    [Fact]
    public void Single_zone_reports_its_applied_mapping_aspect_on_get()
    {
        var topology = Topology();
        var response = DevicesRoutes.BuildDeviceMapResponse(topology.FindStructure(DeviceId)!, WithMapping(), topology,
            reportDefaultAspect: true);
        Assert.Equal(2.5f, response.AspectRatio);
    }

    [Fact]
    public void Chain_preview_response_does_not_carry_the_default_aspect()
    {
        var topology = Topology();
        var response = DevicesRoutes.BuildDeviceMapResponse(topology.FindStructure(DeviceId)!, WithMapping(), topology);
        Assert.Equal(0f, response.AspectRatio);
    }

    [Fact]
    public void Multi_zone_partition_reports_no_aspect()
    {
        var settings = WithMapping();
        settings.Devices.ZonePartitions[DeviceId] = new List<ZoneDef>
        {
            new() { Name = "A", Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = 4 } } },
            new() { Name = "B", Slices = { new ZoneSlice { Segment = 0, Start = 4, Count = 4 } } },
        };
        settings.Devices.AppliedMappings[ZoneResolution.CustomZoneId(DeviceId, 0)] = settings.Devices.AppliedMappings[ZoneId];
        var topology = Topology();
        var response = DevicesRoutes.BuildDeviceMapResponse(topology.FindStructure(DeviceId)!, settings, topology,
            reportDefaultAspect: true);
        Assert.Equal(0f, response.AspectRatio);
    }
}
