using System;
using System.Collections.Generic;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sensors;

namespace Nexus.Service.Monitoring;

/// <summary>
/// Projects first-party cooling-hub temperature probes (NP50 cable + per-FP12, Q-series coolant,
/// iCUE LINK liquid-loop and pump probes) and USB AIO pump speeds into the monitoring "extras"
/// shape so they appear in the widget sensor picker's Cooler category, and probes built into fans
/// (iCUE LINK QX) and device fan speeds into its Fan sensors category. The cooling providers own
/// these; the platform sensor providers only ever see coolers LibreHardwareMonitor recognises, so
/// without this the two lists disagree. <see cref="Merge"/> is the one place readers of the central list
/// apply it.
/// </summary>
internal static class HubCoolerSensors
{
    /// <summary>
    /// Group every device-owned temperature source by its device. Sources with no DeviceId are
    /// motherboard/CPU/GPU channels that the platform provider already reports, and are skipped.
    /// Ids match the curve-source ids, so a probe is the same sensor in both pickers.
    /// </summary>
    public static List<HardwareComponent> Build(IReadOnlyList<TemperatureSource> sources, IReadOnlyList<FanChannel>? pumps = null)
        => Build(sources, pumps, fanProbes: false, fans: null, fanNames: null);

    /// <summary>The categories whose sensors the hub merge supplies, so a reader merges only when it needs to.</summary>
    public static bool UsesHubSensors(string category) => category is "cooler" or "fanSensors";

    /// <summary>
    /// The extras for a one-category lookup: the platform snapshot plus the hub merge when the
    /// category needs it, otherwise none, so the resolver reads what it always did.
    /// </summary>
    public static SensorSnapshotSources SourcesFor(
        ISensorProvider sensors, string category, IFanControlProvider? fans, IReadOnlyDictionary<string, string>? fanNames = null)
    {
        if (!UsesHubSensors(category))
        {
            return new SensorSnapshotSources(null, null, null, fanNames);
        }
        var extras = sensors.GetSensorExtras();
        Merge(extras, fans);
        return new SensorSnapshotSources(extras, null, null, fanNames);
    }

    /// <summary>
    /// Probes built into fans (iCUE LINK QX) and device fan speeds, grouped per device, for the
    /// "Fan sensors" category. A fan's id is its channel id; <paramref name="fanNames"/> are the
    /// Cooling-page renames keyed by channel or device id.
    /// </summary>
    public static List<HardwareComponent> BuildFanSensors(
        IReadOnlyList<TemperatureSource> sources,
        IReadOnlyList<FanChannel>? fans = null,
        IReadOnlyDictionary<string, string>? fanNames = null)
        => Build(sources, null, fanProbes: true, fans, fanNames);

    /// <summary>
    /// Adds the first-party hub sensors to a platform extras snapshot so every reader of the central
    /// list sees them. Hub state is walked lock-free while its poll thread mutates it, so a torn read
    /// can throw; that is contained here rather than losing the whole extras read.
    /// </summary>
    public static void Merge(SensorExtras extras, IFanControlProvider? fans) => Merge(extras, () => fans);

