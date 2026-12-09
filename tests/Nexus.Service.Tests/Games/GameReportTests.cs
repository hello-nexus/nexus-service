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

    private static GameReport Build(GameReportSummary head, IReadOnlyList<float[]> rows, IReadOnlyList<bool> focused, Func<int, long>? at = null)
    {
        var acc = new GameReportAccumulator();
        for (var i = 0; i < rows.Count; i++) acc.Add(at?.Invoke(i) ?? head.StartedUtcMs + i * 1000L, rows[i], focused[i]);
        return acc.Build(head);
    }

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
        var report = Build(Head(), rows, focused);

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
        var report = Build(Head(), rows, focused);

        Assert.Equal(4, report.StepSec);
        Assert.True(report.Series["fps"].Length <= GameReportBuilder.MaxSteps);
        Assert.Equal(40, report.Series["fps.low1"][0]);
        Assert.Equal(80f, report.Series["fps"][0]);
        Assert.Empty(report.Away);
        // Ending away closes the band at the last second.
        focused[^1] = false;
        var away = Build(Head(), rows, focused);
        Assert.Equal(1_000_000 + n * 1000L, Assert.Single(away.Away).EndUtcMs);
    }

    [Fact]
    public void The_store_lists_newest_first_survives_a_restart_and_deletes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GameReportStore(dir);
            var older = Build(Head(started: 1_000), new[] { Row(60, 50, 40) }, new[] { true });
            var newer = Build(Head(started: 2_000), new[] { Row(90, 70, 45) }, new[] { true });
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
                store.Save(Build(Head(started: 1_000 + i), new[] { Row(60, 50, 40) }, new[] { true }));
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

    [Fact]
    public void A_gap_in_the_run_leaves_null_samples_and_keeps_later_times_true()
    {
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < 20; i++)
        {
            rows.Add(Row(100, 80, 70));
            focused.Add(i is < 5 or >= 12);
        }
        // The first half is on time, then the machine sleeps before the next tick.
        var report = Build(Head(), rows, focused, i => 1_000_000 + (i < 10 ? i : i + 30) * 1000L);

        Assert.Equal(1, report.StepSec);
        Assert.Equal(50, report.Series["fps"].Length);
        Assert.Equal(100f, report.Series["fps"][9]);
        Assert.All(Enumerable.Range(10, 30), k => Assert.Null(report.Series["fps"][k]));
        Assert.Equal(100f, report.Series["fps"][40]);
        // The away span runs from its first sample to the first focused one, across the gap.
        var band = Assert.Single(report.Away);
        Assert.Equal(1_005_000, band.StartUtcMs);
        Assert.Equal(1_000_000 + 42 * 1000L, band.EndUtcMs);
    }

    [Fact]
    public void Ticks_that_fire_a_little_early_or_late_fill_every_step()
    {
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < 100; i++)
        {
            rows.Add(Row(100, 80, 70));
            focused.Add(true);
        }
        var report = Build(Head(), rows, focused, i => 1_000_000 + i * 1000L + (i == 0 ? 0 : i % 2 == 0 ? 15 : -15));

        Assert.Equal(1, report.StepSec);
        Assert.Equal(100, report.Series["fps"].Length);
        Assert.All(report.Series["fps"], v => Assert.Equal(100f, v));
    }

    [Fact]
    public void A_sleep_that_shifts_the_tick_phase_leaves_nulls_only_for_the_gap()
    {
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < 40; i++)
        {
            rows.Add(Row(100, 80, 70));
            focused.Add(true);
        }
        // After the sleep the ticks sit almost half a period off the run's start, jittering either way.
        var report = Build(Head(), rows, focused, i => 1_000_000 + (i < 10 ? i * 1000L : (i + 20) * 1000L + 400 + (i % 2 == 0 ? 15 : -15)));

        var fps = report.Series["fps"];
        Assert.Equal(60, fps.Length);
        Assert.All(Enumerable.Range(10, 20), k => Assert.Null(fps[k]));
        Assert.All(Enumerable.Range(0, 10).Concat(Enumerable.Range(30, 30)), k => Assert.Equal(100f, fps[k]));
    }

    [Fact]
    public void A_late_tick_and_its_catch_up_do_not_shift_later_samples()
    {
        var acc = new GameReportAccumulator();
        var times = new long[] { 0, 1000, 2000, 4600, 5000, 6000, 7000 };
        foreach (var t in times) acc.Add(1_000_000 + t, Row(100, 80, 70), true);

        var fps = acc.Build(Head()).Series["fps"];

        Assert.Equal(8, fps.Length);
        Assert.Null(fps[3]);
        Assert.Equal(100f, fps[7]);
    }

    [Fact]
    public void After_a_sleep_ticks_near_a_slot_boundary_leave_no_recurring_gaps()
    {
        var acc = new GameReportAccumulator();
        for (var i = 0; i < 40; i++)
            acc.Add(1_000_000 + (i < 10 ? i * 1000L : (i + 20) * 1000L + 740 + (i % 2 == 0 ? 15 : -15)), Row(100, 80, 70), true);

        var fps = acc.Build(Head()).Series["fps"];

        Assert.Equal(40, fps.Count(v => v is not null));
        Assert.Equal(fps.Length - 40, fps.Count(v => v is null));
        Assert.All(fps.Skip(fps.Length - 30), v => Assert.Equal(100f, v));
    }

    [Fact]
    public void A_stall_of_most_of_a_period_costs_one_step_and_a_clock_step_back_continues_the_run()
    {
        var acc = new GameReportAccumulator();
        var times = new long[] { 0, 1000, 2000, 3000, 4800, 5000, 6000, 3_000, 4_000 };
        foreach (var t in times) acc.Add(1_000_000 + t, Row(100, 80, 70), true);

        var fps = acc.Build(Head()).Series["fps"];

        Assert.Equal(9, fps.Length);
        Assert.Null(fps[4]);
        Assert.All(new[] { 0, 1, 2, 3, 5, 6, 7, 8 }, k => Assert.Equal(100f, fps[k]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_run_one_slot_past_a_step_boundary_stays_within_the_step_limit(int widths)
    {
        var acc = new GameReportAccumulator();
        var n = GameReportBuilder.MaxSteps * widths + 1;
        for (var i = 0; i < n; i++) acc.Add(1_000_000 + i * 1000L + (i == 0 ? 0 : i % 2 == 0 ? -15 : 15), Row(100, 80, 70), true);

        var report = acc.Build(Head());

        Assert.True(report.Series["fps"].Length <= GameReportBuilder.MaxSteps);
        Assert.All(report.Series["fps"], v => Assert.Equal(100f, v));
    }

    [Fact]
    public void Recording_bounds_memory_and_the_saved_report_matches_the_unmerged_summary()
    {
        var n = GameReportBuilder.MaxSteps * 8 + 5;
        var acc = new GameReportAccumulator();
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            var fps = 50 + i % 7;
            sum += fps;
            acc.Add(1_000_000 + i * 1000L, Row(fps, 30 + i % 5, 40 + i % 90), true);
        }
        Assert.True(acc.BucketCount <= GameReportBuilder.MaxSteps * 2);
        Assert.Equal(n, acc.RowCount);
        Assert.True(acc.SlotsPerBucket > 1);

        var report = acc.Build(Head());
        Assert.True(report.Series["fps"].Length <= GameReportBuilder.MaxSteps);
        Assert.Equal(0, report.StepSec % acc.SlotsPerBucket);
        Assert.Equal(Math.Round(sum / n, 1), report.AvgFps);
        Assert.Equal(129, report.MaxCpuTemp);
        Assert.Equal(30, report.Series["fps.low1"][0]);
        Assert.Equal(n, report.FocusedSec);
    }

    [Fact]
    public void Merged_steps_average_frame_time_keep_the_worst_frame()
    {
        var frame = Array.IndexOf(GameReportBuilder.SeriesIds, "frametime");
        var frameMax = Array.IndexOf(GameReportBuilder.SeriesIds, "frametime.max");
        var n = GameReportBuilder.MaxSteps * 2 + 1;
        var rows = new List<float[]>();
        var focused = new List<bool>();
        for (var i = 0; i < n; i++)
        {
            var r = Row(100, 90, 50);
            r[frame] = i % 2 == 0 ? 10 : 20;
            r[frameMax] = i % 4 == 0 ? 40 : 15;
            rows.Add(r);
            focused.Add(true);
        }
        var report = Build(Head(), rows, focused);

        Assert.Equal(4, report.StepSec);
        Assert.Equal(15f, report.Series["frametime"][0]);
        Assert.Equal(40f, report.Series["frametime.max"][0]);
    }

    [Fact]
    public void Steps_without_frame_stats_have_no_reading()
    {
        var report = Build(Head(), new[] { Row(60, 50, 40) }, new[] { true });
        Assert.Null(report.Series["frametime"][0]);
        Assert.Null(report.Series["frametime.max"][0]);
    }

    [Fact]
    public void An_old_stored_report_without_the_new_series_still_loads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "game-reports-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var id = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(dir, id + ".json"),
                "{\"id\":\"" + id + "\",\"gameKey\":\"steam:1\",\"gameName\":\"Old\",\"stepSec\":1,\"series\":{\"fps\":[60,null,61],\"gpu.vram\":[2048,2049,2050]},\"away\":[]}");
            var store = new GameReportStore(dir);
            var report = store.Get(id);
            Assert.NotNull(report);
            Assert.Equal(3, report!.Series["fps"].Length);
            Assert.False(report.Series.ContainsKey("frametime"));
            Assert.Contains(store.List(), r => r.Id == id);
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
        public bool TryReadFrameStats(TimeSpan window, out FrameStats? stats)
        {
            stats = new FrameStats { AvgMs = 8.3, MaxMs = 12 };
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
