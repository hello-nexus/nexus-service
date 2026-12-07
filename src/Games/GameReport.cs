namespace Nexus.Service.Games;

/// <summary>One game run's headline numbers, listed without loading its series.</summary>
public class GameReportSummary
{
    public string Id { get; set; } = "";
    public string GameKey { get; set; } = "";
    public string GameName { get; set; } = "";
    public string Store { get; set; } = "";
    public long StartedUtcMs { get; set; }
    public long EndedUtcMs { get; set; }
    /// <summary>Seconds the game had focus; the rest of the run was spent alt-tabbed.</summary>
    public int FocusedSec { get; set; }
    public double? AvgFps { get; set; }
    /// <summary>Average of the per-second 1% low readings (each over the trailing 10 s).</summary>
    public double? Low1Fps { get; set; }
    public double? MaxCpuTemp { get; set; }
    public double? MaxGpuTemp { get; set; }
}

/// <summary>A game run from launch to exit: every series sampled once a second, stored at <see cref="StepSec"/>.</summary>
public sealed class GameReport : GameReportSummary
{
    public int StepSec { get; set; } = 1;
    /// <summary>Series id (a perf-overlay catalog id) to one value per step from StartedUtcMs; null where there was no reading.</summary>
    public Dictionary<string, float?[]> Series { get; set; } = new();
    /// <summary>Spans the game was not in focus.</summary>
    public List<GameReportBand> Away { get; set; } = new();
}

public sealed class GameReportBand
{
    public long StartUtcMs { get; set; }
    public long EndUtcMs { get; set; }
}

public sealed class GameReportList
{
    public List<GameReportSummary> Reports { get; set; } = new();
}

/// <summary>Turns a run's per-second rows into a stored report.</summary>
public static class GameReportBuilder
{
    /// <summary>The series a report records, in row order; all are perf-overlay catalog ids.</summary>
    public static readonly string[] SeriesIds =
    {
        "fps", "fps.low1",
        "cpu.load", "cpu.temp", "cpu.clock", "cpu.power",
        "gpu.load", "gpu.temp", "gpu.clock", "gpu.power", "gpu.vram",
        "ram.used",
    };

    /// <summary>A stored report holds at most this many steps, so a long run widens its step instead of growing the file.</summary>
    public const int MaxSteps = 1800;

    /// <summary>
    /// Builds the report from one row per second (NaN = no reading) and each second's focus. Steps average their seconds,
    /// except the 1% low, which keeps its lowest.
    /// </summary>
    public static GameReport Build(GameReportSummary head, IReadOnlyList<float[]> rows, IReadOnlyList<bool> focused)
    {
        var n = Math.Min(rows.Count, focused.Count);
        var step = Math.Max(1, (n + MaxSteps - 1) / MaxSteps);
        var steps = (n + step - 1) / step;
        var report = new GameReport
        {
            Id = head.Id, GameKey = head.GameKey, GameName = head.GameName, Store = head.Store,
            StartedUtcMs = head.StartedUtcMs, EndedUtcMs = head.EndedUtcMs, StepSec = step,
        };
        var low1 = Array.IndexOf(SeriesIds, "fps.low1");
        for (var s = 0; s < SeriesIds.Length; s++)
        {
            var values = new float?[steps];
            for (var k = 0; k < steps; k++)
            {
                double sum = 0;
                var count = 0;
                var min = float.PositiveInfinity;
                for (var i = k * step; i < Math.Min(n, (k + 1) * step); i++)
                {
                    var v = rows[i][s];
                    if (float.IsNaN(v)) continue;
                    sum += v;
                    count++;
                    min = Math.Min(min, v);
                }
                if (count > 0) values[k] = (float)Math.Round(s == low1 ? min : sum / count, 1);
            }
            report.Series[SeriesIds[s]] = values;
        }

        var focusedSec = 0;
        long? awayStart = null;
        for (var i = 0; i < n; i++)
        {
            if (focused[i]) focusedSec++;
            var at = head.StartedUtcMs + i * 1000L;
            if (!focused[i] && awayStart is null) awayStart = at;
            if (focused[i] && awayStart is { } a)
            {
                report.Away.Add(new GameReportBand { StartUtcMs = a, EndUtcMs = at });
                awayStart = null;
            }
        }
        if (awayStart is { } open) report.Away.Add(new GameReportBand { StartUtcMs = open, EndUtcMs = head.StartedUtcMs + n * 1000L });

        report.FocusedSec = focusedSec;
        report.AvgFps = Mean(rows, n, Array.IndexOf(SeriesIds, "fps"));
        report.Low1Fps = Mean(rows, n, low1);
        report.MaxCpuTemp = Max(rows, n, Array.IndexOf(SeriesIds, "cpu.temp"));
        report.MaxGpuTemp = Max(rows, n, Array.IndexOf(SeriesIds, "gpu.temp"));
        return report;
    }

    private static double? Mean(IReadOnlyList<float[]> rows, int n, int s)
    {
        double sum = 0;
        var count = 0;
        for (var i = 0; i < n; i++)
        {
            if (float.IsNaN(rows[i][s])) continue;
            sum += rows[i][s];
            count++;
        }
        return count > 0 ? Math.Round(sum / count, 1) : null;
    }

    private static double? Max(IReadOnlyList<float[]> rows, int n, int s)
    {
        double? max = null;
        for (var i = 0; i < n; i++)
            if (!float.IsNaN(rows[i][s])) max = Math.Max(max ?? double.MinValue, rows[i][s]);
        return max is { } m ? Math.Round(m, 1) : null;
    }
}
