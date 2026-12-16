#if WINDOWS
using Nexus.Service.Activity;
using Nexus.Service.Fps;
using Nexus.Service.Models.Activity;

namespace Nexus.Service.Tests.Fps;

public class WindowsFpsProviderRecoveryTests
{
    private const double BaseBackoff = 10;

    private sealed class FakeScreenTime : IScreenTimeProvider
    {
        public event Action? FocusChanged { add { } remove { } }
        public FocusSession? GetCurrentSession() => new() { Id = "1234", Name = "game" };
        public IReadOnlyList<AppUsage> GetTodayUsage() => Array.Empty<AppUsage>();
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(double seconds) =>
            Interlocked.Exchange(ref _ticks, Interlocked.Read(ref _ticks) + (long)(seconds * TimeSpan.TicksPerSecond));

        private int _liveTimers;
        public int LiveTimers => Volatile.Read(ref _liveTimers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _liveTimers);
            return new TrackedTimer(base.CreateTimer(callback, state, dueTime, period), () => Interlocked.Decrement(ref _liveTimers));
        }

        private sealed class TrackedTimer(ITimer inner, Action onDispose) : ITimer
        {
            private int _disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);
            public void Dispose()
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose();
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeRunner : IFpsTraceRunner
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, TaskCompletionSource> _live = new();
        private readonly List<string> _started = new();
        private readonly List<string> _stopped = new();
        private Action<int, long>? _onPresent;
        public Exception? ThrowOnRun;

        public void Run(string sessionName, Action<int, long> onPresent, CancellationToken token)
        {
            // A capture cancelled before its Run starts never registers, so a
            // stale one cannot land after the final capture and shadow it.
            if (token.IsCancellationRequested)
                return;

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _started.Add(sessionName);
                _live[sessionName] = done;
                _onPresent = onPresent;
            }

            if (ThrowOnRun is not null)
                throw ThrowOnRun;

