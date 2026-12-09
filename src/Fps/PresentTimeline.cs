namespace Nexus.Service.Fps;

/// <summary>
/// Bounded ring of one target's present timestamps (DateTime ticks), oldest first. ETW can hand presents
/// over slightly out of order across per-CPU buffers, so a late one is moved back into place within a short
/// reach; anything later than that, or a duplicate, is dropped. Not thread-safe: the provider's lock guards it.
/// </summary>
internal sealed class PresentTimeline
{
    public const int DefaultCapacity = 8192;
    private const int MaxReorderReach = 64;

    private readonly long[] _ticks;
    private int _next;
    private int _count;

    public PresentTimeline(int capacity = DefaultCapacity)
    {
        if (capacity < 2)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _ticks = new long[capacity];
    }

    public int Count => _count;

    /// <summary>The newest present's ticks, or 0 when empty.</summary>
    public long Newest => _count == 0 ? 0 : At(_count - 1);

    public void Reset()
    {
        _next = 0;
        _count = 0;
    }

    public void Add(long ticks)
    {
        var cap = _ticks.Length;
        if (_count > 0)
        {
            var newest = At(_count - 1);
            if (ticks == newest)
                return;
            if (ticks < newest)
            {
                InsertLate(ticks);
                return;
            }
        }
        _ticks[_next] = ticks;
        _next = (_next + 1) % cap;
        if (_count < cap)
            _count++;
    }

    /// <summary>Copies the timestamps within <paramref name="windowTicks"/> of the newest into <paramref name="dest"/>, oldest first; returns how many. <paramref name="withAnchor"/> adds the present before the window, so the interval crossing the window start is measured too.</summary>
    public int CopyWindow(long windowTicks, long[] dest, bool withAnchor = false)
    {
        if (_count == 0)
            return 0;
        var newest = At(_count - 1);
        var first = _count - 1;
        while (first > 0 && newest - At(first - 1) <= windowTicks)
            first--;
        if (withAnchor && first > 0)
            first--;
        var n = Math.Min(_count - first, dest.Length);
        var start = _count - n;
        for (var i = 0; i < n; i++)
            dest[i] = At(start + i);
        return n;
    }

    /// <summary>
    /// Copies the presents newer than <paramref name="afterTicks"/>, no older than <paramref name="minTicks"/> and no newer than
    /// <paramref name="maxTicks"/>, oldest first, preceded by the present before the first of them so every copied present has
    /// a frame time; returns how many, anchor included. A full <paramref name="dest"/> keeps the newest. The ceiling holds back
    /// presents a late older one may still be inserted before, so a returned cursor never has an unseen present behind it.
    /// </summary>
    public int CopySince(long afterTicks, long minTicks, long maxTicks, Span<long> dest)
    {
        if (_count == 0 || dest.Length < 2)
            return 0;
        var end = _count;
        while (end > 0 && At(end - 1) > maxTicks)
            end--;
        var floor = Math.Max(afterTicks + 1, minTicks);
        var first = end;
        while (first > 0 && At(first - 1) >= floor)
            first--;
        if (first == end)
            return 0;
        var anchor = Math.Max(0, first - 1);
        anchor = Math.Max(anchor, end - dest.Length);
        var n = end - anchor;
        for (var i = 0; i < n; i++)
            dest[i] = At(anchor + i);
        return n;
    }

    private long At(int index) => _ticks[(_next - _count + index + _ticks.Length * 2) % _ticks.Length];

    private void InsertLate(long ticks)
    {
        var cap = _ticks.Length;
        // Position the late stamp belongs before, searched from the newest back.
        var pos = _count - 1;
        var reach = 0;
        while (pos > 0 && At(pos - 1) > ticks)
        {
            pos--;
            if (++reach >= MaxReorderReach)
                return;
        }
        if (pos > 0 && At(pos - 1) == ticks)
            return;
        if (_count == cap && pos == 0)
            return;

        // Append a slot, then shift [pos, newest] up by one.
        _ticks[_next] = 0;
        _next = (_next + 1) % cap;
        var dropOldest = _count == cap;
        if (!dropOldest)
            _count++;
        else
            pos--;
        for (var i = _count - 1; i > pos; i--)
            _ticks[(_next - _count + i + cap * 2) % cap] = At(i - 1);
        _ticks[(_next - _count + pos + cap * 2) % cap] = ticks;
    }
}
