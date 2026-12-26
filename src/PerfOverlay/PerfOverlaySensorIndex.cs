using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sensors;

namespace Nexus.Service.PerfOverlay;

public enum PerfSourceKind { Cpu, Memory, Motherboard, Gpu, Storage, Extra, Network }

/// <summary>Where a sensor list comes from, parsed once at index build so a tick does no string work.</summary>
public readonly record struct PerfSourceRef(PerfSourceKind Kind, string Id = "", string List = "");

/// <summary>One piece of hardware and its sensors, as the picker lists them.</summary>
public sealed class PerfOverlayHardware
{
    public PerfSourceRef Source { get; init; }
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>The monitoring picker's category key: "cpu" | "gpu" | "gpu2" | "igpu" | "memory" | "memoryModule" | "motherboard" | "storage" | "network" | "battery" | "cooler" | "fanSensors" | "psu" | "embeddedController".</summary>
    public string Kind { get; init; } = "";
    public List<HardwareSensor> Sensors { get; init; } = new();
}

/// <summary>Sensor id to its hardware source. Built once, then again for the picker and, in the background, while a shown id is unknown; a tick never waits for a rebuild.</summary>
public sealed class PerfOverlaySensorIndex
{
    private const long MinSearchGapMs = 2_000;
    // Waits between the searches for one set of unknown ids on unchanged hardware; after the last one only a change of either, or a settings change, searches again.
    private static readonly long[] SearchDelaysMs = { 2_000, 5_000, 10_000, 30_000 };
    internal static int MaxSearches => SearchDelaysMs.Length + 1;
    private const long SettingsSearchGapMs = 30_000;

    public sealed record Entry(PerfSourceRef Source, string Type, string Name);

    private readonly ISensorProvider _sensors;
    private readonly Func<string?> _preferredGpu;
    private readonly Func<long> _nowMs;
    // Held for a whole rebuild so the picker, the first build and a background search never walk the hardware at once. Taken before _gate.
    private readonly object _rebuildGate = new();
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _byId;
    private long _builtAtMs;
    private (long Revision, int UnknownIds)? _searchedFor;
    private int _searches;
    private long _nextSearchAtMs;
    private bool _settingsChanged;
    private Task _search = Task.CompletedTask;

    /// <param name="preferredGpu">The stored Cooling.PreferredGpuId (a model name; null or empty = auto).</param>
    public PerfOverlaySensorIndex(ISensorProvider sensors, Func<string?>? preferredGpu = null, Func<long>? nowMs = null)
    {
        _sensors = sensors;
        _preferredGpu = preferredGpu ?? (() => null);
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Walks every hardware source; also refreshes the id dictionary.</summary>
    public List<PerfOverlayHardware> Rebuild()
    {
        lock (_rebuildGate) return RebuildLocked();
    }

    private List<PerfOverlayHardware> RebuildLocked(bool volumes = true)
    {
        var hardware = new List<PerfOverlayHardware>();
        void Add(PerfSourceRef source, string key, string name, string kind, IReadOnlyList<HardwareSensor>? sensors)
        {
            if (sensors is null || sensors.Count == 0) return;
            hardware.Add(new PerfOverlayHardware { Source = source, Key = key, Name = name, Kind = kind, Sensors = new List<HardwareSensor>(sensors) });
        }
        Add(new PerfSourceRef(PerfSourceKind.Cpu), "cpu", Safe(() => _sensors.GetCpuModel(), "CPU") ?? "CPU", "cpu", Safe(_sensors.GetCpuSensors));
        var gpus = Safe(_sensors.GetGpus) ?? Array.Empty<GpuReadout>();
        var primary = PerfOverlayGpu.Primary(gpus, _preferredGpu());
        foreach (var gpu in gpus)
        {
            foreach (var category in PerfOverlayGpu.Categories(gpu, primary, gpus))
                Add(new PerfSourceRef(PerfSourceKind.Gpu, gpu.Id), "gpu:" + gpu.Id, gpu.Name, category, gpu.Sensors);
        }
        Add(new PerfSourceRef(PerfSourceKind.Memory), "mem", "Memory", "memory", Safe(_sensors.GetMemorySensors));
        var mobo = Safe(_sensors.GetMotherboardSensorsCached);
        if (mobo is not null) mobo = mobo.Where(x => !PerfOverlayExclusions.IsMotherboardNic(x.Id)).ToList();
        Add(new PerfSourceRef(PerfSourceKind.Motherboard), "mobo", Safe(_sensors.GetMotherboardModel, "Motherboard") ?? "Motherboard", "motherboard", mobo);
        var storage = volumes ? Safe(() => _sensors.GetStorageComponents(true)) : null;
        if (storage is not null)
        {
            foreach (var (key, component) in storage)
            {
                if (PerfOverlayExclusions.IsSmartDrive(key)) continue;
                Add(new PerfSourceRef(PerfSourceKind.Storage, key), "storage:" + key, component.Name, "storage", component.Sensors);
            }
        }
        var extras = Safe(_sensors.GetSensorExtras);
        if (extras is not null)
        {
            AddExtras(hardware, "battery", "battery", extras.Batteries);
            // The dashboard's three totals, not each adapter: Windows reports every filter and scheduler pseudo-adapter as its own NIC.
            Add(new PerfSourceRef(PerfSourceKind.Network), "network", "Network", "network", SensorSnapshotResolver.BuildNicNetworkSensors(extras.Nics));
            AddExtras(hardware, "cooler", "cooler", extras.Coolers);
            AddExtras(hardware, "fan", "fanSensors", extras.FanSensors);
            AddExtras(hardware, "psu", "psu", extras.Psus);
            AddExtras(hardware, "ec", "embeddedController", extras.EmbeddedControllers);
            AddExtras(hardware, "dimm", "memoryModule", extras.MemoryModules);
        }

        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var h in hardware)
        {
            foreach (var s in h.Sensors)
                map.TryAdd(s.Id, new Entry(h.Source, s.Type, s.Name));
        }
        lock (_gate)
        {
            // Hardware that is away right now keeps its entries, so its sensors read again as soon as it returns.
            if (_byId is not null)
            {
                foreach (var (id, entry) in _byId) map.TryAdd(id, entry);
            }
            _byId = map;
            _builtAtMs = _nowMs();
        }
        return hardware;
    }

