using System;
using System.Collections.Generic;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sensors;

namespace Nexus.Service.PerfOverlay;

/// <summary>One piece of hardware and its sensors, as the picker lists them.</summary>
public sealed class PerfOverlayHardware
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>"cpu" | "gpu" | "memory" | "motherboard" | "storage" | "network" | "cooler" | "psu" | "battery" | "controller" | "module".</summary>
    public string Kind { get; init; } = "";
    public List<HardwareSensor> Sensors { get; init; } = new();
}

/// <summary>
/// Sensor id to its hardware source, rebuilt only when asked for (the picker) or when an id the overlay needs is unknown and
/// hardware may have appeared, so a tick never walks the hardware list. Reading a value then touches one source list per
/// distinct source the shown items use.
/// </summary>
public sealed class PerfOverlaySensorIndex
{
    private const long MinRebuildGapMs = 10_000;

    public sealed record Entry(string SourceKey, string Type, string Name);

    private readonly ISensorProvider _sensors;
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _byId;
    private long _builtAtMs;

    public PerfOverlaySensorIndex(ISensorProvider sensors)
    {
        _sensors = sensors;
    }

    /// <summary>Walks every hardware source; also refreshes the id dictionary.</summary>
    public List<PerfOverlayHardware> Rebuild()
    {
        var hardware = new List<PerfOverlayHardware>();
        void Add(string key, string name, string kind, IReadOnlyList<HardwareSensor>? sensors)
        {
            if (sensors is null || sensors.Count == 0) return;
            hardware.Add(new PerfOverlayHardware { Key = key, Name = name, Kind = kind, Sensors = new List<HardwareSensor>(sensors) });
        }
        Add("cpu", Safe(() => _sensors.GetCpuModel(), "CPU") ?? "CPU", "cpu", Safe(_sensors.GetCpuSensors));
        foreach (var gpu in Safe(_sensors.GetGpus) ?? Array.Empty<GpuReadout>())
            Add("gpu:" + gpu.Id, gpu.Name, "gpu", gpu.Sensors);
        Add("mem", "Memory", "memory", Safe(_sensors.GetMemorySensors));
        Add("mobo", Safe(_sensors.GetMotherboardModel, "Motherboard") ?? "Motherboard", "motherboard", Safe(_sensors.GetMotherboardSensors));
        var storage = Safe(() => _sensors.GetStorageComponents(true));
        if (storage is not null)
        {
            foreach (var (key, component) in storage)
                Add("storage:" + key, component.Name, "storage", component.Sensors);
        }
        var extras = Safe(_sensors.GetSensorExtras);
        if (extras is not null)
        {
            AddExtras(hardware, "battery", "battery", extras.Batteries);
            AddExtras(hardware, "nic", "network", extras.Nics);
            AddExtras(hardware, "cooler", "cooler", extras.Coolers);
            AddExtras(hardware, "fan", "controller", extras.FanSensors);
            AddExtras(hardware, "psu", "psu", extras.Psus);
            AddExtras(hardware, "nvme", "storage", extras.NvmeStorage);
            AddExtras(hardware, "ec", "controller", extras.EmbeddedControllers);
            AddExtras(hardware, "dimm", "module", extras.MemoryModules);
        }

        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var h in hardware)
        {
            foreach (var s in h.Sensors)
                map.TryAdd(s.Id, new Entry(h.Key, s.Type, s.Name));
        }
        lock (_gate)
        {
            _byId = map;
            _builtAtMs = Environment.TickCount64;
        }
        return hardware;
    }

    private static void AddExtras(List<PerfOverlayHardware> hardware, string list, string kind, List<HardwareComponent> components)
    {
        foreach (var c in components)
        {
            if (c.Sensors.Count > 0)
                hardware.Add(new PerfOverlayHardware { Key = "extra:" + list + ":" + c.Id, Name = c.Name, Kind = kind, Sensors = new List<HardwareSensor>(c.Sensors) });
        }
    }

    /// <summary>Builds the dictionary once if it was never built.</summary>
    public void EnsureBuilt()
    {
        bool build;
        lock (_gate) build = _byId is null;
        if (build) Rebuild();
    }

    /// <summary>The entry of a sensor id. An unknown id rebuilds at most once per <see cref="MinRebuildGapMs"/>, since hardware may have appeared.</summary>
    public Entry? Find(string id, bool allowRebuild = true)
    {
        long now = Environment.TickCount64;
        bool rebuild;
        lock (_gate)
        {
            if (_byId is not null && _byId.TryGetValue(id, out var hit)) return hit;
            rebuild = allowRebuild && (_byId is null || now - _builtAtMs >= MinRebuildGapMs);
        }
        if (!rebuild) return null;
        Rebuild();
        lock (_gate) return _byId!.TryGetValue(id, out var found) ? found : null;
    }

    public string? TypeOf(string id)
    {
        lock (_gate) return _byId is not null && _byId.TryGetValue(id, out var e) ? e.Type : null;
    }

    /// <summary>The current sensor list of one source; <paramref name="extras"/> caches the extras read across sources within one tick.</summary>
    public IReadOnlyList<HardwareSensor>? ReadSource(string key, ref SensorExtras? extras)
    {
        try
        {
            if (key == "cpu") return _sensors.GetCpuSensors();
            if (key == "mem") return _sensors.GetMemorySensors();
            if (key == "mobo") return _sensors.GetMotherboardSensors();
            if (key.StartsWith("gpu:", StringComparison.Ordinal))
            {
                var id = key[4..];
                foreach (var g in _sensors.GetGpus())
                {
                    if (g.Id == id) return g.Sensors;
                }
                return null;
            }
            if (key.StartsWith("storage:", StringComparison.Ordinal))
                return _sensors.GetStorageComponents(true).TryGetValue(key[8..], out var drive) ? drive.Sensors : null;
            if (key.StartsWith("extra:", StringComparison.Ordinal))
            {
                extras ??= _sensors.GetSensorExtras();
                var rest = key[6..];
                var colon = rest.IndexOf(':');
                var list = rest[..colon];
                var id = rest[(colon + 1)..];
                var components = list switch
                {
                    "battery" => extras.Batteries,
                    "nic" => extras.Nics,
                    "cooler" => extras.Coolers,
                    "fan" => extras.FanSensors,
                    "psu" => extras.Psus,
                    "nvme" => extras.NvmeStorage,
                    "ec" => extras.EmbeddedControllers,
                    "dimm" => extras.MemoryModules,
                    _ => null,
                };
                return components?.Find(c => c.Id == id)?.Sensors;
            }
        }
        catch
        {
        }
        return null;
    }

    private static T? Safe<T>(Func<T> read, T? fallback = default)
    {
        try { return read(); }
        catch { return fallback; }
    }
}
