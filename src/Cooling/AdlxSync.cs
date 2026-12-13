using System;
using System.Diagnostics;
using System.Globalization;
using Nexus.Service.Platform;

namespace Nexus.Service.Cooling;

/// <summary>
/// Shared serialization gate between LibreHardwareMonitor's AMD GPU polling (atiadlxx.dll)
/// and ADLX fan tuning (amdadlx64.dll), plus lightweight wait-time instrumentation.
/// Lock order: WindowsFanControlProvider._discoveryLock -> LhmComputer._updateLock -> AdlxSync.Gate.
/// Nothing holding Gate may acquire _discoveryLock or _updateLock.
/// </summary>
internal static class AdlxSync
{
    internal static readonly object Gate = new();

    private static readonly LockWaitWindow Stats = new();

    /// <summary>
    /// Records the time spent waiting to acquire <see cref="Gate"/>.
    /// Caller holds <see cref="Gate"/>. Logs at most once per reporting window.
    /// </summary>
    internal static void RecordWait(bool isLhm, long waitStartTimestamp)
    {
        var elapsedTicks = Stopwatch.GetTimestamp() - waitStartTimestamp;
        var waitUs = elapsedTicks <= 0 ? 0 : elapsedTicks * 1_000_000L / Stopwatch.Frequency;
        if (Stats.Record(isLhm, waitUs, Environment.TickCount64) is { } line)
        {
            ServiceLog.Info(line);
        }
    }

    /// <summary>
    /// Bounded-memory wait-time accumulator (max and p99 per caller over a window).
    /// All callers hold <see cref="Gate"/>, so no extra synchronization is required.
    /// </summary>
    internal sealed class LockWaitWindow
    {
        internal const long DefaultReportIntervalMs = 5 * 60 * 1000;
        private const int RingCapacity = 512;

        private readonly long _reportIntervalMs;
        private readonly long[] _lhmSamples = new long[RingCapacity];
        private readonly long[] _adlxSamples = new long[RingCapacity];
        private readonly long[] _sortScratch = new long[RingCapacity];

        private long _windowStartMs;
        private bool _windowStarted;

        private int _lhmCount;
        private int _lhmStored;
        private int _lhmWriteIndex;
        private long _lhmMaxUs;

        private int _adlxCount;
        private int _adlxStored;
        private int _adlxWriteIndex;
        private long _adlxMaxUs;

        internal LockWaitWindow(long reportIntervalMs = DefaultReportIntervalMs)
        {
            _reportIntervalMs = Math.Max(1, reportIntervalMs);
        }

        internal readonly record struct Summary(
            int LhmCount,
            long LhmMaxUs,
            long LhmP99Us,
            int AdlxCount,
            long AdlxMaxUs,
            long AdlxP99Us);

        internal string? Record(bool isLhm, long waitUs, long nowMs)
        {
            if (waitUs < 0)
            {
                waitUs = 0;
            }
            if (!_windowStarted)
            {
                _windowStartMs = nowMs;
                _windowStarted = true;
            }

            if (isLhm)
            {
                _lhmCount++;
                if (waitUs > _lhmMaxUs)
                {
                    _lhmMaxUs = waitUs;
                }
                _lhmSamples[_lhmWriteIndex] = waitUs;
                _lhmWriteIndex = (_lhmWriteIndex + 1) % RingCapacity;
                if (_lhmStored < RingCapacity)
                {
                    _lhmStored++;
                }
            }
            else
            {
                _adlxCount++;
                if (waitUs > _adlxMaxUs)
                {
                    _adlxMaxUs = waitUs;
                }
                _adlxSamples[_adlxWriteIndex] = waitUs;
                _adlxWriteIndex = (_adlxWriteIndex + 1) % RingCapacity;
                if (_adlxStored < RingCapacity)
                {
                    _adlxStored++;
                }
            }

            if (nowMs - _windowStartMs < _reportIntervalMs)
            {
                return null;
            }

            var summary = Flush(nowMs);
            return summary.AdlxCount == 0 ? null : FormatSummary(summary, _reportIntervalMs);
        }

        internal Summary Flush(long nowMs)
        {
            var lhmP99 = ComputeP99(_lhmSamples, _lhmStored);
            var adlxP99 = ComputeP99(_adlxSamples, _adlxStored);
            var summary = new Summary(_lhmCount, _lhmMaxUs, lhmP99, _adlxCount, _adlxMaxUs, adlxP99);

            _windowStartMs = nowMs;
            _windowStarted = true;
            _lhmCount = 0;
            _lhmStored = 0;
            _lhmWriteIndex = 0;
            _lhmMaxUs = 0;
            _adlxCount = 0;
            _adlxStored = 0;
            _adlxWriteIndex = 0;
            _adlxMaxUs = 0;
            return summary;
        }

        private long ComputeP99(long[] samples, int count)
        {
            if (count <= 0)
            {
                return 0;
            }
            Array.Copy(samples, _sortScratch, count);
            Array.Sort(_sortScratch, 0, count);
            var index = Math.Clamp((int)Math.Ceiling(count * 0.99) - 1, 0, count - 1);
            return _sortScratch[index];
        }

        private static string FormatSummary(Summary s, long intervalMs)
        {
            var windowLabel = intervalMs >= 60_000
                ? string.Create(CultureInfo.InvariantCulture, $"{intervalMs / 60_000}m")
                : string.Create(CultureInfo.InvariantCulture, $"{intervalMs / 1000.0:F0}s");
            return string.Create(
                CultureInfo.InvariantCulture,
                $"[amd-fan] lock wait ({windowLabel}): lhm n={s.LhmCount} max={s.LhmMaxUs / 1000.0:F2}ms p99={s.LhmP99Us / 1000.0:F2}ms, adlx n={s.AdlxCount} max={s.AdlxMaxUs / 1000.0:F2}ms p99={s.AdlxP99Us / 1000.0:F2}ms");
        }
    }
}
