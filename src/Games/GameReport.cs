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
    /// <summary>Average of the per-second 1% low readings (each over the pacing window).</summary>
    public double? Low1Fps { get; set; }
    public double? MaxCpuTemp { get; set; }
    public double? MaxGpuTemp { get; set; }
}

/// <summary>A game run from launch to exit: every series sampled once a second, stored at <see cref="StepSec"/>.</summary>
public sealed class GameReport : GameReportSummary
{
    public int StepSec { get; set; } = 1;
    /// <summary>Series id (a perf-overlay catalog id) to one value per step from StartedUtcMs; null where there was no reading, including a stretch with no samples.</summary>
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

/// <summary>
/// Collects a run's samples (NaN = no reading) with their wall-clock times and builds the stored report. Adjacent samples
/// merge whenever the count passes twice <see cref="GameReportBuilder.MaxSteps"/>, so memory stays bounded however long the run.
/// Not thread-safe: the caller locks.
/// </summary>
public sealed class GameReportAccumulator
{
    private sealed class Bucket
    {
        public long Slot;
        public double[] Sum = Array.Empty<double>();
        public int[] Count = Array.Empty<int>();
        public float[] Min = Array.Empty<float>();
        public float[] Max = Array.Empty<float>();

        public static Bucket Of(long slot, float[] row)
        {
            var n = row.Length;
            var b = new Bucket { Slot = slot, Sum = new double[n], Count = new int[n], Min = new float[n], Max = new float[n] };
            for (var i = 0; i < n; i++)
            {
                b.Min[i] = float.PositiveInfinity;
                b.Max[i] = float.NegativeInfinity;
                if (float.IsNaN(row[i])) continue;
                b.Sum[i] = row[i];
                b.Count[i] = 1;
                b.Min[i] = row[i];
                b.Max[i] = row[i];
            }
            return b;
        }

        public void Absorb(Bucket o)
        {
            for (var i = 0; i < Sum.Length; i++)
            {
                Sum[i] += o.Sum[i];
                Count[i] += o.Count[i];
                Min[i] = Math.Min(Min[i], o.Min[i]);
                Max[i] = Math.Max(Max[i], o.Max[i]);
            }
        }
    }

    private List<Bucket> _buckets = new();
    private readonly List<GameReportBand> _away = new();
    private long? _awayStart;
    private long _lastMs;
    private long _lastSlot = -1;
    private long _firstMs;
    private int _focusedRows;

    /// <summary>Samples added so far, merged or not.</summary>
    public int RowCount { get; private set; }

    /// <summary>Sample slots each merged bucket spans.</summary>
    internal int SlotsPerBucket { get; private set; } = 1;

    internal int BucketCount => _buckets.Count;

    public void Add(long ms, float[] row, bool focused)
    {
        _lastSlot = SlotFor(ms);
        _buckets.Add(Bucket.Of(_lastSlot, row));
        RowCount++;
        _lastMs = ms;
        if (focused) _focusedRows++;
        if (!focused && _awayStart is null) _awayStart = ms;
        if (focused && _awayStart is { } a)
        {
            _away.Add(new GameReportBand { StartUtcMs = a, EndUtcMs = ms });
            _awayStart = null;
        }
        if (_buckets.Count > GameReportBuilder.MaxSteps * 2) Halve();
    }

    // Periods elapsed since an anchor at the earliest tick phase (with early-jitter tolerance) name the tick; a very late tick shares the next slot instead of shifting later samples.
    private long SlotFor(long ms)
    {
        const int period = GameReportBuilder.SampleMs;
        if (_lastSlot < 0)
        {
            _firstMs = ms;
            return 0;
        }
        var slot = (ms - _firstMs + period / 4) / period;
        if (slot < _lastSlot - 1)
        {
            // The wall clock stepped back; continue from the last slot.
            _firstMs = ms - (_lastSlot + 1) * period;
            return _lastSlot + 1;
        }
        if (slot <= _lastSlot) return _lastSlot;
        // The anchor follows the earliest-arriving ticks, so a phase shift after sleep settles instead of straddling a boundary.
        var offset = ms - _firstMs - slot * period;
        if (offset < 0) _firstMs += offset;
        return slot;
    }

    private void Halve()
    {
        var width = SlotsPerBucket * 2;
        var merged = new List<Bucket>((_buckets.Count + 1) / 2);
        foreach (var b in _buckets)
        {
            var window = b.Slot / width * width;
            if (merged.Count > 0 && merged[^1].Slot == window)
            {
                merged[^1].Absorb(b);
            }
            else
            {
                b.Slot = window;
                merged.Add(b);
            }
        }
        _buckets = merged;
        SlotsPerBucket = width;
    }

