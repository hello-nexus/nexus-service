using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Hyte.Np50;

/// <summary>
/// Diagnostic-only logging for chasing intermittent NP50 flicker. Every line
/// carries the <c>[np50-diag]</c> prefix. Nothing here changes behavior, and
/// callers build their message strings only after <see cref="Allow"/> or a
/// state transition says a line is due, so the steady state allocates nothing.
/// </summary>
internal static class Np50Diag
{
    private const string Prefix = "[np50-diag] ";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (long LastMs, int Suppressed)> Limits = new(StringComparer.Ordinal);
    private static int _lastSwapCount = -1;
    private static int _lastSwapSignature;

    internal static void Info(string message) => ServiceLog.Info(Prefix + message);

    internal static void Warn(string message) => ServiceLog.Warn(Prefix + message);

    /// <summary>
    /// True when a line for <paramref name="key"/> may be written now. When it
    /// returns true, <paramref name="suppressed"/> is how many calls were
    /// swallowed since the previous line.
    /// </summary>
    internal static bool Allow(string key, long minIntervalMs, out int suppressed)
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (Limits.TryGetValue(key, out var state))
            {
                if (now - state.LastMs < minIntervalMs)
                {
                    Limits[key] = (state.LastMs, state.Suppressed + 1);
                    suppressed = 0;
                    return false;
                }
                suppressed = state.Suppressed;
            }
            else
            {
                suppressed = 0;
            }
            Limits[key] = (now, 0);
            return true;
        }
    }

    private const double NearLedMs = 5;
    private const double SummaryMinutes = 10;

    private static int _ledInFlight;
    private static long _ledSeq;
    private static long _ledStartTs;
    private static long _ledEndTs;
    private static long _ledOkTs;
    private static long _ledFrames;
    private static long _writeFailures;
    private static long _controlFrames;
    private static long _overlaps;
    private static long _summaryTs = Stopwatch.GetTimestamp();

    /// <summary>One in-flight control frame's view of the LED stream at its start.</summary>
    internal readonly struct ControlProbe
    {
        internal ControlProbe(long seq, bool inFlight, double sinceLedStartMs, double sinceLedEndMs)
        {
            Seq = seq;
            InFlight = inFlight;
            SinceLedStartMs = sinceLedStartMs;
            SinceLedEndMs = sinceLedEndMs;
            StartTs = Stopwatch.GetTimestamp();
        }

        internal long StartTs { get; }
        internal long Seq { get; }
        internal bool InFlight { get; }
        internal double SinceLedStartMs { get; }
        internal double SinceLedEndMs { get; }
    }

    private static double MsSince(long ts) =>
        ts == 0 ? -1 : Stopwatch.GetElapsedTime(ts).TotalMilliseconds;

    internal static void LedBegin()
    {
        Interlocked.Increment(ref _ledInFlight);
        Interlocked.Increment(ref _ledSeq);
        Volatile.Write(ref _ledStartTs, Stopwatch.GetTimestamp());
    }

    internal static void LedEnd(bool ok)
    {
        var now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _ledEndTs, now);
        Interlocked.Decrement(ref _ledInFlight);
        if (!ok) return;
        Volatile.Write(ref _ledOkTs, now);
        Interlocked.Increment(ref _ledFrames);
    }

    /// <summary>Ms since the last LED frame that completed without error, -1 if none yet.</summary>
    internal static double MsSinceLastLedOk() => MsSince(Volatile.Read(ref _ledOkTs));

    internal static void NoteWriteFailure() => Interlocked.Increment(ref _writeFailures);

    internal static ControlProbe ControlBegin() => new(
        Volatile.Read(ref _ledSeq),
        Volatile.Read(ref _ledInFlight) > 0,
        MsSince(Volatile.Read(ref _ledStartTs)),
        MsSince(Volatile.Read(ref _ledEndTs)));

    /// <summary>
    /// Closes a control-frame probe. <paramref name="failure"/> is null on
    /// success. Successes log only when an LED frame was in flight, started
    /// during the frame, or ended within a few ms before it began.
    /// </summary>
    internal static void ControlEnd(in ControlProbe probe, string operation, string? failure, ReadOnlySpan<byte> raw)
    {
        var ledDuring = Volatile.Read(ref _ledSeq) - probe.Seq;
        var inFlightAtEnd = Volatile.Read(ref _ledInFlight) > 0;
        var overlapped = probe.InFlight || ledDuring > 0 || inFlightAtEnd;
        var near = !overlapped && probe.SinceLedEndMs >= 0 && probe.SinceLedEndMs <= NearLedMs;
        Interlocked.Increment(ref _controlFrames);
        if (overlapped) Interlocked.Increment(ref _overlaps);
        if (failure is null && !overlapped && !near) return;

        var key = failure is null ? "ctl-overlap" : "ctl-fail:" + operation;
        if (!Allow(key, failure is null ? 2_000 : 1_000, out var suppressed)) return;

        var durMs = Stopwatch.GetElapsedTime(probe.StartTs).TotalMilliseconds;
        var rawText = raw.IsEmpty ? string.Empty : $" raw={Convert.ToHexString(raw[..Math.Min(raw.Length, 16)])} rawLen={raw.Length}";
        var detail = $"{operation} dur={durMs:F1}ms ledInFlightAtStart={probe.InFlight} ledFramesStartedDuring={ledDuring} ledInFlightAtEnd={inFlightAtEnd} msSinceLedStartAtStart={probe.SinceLedStartMs:F1} msSinceLedEndAtStart={probe.SinceLedEndMs:F1}{rawText} (+{suppressed} suppressed)";
        if (failure is null) Info("control frame overlaps LED stream: " + detail);
        else Warn($"control frame failed ({failure}): " + detail);
    }

    /// <summary>Writes the periodic counter line; call from a loop that ticks continuously.</summary>
    internal static void MaybeSummary()
    {
        var ts = Volatile.Read(ref _summaryTs);
        if (Stopwatch.GetElapsedTime(ts).TotalMinutes < SummaryMinutes) return;
        Volatile.Write(ref _summaryTs, Stopwatch.GetTimestamp());
        Info($"summary: ledFrames={Interlocked.Exchange(ref _ledFrames, 0)} writeFailures={Interlocked.Exchange(ref _writeFailures, 0)} controlFrames={Interlocked.Exchange(ref _controlFrames, 0)} controlOverlaps={Interlocked.Exchange(ref _overlaps, 0)}");
    }

    /// <summary>
    /// Logs when the engine's device array gains or loses NP50 frames (or a
    /// frame changes LED count). Cheap signature compare per swap; the diff is
    /// built only when the signature moved.
    /// </summary>
    internal static void NoteDeviceSwap(DeviceFrame[]? previous, DeviceFrame[] next)
    {
        var count = 0;
        var signature = 0;
        for (var i = 0; i < next.Length; i++)
        {
            var id = next[i].Id;
            if (string.IsNullOrEmpty(id) || !id.StartsWith("np50:", StringComparison.Ordinal)) continue;
            count++;
            signature ^= HashCode.Combine(id, next[i].LedCount);
        }

        lock (Gate)
        {
            if (count == _lastSwapCount && signature == _lastSwapSignature) return;
            var hadPrevious = _lastSwapCount >= 0;
            _lastSwapCount = count;
            _lastSwapSignature = signature;
            if (!hadPrevious && count == 0) return;
        }

        var added = new List<string>();
        var removed = new List<string>();
        var before = new Dictionary<string, int>(StringComparer.Ordinal);
        if (previous is not null)
        {
            foreach (var f in previous)
            {
                if (IsNp50(f.Id)) before[f.Id] = f.LedCount;
            }
        }
        foreach (var f in next)
        {
            if (!IsNp50(f.Id)) continue;
            if (!before.Remove(f.Id, out var oldLeds)) added.Add($"{f.Id}({f.LedCount})");
            else if (oldLeds != f.LedCount) added.Add($"{f.Id}({oldLeds}->{f.LedCount})");
        }
        foreach (var kv in before) removed.Add($"{kv.Key}({kv.Value})");
        Info($"engine device swap: np50 frames={count} total={next.Length} added=[{string.Join(", ", added)}] removed=[{string.Join(", ", removed)}]");
    }

    private static bool IsNp50(string? id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("np50:", StringComparison.Ordinal);
}
