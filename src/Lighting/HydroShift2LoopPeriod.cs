using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

// Open item: the loop's phase against the live devices and the ring-vs-host clock rate are unmeasured; the loop is uploaded once per settled change and starts at its first frame.
public sealed partial class HydroShift2LightingFrameWriter
{
    private const int LoopMaxRenderAttempts = 3;
    /// <summary>After an upload that did not fit, the next candidate has at most this share of its frames.</summary>
    private const double LoopShrinkOnMiss = 0.85;
    /// <summary>Uncertainty of the fitted period, in search frames: a candidate nearer the period than this is as good as an exact one.</summary>
    private const double LoopPeriodNoiseFrames = 0.05;

    /// <summary>A frame count and interval whose product is nearest the period, and how far it is off in ring ticks.</summary>
    internal readonly record struct LoopCandidate(int Count, int Ticks, double ErrorTicks);

    /// <summary>A loop ready to upload, with the preview copies indexed by playback time.</summary>
    internal readonly record struct BuiltLoop(byte[] Upload, int Count, byte Interval, byte[] Driven, byte[] Plain);

    /// <summary>The state between the search render and the upload: the frames, the candidates that remain, and the one being rendered.</summary>
    private sealed class PeriodSearch
    {
        public Composed Composed;
        public List<LoopCandidate> Candidates = new();
        public int MaxCount = int.MaxValue;
        public int Attempts;
        public LoopCandidate Current;
        public bool Rendering;
        public LoopSource[] Sources = Array.Empty<LoopSource>();
        public long OriginMs;
    }

    private PeriodSearch? _search;
    private long _searchStartMs;

    /// <summary>
    /// Every frame count that can carry a period of <paramref name="periodFrames"/> search frames at a whole interval between the
    /// search step and the byte cap. Counts within the period's uncertainty come first, most frames first; the rest follow by error.
    /// </summary>
    internal static List<LoopCandidate> PlanCandidates(double periodFrames)
    {
        var ticks = periodFrames * LoopIntervalTicks;
        var tolerance = LoopPeriodNoiseFrames * LoopIntervalTicks;
        var most = Math.Min((int)Math.Round(periodFrames), ushort.MaxValue);
        var fewest = Math.Max(1, (int)Math.Ceiling(ticks / byte.MaxValue));
        var list = new List<LoopCandidate>(Math.Max(0, most - fewest + 1));
        for (int n = fewest; n <= most; n++)
        {
            var interval = Math.Clamp((int)Math.Round(ticks / n), LoopIntervalTicks, byte.MaxValue);
            list.Add(new LoopCandidate(n, interval, Math.Abs((n * interval) - ticks)));
        }
        list.Sort((a, b) =>
        {
            var aNear = a.ErrorTicks <= tolerance;
            if (aNear != (b.ErrorTicks <= tolerance))
            {
                return aNear ? -1 : 1;
            }
            return aNear ? b.Count.CompareTo(a.Count) : a.ErrorTicks.CompareTo(b.ErrorTicks);
        });
        return list;
    }

