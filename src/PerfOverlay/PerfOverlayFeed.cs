using System;
using System.Collections.Generic;
using Nexus.Service.Activity;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;

namespace Nexus.Service.PerfOverlay;

/// <summary>Builds the performance overlay's poll response and holds the overlay's fps capture demand.</summary>
public sealed class PerfOverlayFeed
{
    public const string FpsDemandSource = "perf-overlay";
    /// <summary>Window of the average and 1% low.</summary>
    public static readonly TimeSpan StatsWindow = TimeSpan.FromSeconds(10);

    private readonly ISensorProvider _sensors;

    /// <summary>Where every hardware sensor id lives; shared by the sources list, state units and the per-tick reads.</summary>
    public PerfOverlaySensorIndex SensorIndex { get; }
    private readonly IFpsProvider _fps;
    private readonly IConfigStore _store;
    private readonly IFocusDetailsProvider? _focus;
    private readonly GameCatalog? _catalog;
    private readonly PerfOverlayEditing? _editing;
    private readonly object _gameGate = new();
    private string? _lastExe;
    private bool _lastExeIsGame;
    private long _lastExeCheckMs;
    private const long GameRecheckMs = 30_000;

    public PerfOverlayFeed(ISensorProvider sensors, IFpsProvider fps, IConfigStore store,
        IFocusDetailsProvider? focus = null, GameCatalog? catalog = null, PerfOverlayEditing? editing = null, Func<long>? nowMs = null)
    {
        _sensors = sensors;
        SensorIndex = new PerfOverlaySensorIndex(sensors, PreferredGpu, nowMs);
        _fps = fps;
        _store = store;
        _focus = focus;
        _catalog = catalog;
        _editing = editing;
        _tick = new PerfOverlayTickSources(sensors);
        _store.OnChanged += OnSettingsChanged;
    }

    private string? PreferredGpu() => _store.Load().Cooling?.PreferredGpuId;

    // The normalized settings block, built once per settings change so a tick only reads the cached shown items.
    private sealed record Compiled(string Mode, PerfOverlayItem[] Items, Needs Needs, bool WantsFps, string? PreferredGpu)
    {
        public bool Active => PerfOverlayRules.IsActive(Mode);
        public bool GamesOnly => Mode == PerfOverlayRules.ModeGames;
    }

    private readonly object _readGate = new();
    private readonly PerfOverlayTickSources _tick;
    private Compiled? _compiled;

    private void OnSettingsChanged()
    {
        lock (_readGate) _compiled = null;
        SensorIndex.NoteSettingsChanged();
        UpdateDemand();
    }

    /// <summary>Asks for fps capture while the overlay is on and something it shows reads fps.</summary>
    public void UpdateDemand()
    {
        try
        {
            lock (_readGate) _ = Current();
        }
        catch { }
    }

    private Compiled Current()
    {
        if (_compiled is { } cached) return cached;
        var settings = _store.Load();
        var s = PerfOverlayRules.Normalized(settings.PerfOverlay);
        var items = s.Items!.ToArray();
        if (Array.Exists(items, i => i.Sensor is not null)) SensorIndex.EnsureBuilt();
        var compiled = new Compiled(s.Mode, items, Needs.Of(items), PerfOverlayRules.WantsFps(s), settings.Cooling?.PreferredGpuId);
        // Games mode needs PresentMon running to know whether the focused game is presenting, even without an fps item.
        _fps.SetDemand(FpsDemandSource, compiled.Active && (compiled.WantsFps || compiled.GamesOnly));
        _compiled = compiled;
        return compiled;
    }

    public PerfOverlayFeedResponse Read()
    {
        lock (_readGate)
        {
            return ReadLocked();
        }
    }

    /// <summary>Presents of the last <see cref="LiveWindow"/> the first poll gets; later polls get only newer ones.</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(10);

    /// <summary>The presents since <paramref name="cursor"/> while a frame-time graph is shown; empty otherwise.</summary>
    public PerfOverlayFramesResponse ReadFrames(long cursor)
    {
        bool graph;
        lock (_readGate)
        {
            var compiled = Current();
            graph = (compiled.Active || _editing?.Active == true) && compiled.Needs.FrameGraph;
        }
        if (!graph || !_fps.TryReadFramesSince(cursor, LiveWindow, out var frames) || frames is null)
            return new PerfOverlayFramesResponse();
        return new PerfOverlayFramesResponse { Cursor = frames.Cursor, Ago = frames.AgoMs, Ms = frames.FrameMs };
    }