    private static void AddExtras(List<PerfOverlayHardware> hardware, string list, string kind, List<HardwareComponent> components)
    {
        foreach (var c in components)
        {
            if (c.Sensors.Count > 0)
                hardware.Add(new PerfOverlayHardware { Source = new PerfSourceRef(PerfSourceKind.Extra, c.Id, list), Key = "extra:" + list + ":" + c.Id, Name = c.Name, Kind = kind, Sensors = new List<HardwareSensor>(c.Sensors) });
        }
    }

    /// <summary>Builds the dictionary once if it was never built.</summary>
    public void EnsureBuilt()
    {
        if (IsBuilt()) return;
        lock (_rebuildGate)
        {
            if (!IsBuilt()) RebuildLocked();
        }
    }

    private bool IsBuilt()
    {
        lock (_gate) return _byId is not null;
    }

    /// <summary>The entry of a sensor id, or null while no build has seen it.</summary>
    public Entry? Find(string id)
    {
        lock (_gate) return _byId is not null && _byId.TryGetValue(id, out var hit) ? hit : null;
    }

    /// <summary>
    /// Called by each tick that shows an unknown sensor id: rebuilds on a pool thread once the sensors are open, at most <see cref="MaxSearches"/>
    /// times until the hardware or the unknown ids change, then once per settings change. The hardware revision covers what the provider can tell cheaply; the retries cover the rest.
    /// </summary>
    /// <param name="unknownIds">Hash of the unknown ids.</param>
    /// <param name="volumes">True when one of them is a volume's. Reading free space can wake a sleeping drive, so no other search does it.</param>
    public void SearchInBackground(int unknownIds, bool volumes)
    {
        if (!_sensors.ReadyAsync().IsCompleted) return;
        long? revision = null;
        try { revision = _sensors.GetHardwareRevision(); }
        catch { }
        lock (_gate)
        {
            if (!_search.IsCompleted) return;
            var key = (revision ?? _searchedFor?.Revision ?? 0, unknownIds);
            if (_searchedFor != key)
            {
                _searchedFor = key;
                _searches = 0;
                _nextSearchAtMs = _builtAtMs + MinSearchGapMs;
            }
            var now = _nowMs();
            if (_searches < MaxSearches)
            {
                if (now < _nextSearchAtMs) return;
                if (_searches < SearchDelaysMs.Length) _nextSearchAtMs = now + SearchDelaysMs[_searches];
                _searches++;
            }
            else if (!_settingsChanged || now - _builtAtMs < SettingsSearchGapMs)
            {
                return;
            }
            _settingsChanged = false;
            _search = Task.Run(() =>
            {
                try
                {
                    lock (_rebuildGate) RebuildLocked(volumes);
                }
                catch (Exception ex) { Console.Error.WriteLine($"[perf-overlay] sensor search failed: {ex.Message}"); }
            });
        }
    }

    /// <summary>Lets the next tick that shows an unknown id search once more, <see cref="SettingsSearchGapMs"/> after the last build at the earliest.</summary>
    public void NoteSettingsChanged()
    {
        lock (_gate) _settingsChanged = true;
    }

    /// <summary>The running or last background search, for tests to wait on.</summary>
    internal Task Search
    {
        get { lock (_gate) return _search; }
    }

    public string? TypeOf(string id)
    {
        lock (_gate) return _byId is not null && _byId.TryGetValue(id, out var e) ? e.Type : null;
    }

    private static T? Safe<T>(Func<T> read, T? fallback = default)
    {
        try { return read(); }
        catch { return fallback; }
    }
}