    /// <summary>The first candidate with at most <paramref name="maxCount"/> frames that <paramref name="fits"/>; a miss caps the frames of every later try, so the search shrinks geometrically.</summary>
    internal static LoopCandidate? ChooseCandidate(IReadOnlyList<LoopCandidate> candidates, ref int maxCount, Func<LoopCandidate, bool> fits)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.Count > maxCount)
            {
                continue;
            }
            if (fits(candidate))
            {
                return candidate;
            }
            maxCount = (int)(candidate.Count * LoopShrinkOnMiss);
        }
        return null;
    }

    /// <summary>Whether a candidate's times fall on the search render's own frames, so no second render is needed.</summary>
    internal static bool OnSearchGrid(LoopCandidate candidate) => candidate.Ticks % LoopIntervalTicks == 0;

    /// <summary>The search frames a grid candidate shows, spaced by its interval.</summary>
    private static int GridStride(LoopCandidate candidate) => candidate.Ticks / LoopIntervalTicks;

    private static bool FitsRing(byte[] frames)
    {
        try
        {
            TinyUz.Compress(frames);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void FinishSearch(
        NexusSettings settings, LoopSource[] sources, IReadOnlyList<Block> loopBlocks, int total, Block[] blocks,
        IReadOnlySet<string> hold, string context, string[] ids)
    {
        const int pre = LoopMatchFrames;
        var composed = Compose(settings, sources, total, LoopMasterBrightness(settings), blocks, hold, _sent);
        var body = composed.Raws.Count - pre;
        var period = body < LoopMatchFrames + LoopMinFrames ? 0 : FindRepeat(composed.Raws, pre, body);
        if (period > 0)
        {
            var search = new PeriodSearch
            {
                Composed = composed,
                Sources = sources,
                Candidates = PlanCandidates(period),
                OriginMs = _searchStartMs + (long)(pre * LoopFrameMs),
            };
            if (NextPeriodStep(settings, search, total, blocks, hold, context, ids))
            {
                return;
            }
        }
        SendSeam(settings, sources, loopBlocks, total, blocks, hold, context);
    }

    private void FinishRender(
        NexusSettings settings, PeriodSearch search, LoopSource[] sources, int total, Block[] blocks,
        IReadOnlySet<string> hold, string context, string[] ids)
    {
        search.Rendering = false;
        var composed = Compose(settings, sources, total, LoopMasterBrightness(settings), blocks, hold, _sent);
        if (BuildPeriod(settings, sources, composed, 0, 1, search.Current, total) is { } loop
            && AdoptLoop(loop, LoopBlocks(blocks, ids), total, blocks, hold, context))
        {
            _search = null;
            return;
        }
        if (NextPeriodStep(settings, search, total, blocks, hold, context, ids))
        {
            return;
        }
        SendSeam(settings, search.Sources, LoopBlocks(blocks, ids), total, blocks, hold, context);
    }

    /// <summary>Picks the next candidate that should fit and uploads it from the search frames when its times are on their grid, otherwise asks for a render at exactly its times; false when none remains.</summary>
    private bool NextPeriodStep(
        NexusSettings settings, PeriodSearch search, int total, Block[] blocks, IReadOnlySet<string> hold, string context, string[] ids)
    {
        const int pre = LoopMatchFrames;
        while (search.Attempts < LoopMaxRenderAttempts
            && ChooseCandidate(search.Candidates, ref search.MaxCount, c => OnSearchGrid(c) || FitsRing(SearchFrames(search, c))) is { } candidate)
        {
            search.Current = candidate;
            search.Attempts++;
            search.MaxCount = (int)(candidate.Count * LoopShrinkOnMiss);
            if (OnSearchGrid(candidate))
            {
                if (BuildPeriod(settings, search.Sources, search.Composed, pre, GridStride(candidate), candidate, total) is { } loop
                    && AdoptLoop(loop, LoopBlocks(blocks, ids), total, blocks, hold, context))
                {
                    _search = null;
                    return true;
                }
                continue;
            }
            var times = new long[candidate.Count];
            for (int k = 0; k < times.Length; k++)
            {
                times[k] = search.OriginMs + (long)Math.Round(k * candidate.Ticks * HydroShift2Protocol.RingTickMs);
            }
            search.Rendering = true;
            _search = search;
            _loopRequest = _engine.RequestAhead(ids, times);
            _loopRequestContext = context;
            return true;
        }
        return false;
    }

    /// <summary>The search frames nearest the times a candidate's frames show, to judge its fit before rendering it.</summary>
    private static byte[] SearchFrames(PeriodSearch search, LoopCandidate candidate)
    {
        var frames = search.Composed.Frames;
        const int pre = LoopMatchFrames;
        var size = frames[pre].Length;
        var packed = new byte[candidate.Count * size];
        for (int k = 0; k < candidate.Count; k++)
        {
            var index = pre + (int)Math.Round(k * candidate.Ticks * HydroShift2Protocol.RingTickMs / LoopFrameMs);
            frames[index].CopyTo(packed, k * size);
        }
        return packed;
    }

    /// <summary>The loop of <paramref name="candidate"/>'s frames, every <paramref name="stride"/>th of <paramref name="composed"/> from <paramref name="first"/>; null when its upload does not fit.</summary>
    internal static BuiltLoop? BuildPeriod(
        NexusSettings settings, IReadOnlyList<LoopSource> sources, Composed composed, int first, int stride, LoopCandidate candidate, int total)
    {
        var size = total * 3;
        var upload = new byte[candidate.Count * size];
        var plain = new byte[upload.Length];
        for (int k = 0; k < candidate.Count; k++)
        {
            composed.Frames[first + (k * stride)].CopyTo(upload, k * size);
            composed.Plain[first + (k * stride)].CopyTo(plain, k * size);
        }
        if (!FitsRing(upload))
        {
            return null;
        }
        var driven = (byte[])upload.Clone();
        UnorderBlocks(settings, sources, size, driven);
        UnorderBlocks(settings, sources, size, plain);
        return new BuiltLoop(upload, candidate.Count, (byte)candidate.Ticks, driven, plain);
    }

    /// <summary>Uploads <paramref name="loop"/> and starts its preview; false when the ring would refuse the bytes that go out, so nothing changed.</summary>
    private bool AdoptLoop(BuiltLoop loop, IReadOnlyList<Block> loopBlocks, int total, Block[] blocks, IReadOnlySet<string> hold, string context)
    {
        var queued = SendLoop(loop.Upload, loop.Count, loop.Interval, total, blocks, hold, out var refused);
        if (refused)
        {
            return false;
        }
        var hadLoop = _loopLive is not null;
        _loopLive = loop.Driven;
        _loopLivePlain = loop.Plain;
        _loopLiveCount = loop.Count;
        _loopLiveFrameMs = loop.Interval * HydroShift2Protocol.RingTickMs;
        _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
        _loopBlocks = loopBlocks.ToArray();
        _loopContext = context;
        return true;
    }

    /// <summary>Uploads the seam loop of an effect that does not repeat, or whose period does not fit; if the ring would refuse even that, a still frame, so the previous effect never keeps playing.</summary>
    private void SendSeam(
        NexusSettings settings, LoopSource[] sources, IReadOnlyList<Block> loopBlocks, int total, Block[] blocks,
        IReadOnlySet<string> hold, string context)
    {
        _search = null;
        var built = BuildLoop(settings, sources, total, LoopMasterBrightness(settings), blocks, hold, _sent);
        ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: {built.Count} frames from {sources[0].Frames.Count} rendered over {loopBlocks.Count} zone(s)");
        var loop = new BuiltLoop(built.Upload, built.Count, built.Interval, built.Driven, built.Plain);
        if (AdoptLoop(loop, loopBlocks, total, blocks, hold, context))
        {
            return;
        }
        ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] ring loop refused by the decompressor; sending its first frame");
        var size = total * 3;
        AdoptLoop(new BuiltLoop(built.Upload[..size], 1, 1, built.Driven[..size], built.Plain[..size]), loopBlocks, total, blocks, hold, context);
    }
}
