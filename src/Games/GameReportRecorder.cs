using Microsoft.Extensions.Hosting;
using Nexus.Service.Activity;
using Nexus.Service.FocusModes;
using Nexus.Service.Fps;
using Nexus.Service.Models.Sensors;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Games;

/// <summary>
/// Records one report per game run, launch to exit, spanning alt-tabs. Runs are the game processes FocusModeState
/// tracks; this notes a focused catalog game itself so reports do not depend on fps tracking being on. Once a second
/// it reads the same sensor snapshots the monitoring sampler refreshes that second, so it adds no hardware reads.
/// </summary>
public sealed class GameReportRecorder : IHostedService, IDisposable
{
    public const string FpsDemandSource = "game-reports";
    /// <summary>Shorter runs (a launcher flash, a crash at start) keep no report.</summary>
    public const int MinRunSeconds = 60;
    private static readonly TimeSpan PacingWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FrameWindow = TimeSpan.FromSeconds(1);

    private readonly IFpsProvider _fps;
    private readonly IFocusDetailsProvider _focusDetails;
    private readonly GameCatalog _catalog;
    private readonly IConfigStore _config;
    private readonly ISensorProvider _sensors;
    private readonly FocusModeState _focus;
    private readonly GameReportStore _store;

    private readonly object _lock = new();
    private readonly Dictionary<(int Pid, long Started), Run> _runs = new();
    private readonly Dictionary<string, string> _storeByGame = new(StringComparer.Ordinal);
    private readonly int _fpsIndex = Array.IndexOf(GameReportBuilder.SeriesIds, "fps");
    private readonly int _low1Index = Array.IndexOf(GameReportBuilder.SeriesIds, "fps.low1");
    private readonly int _frameIndex = Array.IndexOf(GameReportBuilder.SeriesIds, "frametime");
    private readonly int _frameMaxIndex = Array.IndexOf(GameReportBuilder.SeriesIds, "frametime.max");
    private CancellationTokenSource? _cts;
    private Task? _pollTask;

    private sealed class Run
    {
        public required string Id { get; init; }
        public required TrackedGame Game { get; init; }
        public required long StartedUtcMs { get; init; }
        public GameReportAccumulator Samples { get; } = new();
    }

    public GameReportRecorder(IFpsProvider fps, IFocusDetailsProvider focusDetails, GameCatalog catalog, IConfigStore config,
        ISensorProvider sensors, FocusModeState focus, GameReportStore store)
    {
        _fps = fps;
        _focusDetails = focusDetails;
        _catalog = catalog;
        _config = config;
        _sensors = sensors;
        _focus = focus;
        _store = store;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_pollTask is not null)
        {
            try { await _pollTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
        List<Run> open;
        lock (_lock)
        {
            open = _runs.Values.ToList();
            _runs.Clear();
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var run in open) Persist(run, now);
    }

    public void Dispose() => _cts?.Dispose();

    private async Task PollLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(GameReportBuilder.SampleMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
                catch (Exception ex) { ServiceLog.Warn($"[game-reports] tick failed: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal void Tick(long nowMs)
    {
        if (!IsEnabled())
        {
            _fps.SetDemand(FpsDemandSource, false);
            lock (_lock) _runs.Clear();
            return;
        }

        var details = _focusDetails.GetCurrentFocusDetails();
        if (details is { Pid: > 0, ExePath: { Length: > 0 } exe } && _catalog.TryResolve(exe, out var identity))
        {
            lock (_lock) _storeByGame[identity.GameKey] = identity.Store;
            _focus.NoteGameStarted(identity.GameKey, identity.Name, details.Pid);
        }

        var games = _focus.Games;
        List<Run> ended;
        lock (_lock)
        {
            ended = _runs.Where(kv => !games.Any(g => g.Pid == kv.Key.Pid && g.StartedUtcMs == kv.Key.Started)).Select(kv => kv.Value).ToList();
            foreach (var run in ended) _runs.Remove((run.Game.Pid, run.Game.StartedUtcMs));
            foreach (var g in games)
            {
                var key = (g.Pid, g.StartedUtcMs);
                if (!_runs.ContainsKey(key))
                    _runs[key] = new Run { Id = Guid.NewGuid().ToString("N"), Game = g, StartedUtcMs = nowMs };
            }
        }
        foreach (var run in ended) Persist(run, nowMs);

        bool any;
        lock (_lock) any = _runs.Count > 0;
        // Capture runs only while a game does; its first second has no fps yet.
        _fps.SetDemand(FpsDemandSource, any);
        if (!any) return;

        var row = SampleHardware();
        var focusedPid = details?.Pid ?? 0;
        FramePacing? pacing = null;
        FrameStats? frames = null;
        lock (_lock)
        {
            if (_runs.Keys.Any(k => k.Pid == focusedPid) && _fps.TryReadFramePacing(PacingWindow, out var read)) pacing = read;
            if (pacing is not null && _fps.TryReadFrameStats(FrameWindow, out var stats)) frames = stats;
            foreach (var run in _runs.Values)
            {
                var focused = run.Game.Pid == focusedPid;
                var r = (float[])row.Clone();
                r[_fpsIndex] = focused && pacing is not null ? (float)pacing.Fps : float.NaN;
                r[_low1Index] = focused && pacing?.Low1Fps is { } low ? (float)low : float.NaN;
                r[_frameIndex] = focused && frames is not null ? (float)frames.AvgMs : float.NaN;
                r[_frameMaxIndex] = focused && frames is not null ? (float)frames.MaxMs : float.NaN;
                run.Samples.Add(nowMs, r, focused);
            }
        }
    }

    private float[] SampleHardware()
    {
        var ids = GameReportBuilder.SeriesIds;
        var row = new float[ids.Length];
        Array.Fill(row, float.NaN);
        var gpu = PerfOverlayGpu.Primary(_sensors.GetGpus(), _config.Load().Cooling?.PreferredGpuId);
        var src = new PerfOverlayReadings.Sources(_sensors.GetCpuSensors(), gpu?.Sensors, _sensors.GetMemorySensors(), default, default);
        for (var i = 0; i < ids.Length; i++)
        {
            if (i == _fpsIndex || i == _low1Index || i == _frameIndex || i == _frameMaxIndex) continue;
            if (PerfOverlayReadings.Read(ids[i], src).V is { } v && double.IsFinite(v)) row[i] = (float)v;
        }
        return row;
    }

    private void Persist(Run run, long endedUtcMs)
    {
        if (run.Samples.RowCount < MinRunSeconds) return;
        string store;
        lock (_lock) store = _storeByGame.GetValueOrDefault(run.Game.GameKey, "");
        var head = new GameReportSummary
        {
            Id = run.Id, GameKey = run.Game.GameKey, GameName = run.Game.Name, Store = store,
            StartedUtcMs = run.StartedUtcMs, EndedUtcMs = endedUtcMs,
        };
        try
        {
            _store.Save(run.Samples.Build(head));
            ServiceLog.Info($"[game-reports] saved {ServiceLog.Redactable("game", run.Game.Name)} ({run.Samples.RowCount} s)");
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[game-reports] save failed: {ServiceLog.RedactableException(ex)}");
        }
    }

    private bool IsEnabled()
    {
        try { return _config.Load().Fps?.SessionReportsEnabled ?? true; }
        catch { return true; }
    }
}
