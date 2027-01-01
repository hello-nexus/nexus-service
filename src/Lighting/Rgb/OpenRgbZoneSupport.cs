using System.Collections.Generic;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Zone structure and card emission for OpenRGB-backed devices. One
/// structure per controller; segments mirror the controller's zones.
/// Resizable is true only for split-motherboard headers (the single surface
/// our RESIZEZONE path can actually re-wire); every other controller zone is
/// fixed because nothing in the system changes its count, so partitions over
/// them are index-stable. Single-zone (and zoneless) controllers expose one
/// fixed segment covering the device. The default partition reproduces
/// today's cards exactly: per-header cards for split motherboards, one
/// whole-device card for everything else.
/// </summary>
public static class OpenRgbZoneSupport
{
    /// <summary>A multi-header motherboard, or a <see cref="IsPortController"/> device, which needs the same one-device-per-header model.</summary>
    public static bool IsSplitMotherboard(RgbDevice d)
        => d.Type == 0 ? d.Zones.Count > 1 : IsPortController(d);

    /// <summary>
    /// A non-motherboard controller whose every zone is user-sized (Thermaltake Riing,
    /// Corsair Lighting Node: each port reports 0 LEDs until it is resized), or a Commander Duo.
    /// </summary>
    public static bool IsPortController(RgbDevice d)
    {
        if (d.Zones.Count == 0)
            return false;
        foreach (var zone in d.Zones)
        {
            // Duo headers retain independent size overrides even when the firmware detected a strip.
            var duoHeader = d.Name == NexusCoolingProtocol.DuoName && zone.IsResizable;
            if (!(zone.IsUserSized || duoHeader) || !IsZoneResizable(zone.ZoneType))
                return false;
        }
        return true;
    }

    /// <summary>Caps a port controller's count at leds_max, which its driver never checks: the Riing packs every LED into one fixed-size HID report and overruns it.</summary>
    public static int ClampPortLedCount(RgbDevice d, int zoneIndex, int count)
    {
        if (d.Type == 0 || zoneIndex < 0 || zoneIndex >= d.Zones.Count)
            return count;
        var max = d.Zones[zoneIndex].LedsMax;
        return max > 0 && count > max ? (int)max : count;
    }

