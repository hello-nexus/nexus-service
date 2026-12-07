using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Activity;
using Nexus.Service.FocusModes;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Games;

public class GameReportTests
{
    private static readonly int Fps = Array.IndexOf(GameReportBuilder.SeriesIds, "fps");
    private static readonly int Low1 = Array.IndexOf(GameReportBuilder.SeriesIds, "fps.low1");
    private static readonly int CpuTemp = Array.IndexOf(GameReportBuilder.SeriesIds, "cpu.temp");

    private static float[] Row(float fps, float low1, float cpuTemp)
    {
        var r = new float[GameReportBuilder.SeriesIds.Length];
        Array.Fill(r, float.NaN);
        r[Fps] = fps;
        r[Low1] = low1;
        r[CpuTemp] = cpuTemp;
        return r;
    }

    private static GameReportSummary Head(string? id = null, long started = 1_000_000) =>
        new() { Id = id ?? Guid.NewGuid().ToString("N"), GameKey = "steam:1", GameName = "Game", StartedUtcMs = started, EndedUtcMs = started + 10_000 };

    [Fact]
    public void A_short_run_keeps_every_second_and_marks_the_alt_tabbed_span()
    {
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < 10; i++)
        {
            var away = i is >= 3 and < 6;
            rows.Add(away ? Row(float.NaN, float.NaN, 60) : Row(100 + i, 80, 70 + i));
            focused.Add(!away);
        }
        var report = GameReportBuilder.Build(Head(), rows, focused);

