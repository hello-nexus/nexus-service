using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals.LianLiFlex;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

/// <summary>
/// Exposes every SLV3 wireless fan chain currently bound to this host as a
/// lighting device with inner/outer ring zones, mirroring
/// <see cref="LianLiLightingDeviceProvider"/> for the wired hub. One device
/// per bound MAC (identity is the MAC, stable across rebinds and rx_type
/// slot reassignment - never the dynamically-assigned slot). Unlike the
/// wired hub there is no fixed port range or mirror/combine composition:
/// each bound chain is already a natural 1:1 device, so this provider does
/// not implement IComposableHubSource.
///
/// The family's wire LED count per fan (Slv3Protocol.LedsPerFanFor) is split
/// into two equal zones: the first half of each fan's wire indices, then the
/// last half. SL fans light edge bars, not rings: per fan the wire runs the
/// top V-shaped bar, the top edge line, the bottom bar and the bottom edge
/// line, each left to right, so the halves are the "Top" and "Bottom" zones.
/// Camera-mapped on SL V3 LCD; the LED-only SL V3 is assumed to share it.
/// Other families keep the concentric ring approximation.
///
/// A bound Strimer Wireless cable is a device of its own on the same link:
/// one fixed segment holding the whole cable (Slv3Protocol.StrimerGeometryFor),
/// pre-wired on first sight with its catalog product the way the Nollie 32
/// pre-wires its Strimer ports, so the card carries the cable's LED map. It
/// reports no fans, so it never goes through the fan path.
/// </summary>
public sealed class Slv3LightingDeviceProvider : ILightingDeviceProvider, ILightingFrameContributor, IDeviceStructureSource
{
    public const int InnerSegment = 0;
    public const int OuterSegment = 1;

    /// <summary>Logical group label for card layout; matches the device-handler id ("lianli-wireless") used elsewhere.</summary>
    public const string GroupId = "lianli-wireless";

    // Concentric ring radii in canvas-normalised units, matching LianLiZoneSupport's convention.
    private const float InnerRadius = 0.24f;
    private const float OuterRadius = 0.42f;

    private readonly Slv3Hub _hub;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private string _lastSignature = "";
    private readonly Dictionary<string, DeviceFrame> _frameCache = new();

    public Slv3LightingDeviceProvider(Slv3Hub hub, IConfigStore store, Np50IdentifyTracker identify)
    {
        _hub = hub;
        _store = store;
        _identify = identify;
    }

    public bool IsConnected => _hub.IsConnected;

    public event Action? DevicesChanged;

    /// <summary>
    /// Called by the connection worker each poll tick. Fires
    /// <see cref="DevicesChanged"/> only when the set of bound fan chains (or
    /// a chain's fan count) changes, so the bridge rebuilds frame mappings
    /// without churning on every RPM/telemetry tick.
    /// </summary>
    public void OnHubStateUpdated()
    {
        MigrateFlexZones();
        MigrateLancool217();
        var sig = BuildSignature();
        if (sig == _lastSignature) return;
        _lastSignature = sig;
        WireNewStrimers();
        try { DevicesChanged?.Invoke(); } catch { /* swallow subscriber failures */ }
    }

    // First sight of a bound SL-INF Flex chain moves its saved zone data to the real zones.
    private void MigrateFlexZones()
    {
        List<string>? pending = null;
        var done = _store.Load().Devices.LianLiWireless.FlexZonesMigrated;
        foreach (var fan in _hub.State.Fans)
        {
            if (fan.BoundToUs && !fan.Stale && fan.FanCount > 0 && FlexFamilyOf(fan) == FlexFamily.SlInfFlex
                && !done.Contains(fan.Mac, StringComparer.OrdinalIgnoreCase))
            {
                (pending ??= new()).Add(fan.Mac);
            }
        }
        if (pending is null) return;
        _store.Update(s =>
        {
            foreach (var mac in pending)
            {
                if (Slv3FlexZoneMigration.Apply(s, mac))
                {
                    ServiceLog.Info($"[lianli-wireless] {mac}: saved zone data moved to Center/Inner/Outer");
                }
            }
        });
    }

    // First sight of a bound LANCOOL 217 chain clears what the old two-ring fan build saved for it.
    private void MigrateLancool217()
    {
        List<string>? pending = null;
        var done = _store.Load().Devices.LianLiWireless.Lancool217Migrated;
        foreach (var fan in _hub.State.Fans)
        {
            if (fan.BoundToUs && !fan.Stale && Slv3Protocol.IsLancool217DevType((byte)fan.DevType)
                && !done.Contains(fan.Mac, StringComparer.OrdinalIgnoreCase))
            {
                (pending ??= new()).Add(fan.Mac);
            }
        }
        if (pending is null) return;
        _store.Update(s =>
        {
            foreach (var mac in pending)
            {
                if (Slv3Lancool217Migration.Apply(s, mac))
                {
                    ServiceLog.Info($"[lianli-wireless] {mac}: saved two-ring state cleared for the LANCOOL 217 device");
                }
            }
        });
    }

