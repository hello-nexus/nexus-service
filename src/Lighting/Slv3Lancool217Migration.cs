using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

/// <summary>
/// One-time clear of a LANCOOL 217 chain's saved lighting state from the old generic fan-chain
/// build (Inner Ring / Outer Ring zones over two segments). The old segment-local state cannot
/// be mapped onto the one fixed strip, so the new card starts from the global mode. Other chain
/// families are untouched.
/// </summary>
internal static class Slv3Lancool217Migration
{
    /// <summary>Runs once per chain MAC; false when it was already done.</summary>
    public static bool Apply(NexusSettings settings, string mac)
    {
        var done = settings.Devices.LianLiWireless.Lancool217Migrated;
        if (done.Contains(mac, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
        var deviceId = Slv3LightingDeviceProvider.DeviceIdFor(mac);
        var oldZoneIds = new List<string> { $"{deviceId}:inner", $"{deviceId}:outer" };
        if (settings.Devices.ZonePartitions.Remove(deviceId, out var partition))
        {
            for (var i = 0; i < partition.Count; i++)
            {
                oldZoneIds.Add(ZoneResolution.CustomZoneId(deviceId, i));
            }
        }
        ZoneStateDrop.Drop(settings, oldZoneIds);
        var rates = settings.Devices.LightingMaxRates;
        var ratesChanged = false;
        foreach (var id in oldZoneIds)
        {
            settings.Lighting.DeviceNames.Remove(id);
            settings.Lighting.DevicePins.Remove(id);
            settings.Lighting.LedColorLocks.Remove(id);
            ratesChanged |= rates.ContainsKey(id);
        }
        if (ratesChanged)
        {
            // Replaced wholesale: RgbBridge reads the map lock-free.
            var next = new Dictionary<string, int>(rates);
            foreach (var id in oldZoneIds)
            {
                next.Remove(id);
            }
            settings.Devices.LightingMaxRates = next;
        }
        foreach (var segment in new[] { Slv3LightingDeviceProvider.InnerSegment, Slv3LightingDeviceProvider.OuterSegment })
        {
            settings.Devices.PortChains.Remove(ZoneResolution.ChainKey(deviceId, segment));
        }
        foreach (var group in settings.Lighting.DeviceGroups.Concat(settings.Lighting.DeviceStacks))
        {
            group.Members = group.Members.Where(m => !oldZoneIds.Contains(m)).ToList();
        }
        settings.Devices.DeviceLedOverrides.Remove(deviceId);
        settings.Devices.DeviceAspectRatios.Remove(deviceId);
        done.Add(mac);
        return true;
    }
}
