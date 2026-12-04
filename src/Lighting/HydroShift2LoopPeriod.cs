using System;
using System.Collections.Generic;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

public sealed partial class HydroShift2LightingFrameWriter
{
    /// <summary>Drift of the unit's clock against the host assumed when scheduling a re-sync; the unit's real tick accuracy is not documented.</summary>
    private const double LoopSkewPpm = 1000;
    /// <summary>Shortest wait between re-syncs: each upload holds the pipe the LCD stream shares for a few hundred ms.</summary>
    private const long LoopResyncMinMs = 30_000;
    /// <summary>Phase error under which a loop counts as in step with the live devices.</summary>
    private const double LoopPhaseToleranceMs = 100;
    private const int LoopMaxCorrections = 2;
    private const long LoopMaxLagMs = 5_000;
    private const int LoopMaxRenderAttempts = 3;
    /// <summary>After an upload that did not fit, the next candidate has at most this share of its frames.</summary>
    private const double LoopShrinkOnMiss = 0.85;

    /// <summary>A frame count and interval whose product is nearest the period, and how far it is off in ring ticks.</summary>
    internal readonly record struct LoopCandidate(int Count, int Ticks, double ErrorTicks);

    /// <summary>A repeating loop: the unrotated upload, the time its first frame shows, and what is known of where the unit is in it.</summary>
    internal sealed class PeriodLoop
    {
        public byte[] Upload = Array.Empty<byte>();
        public byte[] Driven = Array.Empty<byte>();
        public byte[] Plain = Array.Empty<byte>();
        public int Count;
        public byte Interval;
        public long OriginMs;
        public int Rotation;
        public long SentAtMs;
        public bool Awaiting;
        public long SeenSeq;
        public long AnchorMs;
        public long LagMs;
        public int Corrections;
        public double IntervalMs => Interval * HydroShift2Protocol.RingTickMs;
    }

    /// <summary>The state between the search render and the upload: the repeat found and the candidates that remain.</summary>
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

    private PeriodLoop? _period;
    private PeriodSearch? _search;
    private long _searchStartMs;

