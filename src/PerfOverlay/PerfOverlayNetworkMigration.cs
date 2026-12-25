using System;
using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.PerfOverlay;

/// <summary>Moves items bound to one network adapter's sensor onto the network totals the overlay lists instead; label, mode and color stay. Runs on every settings load and is a no-op once moved.</summary>
public static class PerfOverlayNetworkMigration
{
    public static bool Apply(PerfOverlaySettings? settings)
    {
        if (settings is null) return false;
        var changed = Move(settings.Items);
        foreach (var preset in settings.SavedPresets ?? new List<PerfOverlaySavedPreset>())
            changed |= Move(preset?.Config?.Items);
        foreach (var look in settings.PresetOverrides?.Values ?? (IEnumerable<PerfOverlayLook>)Array.Empty<PerfOverlayLook>())
            changed |= Move(look?.Items);
        return changed;
    }

    /// <summary>
    /// The total an adapter sensor id moves to, or null for any other id. Only the id is stored, so direction comes from
    /// the providers' fixed ids: LibreHardwareMonitor's Network hardware ("/nic/&lt;interface id&gt;/&lt;type&gt;/&lt;index&gt;":
    /// throughput/7 Upload Speed, throughput/8 Download Speed, data/2 Data Uploaded, data/3 Data Downloaded,
    /// load/1 Network Utilization) and LinuxSensorProvider ("nic/&lt;iface&gt;/rx|tx|speed", and its motherboard copies
    /// "mobo/nic/&lt;iface&gt;/rx|tx"). A sensor with no direction moves to the total.
    /// </summary>
    public static string? TotalFor(string? sensorId)
    {
        if (sensorId is null) return null;
        if (sensorId.StartsWith("/nic/", StringComparison.Ordinal))
        {
            var cut = sensorId.LastIndexOf('/');
            var typeCut = cut > 0 ? sensorId.LastIndexOf('/', cut - 1) : -1;
            if (typeCut <= "/nic".Length) return null;
            return sensorId[(typeCut + 1)..] switch
            {
                "throughput/8" or "data/3" => "network-in",
                "throughput/7" or "data/2" => "network-out",
                _ => "network-total",
            };
        }
        if (sensorId.StartsWith("mobo/nic/", StringComparison.Ordinal)) sensorId = sensorId["mobo/".Length..];
        if (sensorId.StartsWith("nic/", StringComparison.Ordinal) && sensorId.IndexOf('/', "nic/".Length) > 0)
        {
            if (sensorId.EndsWith("/rx", StringComparison.Ordinal)) return "network-in";
            if (sensorId.EndsWith("/tx", StringComparison.Ordinal)) return "network-out";
            return "network-total";
        }
        return null;
    }

    /// <summary>A moved item that repeats an earlier item's label and sensor is dropped: two adapters' download rows become one In line.</summary>
    private static bool Move(List<PerfOverlayItem>? items)
    {
        if (items is null) return false;
        var changed = false;
        for (var i = 0; i < items.Count; i++)
        {
            var total = TotalFor(items[i]?.Sensor);
            if (total is null) continue;
            var item = items[i];
            item.Sensor = total;
            changed = true;
            for (var j = 0; j < i; j++)
            {
                if (items[j]?.Sensor != total || items[j]!.Label != item.Label) continue;
                items.RemoveAt(i--);
                break;
            }
        }
        return changed;
    }
}
