using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Sensors;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>get_game_sessions with reports=true: the run-report headlines (1% low, max temperatures) and the live frame rate.</summary>
public sealed class GameReportsToolTests : IDisposable
{
    private sealed class Fps : IFpsProvider
    {
        public double? Reading;
        public void SetDemand(string source, bool wanted) { }
        public HardwareComponent GetComponent() => new() { Id = "fps", Name = "FPS" };
        public bool TryReadCurrentFps(out double fps)
        {
            fps = Reading ?? 0;
            return Reading is not null;
        }
        public void Dispose() { }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-game-reports-tool-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BinaryFpsSessionStore _sessions;
    private readonly GameReportStore _reports;
    private readonly TestableConfigStore _config;

    public GameReportsToolTests()
    {
        Directory.CreateDirectory(_dir);
        _sessions = new BinaryFpsSessionStore(Path.Combine(_dir, "fps"));
        _reports = new GameReportStore(Path.Combine(_dir, "reports"));
        _config = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
    }

    public void Dispose()
    {
        _sessions.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Save(string id, string gameKey, long startedMs, double low1, double cpuTemp, double gpuTemp) =>
        _reports.Save(new GameReport
        {
            Id = id,
            GameKey = gameKey,
            GameName = gameKey + " name",
            StartedUtcMs = startedMs,
            EndedUtcMs = startedMs + 3_600_000,
            FocusedSec = 3400,
            AvgFps = 98.26,
            Low1Fps = low1,
            MaxCpuTemp = cpuTemp,
            MaxGpuTemp = gpuTemp,
        });

    [Fact]
    public async Task Reports_mode_returns_one_one_percent_low_and_the_max_temperatures_newest_first()
    {
        Save("r1", "doom", 1_000_000, 61.04, 88.5, 77);
        Save("r2", "doom", 9_000_000, 55.5, 91, 80);
        Save("r3", "other", 5_000_000, 40, 70, 60);
        var tool = new GetGameSessionsTool(_sessions, _config, _reports, new Fps());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { reports = true, game = "doom" }), CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        var reports = doc.RootElement.GetProperty("reports").EnumerateArray().ToList();
        Assert.Equal(2, reports.Count);
        Assert.Equal(9_000_000, reports[0].GetProperty("startedUtcMs").GetInt64());
        Assert.Equal(55.5, reports[0].GetProperty("low1Fps").GetDouble());
        Assert.Equal(91, reports[0].GetProperty("maxCpuTemp").GetDouble());
        Assert.Equal(80, reports[0].GetProperty("maxGpuTemp").GetDouble());
        Assert.Equal(98.3, reports[0].GetProperty("avgFps").GetDouble());
    }

    [Fact]
    public async Task Limit_caps_the_reports()
    {
        Save("r1", "doom", 1_000_000, 61, 80, 70);
        Save("r2", "doom", 2_000_000, 61, 80, 70);
        var tool = new GetGameSessionsTool(_sessions, _config, _reports, new Fps());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { reports = true, limit = 1 }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(1, doc.RootElement.GetProperty("reports").GetArrayLength());
    }

    [Fact]
    public async Task The_current_fps_is_reported_only_while_something_is_capturing()
    {
        var fps = new Fps();
        var tool = new GetGameSessionsTool(_sessions, _config, _reports, fps);
        var args = JsonSerializer.SerializeToElement(new { reports = true });

        using var idle = JsonDocument.Parse((await tool.ExecuteAsync(args, CancellationToken.None)).Text);
        fps.Reading = 143.46;
        using var live = JsonDocument.Parse((await tool.ExecuteAsync(args, CancellationToken.None)).Text);

        Assert.False(idle.RootElement.TryGetProperty("currentFps", out _));
        Assert.Equal(143.5, live.RootElement.GetProperty("currentFps").GetDouble());
    }

    [Fact]
    public async Task Without_the_report_store_reports_mode_is_empty_not_an_error()
    {
        var tool = new GetGameSessionsTool(_sessions, _config);

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { reports = true }), CancellationToken.None);

        Assert.False(result.IsError);
    }
}