    // First sight of a bound Strimer wires its catalog product to the cable:
    // one zone, the product's LED map applied. ZoneLedCounts is the seeded
    // marker here as on the Nollie, written even when the product cannot be
    // wired so the seed runs once; a cable the user has since reset or
    // re-partitioned is left alone.
    private void WireNewStrimers()
    {
        List<(string DeviceId, string Key, int LedCount)>? cables = null;
        foreach (var fan in _hub.State.Fans)
        {
            if (!fan.BoundToUs || !Slv3Protocol.IsStrimerDevType((byte)fan.DevType)) continue;
            var ledCount = StrimerLedCountFor((byte)fan.DevType);
            if (ledCount <= 0) continue;
            (cables ??= new()).Add((DeviceIdFor(fan.Mac), StrimerProductKeyFor((byte)fan.DevType), ledCount));
        }
        if (cables is null) return;
        var seeded = _store.Load().Devices.ZoneLedCounts;
        var pending = false;
        foreach (var cable in cables)
        {
            if (!seeded.ContainsKey(cable.DeviceId)) { pending = true; break; }
        }
        if (!pending) return;
        _store.Update(s =>
        {
            foreach (var (deviceId, key, ledCount) in cables)
            {
                if (s.Devices.ZoneLedCounts.ContainsKey(deviceId)) continue;
                if (PortChainWriter.WireProduct(s, deviceId, key, ledCount))
                {
                    ServiceLog.Info($"[lianli-wireless] pre-wired {deviceId} as {key}");
                }
                else
                {
                    s.Devices.ZoneLedCounts[deviceId] = ledCount;
                    ServiceLog.Warn($"[lianli-wireless] {deviceId}: catalog product {key} not wired, cable left as one zone");
                }
            }
        });
    }

    /// <summary>The chain plays its motherboard input: the saved choice, or with none saved, what the chain reports.</summary>
    internal static bool PlaysMotherboardArgb(Slv3FanInfo fan, IReadOnlyDictionary<string, LianLiWirelessChainLighting> chains) =>
        (chains.TryGetValue(fan.Mac, out var chain) ? chain.MotherboardArgb : null) ?? fan.PlayingMotherboardArgb;

    private string BuildSignature()
    {
        if (!_hub.IsConnected) return "disconnected";
        var sb = new System.Text.StringBuilder("connected");
        var settings = _store.Load();
        var chains = settings.Devices.LianLiWireless.Chains;
        foreach (var fan in _hub.State.Fans)
        {
            if (!fan.BoundToUs) continue;
            var argb = PlaysMotherboardArgb(fan, chains) ? ":argb" : "";
            if (FlexFamilyOf(fan) == FlexFamily.TlFlex && settings.Devices.FlexUnits.TryGetValue(fan.Mac, out var flexLook) && flexLook.UpDownSwap)
            {
                argb += ":swap";
            }
            // FanType is part of the signature because the family sets the LED
            // count: a chain first seen with a starved beacon (fans_type all 0,
            // Unknown family) rebuilds once the real subtype arrives. DevType
            // tells a Strimer (and its lane geometry) from a fan chain.
            sb.Append('|').Append(fan.Mac).Append(argb).Append(':').Append(fan.FanCount).Append(':').Append(fan.FanType).Append(':').Append(fan.DevType);
        }
        return sb.ToString();
    }

    // ── ILightingDeviceProvider ──

    public GetLightingDevicesResponse GetAll()
    {
        var resp = new GetLightingDevicesResponse { IsInit = true };
        if (!_hub.IsConnected) return resp;
        var settings = _store.Load();
        var slot = 0;
        // Chains playing the motherboard input keep cards that only point at the device page, after the
        // driven chains so their default slots still match BuildFrames.
        foreach (var playsArgb in new[] { false, true })
        {
            var reason = playsArgb ? LightingDevice.ReasonArgbInput : null;
            foreach (var structure in BuildStructures(playsArgb))
            {
                var iconType = IsStrimerStructure(structure) || IsLancool217Structure(structure) ? "ledstrip" : IsHydroShiftStructure(structure) ? "cooler" : "fan";
                foreach (var zone in ZoneResolution.Resolve(structure, settings))
                {
                    resp.Devices.Add(BuildCard(structure, zone, slot++, settings, iconType, reason));
                }
            }
        }
        return resp;
    }