    /// <summary>Every frame count that can carry a period of <paramref name="periodFrames"/> search frames at a whole interval between the search step and the byte cap, best first: least error in whole ticks, then most frames.</summary>
    internal static List<LoopCandidate> PlanCandidates(double periodFrames)
    {
        var ticks = periodFrames * LoopIntervalTicks;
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
            var byError = Math.Round(a.ErrorTicks).CompareTo(Math.Round(b.ErrorTicks));
            return byError != 0 ? byError : b.Count.CompareTo(a.Count);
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

    /// <summary>The frames, from the search render, nearest the times a candidate's frames show; its interval is the search step itself when the grid already matches.</summary>
    private static byte[] Resample(IReadOnlyList<byte[]> frames, int first, LoopCandidate candidate)
    {
        var size = frames[first].Length;
        var packed = new byte[candidate.Count * size];
        for (int k = 0; k < candidate.Count; k++)
        {
            var index = first + (int)Math.Round(k * candidate.Ticks * HydroShift2Protocol.RingTickMs / LoopFrameMs);
            frames[index].CopyTo(packed, k * size);
        }
        return packed;
    }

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

    /// <summary>The number of frames a loop must start into so that, when it begins at <paramref name="applyMs"/>, it shows what the live devices show then.</summary>
    internal static int LoopShift(long applyMs, long originMs, double intervalMs, int count)
    {
        var frames = (long)Math.Round((applyMs - originMs) / intervalMs);
        return (int)(((frames % count) + count) % count);
    }

    /// <summary>The loop's frames starting at <paramref name="shift"/>, wrapping.</summary>
    internal static byte[] RotateFrames(byte[] frames, int count, int shift)
    {
        var size = frames.Length / count;
        var rotated = new byte[frames.Length];
        var split = shift * size;
        Array.Copy(frames, split, rotated, 0, frames.Length - split);
        Array.Copy(frames, 0, rotated, frames.Length - split, split);
        return rotated;
    }

    /// <summary>How many frames ahead of <paramref name="sent"/> the loop should have started, wrapped into half a loop either way.</summary>
    internal static int PhaseError(int needed, int sent, int count)
    {
        var d = (((needed - sent) % count) + count) % count;
        return d > count / 2 ? d - count : d;
    }

    /// <summary>
    /// Whether to upload the loop again rotated to the present: at once while the phase is out by more than the tolerance
    /// (up to <see cref="LoopMaxCorrections"/> times in a row), otherwise once the assumed clock skew would have moved it half a frame.
    /// </summary>
    internal static bool ResyncDue(long nowMs, long anchorMs, double intervalMs, int errorFrames, int corrections)
    {
        if (Math.Abs(errorFrames) * intervalMs > LoopPhaseToleranceMs && corrections < LoopMaxCorrections)
        {
            return true;
        }
        var skewWait = (long)(intervalMs / 2 / (LoopSkewPpm * 1e-6));
        return nowMs - anchorMs >= Math.Max(LoopResyncMinMs, skewWait);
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
        if (BuildPeriod(settings, sources, composed, 0, search.Current, total, search.OriginMs) is { } loop)
        {
            AdoptPeriod(loop, context, LoopBlocks(blocks, ids), total, blocks, hold);
            return;
        }
        if (NextPeriodStep(settings, search, total, blocks, hold, context, ids))
        {
            return;
        }
        SendSeam(settings, search.Sources, LoopBlocks(blocks, ids), total, blocks, hold, context);
    }

    /// <summary>Picks the next candidate that should fit and either uploads it from the search frames or asks for a render at exactly its times; false when none remains.</summary>
    private bool NextPeriodStep(
        NexusSettings settings, PeriodSearch search, int total, Block[] blocks, IReadOnlySet<string> hold, string context, string[] ids)
    {
        const int pre = LoopMatchFrames;
        var chosen = search.Attempts < LoopMaxRenderAttempts
            ? ChooseCandidate(search.Candidates, ref search.MaxCount, c => FitsRing(Resample(search.Composed.Frames, pre, c)))
            : null;
        if (chosen is not { } candidate)
        {
            return false;
        }
        search.Current = candidate;
        search.Attempts++;
        search.MaxCount = (int)(candidate.Count * LoopShrinkOnMiss);
        if (candidate.Ticks == LoopIntervalTicks)
        {
            if (BuildPeriod(settings, search.Sources, search.Composed, pre, candidate, total, search.OriginMs) is { } loop)
            {
                AdoptPeriod(loop, context, LoopBlocks(blocks, ids), total, blocks, hold);
                return true;
            }
            return NextPeriodStep(settings, search, total, blocks, hold, context, ids);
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

    /// <summary>The loop of <paramref name="candidate"/>'s frames from <paramref name="first"/> of <paramref name="composed"/>; null when its upload does not fit.</summary>
    internal static PeriodLoop? BuildPeriod(
        NexusSettings settings, IReadOnlyList<LoopSource> sources, Composed composed, int first, LoopCandidate candidate, int total, long originMs)
    {
        var upload = new byte[candidate.Count * total * 3];
        var plain = new byte[upload.Length];
        var size = total * 3;
        for (int k = 0; k < candidate.Count; k++)
        {
            composed.Frames[first + k].CopyTo(upload, k * size);
            composed.Plain[first + k].CopyTo(plain, k * size);
        }
        if (!FitsRing(upload))
        {
            return null;
        }
        var driven = (byte[])upload.Clone();
        UnorderBlocks(settings, sources, size, driven);
        UnorderBlocks(settings, sources, size, plain);
        return new PeriodLoop
        {
            Upload = upload,
            Driven = driven,
            Plain = plain,
            Count = candidate.Count,
            Interval = (byte)candidate.Ticks,
            OriginMs = originMs,
        };
    }

    private void AdoptPeriod(
        PeriodLoop loop, string context, IReadOnlyList<Block> loopBlocks, int total, Block[] blocks, IReadOnlySet<string> hold)
    {
        _search = null;
        loop.SeenSeq = _aio.RingApplied.Seq;
        _period = loop;
        _loopBlocks = loopBlocks.ToArray();
        _loopContext = context;
        SendPeriod(loop, total, blocks, hold);
        ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: whole period, {loop.Count} frames at {loop.Interval} ticks");
    }

    private void SendPeriod(PeriodLoop loop, int total, Block[] blocks, IReadOnlySet<string> hold)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        loop.Rotation = LoopShift(now + loop.LagMs + LoopLeadMs, loop.OriginMs, loop.IntervalMs, loop.Count);
        var queued = Send(RotateFrames(loop.Upload, loop.Count, loop.Rotation), loop.Count, loop.Interval, total, blocks, hold);
        var hadLoop = _loopLive is not null;
        _loopLive = RotateFrames(loop.Driven, loop.Count, loop.Rotation);
        _loopLivePlain = RotateFrames(loop.Plain, loop.Count, loop.Rotation);
        _loopLiveCount = loop.Count;
        _loopLiveFrameMs = loop.IntervalMs;
        _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
        loop.SentAtMs = now;
        loop.Awaiting = queued;
        // An identical upload is not re-sent: the loop playing is already in step.
        loop.AnchorMs = queued ? 0 : now;
    }

    private void ServicePeriod(PeriodLoop loop, int total, Block[] blocks, IReadOnlySet<string> hold)
    {
        var applied = _aio.RingApplied;
        if (applied.Seq != loop.SeenSeq)
        {
            loop.SeenSeq = applied.Seq;
            loop.AnchorMs = applied.EpochMs + LoopLeadMs;
            if (loop.Awaiting)
            {
                loop.LagMs = Math.Clamp(applied.EpochMs - loop.SentAtMs, 0, LoopMaxLagMs);
                loop.Awaiting = false;
            }
        }
        if (loop.AnchorMs == 0)
        {
            return;
        }
        var error = PhaseError(LoopShift(loop.AnchorMs, loop.OriginMs, loop.IntervalMs, loop.Count), loop.Rotation, loop.Count);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!ResyncDue(now, loop.AnchorMs, loop.IntervalMs, error, loop.Corrections))
        {
            return;
        }
        loop.Corrections = Math.Abs(error) * loop.IntervalMs > LoopPhaseToleranceMs ? loop.Corrections + 1 : 0;
        SendPeriod(loop, total, blocks, hold);
    }

    /// <summary>Uploads the seam loop of an effect that does not repeat, or whose period does not fit.</summary>
    private void SendSeam(
        NexusSettings settings, LoopSource[] sources, IReadOnlyList<Block> loopBlocks, int total, Block[] blocks,
        IReadOnlySet<string> hold, string context)
    {
        _search = null;
        _period = null;
        var built = BuildLoop(settings, sources, total, LoopMasterBrightness(settings), blocks, hold, _sent);
        ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] ring loop: {built.Count} frames from {sources[0].Frames.Count} rendered over {loopBlocks.Count} zone(s)");
        var queued = Send(built.Upload, built.Count, built.Interval, total, blocks, hold);
        var hadLoop = _loopLive is not null;
        _loopLive = built.Driven;
        _loopLivePlain = built.Plain;
        _loopLiveCount = built.Count;
        _loopLiveFrameMs = built.Interval * HydroShift2Protocol.RingTickMs;
        _loopLiveStartMs = LoopPhaseStart(queued, hadLoop, _loopLiveStartMs, Environment.TickCount64);
        _loopBlocks = loopBlocks.ToArray();
        _loopContext = context;
    }
}
