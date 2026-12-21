using Nexus.Service.Fps;

namespace Nexus.Service.Tests.Fps;

public class PresentTimelineTests
{
    private static long[] Window(PresentTimeline t, long windowTicks = long.MaxValue / 4)
    {
        var dest = new long[PresentTimeline.DefaultCapacity];
        var n = t.CopyWindow(windowTicks, dest);
        return dest[..n];
    }

    [Fact]
    public void An_anchored_window_adds_the_present_before_it()
    {
        var t = new PresentTimeline(8);
        foreach (var x in new long[] { 10, 20, 30, 100 }) t.Add(x);
        var dest = new long[8];
        Assert.Equal(new long[] { 30, 100 }, dest[..t.CopyWindow(70, dest)]);
        Assert.Equal(new long[] { 20, 30, 100 }, dest[..t.CopyWindow(70, dest, withAnchor: true)]);
        Assert.Equal(new long[] { 10, 20, 30, 100 }, dest[..t.CopyWindow(1000, dest, withAnchor: true)]);
    }

    [Fact]
    public void In_order_presents_are_kept_oldest_first()
    {
        var t = new PresentTimeline(8);
        t.Add(10);
        t.Add(20);
        t.Add(30);
        Assert.Equal(new long[] { 10, 20, 30 }, Window(t));
    }

    [Fact]
    public void A_full_ring_drops_the_oldest()
    {
        var t = new PresentTimeline(4);
        for (var i = 1; i <= 6; i++) t.Add(i * 10);
        Assert.Equal(new long[] { 30, 40, 50, 60 }, Window(t));
    }

    [Fact]
    public void A_late_present_is_moved_back_into_order()
    {
        var t = new PresentTimeline(8);
        t.Add(10);
        t.Add(30);
        t.Add(40);
        t.Add(20);
        Assert.Equal(new long[] { 10, 20, 30, 40 }, Window(t));
    }

    [Fact]
    public void A_late_present_in_a_full_ring_keeps_order_and_capacity()
    {
        var t = new PresentTimeline(4);
        t.Add(10);
        t.Add(20);
        t.Add(40);
        t.Add(50);
        t.Add(30);
        Assert.Equal(new long[] { 20, 30, 40, 50 }, Window(t));
    }

    [Fact]
    public void A_present_older_than_a_full_ring_is_dropped()
    {
        var t = new PresentTimeline(3);
        t.Add(20);
        t.Add(30);
        t.Add(40);
        t.Add(10);
        Assert.Equal(new long[] { 20, 30, 40 }, Window(t));
    }

    [Fact]
    public void Duplicates_are_dropped()
    {
        var t = new PresentTimeline(8);
        t.Add(10);
        t.Add(20);
        t.Add(20);
        t.Add(10);
        Assert.Equal(new long[] { 10, 20 }, Window(t));
    }

    [Fact]
    public void Window_keeps_only_stamps_close_to_the_newest()
    {
        var t = new PresentTimeline(16);
        for (var i = 0; i < 10; i++) t.Add(i * 100);
        Assert.Equal(new long[] { 700, 800, 900 }, Window(t, 200));
    }

    [Fact]
    public void Reset_empties_the_ring()
    {
        var t = new PresentTimeline(8);
        t.Add(10);
        t.Reset();
        Assert.Empty(Window(t));
        t.Add(5);
        Assert.Equal(new long[] { 5 }, Window(t));
    }

    private static long[] Since(PresentTimeline t, long after, long min = 0, int capacity = 16, long max = long.MaxValue)
    {
        var dest = new long[capacity];
        var n = t.CopySince(after, min, max, dest);
        return dest[..n];
    }

    [Fact]
    public void Since_returns_the_newer_presents_after_the_one_before_them()
    {
        var t = new PresentTimeline(16);
        for (var i = 1; i <= 5; i++) t.Add(i * 10);
        Assert.Equal(new long[] { 30, 40, 50 }, Since(t, 30));
        Assert.Empty(Since(t, 50));
    }

    [Fact]
    public void Since_from_zero_is_bounded_by_the_oldest_allowed_stamp()
    {
        var t = new PresentTimeline(16);
        for (var i = 1; i <= 5; i++) t.Add(i * 10);
        Assert.Equal(new long[] { 20, 30, 40, 50 }, Since(t, 0, min: 30));
        Assert.Equal(new long[] { 10, 20, 30, 40, 50 }, Since(t, 0));
    }

    [Fact]
    public void Since_keeps_the_newest_when_the_destination_is_full()
    {
        var t = new PresentTimeline(16);
        for (var i = 1; i <= 8; i++) t.Add(i * 10);
        Assert.Equal(new long[] { 60, 70, 80 }, Since(t, 0, capacity: 3));
    }

    [Fact]
    public void Since_holds_back_presents_newer_than_the_ceiling()
    {
        var t = new PresentTimeline(16);
        for (var i = 1; i <= 5; i++) t.Add(i * 10);
        Assert.Equal(new long[] { 20, 30, 40 }, Since(t, 20, max: 40));
        Assert.Empty(Since(t, 40, max: 40));
    }

    [Fact]
    public void A_late_present_inside_the_margin_is_returned_in_order_without_a_doubled_interval()
    {
        const long margin = 30;
        var t = new PresentTimeline(16);
        foreach (var x in new long[] { 10, 20, 30, 50 }) t.Add(x);

        // Only presents older than the newest by the margin are released.
        var first = Since(t, 0, max: 50 - margin);
        Assert.Equal(new long[] { 10, 20 }, first);
        var cursor = first[^1];

        // A present older than one already buffered arrives late and lands in order before the ceiling passes it.
        t.Add(40);
        t.Add(70);
        var second = Since(t, cursor, max: 70 - margin);
        Assert.Equal(new long[] { 20, 30, 40 }, second);

        var intervals = second.Zip(second.Skip(1), (a, b) => b - a).ToArray();
        Assert.Equal(new long[] { 10, 10 }, intervals);
    }
}