    private static LightingDevice BuildCard(DeviceStructure structure, ResolvedZone zone, int slot, NexusSettings settings, string iconType, string? devicePageReason)
    {
        var disabled = settings.Devices.DisabledLightingDevices;
        var prefs = settings.Devices.LightingDevicePrefs;
        var layouts = settings.Lighting.DeviceLayouts;

        var isOn = true;
        for (var i = 0; i < disabled.Count; i++)
        {
            if (disabled[i] == zone.Id) { isOn = false; break; }
        }
        prefs.TryGetValue(zone.Id, out var pref);
        var (defX, defY, defW, defH) = DefaultLayout(slot);
        layouts.TryGetValue(zone.Id, out var layout);
        return new LightingDevice
        {
            Id = zone.Id,
            DeviceKey = zone.DeviceKey,
            Name = zone.Name,
            Type = "ledstrip",
            IconType = iconType,
            LedsOn = isOn,
            Brightness = pref?.Brightness ?? 100,
            Hue = pref?.Hue ?? 0f,
            Saturation = pref?.Saturation ?? 1f,
            LedCount = zone.LedCount,
            EnabledLedCount = ZoneResolution.CountEnabled(structure, zone, zone.Id, zone.LedCount, zoneHint: 0, settings),
            CanvasX = layout?.X ?? defX,
            CanvasY = layout?.Y ?? defY,
            CanvasW = layout?.W ?? defW,
            CanvasH = layout?.H ?? defH,
            CanvasRotation = ((((layout?.Rotation ?? 0) % 360) + 360) % 360),
            ParentDeviceId = GroupId,
            ZoneIndex = zone.Ordinal,
            ZoneType = "linear",
            ZoneResizable = false,
            DeviceId = structure.DeviceId,
            ZoneCustomizable = true,
            DevicePageReason = devicePageReason,
        };
    }

    public void SetDisabled(IReadOnlyList<string> ids) => _store.Update(s =>
    {
        s.Devices.DisabledLightingDevices = new List<string>(ids);
    });

    public void SetPower(string id, bool on) => _store.Update(s =>
    {
        var current = s.Devices.DisabledLightingDevices;
        if (on)
        {
            if (!current.Contains(id)) return;
            var next = new List<string>(current.Count);
            foreach (var x in current)
            {
                if (x != id) next.Add(x);
            }
            s.Devices.DisabledLightingDevices = next;
        }
        else
        {
            if (current.Contains(id)) return;
            var next = new List<string>(current.Count + 1);
            next.AddRange(current);
            next.Add(id);
            s.Devices.DisabledLightingDevices = next;
        }
    });

    public void SetBrightness(string id, int brightness) => _store.Update(s =>
    {
        if (!s.Devices.LightingDevicePrefs.TryGetValue(id, out var pref))
        {
            pref = new LightingDevicePreference();
            s.Devices.LightingDevicePrefs[id] = pref;
        }
        pref.Brightness = Math.Clamp(brightness, 0, 100);
    });

    public void SetHue(string id, float hue) => _store.Update(s =>
    {
        if (!s.Devices.LightingDevicePrefs.TryGetValue(id, out var pref))
        {
            pref = new LightingDevicePreference();
            s.Devices.LightingDevicePrefs[id] = pref;
        }
        pref.Hue = hue;
    });

    public void SetSaturation(string id, float saturation) => _store.Update(s =>
    {
        if (!s.Devices.LightingDevicePrefs.TryGetValue(id, out var pref))
        {
            pref = new LightingDevicePreference();
            s.Devices.LightingDevicePrefs[id] = pref;
        }
        pref.Saturation = saturation;
    });

    // Ring LED counts are fan-derived, not separately editable.
    public void SetZoneLedCount(string id, int count) { }

    public void Identify(string id, int durationMs) => _identify.Schedule(id, durationMs);

    // ── IDeviceStructureSource ──

    public IReadOnlyList<DeviceStructure> GetStructures()
    {
        if (!_hub.IsConnected) return Array.Empty<DeviceStructure>();
        return BuildStructures();
    }

    // ── ILightingFrameContributor ──

    public IReadOnlyList<DeviceFrame> BuildFrames(int startingIndex)
    {
        if (!_hub.IsConnected) return Array.Empty<DeviceFrame>();

        var settings = _store.Load();
        var layouts = settings.Lighting.DeviceLayouts;
        var frames = new List<DeviceFrame>();
        var idx = startingIndex;
        var slot = 0;
        foreach (var structure in BuildStructures())
        {
            foreach (var zone in ZoneResolution.Resolve(structure, settings))
            {
                frames.Add(BuildOrReuseFrame(zone.Id, zone.FrameLedCount, slot++, layouts, ref idx));
            }
        }

        if (_frameCache.Count > frames.Count)
        {
            var live = new HashSet<string>(frames.Count);
            foreach (var f in frames)
            {
                live.Add(f.Id);
            }
            var stale = new List<string>();
            foreach (var k in _frameCache.Keys)
            {
                if (!live.Contains(k)) stale.Add(k);
            }
            foreach (var k in stale)
            {
                _frameCache.Remove(k);
            }
        }
        return frames;
    }