    /// <summary>
    /// Structures this physical controller contributes. A split motherboard is
    /// several DEVICES, one per ARGB header, not one device with several zones:
    /// a header is what a user wires a fan chain to, and a chain re-partitions
    /// only its own port. While all three headers shared a structure, any
    /// partition had to tile every header at once (the full-cover rule), so a
    /// chain on one silently constrained the others.
    ///
    /// The per-port device id is the id its card already had ("{stableId}-{z}"),
    /// so every per-card setting - counts, applied mappings, prefs, uncontrolled
    /// and disabled lists, canvas layout - keeps working untouched. Only the
    /// device-scoped dictionaries that used to hang off the parent need moving,
    /// which SplitMotherboardDeviceMigration does once.
    /// </summary>
    public static List<DeviceStructure> BuildStructures(RgbDevice d, NexusSettings settings)
    {
        var whole = BuildStructure(d, settings);
        if (!IsSplitMotherboard(d))
        {
            return new List<DeviceStructure> { whole };
        }

        var perPort = new List<DeviceStructure>(whole.Segments.Count);
        var baseOffset = 0;
        for (int z = 0; z < whole.Segments.Count; z++)
        {
            var segment = whole.Segments[z];
            var zone = whole.DefaultZones[z];
            var port = new DeviceStructure
            {
                DeviceId = zone.Id,
                Name = zone.Name,
                DeviceKey = zone.DeviceKey,
                // Frames, LED names and RESIZEZONE all address the board, not
                // the port; without these two the port's slices would resolve
                // against header 0 for every header.
                PhysicalDeviceId = whole.DeviceId,
                FrameBaseOffset = baseOffset,
            };
            baseOffset += segment.FrameLedCount;
            // The port owns a single segment, so its slices are segment 0 and a
            // chain partition never reaches past this header. Index stays
            // POSITIONAL: the device-map routes use it as the segment key for
            // ZoneOverrideContext.MapFromSegment and for the override list, so
            // putting the board's zone number here silently unmaps every LED
            // on headers past the first - and the save path then treats the
            // empty result as "no overrides" and deletes the stored ones. The
            // board zone number lives on the default zone's LegacyZoneIndex,
            // which is where the resize path reads it.
            port.Segments.Add(new StructureSegment
            {
                Index = 0,
                Name = segment.Name,
                LedCount = segment.LedCount,
                FrameLedCount = segment.FrameLedCount,
                Resizable = segment.Resizable,
                MaxLedCount = segment.MaxLedCount,
                ZoneType = segment.ZoneType,
            });
            port.DefaultZones.Add(new DefaultZoneDef
            {
                Id = zone.Id,
                Name = zone.Name,
                RawName = zone.RawName,
                DeviceKey = zone.DeviceKey,
                LegacyZoneIndex = zone.LegacyZoneIndex,
                Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = segment.LedCount } },
            });
            perPort.Add(port);
        }
        return perPort;
    }

    public static DeviceStructure BuildStructure(RgbDevice d, NexusSettings settings)
    {
        var baseId = d.StableId;
        var baseKey = DeviceKeyComputer.ForOpenRgbDevice(d);
        var split = IsSplitMotherboard(d);
        var zoneLedCounts = settings.Devices.ZoneLedCounts;

        var structure = new DeviceStructure
        {
            DeviceId = baseId,
            Name = d.Name,
            DeviceKey = baseKey,
            PhysicalDeviceId = baseId,
        };

        if (d.Zones.Count == 0)
        {
            structure.Segments.Add(new StructureSegment
            {
                Index = 0,
                Name = d.Name,
                LedCount = d.LedCount,
                FrameLedCount = d.LedCount,
                Resizable = false,
                ZoneType = "linear",
            });
        }
        else
        {
            for (int z = 0; z < d.Zones.Count; z++)
            {
                var zone = d.Zones[z];
                // Effective count: the persisted resize choice wins over what
                // OpenRGB keeps reporting (12V headers ignore RESIZEZONE on
                // the wire). Only split motherboards ever have persisted
                // entries; their keys are the legacy zone-card ids.
                var raw = zone.LedCount;
                var effective = split && zoneLedCounts.TryGetValue($"{baseId}-{z}", out var persisted)
                    ? persisted
                    : raw;
                structure.Segments.Add(new StructureSegment
                {
                    Index = z,
                    Name = string.IsNullOrWhiteSpace(zone.Name) ? $"Zone {z + 1}" : zone.Name,
                    LedCount = effective,
                    // What the zone holds in the device's color buffer: an
                    // effects-only zone reports its size but holds one LED, and
                    // counting its size here shifts every later header.
                    FrameLedCount = zone.BufferLedCount,
                    Resizable = split && IsZoneResizable(zone.ZoneType),
                    MaxLedCount = zone.LedsMax > int.MaxValue ? 0 : (int)zone.LedsMax,
                    ZoneType = ZoneTypeName(zone.ZoneType),
                });
            }
        }

        if (split)
        {
            for (int z = 0; z < structure.Segments.Count; z++)
            {
                structure.DefaultZones.Add(new DefaultZoneDef
                {
                    Id = $"{baseId}-{z}",
                    Name = BuildZoneName(d.Name, d.Zones[z].Name, z),
                    RawName = structure.Segments[z].Name,
                    DeviceKey = DeviceKeyComputer.ForZone(baseKey, z),
                    LegacyZoneIndex = z,
                    Slices = { new ZoneSlice { Segment = z, Start = 0, Count = structure.Segments[z].LedCount } },
                });
            }
        }
        else
        {
            var whole = new DefaultZoneDef
            {
                Id = baseId,
                Name = d.Name,
                RawName = "All",
                DeviceKey = baseKey,
                LegacyZoneIndex = -1,
            };
            foreach (var seg in structure.Segments)
            {
                whole.Slices.Add(new ZoneSlice { Segment = seg.Index, Start = 0, Count = seg.LedCount });
            }
            structure.DefaultZones.Add(whole);
        }

        return structure;
    }

    /// <summary>True when every card this device would emit is in the uncontrolled set, so the whole physical device should be left off direct mode / skipped on push. Mirrors the card-id derivation in <see cref="BuildCards"/>.</summary>
    public static bool IsFullyUncontrolled(RgbDevice d, NexusSettings settings)
    {
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        if (uncontrolled.Count == 0)
        {
            return false;
        }

        var baseId = d.StableId;
        var isSplitMotherboard = IsSplitMotherboard(d);
        var structure = BuildStructure(d, settings);
        var zones = ZoneResolution.Resolve(structure, settings);
        var isDefault = zones.Count > 0 && zones[0].IsDefault;

        if (isDefault && !isSplitMotherboard)
        {
            return uncontrolled.Contains(baseId);
        }

        if (isDefault)
        {
            if (d.Zones.Count == 0)
            {
                return false;
            }
            // Per PORT, not per board zone: a chained header emits one card per
            // link ("{base}-{z}:zN"), so testing the board's own zone ids here
            // never matched and the board stayed on direct mode with every card
            // handed over.
            foreach (var port in BuildStructures(d, settings))
            {
                foreach (var portZone in ZoneResolution.Resolve(port, settings))
                {
                    if (!uncontrolled.Contains(portZone.Id))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        if (zones.Count == 0)
        {
            return false;
        }
        foreach (var zone in zones)
        {
            if (!uncontrolled.Contains(zone.Id))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Caps are keyed by the owning device (the cards' ParentDeviceId, else the card id), so they survive re-partitioning.</summary>
    // The user's explicit choice wins; otherwise report the cap the bridge enforces by default, so the UI matches the wire.
    private static int? MaxRateFor(Dictionary<string, int> rates, string id, RgbDevice? d = null) =>
        !rates.TryGetValue(id, out var hz) ? d?.DefaultMaxRateHz : d?.MaxRateCeilingHz is int ceiling ? Math.Min(hz, ceiling) : hz;

    // Catalog vendor values that are chip makers, placeholders or model words, not retail brands.
    private static readonly HashSet<string> CatalogNonBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "Advanced", "Anne", "Debug", "ENE", "EVision", "Holtek", "LED", "Linux", "N5312A", "Np93", "Prism8", "QMK", "Sinowealth", "Winbond",
    };

    // Retail vendors OpenRGB reports that no catalog row lists as a vendor.
    private static readonly string[] ExtraBrands =
    {
        "A4Tech", "Blinkinlabs", "Govee", "Hator", "Lexip", "Obinslab", "Pulsar", "TeamGroup", "Wushi",
    };

    // OpenRGB vendor spellings mapped to the retail brand; each target is also a known brand.
    private static readonly Dictionary<string, string> BrandSpellings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ASUS"] = "ASUS",
        ["CLEVO Computers"] = "Clevo",
        ["CoolerMaster"] = "Cooler Master",
        ["Creative Labs"] = "Creative",
        ["Metadot"] = "Das Keyboard",
        ["NVIDIA"] = "NVIDIA",
        ["Pcspecialist"] = "PCSpecialist",
        ["SRGBmods"] = "SRGBmods",
        ["SRGBmods.net"] = "SRGBmods",
    };

    // Longest first, so the first whole-word match is the longest.
    private static readonly Lazy<string[]> KnownBrands = new(() =>
    {
        var brands = new HashSet<string>(BrandSpellings.Values, StringComparer.OrdinalIgnoreCase);
        brands.UnionWith(ExtraBrands);
        foreach (var row in AllSupportedDevices.All)
        {
            if (!CatalogNonBrands.Contains(row.Vendor))
            {
                brands.Add(row.Vendor);
            }
        }
        var ordered = new string[brands.Count];
        brands.CopyTo(ordered);
        Array.Sort(ordered, (x, y) => y.Length.CompareTo(x.Length));
        return ordered;
    });

    internal static string? BrandOf(string? vendor, string? cardName)
    {
        var fromName = LeadingBrand(cardName ?? "");
        if (fromName is not null)
        {
            return fromName;
        }
        var trimmed = vendor?.Trim() ?? "";
        return LeadingBrand(BrandSpellings.TryGetValue(trimmed, out var spelled) ? spelled : trimmed);
    }

    private static string? LeadingBrand(string text)
    {
        foreach (var brand in KnownBrands.Value)
        {
            if (text.StartsWith(brand, StringComparison.OrdinalIgnoreCase)
                && (text.Length == brand.Length || !char.IsLetterOrDigit(text[brand.Length])))
            {
                return brand;
            }
        }
        return null;
    }

    /// <summary>Full GetAll card emission; static and bridge-free so tests cover it with fake controller data.</summary>
    public static GetLightingDevicesResponse BuildCards(IReadOnlyList<RgbDevice> devices, NexusSettings settings, bool isInit)
    {
        var disabled = settings.Devices.DisabledLightingDevices;
        var prefs = settings.Devices.LightingDevicePrefs;
        var maxRates = settings.Devices.LightingMaxRates;
        var layouts = settings.Lighting.DeviceLayouts;
        var zoneLedCounts = settings.Devices.ZoneLedCounts;
        var exclusions = settings.Devices.OpenRgbDetectorExclusions;

        var result = new List<LightingDevice>(devices.Count);
        // Two independent slot counters so device cards and motherboard zone
        // strips get their own non-overlapping default grids on the canvas.
        int cardSlot = 0;
        int stripSlot = 0;
        // An excluded split board runs through the live per-header emission, so
        // its cards keep the ids, names and grouping they had while detected.
        var snapshotBoards = SnapshotSplitBoards(exclusions);
        var total = devices.Count + snapshotBoards.Count;
        for (int i = 0; i < total; i++)
        {
            var fromSnapshot = i >= devices.Count;
            var d = fromSnapshot ? snapshotBoards[i - devices.Count] : devices[i];
            var baseId = d.StableId;
            // Detector-excluded devices render from their persisted snapshot
            // instead; a live entry fetched before the exclusion's re-detect
            // would duplicate or shadow that card.
            if (!fromSnapshot && exclusions.Count > 0 && exclusions.ContainsKey(baseId))
                continue;
            var baseKey = DeviceKeyComputer.ForOpenRgbDevice(d);
            var conflictAppIds = Conflicts.ConflictDeviceOwnership.AppIdsForVendor(d.Vendor);
            var isSplitMotherboard = IsSplitMotherboard(d);
            var structure = BuildStructure(d, settings);
            var zones = ZoneResolution.Resolve(structure, settings);
            var isDefault = zones.Count > 0 && zones[0].IsDefault;

            if (isDefault && !isSplitMotherboard)
            {
                prefs.TryGetValue(baseId, out var pref);
                layouts.TryGetValue(baseId, out var layout);
                var (dx, dy, dw, dh) = OpenRgbLightingDeviceProvider.DefaultCardLayout(cardSlot, d);
                result.Add(new LightingDevice
                {
                    Brand = BrandOf(d.Vendor, d.Name),
                    Id = baseId,
                    DeviceKey = baseKey,
                    Name = d.Name,
                    Type = OpenRgbTypeName(d.Type),
                    IconType = OpenRgbTypeName(d.Type),
                    LedsOn = !disabled.Contains(baseId),
                    Brightness = pref?.Brightness ?? 100,
                    Hue = pref?.Hue ?? 0,
                    Saturation = pref?.Saturation ?? 1.0f,
                    RateCapSupported = true,
                    MaxRateHz = MaxRateFor(maxRates, baseId, d),
                    DefaultMaxRateHz = d.DefaultMaxRateHz,
                    MaxRateCeilingHz = d.MaxRateCeilingHz,
                    LedCount = d.LedCount,
                    EnabledLedCount = ZoneResolution.CountEnabled(structure, zones[0], baseId, d.LedCount, zones[0].LegacyZoneIndex, settings),
                    CanvasX = layout?.X ?? dx,
                    CanvasY = layout?.Y ?? dy,
                    CanvasW = layout?.W ?? dw,
                    CanvasH = layout?.H ?? dh,
                    CanvasRotation = NormalizeRotation(layout?.Rotation ?? 0),
                    DeviceId = baseId,
                    ZoneCustomizable = d.LedCount > 1,
                    ConflictAppIds = new List<string>(conflictAppIds),
                    LightingStopsVolumeDial = d.IsCorsairK70CoreSe,
                });
                cardSlot++;
                continue;
            }

            if (isSplitMotherboard)
            {
                // Every header is its own device, so the BOARD's own partition
                // means nothing here - only each port's does. Keyed on the
                // split alone rather than on isDefault so this never diverges
                // from the engine-frame path, which resolves ports the same
                // way; the two disagreeing lights the wrong LEDs silently.
                var portStructures = BuildStructures(d, settings);
                for (int z = 0; z < d.Zones.Count; z++)
                {
                    var zone = d.Zones[z];
                    var portId = $"{baseId}-{z}";
                    // A port resolves to one card normally and to one card per
                    // product once a chain is wired to it. They all report the
                    // port as their device, which is what makes the chain read
                    // as a single split card rather than unrelated siblings.
                    var portZones = z < portStructures.Count
                        ? ZoneResolution.Resolve(portStructures[z], settings)
                        : System.Array.Empty<ResolvedZone>();
                    foreach (var portZone in portZones)
                    {
                    var zoneId = portZone.Id;
                    prefs.TryGetValue(zoneId, out var pref);
                    layouts.TryGetValue(zoneId, out var layout);
                    // Trust the user's persisted choice over OpenRGB's
                    // reported count (12V headers ignore ResizeZone).
                    var effectiveLedCount = portZone.IsDefault
                        ? (zoneLedCounts.TryGetValue(zoneId, out var persistedCount) ? persistedCount : zone.LedCount)
                        : portZone.LedCount;
                    // Must be the hint the render path resolves this card with,
                    // or the card's enabled count disagrees with what lights.
                    var zoneHint = portZone.IsDefault ? portZone.LegacyZoneIndex : portZone.Ordinal;
                    var (sx, sy, sw, sh) = OpenRgbLightingDeviceProvider.DefaultStripLayout(stripSlot);
                    result.Add(new LightingDevice
                    {
                        Brand = BrandOf(d.Vendor, d.Name),
                        Id = zoneId,
                        DeviceKey = portZone.IsDefault ? DeviceKeyComputer.ForZone(baseKey, z) : portZone.DeviceKey,
                        Name = portZone.IsDefault ? BuildZoneName(d.Name, zone.Name, z) : portZone.Name,
                        Type = OpenRgbTypeName(d.Type),
                        IconType = OpenRgbTypeName(d.Type),
                        LedsOn = !disabled.Contains(zoneId),
                        Brightness = pref?.Brightness ?? 100,
                        Hue = pref?.Hue ?? 0,
                        Saturation = pref?.Saturation ?? 1.0f,
                        RateCapSupported = true,
                        MaxRateHz = MaxRateFor(maxRates, baseId, d),
                        DefaultMaxRateHz = d.DefaultMaxRateHz,
                        MaxRateCeilingHz = d.MaxRateCeilingHz,
                        LedCount = effectiveLedCount,
                        EnabledLedCount = ZoneResolution.CountEnabled(portStructures[z], portZone, zoneId, effectiveLedCount, zoneHint, settings),
                        CanvasX = layout?.X ?? sx,
                        CanvasY = layout?.Y ?? sy,
                        CanvasW = layout?.W ?? sw,
                        CanvasH = layout?.H ?? sh,
                        CanvasRotation = NormalizeRotation(layout?.Rotation ?? 0),
                        ParentDeviceId = baseId,
                        // The hint, not the header: MappingApplyService reads
                        // this to pick the artifact zone, and it has to pick
                        // the one the render path resolved.
                        ZoneIndex = zoneHint,
                        ZoneType = ZoneTypeName(zone.ZoneType),
                        // Only a zone owning the whole header may resize it. A
                        // chain link starts at 0 like a whole-port zone does,
                        // so without the count check every link would offer an
                        // LED-count editor that the resize path then refuses.
                        ZoneResizable = ZoneResolution.WholeResizableSegment(portStructures[z], portZone, settings) >= 0,
                        // Each header is its own device now, so the card points
                        // at the port structure rather than the controller. The
                        // rail still groups it under the board through
                        // ParentDeviceId, and the LED map editor resolves the
                        // port instead of a device that owns every header.
                        DeviceId = portId,
                        ZoneCustomizable = true,
                        ConflictAppIds = new List<string>(conflictAppIds),
                    });
                    stripSlot++;
                    }
                }
                continue;
            }

            // Custom partition on a whole device - one card per user zone.
            foreach (var zone in zones)
            {
                prefs.TryGetValue(zone.Id, out var pref);
                layouts.TryGetValue(zone.Id, out var layout);
                var (zx, zy, zw, zh) = OpenRgbLightingDeviceProvider.DefaultCardLayout(cardSlot);
                var wholeResizable = ZoneResolution.WholeResizableSegment(structure, zone, settings);
                result.Add(new LightingDevice
                {
                    Brand = BrandOf(d.Vendor, d.Name),
                    Id = zone.Id,
                    DeviceKey = "",
                    Name = zone.Name,
                    Type = OpenRgbTypeName(d.Type),
                    IconType = OpenRgbTypeName(d.Type),
                    LedsOn = !disabled.Contains(zone.Id),
                    Brightness = pref?.Brightness ?? 100,
                    Hue = pref?.Hue ?? 0,
                    Saturation = pref?.Saturation ?? 1.0f,
                    RateCapSupported = true,
                    MaxRateHz = MaxRateFor(maxRates, baseId, d),
                    DefaultMaxRateHz = d.DefaultMaxRateHz,
                    MaxRateCeilingHz = d.MaxRateCeilingHz,
                    LedCount = zone.LedCount,
                    EnabledLedCount = ZoneResolution.CountEnabled(structure, zone, zone.Id, zone.LedCount, zone.Ordinal, settings),
                    CanvasX = layout?.X ?? zx,
                    CanvasY = layout?.Y ?? zy,
                    CanvasW = layout?.W ?? zw,
                    CanvasH = layout?.H ?? zh,
                    CanvasRotation = NormalizeRotation(layout?.Rotation ?? 0),
                    ParentDeviceId = baseId,
                    ZoneIndex = zone.Ordinal,
                    ZoneType = ZoneCardType(structure, zone),
                    ZoneResizable = wholeResizable >= 0,
                    DeviceId = baseId,
                    ZoneCustomizable = true,
                    ConflictAppIds = new List<string>(conflictAppIds),
                    LightingStopsVolumeDial = d.IsCorsairK70CoreSe,
                });
                cardSlot++;
            }
        }

        // Detector-excluded devices: the hardware is deliberately undetected
        // (denylisted in the daemon's config), so the card renders from the
        // snapshot taken at exclusion time. Controlled=false is stamped by the
        // composite provider - the base id stays in the uncontrolled list for
        // as long as the exclusion exists - and toggling the card back on
        // lifts the exclusion via the bridge's reconcile pass. Sorted so the
        // default canvas slots stay stable across calls.
        if (exclusions.Count > 0)
        {
            var keys = new List<string>(exclusions.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var snap = exclusions[key];
                if (SnapshotSplitBoard(key, snap) is not null)
                    continue;
                // Pre-map snapshots kept the device name in DetectorName.
                var snapName = string.IsNullOrEmpty(snap.DeviceName) ? snap.DetectorName : snap.DeviceName;
                var snapDevice = new RgbDevice
                {
                    Name = snapName,
                    Vendor = snap.Vendor,
                    Serial = snap.Serial,
                    Location = snap.Location,
                    Type = snap.Type,
                    LedCount = snap.LedCount,
                };
                prefs.TryGetValue(key, out var pref);
                layouts.TryGetValue(key, out var layout);
                var (dx, dy, dw, dh) = OpenRgbLightingDeviceProvider.DefaultCardLayout(cardSlot);
                result.Add(new LightingDevice
                {
                    Brand = BrandOf(snap.Vendor, snapName),
                    Id = key,
                    DeviceKey = DeviceKeyComputer.ForOpenRgbDevice(snapDevice),
                    Name = snapName,
                    Type = OpenRgbTypeName(snap.Type),
                    IconType = OpenRgbTypeName(snap.Type),
                    LedsOn = !disabled.Contains(key),
                    Brightness = pref?.Brightness ?? 100,
                    Hue = pref?.Hue ?? 0,
                    Saturation = pref?.Saturation ?? 1.0f,
                    RateCapSupported = true,
                    MaxRateHz = MaxRateFor(maxRates, key, snapDevice),
                    DefaultMaxRateHz = snapDevice.DefaultMaxRateHz,
                    MaxRateCeilingHz = snapDevice.MaxRateCeilingHz,
                    LedCount = snap.LedCount,
                    EnabledLedCount = snap.LedCount,
                    CanvasX = layout?.X ?? dx,
                    CanvasY = layout?.Y ?? dy,
                    CanvasW = layout?.W ?? dw,
                    CanvasH = layout?.H ?? dh,
                    CanvasRotation = NormalizeRotation(layout?.Rotation ?? 0),
                    DeviceId = key,
                    ZoneCustomizable = false,
                    ConflictAppIds = Conflicts.ConflictDeviceOwnership.AppIdsForVendor(snap.Vendor),
                    LightingStopsVolumeDial = snapDevice.IsCorsairK70CoreSe,
                });
                cardSlot++;
            }
        }

        return new GetLightingDevicesResponse
        {
            IsInit = isInit,
            Devices = result,
        };
    }

    private static List<RgbDevice> SnapshotSplitBoards(Dictionary<string, OpenRgbDetectorExclusion> exclusions)
    {
        var boards = new List<RgbDevice>();
        if (exclusions.Count == 0)
            return boards;
        var keys = new List<string>(exclusions.Keys);
        keys.Sort(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (SnapshotSplitBoard(key, exclusions[key]) is { } board)
                boards.Add(board);
        }
        return boards;
    }

    /// <summary>The snapshot rebuilt as a split motherboard, or null when it is not one (or predates zone snapshots) and renders as a single card.</summary>
    private static RgbDevice? SnapshotSplitBoard(string key, OpenRgbDetectorExclusion snap)
    {
        if (snap.Zones is null)
            return null;
        var board = new RgbDevice
        {
            Name = string.IsNullOrEmpty(snap.DeviceName) ? snap.DetectorName : snap.DeviceName,
            Vendor = snap.Vendor,
            Serial = snap.Serial,
            Location = snap.Location,
            Type = snap.Type,
            LedCount = snap.LedCount,
        };
        foreach (var z in snap.Zones)
        {
            board.Zones.Add(new RgbZone { Name = z.Name, ZoneType = z.ZoneType, LedCount = z.LedCount, LedsMin = z.LedsMin, LedsMax = z.LedsMax, Flags = z.Flags });
        }
        // A Linux i2c board excluded after its keys moved is keyed by its bus-less id.
        board.DropsBusNumber = OpenRgbSmbusIds.BuslessId(board) == key;
        return IsSplitMotherboard(board) && board.StableId == key ? board : null;
    }

    /// <summary>Card zone type for a custom zone: the shared segment type when uniform, else "linear".</summary>
    private static string ZoneCardType(DeviceStructure structure, ResolvedZone zone)
    {
        string? type = null;
        foreach (var slice in zone.Slices)
        {
            if (slice.Segment < 0 || slice.Segment >= structure.Segments.Count)
                continue;
            var t = structure.Segments[slice.Segment].ZoneType;
            if (type is null)
                type = t;
            else if (type != t)
                return "linear";
        }
        return type ?? "linear";
    }

    public static string BuildZoneName(string deviceName, string zoneName, int zoneIndex)
    {
        if (!string.IsNullOrWhiteSpace(zoneName))
        {
            return $"{deviceName} - {zoneName}";
        }
        return $"{deviceName} - Zone {zoneIndex + 1}";
    }

    public static string ZoneTypeName(uint t) => t switch
    {
        0 => "single",
        1 => "linear",
        2 => "matrix",
        _ => "unknown",
    };

    /// <summary>
    /// Single (12V RGB) and Linear (5V ARGB) motherboard zones are both
    /// user-resizable; matrix zones have a fixed layout. See the original
    /// rationale on <see cref="OpenRgbLightingDeviceProvider"/>.
    /// </summary>
    public static bool IsZoneResizable(uint zoneType) => zoneType == 0 || zoneType == 1;

    /// <summary>
    /// OpenRGB device type enum to human-readable string. Mirrors the names
    /// in OpenRGB's RGBController.h DEVICE_TYPE enum.
    /// </summary>
    public static string OpenRgbTypeName(uint type) => type switch
    {
        0 => "motherboard",
        1 => "dram",
        2 => "gpu",
        3 => "cooler",
        4 => "ledstrip",
        5 => "keyboard",
        6 => "mouse",
        7 => "mousemat",
        8 => "headset",
        9 => "headset_stand",
        10 => "gamepad",
        11 => "light",
        12 => "speaker",
        13 => "virtual",
        14 => "storage",
        15 => "case",
        16 => "microphone",
        17 => "accessory",
        _ => "unknown",
    };

    /// <summary>Persisted rotation folded into 0..359 degrees.</summary>
    public static int NormalizeRotation(int rotation) => ((rotation % 360) + 360) % 360;
}