            using var reg = token.Register(() => done.TrySetResult());
            done.Task.Wait();
        }

        public void Stop(string sessionName)
        {
            lock (_lock)
            {
                _stopped.Add(sessionName);
                if (_live.TryGetValue(sessionName, out var d)) d.TrySetResult();
            }
        }

        public void SweepStale(string currentSessionName) { }

        private int _flushes;
        public void Flush(string sessionName) => Interlocked.Increment(ref _flushes);
        public int Flushes => Volatile.Read(ref _flushes);

        // Simulates `logman stop`: the logger ends and Run returns without a cancel.
        public void KillExternally(string sessionName)
        {
            lock (_lock) { _live[sessionName].TrySetResult(); }
        }

        public List<string> Started { get { lock (_lock) return new List<string>(_started); } }
        public List<string> Stopped { get { lock (_lock) return new List<string>(_stopped); } }
        public int StartedCount { get { lock (_lock) return _started.Count; } }
        public Action<int, long>? OnPresent { get { lock (_lock) return _onPresent; } }
    }

    private static bool WaitFor(Func<bool> cond, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (cond()) return true;
            Thread.Sleep(10);
        }
        return cond();
    }

    // The focus loop publishes the target pid asynchronously, so keep feeding
    // presents through the latest callback until the provider counts them.
    private static bool FeedUntilCounted(FakeRunner runner, WindowsFpsProvider provider) =>
        FeedUntilCounted(runner, provider, out _);

    // lastTicks is the stamp of the last present fed.
    private static bool FeedUntilCounted(FakeRunner runner, WindowsFpsProvider provider, out long lastTicks)
    {
        long ticks = 1;
        long last = 0;
        var counted = WaitFor(() =>
        {
            runner.OnPresent?.Invoke(1234, ticks);
            last = ticks;
            ticks += TimeSpan.TicksPerSecond / 60;
            return provider.TryReadCurrentFps(out _);
        });
        lastTicks = last;
        return counted;
    }

    private static (FakeRunner Runner, ManualTime Time, WindowsFpsProvider Provider) Create(bool isElevated = false)
    {
        var runner = new FakeRunner();
        var time = new ManualTime();
        return (runner, time, new WindowsFpsProvider(new FakeScreenTime(), runner, BaseBackoff, time, isElevated));
    }

    // Kills the logger and waits until the provider has registered the failure.
    private static void KillAndAwaitFailure(FakeRunner runner, int index)
    {
        var name = runner.Started[index];
        runner.KillExternally(name);
        Assert.True(WaitFor(() => runner.Stopped.Contains(name)));
    }

    [Fact]
    public void NextSessionName_IsUniqueAndKeepsPrefix()
    {
        var names = Enumerable.Range(0, 50).Select(_ => WindowsFpsProvider.NextSessionName()).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.All(names, n => Assert.StartsWith("Nexus-Fps-" + Environment.ProcessId + "-", n));
    }

    [Theory]
    [InlineData("Nexus-Fps-100-3", "Nexus-Fps-100-5", true)]
    [InlineData("Nexus-Fps-100-5", "Nexus-Fps-100-5", false)]
    [InlineData("Nexus-Fps-100-6", "Nexus-Fps-100-5", false)]
    [InlineData("Nexus-Fps-200-9", "Nexus-Fps-100-5", true)]
    [InlineData("Nexus-Fps-200", "Nexus-Fps-100-5", true)]
    [InlineData("Other-Logger-1", "Nexus-Fps-100-5", false)]
    public void ShouldSweep_KeepsOnlyThisProcessCurrentAndNewerCaptures(string name, string current, bool expected)
    {
        Assert.Equal(expected, EtwFpsTraceRunner.ShouldSweep(name, current));
    }

    [Fact]
    public void RapidToggle_EachCaptureGetsItsOwnSessionAndTheLastOneIsLive()
    {
        var (runner, _, provider) = Create();
        using (provider)
        {
            for (var i = 0; i < 20; i++)
            {
                provider.SetDemand("t", true);
                provider.SetDemand("t", false);
            }
            provider.SetDemand("t", true);

            // The final capture's Run is the latest registered callback; wait
            // until it is up and the stale ones have been stopped.
            Assert.True(WaitFor(() => runner.StartedCount >= 1));
            Assert.True(FeedUntilCounted(runner, provider));

            var started = runner.Started;
            Assert.Equal(started.Count, started.Distinct().Count());
            // Only the final capture can still be running: every earlier name was stopped.
            Assert.True(WaitFor(() => started.Take(started.Count - 1).All(n => runner.Stopped.Contains(n))));
            Assert.DoesNotContain(started[^1], runner.Stopped);
            Assert.True(provider.TryReadCurrentFps(out _));
        }
    }

    [Fact]
    public void CleanExitOfTheLogger_IsTreatedAsFailureAndRestartsAfterBackoff()
    {
        var (runner, time, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            var first = runner.Started[0];

            KillAndAwaitFailure(runner, 0);

            // Inside the backoff the demand tick must not restart.
            time.Advance(BaseBackoff - 1);
            provider.SetDemand("t", true);
            Assert.Empty(provider.GetComponent().Sensors);

            time.Advance(2);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 2));
            Assert.NotEqual(first, runner.Started[1]);
        }
    }

    [Fact]
    public void StaleTaskStop_DoesNotTearDownTheNewerCapture()
    {
        var (runner, _, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            provider.SetDemand("t", false);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 2));

            Assert.True(FeedUntilCounted(runner, provider));
            Assert.True(provider.TryReadCurrentFps(out _));
            Assert.DoesNotContain(runner.Started[1], runner.Stopped);
        }
    }

    [Fact]
    public void ConsecutiveCleanExits_DoubleTheBackoff_AndAPresentResetsIt()
    {
        var (runner, time, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            KillAndAwaitFailure(runner, 0);
            time.Advance(BaseBackoff + 1);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 2));

            // Second exit with no present delivered: the backoff doubles the base.
            KillAndAwaitFailure(runner, 1);
            time.Advance(BaseBackoff + 1);
            provider.SetDemand("t", true);
            Assert.Empty(provider.GetComponent().Sensors);
            time.Advance(BaseBackoff);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 3));

            // A delivered present resets the streak: the next backoff is the base again.
            Assert.True(FeedUntilCounted(runner, provider));
            KillAndAwaitFailure(runner, 2);
            time.Advance(BaseBackoff + 1);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 4));
        }
    }

    [Fact]
    public void ARunLongerThanTheHealthyWindow_ResetsTheBackoffEvenWithoutPresents()
    {
        var (runner, time, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            KillAndAwaitFailure(runner, 0);
            time.Advance(BaseBackoff + 1);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 2));

            // Streak is 1 here; a long healthy run must bring the backoff back to the base.
            time.Advance(120);
            KillAndAwaitFailure(runner, 1);
            time.Advance(BaseBackoff + 1);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 3));
        }
    }

    [Fact]
    public void AccessDenied_NotElevated_BacksOffPermanently()
    {
        var (runner, time, provider) = Create(isElevated: false);
        runner.ThrowOnRun = new UnauthorizedAccessException("denied");
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            Assert.True(WaitFor(() => runner.Stopped.Count >= 1));

            time.Advance(60 * 60 * 24 * 365);
            provider.SetDemand("t", true);
            Assert.Empty(provider.GetComponent().Sensors);
            Assert.Equal(0, time.LiveTimers);
        }
    }

    [Fact]
    public void AccessDenied_WhenElevated_RetriesWithCappedExponentialBackoffAndRecovers()
    {
        var (runner, time, provider) = Create(isElevated: true);
        runner.ThrowOnRun = new UnauthorizedAccessException("denied");
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 1));
            // Each failed attempt stops twice (FailCapture, then TraceLoop's finally).
            Assert.True(WaitFor(() => runner.Stopped.Count >= 2));
            Assert.Equal(1, time.LiveTimers);

            // Inside the base backoff: does not retry yet.
            time.Advance(9);
            provider.SetDemand("t", true);
            Assert.Equal(1, runner.StartedCount);

            // Past the base backoff: retries (attempt 2) and the backoff doubles.
            time.Advance(2);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 2));
            Assert.True(WaitFor(() => runner.Stopped.Count >= 4));

            // Inside the doubled backoff: does not retry yet.
            time.Advance(15);
            provider.SetDemand("t", true);
            Assert.Equal(2, runner.StartedCount);

            // Clear the fault and advance past the doubled backoff: attempt 3 succeeds and delivers presents.
            runner.ThrowOnRun = null;
            time.Advance(6);
            provider.SetDemand("t", true);
            Assert.True(WaitFor(() => runner.StartedCount == 3));
            Assert.True(FeedUntilCounted(runner, provider));
            Assert.True(provider.TryReadCurrentFps(out _));
        }
    }

    [Fact]
    public void A_live_read_returns_each_new_present_once_with_its_frame_time()
    {
        var (runner, _, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(FeedUntilCounted(runner, provider, out var last));
            // Presents inside the reorder margin of the newest are held back, so feed past it.
            for (var i = 1; i <= 10; i++)
                runner.OnPresent!(1234, last + i * (TimeSpan.TicksPerSecond / 60));
            Assert.True(provider.TryReadFramesSince(0, TimeSpan.MaxValue, out var first));
            Assert.NotEmpty(first!.FrameMs);
            Assert.All(first.FrameMs, ms => Assert.InRange(ms, 16.6f, 16.7f));
            Assert.All(first.AgoMs, ago => Assert.True(ago >= 0));

            var s1 = first.Cursor + TimeSpan.TicksPerSecond;
            var s2 = s1 + TimeSpan.TicksPerSecond / 20;
            var s3 = s2 + TimeSpan.TicksPerSecond / 5;
            runner.OnPresent!(1234, s1);
            runner.OnPresent!(1234, s2);
            runner.OnPresent!(1234, s3);
            Assert.True(provider.TryReadFramesSince(first.Cursor, TimeSpan.MaxValue, out var second));
            // The presents held back by the first read come first, then s1 and s2.
            Assert.True(second!.FrameMs.Length >= 2);
            Assert.InRange(second.FrameMs[^1], 49.9f, 50.1f);
            Assert.Equal(s2, second.Cursor);
        }
    }

    [Fact]
    public void Live_reads_flush_the_logger_until_they_stop()
    {
        var (runner, time, provider) = Create();
        using (provider)
        {
            provider.SetDemand("t", true);
            Assert.True(FeedUntilCounted(runner, provider));
            Assert.Equal(0, runner.Flushes);
            Assert.Equal(0, time.LiveTimers);

            provider.TryReadFramesSince(0, TimeSpan.FromSeconds(10), out _);
            Assert.True(WaitFor(() => runner.Flushes >= 3));
            Assert.Equal(1, time.LiveTimers);

            time.Advance(5);
            // The loop disposes its timer after its last flush, so no flush can follow.
            Assert.True(WaitFor(() => time.LiveTimers == 0));
            var settled = runner.Flushes;
            Assert.Equal(settled, runner.Flushes);
        }
    }
}
#endif
