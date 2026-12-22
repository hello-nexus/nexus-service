using System;
using System.Threading;
using Nexus.Service.Platform;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class SmbusHolderTrackerTests
{
    [Fact]
    public void Active_in_process_user_reports_user_thread_and_duration()
    {
        var now = 1_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));

        using (tracker.Enter("lhm-dimm:/memory/dimm/0"))
        {
            now = 1_250;
            var detail = tracker.DescribeCurrent();
            Assert.Contains("in-process active=lhm-dimm:/memory/dimm/0", detail);
            Assert.Contains($"tid={Environment.CurrentManagedThreadId}", detail);
            Assert.Contains("held=250ms", detail);
        }
    }

    [Fact]
    public void Released_user_reports_likely_another_process_and_last_owner()
    {
        var now = 2_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));

        using (tracker.Enter("lhm-open"))
        {
            now = 2_100;
        }
        now = 2_600;

        var detail = tracker.DescribeCurrent();
        Assert.Contains("in-process active=none (likely another process, or our untracked RAM re-detection)", detail);
        Assert.Contains("last=lhm-open", detail);
        Assert.Contains("500ms ago", detail);
    }

    [Fact]
    public void Abandoned_acquires_are_included_with_count_and_recency()
    {
        var now = 5_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));

        tracker.RecordAbandoned("smbus-reclaim");
        now = 5_100;
        tracker.RecordAbandoned("smbus-probe");
        now = 5_400;

        var detail = tracker.DescribeCurrent();
        Assert.Contains("abandoned=2", detail);
        Assert.Contains("last=smbus-probe", detail);
        Assert.Contains("300ms ago", detail);
    }

    [Fact]
    public void Held_diagnostic_logs_only_on_state_change_and_resets_after_non_held()
    {
        var now = 10_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));

        Assert.True(tracker.TryDescribeHeldOnChange(out var first));
        Assert.Contains("in-process active=none", first);

        // Advancing time alone is not a state change.
        now = 12_000;
        Assert.False(tracker.TryDescribeHeldOnChange(out _));

        // Entering an in-process SMBus user is a state change.
        using (tracker.Enter("lhm-dimm:/memory/dimm/0"))
        {
            Assert.True(tracker.TryDescribeHeldOnChange(out var active));
            Assert.Contains("in-process active=lhm-dimm:/memory/dimm/0", active);
            Assert.False(tracker.TryDescribeHeldOnChange(out _));
        }

        // Releasing back to idle is a state change.
        Assert.True(tracker.TryDescribeHeldOnChange(out var released));
        Assert.Contains("last=lhm-dimm:/memory/dimm/0", released);
        Assert.False(tracker.TryDescribeHeldOnChange(out _));

        // An abandoned-acquire event changes the state.
        tracker.RecordAbandoned("smbus-reclaim");
        Assert.True(tracker.TryDescribeHeldOnChange(out var afterAbandoned));
        Assert.Contains("abandoned=1", afterAbandoned);
        Assert.False(tracker.TryDescribeHeldOnChange(out _));

        // Seeing the mutex free resets the latch so the next HeldByOther logs again.
        tracker.ObserveNonHeld();
        Assert.True(tracker.TryDescribeHeldOnChange(out _));
    }

    [Fact]
    public void Overlapping_scopes_record_most_recently_released_user_as_last()
    {
        var now = 1_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));

        using (tracker.Enter("lhm-open"))
        {
            now = 1_100;
            using (tracker.Enter("smbus-probe"))
            {
                now = 1_150;
            }
            now = 1_300;
        }
        now = 1_500;

        var detail = tracker.DescribeCurrent();
        Assert.Contains("last=lhm-open", detail);
        Assert.Contains("200ms ago", detail);
    }

    [Fact]
    public void TryDescribeActive_reports_active_scopes_and_false_when_idle()
    {
        var now = 1_000L;
        var tracker = new SmbusHolderTracker(() => Volatile.Read(ref now));
        Assert.False(tracker.TryDescribeActive(out var idle));
        Assert.Equal("", idle);

        using (tracker.Enter("lhm-open"))
        {
            now = 1_150;
            Assert.True(tracker.TryDescribeActive(out var single));
            Assert.Contains("in-process active=lhm-open", single);
            Assert.Contains("held=150ms", single);

            using (tracker.Enter("smbus-probe"))
            {
                Assert.True(tracker.TryDescribeActive(out var nested));
                Assert.Contains("lhm-open", nested);
                Assert.Contains("smbus-probe", nested);
            }
            Assert.True(tracker.TryDescribeActive(out var outer));
            Assert.Contains("lhm-open", outer);
            Assert.DoesNotContain("smbus-probe", outer);
        }

        Assert.False(tracker.TryDescribeActive(out _));
    }
}