    private DeviceFrame BuildOrReuseFrame(
        string id, int ledCount, int slot,
        IReadOnlyDictionary<string, DeviceLayout> layouts,
        ref int idx)
    {
        var (defX, defY, defW, defH) = DefaultLayout(slot);
        layouts.TryGetValue(id, out var layout);
        var rot = ((((layout?.Rotation ?? 0) % 360) + 360) % 360);
        var thisIdx = idx++;

        if (_frameCache.TryGetValue(id, out var existing)
            && existing.Index == thisIdx
            && existing.LedCount == ledCount)
        {
            existing.X = layout?.X ?? defX;
            existing.Y = layout?.Y ?? defY;
            existing.W = layout?.W ?? defW;
            existing.H = layout?.H ?? defH;
            existing.Rotation = rot;
            return existing;
        }

        var frame = new DeviceFrame(
            index: thisIdx,
            id: id,
            ledCount: ledCount,
            x: layout?.X ?? defX,
            y: layout?.Y ?? defY,
            w: layout?.W ?? defW,
            h: layout?.H ?? defH,
            rotation: rot);
        _frameCache[id] = frame;
        return frame;
    }

    /// <summary>Stable per-fan device id: the MAC survives rebinds and rx_type slot reassignment, unlike either.</summary>
    public static string DeviceIdFor(string macHex) => $"lianli-wireless:{macHex}";

    /// <summary>Strips the device id prefix back to the fan's MAC hex, or "" if it is not one of ours.</summary>
    public static string MacFromDeviceId(string deviceId)
    {
        const string prefix = "lianli-wireless:";
        return deviceId.StartsWith(prefix, StringComparison.Ordinal) ? deviceId[prefix.Length..] : "";
    }

    /// <summary>Every currently-bound chain the engine drives, as a partitionable structure. Skips a chain with no LEDs to build.</summary>
    internal List<DeviceStructure> BuildStructures() => BuildStructures(playsArgb: false);

    /// <summary>The bound chains whose motherboard input choice equals <paramref name="playsArgb"/>; true yields the cards-only set the engine never drives.</summary>
    private List<DeviceStructure> BuildStructures(bool playsArgb)
    {
        var structures = new List<DeviceStructure>();
        var settings = _store.Load();
        var chains = settings.Devices.LianLiWireless.Chains;
        foreach (var fan in _hub.State.Fans)
        {
            if (ExclusionReason(fan, chains, playsArgb) is not null) continue;
            if (Slv3Protocol.IsStrimerDevType((byte)fan.DevType))
            {
                structures.Add(BuildStrimerStructure(fan, StrimerLedCountFor((byte)fan.DevType)));
                continue;
            }
            if (Slv3Protocol.IsHydroShiftDevType((byte)fan.DevType))
            {
                structures.Add(BuildHydroShiftStructure(fan));
                continue;
            }
            if (Slv3Protocol.IsLancool217DevType((byte)fan.DevType))
            {
                structures.Add(BuildLancool217Structure(fan));
                continue;
            }
            structures.Add(BuildStructure(fan, settings.Devices.FlexUnits.TryGetValue(fan.Mac, out var look) && look.UpDownSwap));
        }
        return structures;
    }

    /// <summary>The single filter behind <see cref="BuildStructures()"/>: why a chain gets no structure, or null when it gets one.</summary>
    internal static string? ExclusionReason(Slv3FanInfo fan, IReadOnlyDictionary<string, LianLiWirelessChainLighting> chains, bool playsArgb = false)
    {
        if (!fan.BoundToUs) return "BoundToUs=false";
        // A chain playing its motherboard ARGB input is not engine driven.
        if (PlaysMotherboardArgb(fan, chains) != playsArgb) return playsArgb ? "not on its motherboard ARGB input" : "on its motherboard ARGB input";
        if (Slv3Protocol.IsStrimerDevType((byte)fan.DevType))
        {
            return StrimerLedCountFor((byte)fan.DevType) > 0 ? null : "strimer LED count unknown";
        }
        if (Slv3Protocol.IsHydroShiftDevType((byte)fan.DevType) || Slv3Protocol.IsLancool217DevType((byte)fan.DevType)) return null;
        return fan.FanCount <= 0 ? "FanCount<=0" : null;
    }

    // Community mappings pool and auto-apply by card DeviceKey, which the
    // default zone's card carries (a pre-wired custom zone has none), so each
    // cable model gets its own key; the shared prefix is what marks a Strimer.
    private static readonly string StrimerDeviceKeyPrefix =
        DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-strimer");

    private static string StrimerDeviceKeyFor(byte devType) => $"{StrimerDeviceKeyPrefix}-{devType}";

    /// <summary>
    /// Stock layout of a Strimer from its catalog product, so a cable whose
    /// applied mapping was dropped by a zone reset or save still resets to the
    /// product grid instead of one linear row. Unchanged when the product is
    /// unknown or its LED count differs from the cable's.
    /// </summary>
    internal static void ApplyCatalogDefaults(StructureSegment segment, string productKey, int ledCount)
    {
        // BuildStructures runs every frame tick; the result is immutable
        // per product and consumers clone, so one shared copy is safe.
        var defaults = CatalogDefaults.GetOrAdd((productKey, ledCount), static k => ComputeCatalogDefaults(k.Key, k.Count));
        if (defaults is not { } d) return;
        segment.DefaultU = d.U;
        segment.DefaultV = d.V;
        segment.DefaultAspectRatio = d.Aspect;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Key, int Count), (float[] U, float[] V, float? Aspect)?> CatalogDefaults = new();

