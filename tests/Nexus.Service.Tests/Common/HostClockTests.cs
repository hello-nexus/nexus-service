using System;
using System.Diagnostics;
using Nexus.Service.Common;

namespace Nexus.Service.Tests.Common;

public class HostClockTests
{
    [Theory]
    [InlineData(1UL, 1U, 1U, 1L)]
    [InlineData(24UL, 125U, 3U, 1000L)]
    [InlineData(3_000_000UL, 125U, 3U, 125_000_000L)]
    public void Mach_ticks_convert_through_the_timebase_ratio(ulong ticks, uint numerator, uint denominator, long nanoseconds)
    {
        Assert.Equal(nanoseconds, BootClock.MachToNanoseconds(ticks, numerator, denominator));
    }

    [Fact]
    public void Mach_conversion_widens_so_the_intermediate_product_cannot_overflow()
    {
        // The product with the numerator exceeds a 64-bit integer; the result still fits.
        Assert.Equal(8_333_333_333_333_333_333L, BootClock.MachToNanoseconds(200_000_000_000_000_000UL, 125, 3));
    }

    [Fact]
    public void The_provider_reads_the_injected_boot_source_as_a_timespan()
    {
        var nanoseconds = 90_000_000_000L;
        var clock = new HostClock(() => nanoseconds);

        Assert.Equal(TimeSpan.FromSeconds(90), HostClock.MonotonicNow(clock));
        Assert.Equal(90_000, HostClock.MonotonicMs(clock));
    }

    [Fact]
    public void A_suspend_in_the_boot_source_shows_up_as_elapsed_time()
    {
        var nanoseconds = 10_000_000_000L;
        var clock = new HostClock(() => nanoseconds);
        var before = clock.GetTimestamp();

        nanoseconds += 8L * 3600 * 1_000_000_000L;

        Assert.Equal(TimeSpan.FromHours(8), clock.GetElapsedTime(before));
    }

    [Fact]
    public void The_real_boot_clock_never_runs_backward_and_tracks_a_stopwatch()
    {
        var first = BootClock.NowNanoseconds();
        var watch = Stopwatch.StartNew();
        System.Threading.Thread.Sleep(50);
        var second = BootClock.NowNanoseconds();
        watch.Stop();

        Assert.True(first > 0);
        Assert.True(second >= first);
        var elapsedMs = (second - first) / 1_000_000.0;
        Assert.InRange(elapsedMs, watch.Elapsed.TotalMilliseconds - 30, watch.Elapsed.TotalMilliseconds + 150);
    }

    [Fact]
    public void The_shared_instance_reads_the_boot_clock()
    {
        var before = HostClock.MonotonicNow(HostClock.Instance);
        var after = HostClock.MonotonicNow(HostClock.Instance);
        Assert.True(after >= before);
        Assert.True(before > TimeSpan.Zero);
    }
}
