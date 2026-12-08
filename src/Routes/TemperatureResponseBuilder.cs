using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Diagnostics.Temperature;
using Nexus.Service.Monitoring.History;

namespace Nexus.Service.Routes;

/// <summary>
/// Folds streamed temperature buckets into the /diagnostics/temperatures response in one pass:
/// each native bucket feeds the episode detector and the tier-width merge directly, so no
/// per-bucket row objects or global sorts exist. Episodes stay exact on native buckets; the
/// list keeps only the newest maxEpisodes and EpisodeTotal reports how many were detected.
/// </summary>
internal sealed class TemperatureResponseBuilder : ITemperatureBucketSink
{
    private readonly int _tierWidthMinutes;
    private readonly long _widthMs;
    private readonly int _maxEpisodes;
    private readonly TemperatureInsights.EpisodeDetector _detector;
    private readonly List<TemperatureSeriesWire> _series = new();
    private readonly PriorityQueue<TemperatureEpisode, (DateTime Start, long Seq)> _newest = new();
    private long _episodeSeq;

    private string _id = "";
    private string _kind = "";
    private string _name = "";
    private List<TemperatureBucketRow> _merged = new();

    private bool _hasChunk;
    private long _slot;
    private long _chunkSamples;
    private double _chunkWeighted;
    private double _chunkAvgSum;
    private int _chunkCount;
    private double _chunkMax;

    public TemperatureResponseBuilder(int tierWidthMinutes, IReadOnlyDictionary<string, double>? limits, int maxEpisodes = DiagnosticsHealthRoutes.MaxEpisodes)
    {
        _tierWidthMinutes = tierWidthMinutes;
        _widthMs = tierWidthMinutes * 60_000L;
        _maxEpisodes = maxEpisodes;
        _detector = new TemperatureInsights.EpisodeDetector(limits, OnEpisode);
    }

    private int EpisodeTotal { get; set; }

    public void BeginComponent(string id, string kind, string name)
    {
        _id = id;
        _kind = kind;
        _name = name;
        _merged = new List<TemperatureBucketRow>();
        _hasChunk = false;
        _detector.Begin(id, kind, name);
    }

    public void Bucket(long bucketUtcMs, double avgC, double maxC, int samples)
    {
        _detector.Add(bucketUtcMs, avgC, maxC, _name);

        const long rawBucketMs = TemperatureInsights.NativeBucketMinutes * 60_000L;
        if (_widthMs <= rawBucketMs)
        {
            _merged.Add(new TemperatureBucketRow(_id, _kind, _name, bucketUtcMs, avgC, maxC, samples));
            return;
        }

        var slot = bucketUtcMs / _widthMs * _widthMs;
        if (_hasChunk && slot != _slot)
        {
            FlushChunk();
        }
        if (!_hasChunk)
        {
            _hasChunk = true;
            _chunkSamples = 0;
            _chunkWeighted = 0;
            _chunkAvgSum = 0;
            _chunkCount = 0;
            _chunkMax = double.NegativeInfinity;
        }
        _slot = slot;
        _chunkSamples += samples;
        _chunkWeighted += avgC * samples;
        _chunkAvgSum += avgC;
        _chunkCount++;
        _chunkMax = Math.Max(_chunkMax, maxC);
    }

    public void EndComponent()
    {
        _detector.End();
        if (_hasChunk)
        {
            FlushChunk();
        }
        if (_merged.Count == 0)
        {
            return;
        }
        _series.Add(new TemperatureSeriesWire
        {
            Id = _id,
            Kind = _kind,
            Name = _name,
            Points = TemperatureInsights.Decimate(_merged, DiagnosticsHealthRoutes.MaxPointsPerSeries)
                .Select(p => p with { Avg = Math.Round(p.Avg, 1), Max = Math.Round(p.Max, 1) })
                .ToList(),
        });
        _merged = new List<TemperatureBucketRow>();
    }

    public TemperatureHistoryResponse Build()
    {
        var episodes = new List<(TemperatureEpisode Episode, (DateTime Start, long Seq) Key)>(_newest.Count);
        while (_newest.TryDequeue(out var e, out var key))
        {
            episodes.Add((e, key));
        }
        // Dequeued oldest first, so the list is already ascending by start then detection order.
        return new TemperatureHistoryResponse
        {
            Supported = true,
            BucketMinutes = _tierWidthMinutes,
            RetentionDays = TemperatureInsights.RetentionDays,
            Series = _series.OrderBy(s => s.Id, StringComparer.Ordinal).ToList(),
            Episodes = episodes.Select(x => x.Episode with { PeakC = Math.Round(x.Episode.PeakC, 1) }).ToList(),
            EpisodeTotal = EpisodeTotal,
        };
    }

    private void FlushChunk()
    {
        var avg = _chunkSamples > 0 ? _chunkWeighted / _chunkSamples : _chunkAvgSum / _chunkCount;
        _merged.Add(new TemperatureBucketRow(_id, _kind, _name, _slot, avg, _chunkMax, (int)_chunkSamples));
        _hasChunk = false;
    }

    private void OnEpisode(TemperatureEpisode episode)
    {
        EpisodeTotal++;
        _newest.Enqueue(episode, (episode.StartUtc, _episodeSeq++));
        if (_newest.Count > _maxEpisodes)
        {
            _newest.Dequeue();
        }
    }
}