    private static (float[] U, float[] V, float? Aspect)? ComputeCatalogDefaults(string productKey, int ledCount)
    {
        var artifact = BuiltInMappingsCatalog.Find(productKey);
        var zone = artifact is null ? null : LedLayoutResolver.SelectZone(artifact, 0);
        if (zone is null || (zone.LedCount ?? 0) != ledCount) return null;
        var u = new float[ledCount];
        var v = new float[ledCount];
        var seen = 0;
        foreach (var led in zone.Leds)
        {
            if (led.I < 0 || led.I >= ledCount) continue;
            u[led.I] = led.U;
            v[led.I] = led.V;
            seen++;
        }
        if (seen != ledCount) return null;
        return (u, v, zone.AspectRatio is > 0f and var ar ? ar : null);
    }

    /// <summary>Whole-cable LED count for a Strimer dev_type; 0 when the geometry is unknown.</summary>
    internal static int StrimerLedCountFor(byte devType)
    {
        var (lanes, ledsPerLane) = Slv3Protocol.StrimerGeometryFor(devType);
        return lanes * ledsPerLane;
    }

    /// <summary>
    /// Built-in catalog product pre-wired to a Strimer dev_type. dev_type 1 and
    /// 3 each cover two cables with the same LED count, so one product carries both.
    /// </summary>
    internal static string StrimerProductKeyFor(byte devType) => devType switch
    {
        1 => "product:lianli-lian-li-strimer-wireless-gpu-2x8",
        2 => "product:lianli-lian-li-strimer-wireless-24-pin",
        3 => "product:lianli-lian-li-strimer-wireless-gpu-3x8",
        4 => "product:lianli-lian-li-strimer-wireless-cpu-2x8",
        _ => "",
    };

    /// <summary>
    /// True for a structure built by <see cref="BuildStrimerStructure"/>; its
    /// one segment is the whole cable, not fan rings. Keyed on the structure's
    /// DeviceKey prefix, so every Strimer model must keep
    /// <see cref="StrimerDeviceKeyPrefix"/>: a key without it would send the
    /// frame writer down the fan branch.
    /// </summary>
    internal static bool IsStrimerStructure(DeviceStructure structure) =>
        structure.DeviceKey.StartsWith(StrimerDeviceKeyPrefix, StringComparison.Ordinal);

    private static readonly string HydroShiftDeviceKey =
        DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-hydroshift-ii");

    internal static bool IsHydroShiftStructure(DeviceStructure structure) =>
        string.Equals(structure.DeviceKey, HydroShiftDeviceKey, StringComparison.Ordinal);

    private static readonly string Lancool217DeviceKey =
        DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-lancool-217");

    internal static bool IsLancool217Structure(DeviceStructure structure) =>
        string.Equals(structure.DeviceKey, Lancool217DeviceKey, StringComparison.Ordinal);

    /// <summary>True when the structure's one segment is the chain's wire buffer as-is: a Strimer cable, a HydroShift II or a LANCOOL 217.</summary>
    internal static bool IsSingleSegmentStructure(DeviceStructure structure) =>
        IsStrimerStructure(structure) || IsHydroShiftStructure(structure) || IsLancool217Structure(structure);

