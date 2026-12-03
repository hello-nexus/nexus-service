using System;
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
    private readonly PerfOverlayRuntime _runtime;
    private readonly IFocusDetailsProvider? _focus;
    private readonly GameCatalog? _catalog;
    private readonly object _gameGate = new();
    private string? _lastExe;
    private bool _lastExeIsGame;
    private long _lastExeCheckMs;
    private const long GameRecheckMs = 30_000;

    public PerfOverlayFeed(ISensorProvider sensors, IFpsProvider fps, IConfigStore store, PerfOverlayRuntime runtime,
        IFocusDetailsProvider? focus = null, GameCatalog? catalog = null)
    {
        _sensors = sensors;
        _fps = fps;
        _store = store;
        _runtime = runtime;
        _focus = focus;
        _catalog = catalog;
        _store.OnChanged += UpdateDemand;
        _runtime.PreviewChanged += UpdateDemand;
    }

    /// <summary>Asks for fps capture while the overlay is on and not hidden by its shortcut (or previewing), and something it shows reads fps.</summary>
    public void UpdateDemand()
    {
        try
        {
            var s = PerfOverlayRules.Normalized(_store.Load().PerfOverlay);
            var preview = _runtime.PreviewActive;
            _fps.SetDemand(FpsDemandSource, preview || (s.Enabled && !s.Hidden && PerfOverlayRules.WantsFps(s)));
        }
        catch { }
    }

    public PerfOverlayFeedResponse Read(int graphFrames)
    {
        var root = _store.Load();
        var s = PerfOverlayRules.Normalized(root.PerfOverlay);
        var preview = _runtime.PreviewActive;
        UpdateDemand();
        var response = new PerfOverlayFeedResponse { Preview = preview };
        if (!s.Enabled && !preview)
            return response;

        response.Game = FocusedIsGame();
        var rules = root.Diagnostics?.SensorAlerts;
        if (s.ShowCpu)
        {
            response.Cpu = PerfOverlayReadings.Cpu(_sensors.GetCpuSensors(),
                PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.CpuRuleId));
        }
        if (s.ShowGpu && SummarySensors.PrimaryGpu(_sensors) is { } gpu)
        {
            response.Gpu = PerfOverlayReadings.Gpu(gpu.Sensors,
                PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.GpuRuleId(gpu.Id)));
        }
        if (s.ShowRam)
            response.Ram = PerfOverlayReadings.Ram(_sensors.GetMemorySensors());

        var frames = s.ShowFrametime ? Math.Clamp(graphFrames, 0, MaxGraphFrames) : 0;
        if (_fps.TryReadFramePacing(StatsWindow, frames, out var pacing) && pacing is not null)
        {
            response.Fps = new PerfOverlayFpsDto
            {
                Fps = Math.Round(pacing.Fps, 1),
                FrameMs = Math.Round(pacing.FrameMs, 2),
                AvgFps = Round(pacing.AvgFps, 1),
                Low1Fps = Round(pacing.Low1Fps, 1),
                MedianMs = Round(pacing.MedianMs, 2),
                FrameTimesMs = RoundAll(pacing.FrameTimesMs),
            };
        }
        return response;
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
