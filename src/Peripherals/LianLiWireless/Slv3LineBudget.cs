namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>Caps a kind of diagnostic output over all chains together, per fixed window. The caller guards it.</summary>
internal sealed class Slv3LineBudget(int perWindow)
{
    internal const long WindowMs = 600_000;

    private long _windowStartMs = long.MinValue / 2;
    private int _used;

    private int _skipped;

    internal bool Take(long nowMs)
    {
        if (nowMs - _windowStartMs >= WindowMs)
        {
            _windowStartMs = nowMs;
            _used = 0;
        }
        if (_used >= perWindow)
        {
            _skipped++;
            return false;
        }
        _used++;
        return true;
    }

    internal int TakeSkipped()
    {
        var skipped = _skipped;
        _skipped = 0;
        return skipped;
    }
}