    private static DeviceStructure BuildLancool217Structure(Slv3FanInfo fan)
    {
        const string model = "LANCOOL 217";
        const int ledCount = Slv3Protocol.Lancool217Leds;
        var deviceId = DeviceIdFor(fan.Mac);
        var structure = new DeviceStructure
        {
            DeviceId = deviceId,
            Name = "Lian Li Wireless",
            DeviceKey = Lancool217DeviceKey,
        };
        structure.Segments.Add(new StructureSegment
        {
            Index = 0,
            Name = model,
            LedCount = ledCount,
            FrameLedCount = ledCount,
            Resizable = false,
            MaxLedCount = ledCount,
            ZoneType = "linear",
        });
        structure.DefaultZones.Add(new DefaultZoneDef
        {
            Id = $"{deviceId}:lancool217",
            Name = $"Lian Li Wireless - {model}",
            RawName = model,
            DeviceKey = Lancool217DeviceKey,
            LegacyZoneIndex = -1,
            Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = ledCount } },
        });
        return structure;
    }

    // The AIO's RGB frame is the pump head, then each fan wired to the AIO,
    // HydroShiftPumpLeds apiece (lian-li-linux rgb_zone_led_counts): one fixed
    // segment with a default zone per ring.
    private static DeviceStructure BuildHydroShiftStructure(Slv3FanInfo fan)
    {
        var deviceId = DeviceIdFor(fan.Mac);
        const int ringLeds = Slv3Protocol.HydroShiftPumpLeds;
        var rings = 1 + Math.Clamp(fan.FanCount, 0, Slv3Protocol.PortsPerRecord);
        var ledCount = rings * ringLeds;
        var (u, v) = BuildFanRingUV(rings, OuterRadius, ringLeds);
        // The pump head's LEDs sit as they do over USB: round the LCD-S square or the LCD-C circle.
        var square = Slv3Protocol.IsHydroShiftSquare((byte)fan.DevType);
        for (var i = 0; i < ringLeds; i++)
        {
            var (hu, hv) = square
                ? HydroShift2LightingDeviceProvider.SquareRingPosition(i)
                : HydroShift2LightingDeviceProvider.CircleRingPosition(i);
            u[i] = (0.5f / rings) + ((hu - 0.5f) * 2f * OuterRadius / rings);
            v[i] = 0.5f + ((hv - 0.5f) * 2f * OuterRadius);
        }
        var structure = new DeviceStructure
        {
            DeviceId = deviceId,
            Name = "Lian Li Wireless",
            DeviceKey = HydroShiftDeviceKey,
        };
        structure.Segments.Add(new StructureSegment
        {
            Index = 0,
            Name = "HydroShift II",
            LedCount = ledCount,
            FrameLedCount = ledCount,
            Resizable = false,
            MaxLedCount = ledCount,
            ZoneType = "linear",
            DefaultU = u,
            DefaultV = v,
        });
        for (var ring = 0; ring < rings; ring++)
        {
            var name = ring == 0 ? "HydroShift II Pump" : $"HydroShift II Fan {ring}";
            structure.DefaultZones.Add(new DefaultZoneDef
            {
                Id = ring == 0 ? $"{deviceId}:pump" : $"{deviceId}:fan{ring}",
                Name = $"Lian Li Wireless - {name}",
                RawName = name,
                DeviceKey = HydroShiftDeviceKey,
                LegacyZoneIndex = -1,
                Slices = { new ZoneSlice { Segment = 0, Start = ring * ringLeds, Count = ringLeds } },
            });
        }
        return structure;
    }

    /// <summary>
    /// Model per Strimer dev_type (lian-li.com Strimer Wireless line), the
    /// unwired default zone's name under the Lian Li Wireless parent.
    /// </summary>
    internal static string StrimerModelNameFor(byte devType) => devType switch
    {
        1 => "Strimer GPU 2x8 / 16-8",
        2 => "Strimer 24-Pin",
        3 => "Strimer GPU 3x8 / 16-12",
        4 => "Strimer CPU 2x8",
        _ => "Strimer",
    };

    // The whole cable as one fixed segment: the firmware sets the LED count,
    // so there is nothing to resize or chain, and the pre-wired product's
    // partition (one zone over segment 0) tiles it exactly. The structure is
    // named for the parent only, so the custom zone reads
    // "Lian Li Wireless - <product>" and the web groups it with the fans.
    internal static DeviceStructure BuildStrimerStructure(Slv3FanInfo fan, int ledCount)
    {
        var deviceId = DeviceIdFor(fan.Mac);
        var model = StrimerModelNameFor((byte)fan.DevType);
        var deviceKey = StrimerDeviceKeyFor((byte)fan.DevType);
        var structure = new DeviceStructure
        {
            DeviceId = deviceId,
            Name = "Lian Li Wireless",
            DeviceKey = deviceKey,
        };
        var segment = new StructureSegment
        {
            Index = 0,
            Name = model,
            LedCount = ledCount,
            FrameLedCount = ledCount,
            Resizable = false,
            MaxLedCount = ledCount,
            ZoneType = "linear",
        };
        ApplyCatalogDefaults(segment, StrimerProductKeyFor((byte)fan.DevType), ledCount);
        structure.Segments.Add(segment);
        structure.DefaultZones.Add(new DefaultZoneDef
        {
            Id = $"{deviceId}:strimer",
            Name = $"Lian Li Wireless - {model}",
            RawName = model,
            DeviceKey = deviceKey,
            LegacyZoneIndex = -1,
            Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = ledCount } },
        });
        return structure;
    }

    /// <summary>Inner ring LEDs per fan: half the family's wire LED count (v1 approximation).</summary>
    internal static int RingLedsFor(Slv3FanInfo fan) => LedsPerFan(fan) / 2;

    /// <summary>Outer ring LEDs per fan: the rest of the wire count, so an odd count still reaches every LED.</summary>
    internal static int OuterRingLedsFor(Slv3FanInfo fan) => LedsPerFan(fan) - RingLedsFor(fan);

    private static int LedsPerFan(Slv3FanInfo fan) =>
        Slv3Protocol.LedsPerFanFor(Slv3Protocol.ClassifyFanFamily((byte)fan.FanType));

    /// <summary>The Flex family of a chain, or null for any other fan.</summary>
    internal static FlexFamily? FlexFamilyOf(Slv3FanInfo fan) => Slv3Protocol.ClassifyFanFamily((byte)fan.FanType) switch
    {
        Slv3FanFamily.TlFlex => FlexFamily.TlFlex,
        Slv3FanFamily.SlInfFlex => FlexFamily.SlInfFlex,
        _ => null,
    };

    /// <summary>Zones of a Flex chain in segment order: the zone id suffix, the wired-Flex zone key and its label. TL keeps the inner and outer ids.</summary>
    internal static (string Suffix, string Key, string Label)[] FlexZonesOf(FlexFamily family)
    {
        var keys = FlexLightingDeviceProvider.ZonesOf(family);
        var zones = new (string, string, string)[keys.Count];
        for (var i = 0; i < zones.Length; i++)
        {
            var suffix = family == FlexFamily.TlFlex ? (i == 0 ? "inner" : "outer") : keys[i];
            zones[i] = (suffix, keys[i], FlexLightingDeviceProvider.ZoneLabel(keys[i]));
        }
        return zones;
    }

    /// <summary>Fans in a chain from its first segment's size; the segment layout depends on the family.</summary>
    internal static int FanCountOf(DeviceStructure structure, Slv3FanInfo fan)
    {
        if (FlexFamilyOf(fan) is { } flex)
        {
            var first = FlexZonesOf(flex)[0];
            var per = FlexProtocol.ZoneWireIndexes(flex, first.Key).Count;
            return per > 0 ? structure.Segments[InnerSegment].LedCount / per : 0;
        }
        return structure.Segments[InnerSegment].LedCount / RingLedsFor(fan);
    }

    private static DeviceStructure BuildFlexStructure(Slv3FanInfo fan, FlexFamily flex, bool swap)
    {
        var deviceId = DeviceIdFor(fan.Mac);
        var deviceKey = DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-fan");
        var structure = new DeviceStructure { DeviceId = deviceId, Name = "Lian Li Wireless Fan", DeviceKey = deviceKey };
        var zones = FlexZonesOf(flex);
        for (var i = 0; i < zones.Length; i++)
        {
            var (suffix, key, label) = zones[i];
            var total = FlexProtocol.ZoneWireIndexes(flex, key).Count * fan.FanCount;
            var (u, v) = FlexFanLayout.ZonePositions(flex, key, fan.FanCount, swap);
            structure.Segments.Add(new StructureSegment
            {
                Index = i,
                Name = label,
                LedCount = total,
                FrameLedCount = total,
                Resizable = false,
                ZoneType = "linear",
                DefaultU = u,
                DefaultV = v,
            });
            structure.DefaultZones.Add(new DefaultZoneDef
            {
                Id = $"{deviceId}:{suffix}",
                Name = $"Lian Li Wireless - {label}",
                RawName = label,
                DeviceKey = DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, $"wireless-fan-{suffix}"),
                LegacyZoneIndex = -1,
                Slices = { new ZoneSlice { Segment = i, Start = 0, Count = total } },
            });
        }
        return structure;
    }

    private static DeviceStructure BuildStructure(Slv3FanInfo fan, bool swap = false)
    {
        if (FlexFamilyOf(fan) is { } flexFamily)
        {
            return BuildFlexStructure(fan, flexFamily, swap && flexFamily == FlexFamily.TlFlex);
        }
        var deviceId = DeviceIdFor(fan.Mac);
        var deviceKey = DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-fan");
        var ledsPerRing = RingLedsFor(fan);
        var outerPerRing = OuterRingLedsFor(fan);
        var ringLeds = fan.FanCount * ledsPerRing;
        var outerLeds = fan.FanCount * outerPerRing;
        var family = Slv3Protocol.ClassifyFanFamily((byte)fan.FanType);
        var edgeBars = family is Slv3FanFamily.Slv3Led or Slv3FanFamily.Slv3Lcd && ledsPerRing == EdgeBarLeds + EdgeLineLeds;
        var (innerU, innerV) = edgeBars ? BuildEdgeBarUV(fan.FanCount, top: true) : BuildFanRingUV(fan.FanCount, InnerRadius, ledsPerRing);
        var (outerU, outerV) = edgeBars ? BuildEdgeBarUV(fan.FanCount, top: false) : BuildFanRingUV(fan.FanCount, OuterRadius, outerPerRing);
        var innerName = edgeBars ? "Top" : "Inner Ring";
        var outerName = edgeBars ? "Bottom" : "Outer Ring";

        var structure = new DeviceStructure
        {
            DeviceId = deviceId,
            Name = "Lian Li Wireless Fan",
            DeviceKey = deviceKey,
        };
        structure.Segments.Add(new StructureSegment
        {
            Index = InnerSegment,
            Name = innerName,
            LedCount = ringLeds,
            FrameLedCount = ringLeds,
            Resizable = false,
            ZoneType = "linear",
            DefaultU = innerU,
            DefaultV = innerV,
        });
        structure.Segments.Add(new StructureSegment
        {
            Index = OuterSegment,
            Name = outerName,
            LedCount = outerLeds,
            FrameLedCount = outerLeds,
            Resizable = false,
            ZoneType = "linear",
            DefaultU = outerU,
            DefaultV = outerV,
        });
        structure.DefaultZones.Add(new DefaultZoneDef
        {
            Id = $"{deviceId}:inner",
            Name = $"Lian Li Wireless - {innerName}",
            RawName = innerName,
            DeviceKey = DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-fan-inner"),
            LegacyZoneIndex = -1,
            Slices = { new ZoneSlice { Segment = InnerSegment, Start = 0, Count = ringLeds } },
        });
        structure.DefaultZones.Add(new DefaultZoneDef
        {
            Id = $"{deviceId}:outer",
            Name = $"Lian Li Wireless - {outerName}",
            RawName = outerName,
            DeviceKey = DeviceKeyComputer.ForFirstParty(Slv3Protocol.TxVendorId, Slv3Protocol.TxProductId, "wireless-fan-outer"),
            LegacyZoneIndex = -1,
            Slices = { new ZoneSlice { Segment = OuterSegment, Start = 0, Count = outerLeds } },
        });
        return structure;
    }

    // SL edge-bar geometry per fan, in fan-square units: the bar dips into a V
    // at each side (where neighbouring fans meet) and runs flat in between.
    private const int EdgeBarLeds = 12;
    private const int EdgeLineLeds = 8;
    private const double BarSlopeWidth = 0.24;
    private const double BarDipDepth = 0.25;
    private const double BarInset = 0.04;

    /// <summary>
    /// U/V for one half of an SL fan chain: per fan the V-shaped bar then the
    /// straight edge line, both left to right, at the top or mirrored at the
    /// bottom. The bar's LEDs sit at even steps along its polyline.
    /// </summary>
    internal static (float[] u, float[] v) BuildEdgeBarUV(int fans, bool top)
    {
        var perFan = EdgeBarLeds + EdgeLineLeds;
        var u = new float[fans * perFan];
        var v = new float[fans * perFan];
        (double X, double Y)[] path =
        {
            (0, BarDipDepth), (BarSlopeWidth, BarInset), (1 - BarSlopeWidth, BarInset), (1, BarDipDepth),
        };
        var segLen = new double[path.Length - 1];
        var total = 0.0;
        for (var i = 0; i < segLen.Length; i++)
        {
            segLen[i] = Math.Sqrt(Math.Pow(path[i + 1].X - path[i].X, 2) + Math.Pow(path[i + 1].Y - path[i].Y, 2));
            total += segLen[i];
        }
        for (var f = 0; f < fans; f++)
        {
            for (var k = 0; k < EdgeBarLeds; k++)
            {
                var d = (k + 0.5) / EdgeBarLeds * total;
                var seg = 0;
                while (seg < segLen.Length - 1 && d > segLen[seg])
                {
                    d -= segLen[seg];
                    seg++;
                }
                var t = d / segLen[seg];
                var x = path[seg].X + (path[seg + 1].X - path[seg].X) * t;
                var y = path[seg].Y + (path[seg + 1].Y - path[seg].Y) * t;
                u[f * perFan + k] = (float)((f + x) / fans);
                v[f * perFan + k] = (float)(top ? y : 1 - y);
            }
            for (var k = 0; k < EdgeLineLeds; k++)
            {
                u[f * perFan + EdgeBarLeds + k] = (float)((f + (k + 0.5) / EdgeLineLeds) / fans);
                v[f * perFan + EdgeBarLeds + k] = top ? 0f : 1f;
            }
        }
        return (u, v);
    }

    // One ring of ledsPerRing LEDs per fan, fans laid side by side along
    // u; radius/fans in u keeps each ring round inside its column.
    private static (float[] u, float[] v) BuildFanRingUV(int fans, float radius, int ledsPerRing)
    {
        var ledCount = fans * ledsPerRing;
        var u = new float[ledCount];
        var v = new float[ledCount];
        for (var f = 0; f < fans; f++)
        {
            var centerU = (f + 0.5f) / fans;
            for (var i = 0; i < ledsPerRing; i++)
            {
                var angle = (i / (double)ledsPerRing) * 2.0 * Math.PI;
                u[f * ledsPerRing + i] = centerU + (radius / fans) * (float)Math.Cos(angle);
                v[f * ledsPerRing + i] = 0.5f + radius * (float)Math.Sin(angle);
            }
        }
        return (u, v);
    }

    /// <summary>4-col, 2-row grid, same shape as the MiniHub/NP50 defaults,
    /// so zone cards stay on canvas instead of wrapping past the bottom
    /// edge.</summary>
    internal static (float x, float y, float w, float h) DefaultLayout(int slot)
    {
        const float BaseX = 40f;
        const float Y = 370f;
        const float W = 120f;
        const float H = 105f;
        const float Gap = 140f;
        const int Cols = 4;
        const int Rows = 2; // 370 + 105 + 105 = 580 ≤ canvas bottom
        const float RowGap = 105f;
        var s = ((slot % (Cols * Rows)) + Cols * Rows) % (Cols * Rows);
        var col = s % Cols;
        var row = s / Cols;
        return (BaseX + col * Gap, Y + row * RowGap, W, H);
    }
}