/// <summary>The dashboard's GPU split (resolvePrimaryGpu, gpu2Components, igpuComponents in nexus-web), so the overlay's GPU is the card the monitoring picker calls GPU.</summary>
public static class PerfOverlayGpu
{
    /// <summary>The preferred model while a present card has that name, else <see cref="SummarySensors.PrimaryGpu(IReadOnlyList{GpuReadout})"/>.</summary>
    public static GpuReadout? Primary(IReadOnlyList<GpuReadout> gpus, string? preferredName)
    {
        if (!string.IsNullOrEmpty(preferredName))
        {
            foreach (var g in gpus)
            {
                if (g.Name == preferredName) return g;
            }
        }
        return SummarySensors.PrimaryGpu(gpus);
    }

    /// <summary>The picker categories a card is listed under: "gpu" for the primary; "igpu" for an integrated card beside a discrete one (a preferred iGPU is listed under both, as the dashboard does); "gpu2" for any other discrete card. An integrated card that is not primary on a box with no discrete card gets none, as in the dashboard.</summary>
    public static IEnumerable<string> Categories(GpuReadout gpu, GpuReadout? primary, IReadOnlyList<GpuReadout> gpus)
    {
        if (ReferenceEquals(gpu, primary)) yield return "gpu";
        if (gpu.Integrated)
        {
            foreach (var g in gpus)
            {
                if (g.Integrated) continue;
                yield return "igpu";
                yield break;
            }
        }
        else if (!ReferenceEquals(gpu, primary))
        {
            yield return "gpu2";
        }
    }
}

/// <summary>Sources the overlay never offers, each with its reason; the index skips them so neither the picker nor a tick sees them.</summary>
public static class PerfOverlayExclusions
{
    /// <summary>SMART drives (the smart/* storage components; the same LHM drives as the extras NVMe/SATA list, which the index does not walk): their values refresh only on the SMART poll schedule, so an overlay line would sit on a stale number.</summary>
    public static bool IsSmartDrive(string storageKey) => LhmComponentIdentifiers.IsSmartStorageComponent(storageKey);

    /// <summary>LinuxSensorProvider's per-interface rates on the motherboard ("mobo/nic/&lt;iface&gt;/rx|tx"): the Network group's totals already sum every adapter.</summary>
    public static bool IsMotherboardNic(string sensorId) => sensorId.StartsWith("mobo/nic/", StringComparison.Ordinal);
}

/// <summary>The hardware lists one overlay tick reads, each fetched at most once per tick and shared by metrics and sensors; the motherboard comes from the cached reader.</summary>
public sealed class PerfOverlayTickSources
{
    private readonly ISensorProvider _sensors;
    private IReadOnlyList<HardwareSensor>? _cpu, _memory, _mobo, _network;
    private IReadOnlyList<GpuReadout>? _gpus;
    private IReadOnlyDictionary<string, StorageComponent>? _storage;
    private SensorExtras? _extras;

    public PerfOverlayTickSources(ISensorProvider sensors)
    {
        _sensors = sensors;
    }

    /// <summary>Starts a new tick: every list is fetched again on first use.</summary>
    public void Reset()
    {
        _cpu = _memory = _mobo = _network = null;
        _gpus = null;
        _storage = null;
        _extras = null;
    }

    public IReadOnlyList<HardwareSensor> Cpu => _cpu ??= _sensors.GetCpuSensors();
    public IReadOnlyList<HardwareSensor> Memory => _memory ??= _sensors.GetMemorySensors();
    public IReadOnlyList<GpuReadout> Gpus => _gpus ??= _sensors.GetGpus();
    public IReadOnlyList<HardwareSensor> Motherboard => _mobo ??= _sensors.GetMotherboardSensorsCached();
    private IReadOnlyDictionary<string, StorageComponent> Storage => _storage ??= _sensors.GetStorageComponents(true);
    private SensorExtras Extras => _extras ??= _sensors.GetSensorExtras();

    /// <summary>The sensor list behind a parsed source; null when it is gone.</summary>
    public IReadOnlyList<HardwareSensor>? ListFor(in PerfSourceRef source)
    {
        try
        {
            switch (source.Kind)
            {
                case PerfSourceKind.Cpu: return Cpu;
                case PerfSourceKind.Memory: return Memory;
                case PerfSourceKind.Motherboard: return Motherboard;
                case PerfSourceKind.Gpu:
                    foreach (var g in Gpus)
                    {
                        if (g.Id == source.Id) return g.Sensors;
                    }
                    return null;
                case PerfSourceKind.Storage:
                    return Storage.TryGetValue(source.Id, out var drive) ? drive.Sensors : null;
                case PerfSourceKind.Network:
                    return _network ??= SensorSnapshotResolver.BuildNicNetworkSensors(Extras.Nics);
                case PerfSourceKind.Extra:
                    var components = source.List switch
                    {
                        "battery" => Extras.Batteries,
                        "cooler" => Extras.Coolers,
                        "fan" => Extras.FanSensors,
                        "psu" => Extras.Psus,
                        "ec" => Extras.EmbeddedControllers,
                        "dimm" => Extras.MemoryModules,
                        _ => null,
                    };
                    if (components is null) return null;
                    foreach (var c in components)
                    {
                        if (c.Id == source.Id) return c.Sensors;
                    }
                    return null;
            }
        }
        catch
        {
        }
        return null;
    }
}
