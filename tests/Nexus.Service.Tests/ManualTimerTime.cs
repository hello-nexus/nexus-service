using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Tests;

/// <summary>TimeProvider with a manual clock and manually fired one-shot timers,
/// so a test chooses exactly when (and in what order) each timer callback runs.</summary>
internal sealed class ManualTimerTime : TimeProvider
{
    public long Ms;
    private readonly List<Timer> _timers = new();

    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Ms;

    /// <summary>Waits for the switcher's startup Schedule, which BackgroundService.StartAsync runs off the caller's thread.</summary>
    public void WaitForStartupTimers()
    {
        Assert.True(SpinWait.SpinUntil(() => LiveCount > 0, TimeSpan.FromSeconds(10)), "no timer was created at startup");
    }

    public int LiveCount
    {
        get
        {
            lock (_timers)
            {
                return _timers.Count(t => t.IsLive);
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(callback, state, Ms + (long)dueTime.TotalMilliseconds);
        lock (_timers)
        {
            _timers.Add(timer);
        }
        return timer;
    }

    /// <summary>Moves the clock to <paramref name="atMs"/> and fires the earliest-due live timer.</summary>
    public void FireEarliestAt(long atMs)
    {
        Timer? next;
        lock (_timers)
        {
            next = _timers.Where(t => t.IsLive).OrderBy(t => t.DueMs).FirstOrDefault();
        }
        Assert.NotNull(next);
        Ms = atMs;
        next!.Fire();
    }

    private sealed class Timer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _done;

        public Timer(TimerCallback callback, object? state, long dueMs)
        {
            _callback = callback;
            _state = state;
            DueMs = dueMs;
        }

        public long DueMs { get; }
        public bool IsLive => !_done;

        public void Fire()
        {
            _done = true;
            _callback(_state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() => _done = true;
        public ValueTask DisposeAsync()
        {
            _done = true;
            return ValueTask.CompletedTask;
        }
    }
}
