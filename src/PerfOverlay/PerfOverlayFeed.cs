using System;
using System.Collections.Generic;
using Nexus.Service.Activity;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;

namespace Nexus.Service.PerfOverlay;

/// <summary>Builds the performance overlay's poll response and holds the overlay's fps capture demand.</summary>
public sealed class PerfOverlayFeed
{
    public const string FpsDemandSource = "perf-overlay";
    public const int MaxGraphFrames = 512;
    /// <summary>Window of the average and 1% low.</summary>
    public static readonly TimeSpan StatsWindow = TimeSpan.FromSeconds(10);

    private readonly ISensorProvider _sensors;
    private readonly IFpsProvider _fps;
    private readonly IConfigStore _store;
    private readonly IFocusDetailsProvider? _focus;
    private readonly GameCatalog? _catalog;
    private readonly object _gameGate = new();
    private string? _lastExe;
    private bool _lastExeIsGame;
    private long _lastExeCheckMs;
    private const long GameRecheckMs = 30_000;

    public PerfOverlayFeed(ISensorProvider sensors, IFpsProvider fps, IConfigStore store,
        IFocusDetailsProvider? focus = null, GameCatalog? catalog = null)
    {
        _sensors = sensors;
        _fps = fps;
        _store = store;
        _focus = focus;
        _catalog = catalog;
        _store.OnChanged += UpdateDemand;
    }

    /// <summary>Asks for fps capture while the overlay is on and something it shows reads fps.</summary>
    public void UpdateDemand()
    {
        try
        {
            ApplyDemand(PerfOverlayRules.Normalized(_store.Load().PerfOverlay));
        }
        catch { }
    }

    private void ApplyDemand(PerfOverlaySettings normalized) =>
        _fps.SetDemand(FpsDemandSource, normalized.Enabled && PerfOverlayRules.WantsFps(normalized));

    public PerfOverlayFeedResponse Read(int graphFrames)
    {
        var root = _store.Load();
        var s = PerfOverlayRules.Normalized(root.PerfOverlay);
        ApplyDemand(s);
        var response = new PerfOverlayFeedResponse();
        if (!s.Enabled)
            return response;

        response.Game = FocusedIsGame();
        var items = PerfOverlayRules.OnItems(s.Items);
        var needs = Needs.Of(items);

        // Only what a configured item shows is read; an unread list stays null.
        var cpu = needs.Cpu ? _sensors.GetCpuSensors() : null;
        var gpu = needs.Gpu ? SummarySensors.PrimaryGpu(_sensors) : null;
        var memory = needs.Memory ? _sensors.GetMemorySensors() : null;
        var rules = needs.TempLevels ? root.Diagnostics?.SensorAlerts : null;
        var sources = new PerfOverlayReadings.Sources(
            cpu,
            gpu?.Sensors,
            memory,
            needs.CpuTemp ? PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.CpuRuleId) : default,
            needs.GpuTemp && gpu is not null ? PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.GpuRuleId(gpu.Id)) : default);

        FramePacing? pacing = null;
        if (needs.Fps)
        {
            var frames = needs.FrameGraph ? Math.Clamp(graphFrames, 0, MaxGraphFrames) : 0;
            if (_fps.TryReadFramePacing(StatsWindow, frames, out var read) && read is not null)
                pacing = read;
        }
        response.Presenting = pacing is not null;
        if (pacing is not null && needs.FrameGraph)
        {
            response.FrameTimesMs = RoundAll(pacing.FrameTimesMs);
            response.MedianMs = Round(pacing.MedianMs, 2);
        }

        foreach (var item in items)
        {
            if (!PerfOverlayCatalog.NeedsServiceRead(item.Id))
                continue;
            var reading = PerfOverlayCatalog.IsFpsMetric(item.Id)
                ? FpsReading(item.Id, pacing)
                : PerfOverlayReadings.Read(item.Id, sources);
            if (reading.V is not null || reading.Cores is not null)
                response.Items.Add(reading);
        }
        return response;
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

        public static Needs Of(List<PerfOverlayItem> items)
        {
            bool cpu = false, gpu = false, memory = false, cpuTemp = false, gpuTemp = false, fps = false, graph = false;
            foreach (var item in items)
            {
                if (PerfOverlayCatalog.IsFpsMetric(item.Id))
                {
                    fps = true;
                    graph |= item.Id == PerfOverlayCatalog.FrametimeId && item.Show == PerfOverlayModes.Graph;
                }
                else if (item.Id.StartsWith("cpu.", StringComparison.Ordinal))
                {
                    cpu = true;
                    cpuTemp |= item.Id == "cpu.temp";
                }
                else if (item.Id.StartsWith("gpu.", StringComparison.Ordinal))
                {
                    gpu = true;
                    gpuTemp |= item.Id == "gpu.temp";
                }
                else if (item.Id == "ram.used")
                {
                    memory = true;
                }
            }
            return new Needs(cpu, gpu, memory, cpuTemp, gpuTemp, fps, graph);
        }
    }

    private const long AvailabilityTtlMs = 60_000;
    private readonly object _availabilityGate = new();
    private Dictionary<string, bool>? _availability;
    private long _availabilityAtMs;

    /// <summary>Whether this machine's sensors supply each catalog metric, cached for a minute: the settings reads would otherwise poll hardware on every edit.</summary>
    public IReadOnlyDictionary<string, bool> Availability()
    {
        var now = Environment.TickCount64;
        lock (_availabilityGate)
        {
            if (_availability is not null && now - _availabilityAtMs < AvailabilityTtlMs)
                return _availability;
        }
        var map = ReadAvailability();
        lock (_availabilityGate)
        {
            _availability = map;
            _availabilityAtMs = now;
        }
        return map;
    }

    private Dictionary<string, bool> ReadAvailability()
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            var gpu = SummarySensors.PrimaryGpu(_sensors);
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

    private static float[] RoundAll(float[] values)
    {
        for (var i = 0; i < values.Length; i++)
            values[i] = MathF.Round(values[i], 2);
        return values;
    }
}