    /// <summary>As <see cref="Merge(SensorExtras, IFanControlProvider?)"/>, resolving the provider inside the guard for lazily wired readers.</summary>
    public static void Merge(SensorExtras extras, Func<IFanControlProvider?>? fansSource)
    {
        if (fansSource is null) return;
        try
        {
            var fans = fansSource();
            if (fans is null) return;
            var sources = fans.GetDeviceTemperatureSources();
            var channels = fans.GetDeviceCoolingChannels();
            extras.Coolers.AddRange(Build(sources, channels.Pumps));
            extras.FanSensors.AddRange(BuildFanSensors(sources, channels.Fans, channels.FanNames));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[hub-sensors] hub sensors skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<HardwareComponent> Build(
        IReadOnlyList<TemperatureSource> sources,
        IReadOnlyList<FanChannel>? pumps,
        bool fanProbes,
        IReadOnlyList<FanChannel>? fans,
        IReadOnlyDictionary<string, string>? fanNames)
    {
        var byDevice = new Dictionary<string, HardwareComponent>();
        var ordered = new List<HardwareComponent>();

        HardwareComponent ComponentFor(string deviceId, string? deviceName)
        {
            if (!byDevice.TryGetValue(deviceId, out var component))
            {
                component = new HardwareComponent
                {
                    Id = deviceId,
                    Name = string.IsNullOrEmpty(deviceName) ? deviceId : deviceName,
                };
                byDevice[deviceId] = component;
                ordered.Add(component);
            }
            return component;
        }

        foreach (var s in sources)
        {
            if (string.IsNullOrEmpty(s.DeviceId) || s.FanProbe != fanProbes) continue;
            // A non-finite float fails serialization of the whole extras envelope, not just this row.
            if (!float.IsFinite(s.Value)) continue;

            var component = ComponentFor(s.DeviceId, s.DeviceName);
            component.Sensors.Add(new HardwareSensor
            {
                Id = s.Id,
                Name = s.Name,
                Type = "Temperature",
                Value = s.Value,
                Units = "°C",
                Formatted = $"{s.Value:F1} °C",
                // Min/Max stay at their defaults: the cooling providers track no session extremes,
                // and echoing the live value here would read as one.
                Parent = new SensorParent { Id = component.Id, Name = component.Name },
            });
        }

        if (pumps is not null)
        {
            // Pump speed beside the coolant probe, so an AIO screen can show both; ids are the channel ids.
            foreach (var p in pumps)
            {
                if (string.IsNullOrEmpty(p.DeviceId) || p.RpmUnavailable) continue;
                var component = ComponentFor(p.DeviceId, p.DeviceName);
                component.Sensors.Add(new HardwareSensor
                {
                    Id = p.Id,
                    Name = p.Name,
                    Type = "Fan",
                    Value = p.Rpm,
                    Units = "RPM",
                    Formatted = $"{p.Rpm} RPM",
                    Parent = new SensorParent { Id = component.Id, Name = component.Name },
                });
            }
        }

        if (fans is not null)
        {
            var deviceLabels = DeviceLabels(fans, fanNames);
            foreach (var f in fans)
            {
                if (string.IsNullOrEmpty(f.DeviceId) || f.RpmUnavailable) continue;
                var component = ComponentFor(f.DeviceId, f.DeviceName);
                component.Sensors.Add(new HardwareSensor
                {
                    Id = f.Id,
                    Name = FanLabel(f, deviceLabels[f.DeviceId], fanNames),
                    Type = "Fan",
                    Value = f.Rpm,
                    Units = "RPM",
                    Formatted = $"{f.Rpm} RPM",
                    Parent = new SensorParent { Id = component.Id, Name = component.Name },
                });
            }
        }

        return ordered;
    }

    // The picker lists fan sensors flat, so the name carries the device; a rename is the user's own label.
    private static string FanLabel(FanChannel f, string device, IReadOnlyDictionary<string, string>? fanNames)
    {
        if (fanNames is not null && fanNames.TryGetValue(f.Id, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom.Trim();
        return f.Name.StartsWith(device, StringComparison.OrdinalIgnoreCase) ? f.Name : $"{f.Name} ({device})";
    }

    /// <summary>
    /// Each device's name in fan labels: its Cooling-page rename, else its product name, numbered
    /// when several devices share one (two wireless chains). Numbers follow device id order, so
    /// they hold across restarts.
    /// </summary>
    private static Dictionary<string, string> DeviceLabels(IReadOnlyList<FanChannel> fans, IReadOnlyDictionary<string, string>? fanNames)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in fans)
        {
            if (string.IsNullOrEmpty(f.DeviceId) || labels.ContainsKey(f.DeviceId)) continue;
            labels[f.DeviceId] = fanNames is not null && fanNames.TryGetValue(f.DeviceId, out var custom) && !string.IsNullOrWhiteSpace(custom)
                ? custom.Trim()
                : string.IsNullOrEmpty(f.DeviceName) ? f.DeviceId : f.DeviceName;
        }
        var byLabel = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in labels)
        {
            if (!byLabel.TryGetValue(pair.Value, out var ids)) byLabel[pair.Value] = ids = new List<string>();
            ids.Add(pair.Key);
        }
        foreach (var pair in byLabel)
        {
            if (pair.Value.Count < 2) continue;
            pair.Value.Sort(StringComparer.Ordinal);
            for (var i = 0; i < pair.Value.Count; i++)
                labels[pair.Value[i]] = $"{pair.Key} #{i + 1}";
        }
        return labels;
    }
}
