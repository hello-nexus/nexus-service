using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only history tool: per-game fps rollups, or one game's
/// recent sessions when 'game' is given.</summary>
public sealed class GetGameSessionsTool : IMcpTool
{
    internal const int DefaultSessionsLimit = 50;
    internal const int MaxSessionsLimit = 200;
    internal const int DefaultReportsLimit = 20;

    private readonly BinaryFpsSessionStore _store;
    private readonly IConfigStore _config;
    private readonly GameReportStore? _reports;
    private readonly IFpsProvider? _fps;

    public GetGameSessionsTool(BinaryFpsSessionStore store, IConfigStore config, GameReportStore? reports = null, IFpsProvider? fps = null)
    {
        _store = store;
        _config = config;
        _reports = reports;
        _fps = fps;
    }

    public string Name => "get_game_sessions";
    public string Title => "Game Sessions";

    public string Description =>
        "Without 'game': every tracked game's fps rollup (sessions, focused time, frames, min/max/avg " +
        "fps, last played). With 'game' (a gameKey from that rollup): the game's recent sessions " +
        "(started/ended, resolution, refresh rate, fullscreen, capped, min/max/avg fps). supported is " +
        "false on a host with no fps recorder; trackingEnabled reflects the local fps tracking switch. " +
        "With reports=true: recent game runs from the run-report store, newest first, each with avg fps, 1% low fps, " +
        "max CPU and GPU temperature and focused seconds ('game' filters by gameKey). currentFps is the rate being captured now.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"game\":{\"type\":\"string\",\"description\":\"gameKey from a prior get_game_sessions call without 'game'.\"}," +
        "\"reports\":{\"type\":\"boolean\",\"description\":\"Return per-run reports (1% low fps, max CPU/GPU temp) instead of the fps rollup.\"}," +
        "\"limit\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum recent sessions or reports to return.\"}" +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var supported = OperatingSystem.IsWindows();
        var trackingEnabled = _config.Load().Fps?.TrackingEnabled ?? true;
        var game = McpArgs.StringArg(args, "game");

        if (McpArgs.BoolArg(args, "reports"))
        {
            var take = McpArgs.IntArg(args, "limit") is { } n && n > 0 ? Math.Min(n, MaxSessionsLimit) : DefaultReportsLimit;
            var reports = (_reports?.List() ?? new List<GameReportSummary>())
                .Where(r => string.IsNullOrEmpty(game) || string.Equals(r.GameKey, game, StringComparison.Ordinal))
                .Take(take)
                .Select(ToReport)
                .ToList();
            return Task.FromResult(Ok(new McpGameSessionsResult
            {
                Supported = supported,
                TrackingEnabled = trackingEnabled,
                Reports = reports,
                CurrentFps = CurrentFps(),
            }));
        }

        if (string.IsNullOrEmpty(game))
        {
            var games = supported
                ? _store.QueryGameSummaries().Select(ToSummary).OrderByDescending(g => g.LastPlayedUtcMs).ToList()
                : new List<McpGameSummary>();
            var listResult = new McpGameSessionsResult { Supported = supported, TrackingEnabled = trackingEnabled, Games = games, CurrentFps = CurrentFps() };
            return Task.FromResult(Ok(listResult));
        }

        var summaries = _store.QueryGameSummaries();
        if (!summaries.Any(g => string.Equals(g.GameKey, game, StringComparison.Ordinal)))
        {
            var known = summaries.Select(g => g.GameKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var list = known.Count == 0 ? "(no games recorded)" : string.Join(", ", known);
            return Task.FromResult(McpToolExecutionResult.Error(
                $"Unknown game key '{game}'. Known game keys: {list}. Call get_game_sessions without 'game' to list them with names."));
        }

        var limit = McpArgs.IntArg(args, "limit") is { } requested && requested > 0
            ? Math.Min(requested, MaxSessionsLimit)
            : DefaultSessionsLimit;
        var sessions = _store.QuerySessions(game, limit).Select(ToSessionEntry).ToList();
        var sessionsResult = new McpGameSessionsResult
        {
            Supported = supported,
            TrackingEnabled = trackingEnabled,
            Game = game,
            Sessions = sessions,
        };
        return Task.FromResult(Ok(sessionsResult));
    }

    // A read never starts capture: a reading exists only while something (the overlay, a widget) is capturing.
    private double? CurrentFps() =>
        _fps is { } fps && fps is not StubFpsProvider && fps.TryReadCurrentFps(out var value) ? Math.Round(value, 1) : null;

    private static McpGameReport ToReport(GameReportSummary r) => new()
    {
        GameKey = r.GameKey,
        Name = r.GameName,
        StartedUtcMs = r.StartedUtcMs,
        EndedUtcMs = r.EndedUtcMs,
        FocusedSec = r.FocusedSec,
        AvgFps = r.AvgFps is { } a ? Math.Round(a, 1) : null,
        Low1Fps = r.Low1Fps is { } l ? Math.Round(l, 1) : null,
        MaxCpuTemp = r.MaxCpuTemp is { } c ? Math.Round(c, 1) : null,
        MaxGpuTemp = r.MaxGpuTemp is { } g ? Math.Round(g, 1) : null,
    };

    private static McpToolExecutionResult Ok(McpGameSessionsResult result) =>
        McpToolExecutionResult.Ok(JsonSerializer.Serialize(result, AppJsonContext.Default.McpGameSessionsResult));

    private static McpGameSummary ToSummary(FpsGameSummary s) => new()
    {
        GameKey = s.GameKey,
        Name = s.GameName,
        Store = s.Store,
        Sessions = s.Sessions,
        FocusedSec = s.FocusedSec,
        Frames = s.Frames,
        MinFps = s.MinFps,
        MaxFps = s.MaxFps,
        AvgFps = FpsRoutes.AverageFps(s.Frames, s.ValidSec),
        LastPlayedUtcMs = s.LastPlayedUtcMs,
    };

    private static McpGameSessionEntry ToSessionEntry(FpsSessionRecord r) => new()
    {
        StartedUtcMs = r.StartedUtcMs,
        EndedUtcMs = r.EndedUtcMs,
        AvgFps = FpsRoutes.AverageFps(r.Frames, r.ValidSec),
        MinFps = r.MinFps,
        MaxFps = r.MaxFps,
        DispW = r.DispW,
        DispH = r.DispH,
        RefreshHz = r.RefreshHz,
        Fullscreen = r.Fullscreen,
        Capped = r.Capped,
        CapValue = r.CapValue,
    };
}