    /// <summary>
    /// Builds the report. A step spans enough sample slots to fit <see cref="GameReportBuilder.MaxSteps"/> over the run
    /// (a multiple of the merge width); steps average their samples, except the 1% low, which keeps its lowest, and the worst frame time, which keeps its highest.
    /// A step with no samples (the machine slept) has no reading, and away bands use the real sample times.
    /// </summary>
    public GameReport Build(GameReportSummary head)
    {
        var ids = GameReportBuilder.SeriesIds;
        var spanSlots = Math.Max(0, _lastSlot) + 1;
        var step = (int)Math.Max(1, (spanSlots + GameReportBuilder.MaxSteps - 1) / GameReportBuilder.MaxSteps);
        step = (step + SlotsPerBucket - 1) / SlotsPerBucket * SlotsPerBucket;
        var steps = (int)(Math.Max(0, _lastSlot) / step) + 1;
        var report = new GameReport
        {
            Id = head.Id, GameKey = head.GameKey, GameName = head.GameName, Store = head.Store,
            StartedUtcMs = head.StartedUtcMs, EndedUtcMs = head.EndedUtcMs, StepSec = step * GameReportBuilder.SampleMs / 1000,
        };

        var low1 = Array.IndexOf(ids, "fps.low1");
        var sum = new double[ids.Length, steps];
        var count = new int[ids.Length, steps];
        var min = new float[ids.Length, steps];
        var max = new float[ids.Length, steps];
        var frameMax = Array.IndexOf(ids, "frametime.max");
        for (var s = 0; s < ids.Length; s++)
        {
            for (var k = 0; k < steps; k++)
            {
                min[s, k] = float.PositiveInfinity;
                max[s, k] = float.NegativeInfinity;
            }
        }
        foreach (var b in _buckets)
        {
            var k = (int)(b.Slot / step);
            for (var s = 0; s < ids.Length; s++)
            {
                sum[s, k] += b.Sum[s];
                count[s, k] += b.Count[s];
                min[s, k] = Math.Min(min[s, k], b.Min[s]);
                max[s, k] = Math.Max(max[s, k], b.Max[s]);
            }
        }
        for (var s = 0; s < ids.Length; s++)
        {
            var values = new float?[steps];
            for (var k = 0; k < steps; k++)
                if (count[s, k] > 0) values[k] = (float)Math.Round(s == low1 ? min[s, k] : s == frameMax ? max[s, k] : sum[s, k] / count[s, k], 1);
            report.Series[ids[s]] = values;
        }

        report.Away.AddRange(_away);
        if (_awayStart is { } open) report.Away.Add(new GameReportBand { StartUtcMs = open, EndUtcMs = _lastMs + 1000 });

        report.FocusedSec = _focusedRows;
        report.AvgFps = Mean(Array.IndexOf(ids, "fps"));
        report.Low1Fps = Mean(low1);
        report.MaxCpuTemp = Max(Array.IndexOf(ids, "cpu.temp"));
        report.MaxGpuTemp = Max(Array.IndexOf(ids, "gpu.temp"));
        return report;
    }

    private double? Mean(int s)
    {
        double sum = 0;
        var count = 0;
        foreach (var b in _buckets)
        {
            sum += b.Sum[s];
            count += b.Count[s];
        }
        return count > 0 ? Math.Round(sum / count, 1) : null;
    }

    private double? Max(int s)
    {
        var max = float.NegativeInfinity;
        foreach (var b in _buckets) max = Math.Max(max, b.Max[s]);
        return float.IsNegativeInfinity(max) ? null : Math.Round(max, 1);
    }
}

public static class GameReportBuilder
{
    /// <summary>The series a report records, in row order. Most are perf-overlay catalog ids; the recorder fills the frame-time series itself.</summary>
    public static readonly string[] SeriesIds =
    {
        "fps", "fps.low1", "frametime", "frametime.max",
        "cpu.load", "cpu.temp", "cpu.clock", "cpu.power",
        "gpu.load", "gpu.temp", "gpu.clock", "gpu.power", "gpu.vram",
        "ram.used",
    };

    /// <summary>A stored report holds at most this many steps, so a long run widens its step instead of growing the file.</summary>
    public const int MaxSteps = 1800;

    /// <summary>The recorder's sampling period; a report step spans a whole number of these.</summary>
    public const int SampleMs = 1000;
}
