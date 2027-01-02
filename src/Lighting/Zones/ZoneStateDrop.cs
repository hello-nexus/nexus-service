using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Zones;

/// <summary>
/// Removes the per-zone state of a device's outgoing cards when its
/// partition changes (fresh defaults - simple and predictable). Device-scoped
/// state survives by design: DeviceLedOverrides / DeviceAspectRatios live in
/// segment space, and ZoneLedCounts is keyed by hardware segment (the wiring
/// does not change when the user re-draws zone boundaries).
/// </summary>
public static class ZoneStateDrop
{
    /// <param name="keepLayouts">Leaves the canvas layouts, for a caller that just loaded them from a profile file.</param>
    /// <param name="keepControl">Leaves the uncontrolled list, for a caller that swaps in its final value itself so the frame writers never see a controlled gap.</param>
    public static void Drop(NexusSettings settings, IEnumerable<string> zoneIds, bool keepLayouts = false, bool keepControl = false)
    {
        foreach (var id in zoneIds)
        {
            settings.Devices.LightingDevicePrefs.Remove(id);
            if (!keepLayouts)
            {
                settings.Lighting.DeviceLayouts.Remove(id);
            }
            settings.Devices.AppliedMappings.Remove(id);
            settings.Devices.LedGroups.Remove(id);
            settings.Devices.MappingAutoApplyDeclined.Remove(id);
            if (settings.Devices.SamplingModes.ContainsKey(id))
            {
                // Replaced wholesale: the engine adopts a new dictionary reference.
                var modes = new Dictionary<string, string>(settings.Devices.SamplingModes);
                modes.Remove(id);
                settings.Devices.SamplingModes = modes;
            }
            if (settings.Devices.ColorSamplingModes.ContainsKey(id))
            {
                var colorModes = new Dictionary<string, string>(settings.Devices.ColorSamplingModes);
                colorModes.Remove(id);
                settings.Devices.ColorSamplingModes = colorModes;
            }
            if (settings.Devices.DisabledLightingDevices.Contains(id))
            {
                // Replace rather than mutate: the frame writers read this list
                // lock-free at frame rate.
                var next = new List<string>(settings.Devices.DisabledLightingDevices.Count);
                foreach (var d in settings.Devices.DisabledLightingDevices)
                {
                    if (d != id)
                    {
                        next.Add(d);
                    }
                }
                settings.Devices.DisabledLightingDevices = next;
            }
            if (!keepControl && settings.Devices.UncontrolledLightingDevices.Contains(id))
            {
                var next = new List<string>(settings.Devices.UncontrolledLightingDevices.Count);
                foreach (var d in settings.Devices.UncontrolledLightingDevices)
                {
                    if (d != id)
                    {
                        next.Add(d);
                    }
                }
                settings.Devices.UncontrolledLightingDevices = next;
            }
        }
    }
}
