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
        public IReadOnlyList<DeviceStructure> GetStructures()
        {
            var segment = new StructureSegment
            {
                Index = 0, Name = "Strimer", LedCount = LedCount, FrameLedCount = LedCount, MaxLedCount = LedCount,
            };
            Slv3LightingDeviceProvider.ApplyCatalogDefaults(segment, ProductKey, LedCount);
            var structure = new DeviceStructure { DeviceId = DeviceId, Name = "Lian Li Wireless", DeviceKey = "k" };
            structure.Segments.Add(segment);
            structure.DefaultZones.Add(new DefaultZoneDef
            {
                Id = CardId, Name = "Strimer", RawName = "Strimer", DeviceKey = "k", LegacyZoneIndex = -1,
                Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = LedCount } },
            });
            return new[] { structure };
        }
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
        // Six rows, not one linear row.
        Assert.Equal(6, layout.V.Distinct().Count());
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

    [Fact]
    public void Applied_mapping_still_wins_over_the_catalog_default()
    {
        var settings = new NexusSettings();
        var artifact = BuiltInMappingsCatalog.Find(ProductKey)!;
        settings.Devices.AppliedMappings[CardId] = PortChainWriter.AppliedRef(artifact);

        AssertCatalogGrid(Topology().ResolveCard(CardId, settings)!.Layout);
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
