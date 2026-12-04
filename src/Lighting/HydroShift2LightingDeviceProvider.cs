using System;
using System.Collections.Generic;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

/// <summary>The HydroShift II LCD-S or LCD-C pump-head ring, and the radiator fans that report a speed, driven over USB as fixed zones.</summary>
public sealed class HydroShift2LightingDeviceProvider :
    ILightingDeviceProvider, ILightingFrameContributor, IDeviceStructureSource
{
    public const string RingZoneId = HydroShift2LcdDriver.Id + ":ring";

    /// <summary>Zone id of radiator fan slot <paramref name="slot"/> (0-based), named like the wireless link's "Fan N".</summary>
    public static string FanZoneId(int slot) => $"{HydroShift2LcdDriver.Id}:fan{slot + 1}";

    /// <summary>The fan slot (0-based) a zone id names, or -1 for the ring and anything else.</summary>
    public static int FanSlotOf(string id)
    {
        for (int slot = 0; slot < HydroShift2Protocol.FanSlots; slot++)
        {
            if (id == FanZoneId(slot)) return slot;
        }
        return -1;
    }

    private IReadOnlyList<int> FanSlots()
    {
        var slots = new List<int>(HydroShift2Protocol.FanSlots);
        for (int slot = 0; slot < HydroShift2Protocol.FanSlots; slot++)
        {
            if (_aio.FanPresent(slot)) slots.Add(slot);
        }
        return slots;
    }

    private static readonly string SquareDeviceKey =
        DeviceKeyComputer.ForFirstParty(0x1CBE, HydroShift2Protocol.ProductIdSquare, "aio");

    private static readonly string CircleDeviceKey =
        DeviceKeyComputer.ForFirstParty(0x1CBE, HydroShift2Protocol.ProductIdCircle, "aio");

    private readonly HydroShift2Aio _aio;
    private readonly IConfigStore _store;
    private readonly Np50IdentifyTracker _identify;
    private readonly Dictionary<string, DeviceFrame> _frameCache = new();

    public HydroShift2LightingDeviceProvider(HydroShift2Aio aio, IConfigStore store, Np50IdentifyTracker identify)
    {
        _aio = aio;
        _store = store;
        _identify = identify;
        _aio.AvailabilityChanged += () => DevicesChanged?.Invoke();
    }

    public bool IsConnected => _aio.IsAvailable;

    public event Action? DevicesChanged;

    public static bool IsHydroShift2Id(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith(HydroShift2LcdDriver.Id + ":", StringComparison.Ordinal);

    public GetLightingDevicesResponse GetAll()
    {
        var resp = new GetLightingDevicesResponse { IsInit = true };
        if (!IsConnected)
        {
            return resp;
        }
        var settings = _store.Load();
        var structure = BuildStructure(_aio.Round, FanSlots());
        foreach (var zone in ZoneResolution.Resolve(structure, settings))
        {
            resp.Devices.Add(BuildCard(structure, zone, settings));
        }
        return resp;
    }

    private static LightingDevice BuildCard(DeviceStructure structure, ResolvedZone zone, NexusSettings settings)
    {
        var isOn = !settings.Devices.DisabledLightingDevices.Contains(zone.Id);
        settings.Devices.LightingDevicePrefs.TryGetValue(zone.Id, out var pref);
        settings.Lighting.DeviceLayouts.TryGetValue(zone.Id, out var layout);
        var (defX, defY, defW, defH) = DefaultLayoutFor(zone.Id);
        return new LightingDevice
        {
            Id = zone.Id,
            DeviceKey = zone.DeviceKey,
            Name = zone.Name,
            Type = "ledstrip",
            IconType = FanSlotOf(zone.Id) >= 0 ? "fan" : "aio",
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
            CanvasRotation = (((layout?.Rotation ?? 0) % 360) + 360) % 360,
            ParentDeviceId = HydroShift2LcdDriver.Id,
            ZoneIndex = zone.Ordinal,
            ZoneType = "linear",
            ZoneResizable = false,
            DeviceId = structure.DeviceId,
            ZoneCustomizable = false,
        };
    }

    public void SetDisabled(IReadOnlyList<string> ids) => _store.Update(s =>
        s.Devices.DisabledLightingDevices = new List<string>(ids));

    public void SetPower(string id, bool on) => _store.Update(s =>
    {
        var current = s.Devices.DisabledLightingDevices;
        if (on == !current.Contains(id)) return;
        var next = new List<string>(current);
        if (on) next.Remove(id); else next.Add(id);
        s.Devices.DisabledLightingDevices = next;
    });

    public void SetBrightness(string id, int brightness) =>
        UpdatePref(id, pref => pref.Brightness = Math.Clamp(brightness, 0, 100));

    public void SetHue(string id, float hue) => UpdatePref(id, pref => pref.Hue = hue);

    public void SetSaturation(string id, float saturation) => UpdatePref(id, pref => pref.Saturation = saturation);

    public void SetZoneLedCount(string id, int count) { }

    public void Identify(string id, int durationMs) => _identify.Schedule(id, durationMs);

    private void UpdatePref(string id, Action<LightingDevicePreference> apply) => _store.Update(s =>
    {
        if (!s.Devices.LightingDevicePrefs.TryGetValue(id, out var pref))
        {
            pref = new LightingDevicePreference();
            s.Devices.LightingDevicePrefs[id] = pref;
        }
        apply(pref);
    });

    public IReadOnlyList<DeviceStructure> GetStructures() =>
        IsConnected ? new[] { BuildStructure(_aio.Round, FanSlots()) } : Array.Empty<DeviceStructure>();

    public IReadOnlyList<DeviceFrame> BuildFrames(int startingIndex)
    {
        if (!IsConnected)
        {
            return Array.Empty<DeviceFrame>();
        }
        var settings = _store.Load();
        var frames = new List<DeviceFrame>(1 + HydroShift2Protocol.FanSlots);
        var index = startingIndex;
        foreach (var zone in ZoneResolution.Resolve(BuildStructure(_aio.Round, FanSlots()), settings))
        {
            settings.Lighting.DeviceLayouts.TryGetValue(zone.Id, out var layout);
            var (defX, defY, defW, defH) = DefaultLayoutFor(zone.Id);
            var x = layout?.X ?? defX;
            var y = layout?.Y ?? defY;
            var w = layout?.W ?? defW;
            var h = layout?.H ?? defH;
            var rotation = (((layout?.Rotation ?? 0) % 360) + 360) % 360;
            var thisIndex = index++;
            if (_frameCache.TryGetValue(zone.Id, out var frame)
                && frame.Index == thisIndex
                && frame.LedCount == zone.FrameLedCount)
            {
                frame.X = x;
                frame.Y = y;
                frame.W = w;
                frame.H = h;
                frame.Rotation = rotation;
            }
            else
            {
                frame = new DeviceFrame(thisIndex, zone.Id, zone.FrameLedCount, x, y, w, h, rotation);
                _frameCache[zone.Id] = frame;
            }
            frames.Add(frame);
        }
        return frames;
    }

    internal static DeviceStructure BuildStructure(bool round = false, IReadOnlyList<int>? fanSlots = null)
    {
        const int leds = HydroShift2Protocol.RingLedCount;
        var u = new float[leds];
        var v = new float[leds];
        for (int i = 0; i < leds; i++)
        {
            (u[i], v[i]) = round ? CircleRingPosition(i) : SquareRingPosition(i);
        }
        var deviceKey = round ? CircleDeviceKey : SquareDeviceKey;
        var structure = new DeviceStructure
        {
            DeviceId = HydroShift2LcdDriver.Id,
            Name = "HydroShift II",
            DeviceKey = deviceKey,
            Partitionable = false,
        };
        structure.Segments.Add(new StructureSegment
        {
            Index = 0,
            Name = "Pump Ring",
            LedCount = leds,
            FrameLedCount = leds,
            Resizable = false,
            ZoneType = "linear",
            DefaultU = u,
            DefaultV = v,
        });
        structure.DefaultZones.Add(new DefaultZoneDef
        {
            Id = RingZoneId,
            Name = "HydroShift II Pump Ring",
            RawName = "Pump Ring",
            DeviceKey = deviceKey,
            LegacyZoneIndex = -1,
            Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = leds } },
        });
        // Each fan is its own segment, in slot order; the writer lays them after the ring in one upload.
        foreach (var slot in fanSlots ?? Array.Empty<int>())
        {
            var segment = structure.Segments.Count;
            var fanU = new float[HydroShift2Protocol.FanLedCount];
            var fanV = new float[HydroShift2Protocol.FanLedCount];
            for (int i = 0; i < fanU.Length; i++)
            {
                (fanU[i], fanV[i]) = FanLedPosition(i);
            }
            var rawName = $"Fan {slot + 1}";
            structure.Segments.Add(new StructureSegment
            {
                Index = segment,
                Name = rawName,
                LedCount = HydroShift2Protocol.FanLedCount,
                FrameLedCount = HydroShift2Protocol.FanLedCount,
                Resizable = false,
                ZoneType = "linear",
                DefaultU = fanU,
                DefaultV = fanV,
            });
            structure.DefaultZones.Add(new DefaultZoneDef
            {
                Id = FanZoneId(slot),
                Name = $"HydroShift II {rawName}",
                RawName = rawName,
                DeviceKey = deviceKey,
                LegacyZoneIndex = -1,
                Slices = { new ZoneSlice { Segment = segment, Start = 0, Count = HydroShift2Protocol.FanLedCount } },
            });
        }
        return structure;
    }

    /// <summary>
    /// Where LED <paramref name="index"/> sits on the square pump head, seen from the front with
    /// the tubes up: evenly spaced clockwise round the bezel, six to a side, LED 0 at the top
    /// centre and LEDs 3, 9, 15 and 21 in the corners (camera-mapped one LED at a time).
    /// </summary>
    internal static (float U, float V) SquareRingPosition(int index)
    {
        const float Margin = 0.08f;
        const int leds = HydroShift2Protocol.RingLedCount;
        // Distance round the perimeter from the top-left corner, in sides.
        var s = ((index + 3) % leds) * 4f / leds;
        var (u, v) = s switch
        {
            < 1f => (s, 0f),
            < 2f => (1f, s - 1f),
            < 3f => (3f - s, 1f),
            _ => (0f, 4f - s),
        };
        return (Margin + (u * (1f - (2f * Margin))), Margin + (v * (1f - (2f * Margin))));
    }

    /// <summary>Where LED <paramref name="index"/> sits on the round head: LED 0 at the top, clockwise (seen on an LCD-C).</summary>
    internal static (float U, float V) CircleRingPosition(int index)
    {
        const float Radius = 0.42f;
        var angle = (index / (double)HydroShift2Protocol.RingLedCount * 2.0 * Math.PI) - (Math.PI / 2.0);
        return (0.5f + (Radius * (float)Math.Cos(angle)), 0.5f + (Radius * (float)Math.Sin(angle)));
    }

    /// <summary>
    /// Where fan LED <paramref name="index"/> sits, from the vendor rainbow upload: LEDs 0-7 are a small hub
    /// ring whose index order gives the vendor gradient rank along u, LEDs 8-15 and 16-23 are two
    /// parallel straight bars at the fan's top and bottom edges, both running the same direction along u.
    /// </summary>
    internal static (float U, float V) FanLedPosition(int index)
    {
        const int HubLeds = 8;
        const int BarLeds = 8;
        const float HubRadius = 0.16f;
        const float BarMargin = 0.12f;
        const float BarEdge = 0.1f;
        if (index < HubLeds)
        {
            var angle = ((index * 45.0) - 56.25) * Math.PI / 180.0;
            return (0.5f + (HubRadius * (float)Math.Cos(angle)), 0.5f + (HubRadius * (float)Math.Sin(angle)));
        }
        var bar = (index - HubLeds) / BarLeds;
        var along = (index - HubLeds) % BarLeds;
        return (BarMargin + (along * (1f - (2f * BarMargin)) / (BarLeds - 1)), bar == 0 ? BarEdge : 1f - BarEdge);
    }

    /// <summary>A square on the effect canvas so the ring samples a spread of the effect rather than one patch; fans sit in a row with the last fan first, the order the vendor gradient runs.</summary>
    private static (float X, float Y, float W, float H) DefaultLayoutFor(string zoneId) =>
        FanSlotOf(zoneId) is var slot and >= 0 ? Slv3LightingDeviceProvider.DefaultLayout(HydroShift2Protocol.FanSlots - 1 - slot) : (700f, 340f, 200f, 200f);
}