    private PerfOverlayFeedResponse ReadLocked()
    {
        var compiled = Current();
        var response = new PerfOverlayFeedResponse();
        if (!compiled.Active && _editing?.Active != true)
            return response;

        response.Game = FocusedIsGame();
        var items = compiled.Items;
        var needs = compiled.Needs;

        // One read per hardware list per tick, shared by metrics and sensors; a list no shown item uses is never read.
        var tick = _tick;
        tick.Reset();
        var cpu = needs.Cpu ? tick.Cpu : null;
        var gpu = needs.Gpu ? PerfOverlayGpu.Primary(tick.Gpus, compiled.PreferredGpu) : null;
        var memory = needs.Memory ? tick.Memory : null;
        var rules = needs.TempLevels ? _store.Load().Diagnostics?.SensorAlerts : null;
        var sources = new PerfOverlayReadings.Sources(
            cpu,
            gpu?.Sensors,
            memory,
            needs.CpuTemp ? PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.CpuRuleId) : default,
            needs.GpuTemp && gpu is not null ? PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.GpuRuleId(gpu.Id)) : default);

        FramePacing? pacing = null;
        if (needs.Fps || (compiled.GamesOnly && response.Game))
        {
            if (_fps.TryReadFramePacing(StatsWindow, out var read) && read is not null)
                pacing = read;
        }
        response.Presenting = pacing is not null;
        if (pacing is not null && needs.FrameGraph)
        {
            response.MedianMs = Round(pacing.MedianMs, 2);
        }

        var unknown = false;
        var unknownVolume = false;
        var unknownIds = new HashCode();
        foreach (var item in items)
        {
            PerfOverlayReading reading;
            if (item.Sensor is { } sensor)
            {
                if (SensorIndex.Find(sensor) is not { } entry)
                {
                    unknown = true;
                    unknownVolume |= sensor.StartsWith("storage/", StringComparison.Ordinal);
                    unknownIds.Add(sensor);
                    continue;
                }
                reading = ReadSensor(sensor, entry, tick);
            }
            else if (item.Metric is { } metric)
            {
                if (!PerfOverlayCatalog.NeedsServiceRead(metric)) continue;
                reading = PerfOverlayCatalog.IsFpsMetric(metric) ? FpsReading(metric, pacing) : PerfOverlayReadings.Read(metric, sources);
            }
            else
            {
                continue;
            }
            reading.Id = item.Id;
            if (reading.V is not null || reading.Cores is not null)
                response.Items.Add(reading);
        }
        if (unknown) SensorIndex.SearchInBackground(unknownIds.ToHashCode(), unknownVolume);
        return response;
    }

    private static PerfOverlayReading ReadSensor(string sensorId, PerfOverlaySensorIndex.Entry entry, PerfOverlayTickSources tick)
    {
        var reading = new PerfOverlayReading();
        if (tick.ListFor(entry.Source) is not { } list) return reading;
        foreach (var sensor in list)
        {
            if (sensor.Id != sensorId) continue;
            reading.V = PerfOverlayReadings.SensorValue(sensor);
            break;
        }
        return reading;
    }

    private static PerfOverlayReading FpsReading(string id, FramePacing? pacing) => new()
    {
        Id = id,
        V = pacing is null ? null : id switch
        {
            "fps" => Math.Round(pacing.Fps, 1),
            "fps.low1" => Round(pacing.Low1Fps, 1),
            "fps.avg" => Round(pacing.AvgFps, 1),
            PerfOverlayCatalog.FrametimeId => Math.Round(pacing.FrameMs, 2),
            _ => null,
        },
    };

    /// <summary>Which sources the configured items need.</summary>
    private readonly record struct Needs(bool Cpu, bool Gpu, bool Memory, bool CpuTemp, bool GpuTemp, bool Fps, bool FrameGraph)
    {
        public bool TempLevels => CpuTemp || GpuTemp;

        public static Needs Of(PerfOverlayItem[] items)
        {
            bool cpu = false, gpu = false, memory = false, cpuTemp = false, gpuTemp = false, fps = false, graph = false;
            foreach (var item in items)
            {
                var id = item.Sensor is null ? item.Metric : null;
                if (id is null) continue;
                if (PerfOverlayCatalog.IsFpsMetric(id))
                {
                    fps = true;
                    graph |= id == PerfOverlayCatalog.FrametimeId && item.Show == PerfOverlayModes.Graph;
                }
                else if (id.StartsWith("cpu.", StringComparison.Ordinal))
                {
                    cpu = true;
                    cpuTemp |= id == "cpu.temp";
                }
                else if (id.StartsWith("gpu.", StringComparison.Ordinal))
                {
                    gpu = true;
                    gpuTemp |= id == "gpu.temp";
                }
                else if (id == "ram.used")
                {
                    memory = true;
                }
            }
            return new Needs(cpu, gpu, memory, cpuTemp, gpuTemp, fps, graph);
        }
    }

    /// <summary>The sensor-type lookup for a settings block; builds the id dictionary once first when a sensor item exists.</summary>
    public Func<string, string?> SensorTypeFor(PerfOverlaySettings stored)
    {
        if (stored.Items is not null)
        {
            foreach (var item in stored.Items)
            {
                if (item?.Sensor is { Length: > 0 })
                {
                    SensorIndex.EnsureBuilt();
                    break;
                }
            }
        }
        return SensorIndex.TypeOf;
    }

    /// <summary>Everything the picker offers: frame stats, smart metrics with what they resolve to now, and every hardware sensor. Walks the hardware, so only on demand.</summary>
    public PerfOverlaySourcesResponse ReadSources()
    {
        var hardware = SensorIndex.Rebuild();
        var response = new PerfOverlaySourcesResponse();
        var availability = Availability();
        IReadOnlyList<HardwareSensor>? cpu = null, memory = null, gpuSensors = null;
        var primary = PerfOverlayGpu.Primary(_sensors.GetGpus(), PreferredGpu());
        foreach (var h in hardware)
        {
            if (h.Key == "cpu") cpu = h.Sensors;
            else if (h.Key == "mem") memory = h.Sensors;
            else if (primary is not null && h.Key == "gpu:" + primary.Id) gpuSensors = h.Sensors;
        }
        var sources = new PerfOverlayReadings.Sources(cpu, gpuSensors, memory, default, default);
        foreach (var metric in PerfOverlayCatalog.All)
        {
            var entry = new PerfOverlayMetricSource
            {
                Metric = metric.Id,
                Name = metric.Name,
                Group = metric.Group,
                Unit = metric.Unit,
                Modes = metric.Modes,
                Available = !availability.TryGetValue(metric.Id, out var ok) || ok,
                ResolvedName = PerfOverlayReadings.ResolvedName(metric.Id, sources),
            };
            if (metric.Group == "fps") response.Frame.Add(entry);
            else response.Metrics.Add(entry);
        }
        foreach (var h in hardware)
        {
            var source = new PerfOverlayHardwareSource { Id = h.Key, Name = h.Name, Kind = h.Kind, Group = HardwareGroup(h) };
            foreach (var sensor in h.Sensors)
            {
                var kind = PerfOverlaySensorKind.Of(sensor.Type);
                source.Sensors.Add(new PerfOverlaySensorSource { Id = sensor.Id, Name = sensor.Name, Type = sensor.Type, Unit = kind.Unit, Modes = kind.Modes, Parent = sensor.Parent?.Name ?? "" });
            }
            response.Hardware.Add(source);
        }
        return response;
    }

    private static string HardwareGroup(PerfOverlayHardware h)
    {
        var group = h.Kind switch { "cpu" => "CPU", "gpu" or "gpu2" or "igpu" => "GPU", "memory" => "RAM", "motherboard" => "MB", "storage" => "DISK", "network" => "NET", _ => "" };
        if (group.Length > 0) return group;
        var name = (h.Name ?? "").Trim().ToUpperInvariant();
        return name.Length > PerfOverlayRules.MaxLabelLength ? name[..PerfOverlayRules.MaxLabelLength].TrimEnd() : name;
    }

    private const long AvailabilityTtlMs = 60_000;
    private readonly object _availabilityGate = new();
    private Dictionary<string, bool>? _availability;
    private long _availabilityAtMs;
    private string? _availabilityGpu;

    /// <summary>Whether this machine's sensors supply each catalog metric, cached for a minute per preferred GPU: the settings reads would otherwise poll hardware on every edit.</summary>
    public IReadOnlyDictionary<string, bool> Availability()
    {
        var now = Environment.TickCount64;
        var preferred = PreferredGpu();
        lock (_availabilityGate)
        {
            if (_availability is not null && now - _availabilityAtMs < AvailabilityTtlMs && _availabilityGpu == preferred)
                return _availability;
        }
        var map = ReadAvailability(preferred);
        lock (_availabilityGate)
        {
            _availability = map;
            _availabilityAtMs = now;
            _availabilityGpu = preferred;
        }
        return map;
    }

    private Dictionary<string, bool> ReadAvailability(string? preferredGpu)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            var gpu = PerfOverlayGpu.Primary(_sensors.GetGpus(), preferredGpu);
            var sources = new PerfOverlayReadings.Sources(_sensors.GetCpuSensors(), gpu?.Sensors, _sensors.GetMemorySensors(), default, default);
            foreach (var metric in PerfOverlayCatalog.All)
            {
                // Frame metrics depend on the focused app, and the overlay draws the clock itself: both always offered.
                map[metric.Id] = !PerfOverlayCatalog.NeedsServiceRead(metric.Id) || PerfOverlayCatalog.IsFpsMetric(metric.Id)
                    || PerfOverlayReadings.Read(metric.Id, sources) is { V: not null };
            }
        }
        catch
        {
            foreach (var metric in PerfOverlayCatalog.All) map[metric.Id] = true;
        }
        return map;
    }

    // One catalog walk per focused exe, repeated now and then so a game installed meanwhile is picked up.
    private bool FocusedIsGame()
    {
        var exe = _focus?.GetCurrentFocusDetails()?.ExePath;
        if (string.IsNullOrEmpty(exe) || _catalog is null)
            return false;
        var now = Environment.TickCount64;
        lock (_gameGate)
        {
            if (string.Equals(exe, _lastExe, StringComparison.OrdinalIgnoreCase) && now - _lastExeCheckMs < GameRecheckMs)
                return _lastExeIsGame;
        }
        var isGame = _catalog.TryResolve(exe, out _);
        lock (_gameGate)
        {
            _lastExe = exe;
            _lastExeIsGame = isGame;
            _lastExeCheckMs = now;
        }
        return isGame;
    }

    private static double? Round(double? value, int digits) => value is { } v ? Math.Round(v, digits) : null;

}
