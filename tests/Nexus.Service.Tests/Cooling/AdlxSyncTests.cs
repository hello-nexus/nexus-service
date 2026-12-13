using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public sealed class AdlxSyncTests
{
    [Fact]
    public void LockWaitWindow_computes_max_and_p99_and_rate_limits_reporting()
    {
        var window = new AdlxSync.LockWaitWindow(reportIntervalMs: 300_000);

        for (var i = 1; i <= 100; i++)
        {
            var line = window.Record(isLhm: true, waitUs: i * 100, nowMs: 1_000 + i);
            Assert.Null(line);
        }
        Assert.Null(window.Record(isLhm: false, waitUs: 2_500, nowMs: 5_000));
        Assert.Null(window.Record(isLhm: false, waitUs: 12_000, nowMs: 6_000));

        // Window elapses at 301_001 ms -> emits exactly one summary line and resets.
        var report = window.Record(isLhm: true, waitUs: 50, nowMs: 301_001);
        Assert.NotNull(report);
        Assert.Contains("lock wait (5m)", report);
        Assert.Contains("lhm n=101 max=10.00ms p99=9.90ms", report);
        Assert.Contains("adlx n=2 max=12.00ms p99=12.00ms", report);

        // Next sample inside the new window does not spam.
        Assert.Null(window.Record(isLhm: true, waitUs: 10, nowMs: 302_000));
    }

    [Fact]
    public void LockWaitWindow_suppresses_report_when_no_adlx_calls_occurred()
    {
        var window = new AdlxSync.LockWaitWindow(reportIntervalMs: 300_000);

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(window.Record(isLhm: true, waitUs: 5, nowMs: 1_000 + i * 1_000));
        }

        // Window elapses with lhm > 0 but adlx == 0 -> stays silent (e.g. Ryzen iGPU + NVIDIA box).
        Assert.Null(window.Record(isLhm: true, waitUs: 5, nowMs: 301_001));
    }

    [Fact]
    public async Task Shared_gate_serializes_concurrent_lhm_and_adlx_with_zero_overlap_and_bounded_wait()
    {
        var gate = new object();
        var window = new AdlxSync.LockWaitWindow(reportIntervalMs: 60_000);
        var active = 0;
        var overlaps = 0;
        var lhmRuns = 0;
        var adlxRuns = 0;
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // Simulate 1 Hz LHM GpuAmd updates (~3 ms) contending with 20 Hz ADLX SetDuty (~2 ms) under heavy synthetic load.
        var lhmTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    var waitUs = (Stopwatch.GetTimestamp() - t0) * 1_000_000L / Stopwatch.Frequency;
                    window.Record(isLhm: true, waitUs, Environment.TickCount64);
                    if (Interlocked.Increment(ref active) > 1)
                    {
                        Interlocked.Increment(ref overlaps);
                    }
                    Thread.SpinWait(20_000);
                    Interlocked.Decrement(ref active);
                    Interlocked.Increment(ref lhmRuns);
                }
                Thread.Sleep(5);
            }
        });

        var adlxTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    var waitUs = (Stopwatch.GetTimestamp() - t0) * 1_000_000L / Stopwatch.Frequency;
                    window.Record(isLhm: false, waitUs, Environment.TickCount64);
                    if (Interlocked.Increment(ref active) > 1)
                    {
                        Interlocked.Increment(ref overlaps);
                    }
                    Thread.SpinWait(15_000);
                    Interlocked.Decrement(ref active);
                    Interlocked.Increment(ref adlxRuns);
                }
                Thread.Sleep(3);
            }
        });

        await Task.WhenAll(lhmTask, adlxTask);

        Assert.Equal(0, overlaps);
        Assert.True(lhmRuns > 10, $"Expected >10 LHM runs, got {lhmRuns}");
        Assert.True(adlxRuns > 10, $"Expected >10 ADLX runs, got {adlxRuns}");
        var summary = window.Flush(Environment.TickCount64);
        Assert.Equal(lhmRuns, summary.LhmCount);
        Assert.Equal(adlxRuns, summary.AdlxCount);
    }
}