        Assert.Equal(1, report.StepSec);
        Assert.Equal(10, report.Series["fps"].Length);
        Assert.Null(report.Series["fps"][4]);
        Assert.Equal(7, report.FocusedSec);
        var band = Assert.Single(report.Away);
        Assert.Equal(1_003_000, band.StartUtcMs);
        Assert.Equal(1_006_000, band.EndUtcMs);
        Assert.Equal(79, report.MaxCpuTemp);
        Assert.Equal(80, report.Low1Fps);
    }

    [Fact]
    public void A_long_run_widens_its_step_and_steps_keep_the_lowest_one_percent_low()
    {
        var n = GameReportBuilder.MaxSteps * 2 + 1;
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < n; i++)
        {
            rows.Add(Row(i % 2 == 0 ? 100 : 60, i % 2 == 0 ? 90 : 40, 50));
            focused.Add(true);
        }
        var report = GameReportBuilder.Build(Head(), rows, focused);

        Assert.Equal(3, report.StepSec);
        Assert.True(report.Series["fps"].Length <= GameReportBuilder.MaxSteps);
        Assert.Equal(40, report.Series["fps.low1"][0]);
        Assert.Equal(86.7f, report.Series["fps"][0]);
        Assert.Empty(report.Away);
        // Ending away closes the band at the last second.
        focused[^1] = false;
        var away = GameReportBuilder.Build(Head(), rows, focused);
        Assert.Equal(1_000_000 + n * 1000L, Assert.Single(away.Away).EndUtcMs);
    }

    [Fact]
    public void The_store_lists_newest_first_survives_a_restart_and_deletes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GameReportStore(dir);
            var older = GameReportBuilder.Build(Head(started: 1_000), new[] { Row(60, 50, 40) }, new[] { true });
            var newer = GameReportBuilder.Build(Head(started: 2_000), new[] { Row(90, 70, 45) }, new[] { true });
            store.Save(older);
            store.Save(newer);
            Assert.Equal(new[] { newer.Id, older.Id }, store.List().Select(r => r.Id));

            var reopened = new GameReportStore(dir);
            Assert.Equal(new[] { newer.Id, older.Id }, reopened.List().Select(r => r.Id));
            Assert.Equal(90f, reopened.Get(newer.Id)!.Series["fps"][0]);

            Assert.True(reopened.Delete(older.Id));
            Assert.Null(reopened.Get(older.Id));
            Assert.False(reopened.Delete("../settings"));
            Assert.Equal(1, reopened.DeleteAll());
            Assert.Empty(new GameReportStore(dir).List());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_store_keeps_only_the_newest_reports()
    {
        var dir = Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GameReportStore(dir);
            for (var i = 0; i < GameReportStore.MaxReports + 3; i++)
                store.Save(GameReportBuilder.Build(Head(started: 1_000 + i), new[] { Row(60, 50, 40) }, new[] { true }));
            var list = store.List();
            Assert.Equal(GameReportStore.MaxReports, list.Count);
            Assert.Equal(1_000 + GameReportStore.MaxReports + 2, list[0].StartedUtcMs);
            Assert.Equal(GameReportStore.MaxReports, Directory.GetFiles(dir, "*.json").Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeFocus : IFocusDetailsProvider
    {
        public int Pid;
        public FocusDetails? GetCurrentFocusDetails() => Pid > 0 ? new FocusDetails(Pid, "game", 0, null, 0, 0, null) : null;
        public event Action<FocusSessionEnded>? SessionEnded { add { } remove { } }
    }

    private sealed class FakeFps : IFpsProvider
    {
        public readonly Dictionary<string, bool> Demand = new();
        public void SetDemand(string source, bool wanted) => Demand[source] = wanted;
        public HardwareComponent GetComponent() => new();
        public bool TryReadCurrentFps(out double fps) { fps = 120; return true; }
        public bool TryReadFramePacing(TimeSpan window, out FramePacing? pacing)
        {
            pacing = new FramePacing { Fps = 120, FrameMs = 8.3, Low1Fps = 90 };
            return true;
        }
        public void Dispose() { }
    }

    [Fact]
    public void A_run_spans_alt_tabs_and_is_saved_when_the_game_exits()
    {
        const int pid = 4242;
        var config = new InMemoryConfigStore();
        var alive = new HashSet<int> { pid };
        var focus = new FocusModeState(config, TimeSpan.Zero, g => alive.Contains(g.Pid));
        var details = new FakeFocus { Pid = pid };
        var fps = new FakeFps();
        var sensors = new StubSensorProvider
        {
            CpuSensors = new List<HardwareSensor> { new() { Type = "Temperature", Name = "CPU Package", Value = 71 } },
        };
        var dir = Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GameReportStore(dir);
            var recorder = new GameReportRecorder(fps, details, new GameCatalog(NullLogger<GameCatalog>.Instance), config, sensors, focus, store);
            focus.NoteGameStarted("steam:1", "Test Game", pid);
            focus.SweepForTests();

            var t = 1_000_000L;
            for (var i = 0; i < GameReportRecorder.MinRunSeconds + 10; i++)
            {
                details.Pid = i is >= 20 and < 30 ? 1 : pid;
                recorder.Tick(t += 1000);
            }
            Assert.True(fps.Demand[GameReportRecorder.FpsDemandSource]);
            Assert.Empty(store.List());

            alive.Clear();
            focus.SweepForTests();
            recorder.Tick(t += 1000);

            var summary = Assert.Single(store.List());
            Assert.Equal("Test Game", summary.GameName);
            Assert.Equal(GameReportRecorder.MinRunSeconds, summary.FocusedSec);
            var report = store.Get(summary.Id)!;
            Assert.Single(report.Away);
            Assert.Equal(120f, report.Series["fps"][0]);
            Assert.Null(report.Series["fps"][25]);
            Assert.Equal(71f, report.Series["cpu.temp"][25]);
            Assert.False(fps.Demand[GameReportRecorder.FpsDemandSource]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Turned_off_it_records_nothing_and_drops_the_capture_demand()
    {
        var config = new InMemoryConfigStore();
        config.Update(s => { s.Fps ??= new FpsSettings(); s.Fps.SessionReportsEnabled = false; });
        var focus = new FocusModeState(config, TimeSpan.Zero, _ => true);
        var fps = new FakeFps();
        var store = new GameReportStore(Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N")));
        var recorder = new GameReportRecorder(fps, new FakeFocus { Pid = 7 }, new GameCatalog(NullLogger<GameCatalog>.Instance), config,
            new StubSensorProvider(), focus, store);
        focus.NoteGameStarted("steam:1", "Test Game", 7);
        focus.SweepForTests();
        for (var i = 0; i < GameReportRecorder.MinRunSeconds + 5; i++) recorder.Tick(1000L * i);
        Assert.False(fps.Demand[GameReportRecorder.FpsDemandSource]);
        Assert.Empty(store.List());
    }
}
