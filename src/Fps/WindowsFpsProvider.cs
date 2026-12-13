using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Platform;

namespace Nexus.Service.Fps;

public sealed class WindowsFpsProvider : IFpsProvider
{
    private const int FocusScanDelayMs = 250;
    private const int StaleFrameMs = 2000;
    private const float GaugeMaximumFps = 240f;
    private const float GaugeMaximumFrameMs = 50f;
    private const string SensorName = "FPS";
    private const string FrameTimeName = "Frame Time";
    private const double CleanExitBackoffSeconds = 5;
    private const int LogIntervalSeconds = 30;
    // Interval between ETW buffer flushes while a live graph reads, so presents arrive in small batches instead of coarse ones.
    private const int LiveFlushMs = 15;
    // A few flush intervals: covers per-CPU buffer skew and stays inside the overlay's display delay.
    private const int LiveReorderFlushes = 4;
    private const double LiveHoldSeconds = 3;
    private const int MaxLiveFrames = 2048;

    // Process-wide so two providers (or a restart inside one) can never mint
    // the same logger name; a stale task's stop by name then cannot reach a
    // newer capture's session.
    private static int s_sessionSeq;

    // The nexus-service runs as LocalSystem in Session 0, which has no
    // interactive desktop - GetForegroundWindow() from here always returns
    // nothing useful. The user-session helper polls foreground via
    // ScreenTimePoller and publishes the PID through IScreenTimeProvider,
    // so we read the target PID from there.
    private readonly IScreenTimeProvider _screenTime;
    private readonly IFpsTraceRunner _runner;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly object _transitionGate = new();
    private readonly FpsCalculator _calculator = new();
    private readonly PresentTimeline _timeline = new();
    private readonly HashSet<string> _demands = new(StringComparer.Ordinal);

    private CancellationTokenSource? _cts;
    private Task? _focusTask;
    private Task? _traceTask;
    private Task? _flushTask;
    // UTC ticks until which the flush loop runs; each live read extends it.
    private long _liveUntilTicks;
    private readonly SemaphoreSlim _liveWake = new(0, 1);
    private string? _sessionName;
    private int _targetPid;
    private string _targetName = "";
    private double _fps;
    private bool _hasValue;
    private DateTime _lastPresentUtc = DateTime.MinValue;
    private DateTime _nextStartAllowedUtc = DateTime.MinValue;
    private DateTime _lastErrorLoggedUtc = DateTime.MinValue;
    private DateTime _captureStartedUtc = DateTime.MinValue;
    private readonly double _cleanExitBaseSeconds;
    private readonly bool _isElevated;
    // Consecutive captures that ended on their own without delivering a
    // present or running a healthy stretch; doubles the restart backoff.
    private int _cleanExitStreak;
    // Consecutive Access Denied failures while elevated; drives capped exponential backoff.
    private int _accessDeniedStreak;
    private ITimer? _retryTimer;
    private bool _disposed;

    public WindowsFpsProvider(IScreenTimeProvider screenTime)
        : this(screenTime, new EtwFpsTraceRunner(), CleanExitBackoffSeconds, TimeProvider.System, IsProcessElevated())
    {
    }

    internal WindowsFpsProvider(
        IScreenTimeProvider screenTime,
        IFpsTraceRunner runner,
        double cleanExitBaseSeconds,
        TimeProvider time,
        bool isElevated = false)
    {
        _screenTime = screenTime;
        _runner = runner;
        _cleanExitBaseSeconds = cleanExitBaseSeconds;
        _time = time;
        _isElevated = isElevated;
    }

    private static bool IsProcessElevated()
    {
        if (ProcessElevation.GetCurrent().IsElevated)
            return true;

        try
        {
            return OperatingSystem.IsWindows() && WindowsDirectorySecurity.IsLocalSystem();
        }
        catch
        {
            return false;
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    internal static string NextSessionName() =>
        EtwFpsTraceRunner.SessionPrefix + Environment.ProcessId + "-" + Interlocked.Increment(ref s_sessionSeq);

    /// <summary>Adds or removes <paramref name="source"/> from the demand set and starts
    /// or stops capture to match. Call every tick with a fixed source id (idempotent
    /// against the current state) rather than once on an edge, so two independent
    /// callers (monitoring subscribers, a Tryx overlay) never fight over one flag.</summary>
    public void SetDemand(string source, bool wanted)
    {
        lock (_gate)
        {
            if (wanted) _demands.Add(source);
            else _demands.Remove(source);
        }

        // Serialize the transition and re-read the demand set inside it: when a clear
        // and an add race, the last caller through _transitionGate acts on the final
        // set (StartCapture/StopCapture are idempotent), so a capture a live source
        // still wants is never torn down by a stale decision. Lock order is always
        // _transitionGate then _gate; the mutate above never holds _transitionGate.
        lock (_transitionGate)
        {
            bool want;
            lock (_gate) { want = _demands.Count > 0; }
            if (want)
            {
                // Demand is re-asserted every tick, so a capture whose trace or
                // focus task ended on its own is noticed here and restarted
                // once its backoff passes.
                RecoverIfTasksEnded();
                StartCapture();
            }
            else
            {
                StopCapture();
            }
        }
    }

    private void StartCapture()
    {
        CancellationTokenSource cts;
        string sessionName;
        ITimer? oldRetryTimer;
        lock (_gate)
        {
            if (_disposed || _cts is not null || Now() < _nextStartAllowedUtc)
                return;

            oldRetryTimer = _retryTimer;
            _retryTimer = null;
            cts = new CancellationTokenSource();
            _cts = cts;
            sessionName = NextSessionName();
            _sessionName = sessionName;
            _captureStartedUtc = Now();
            ResetTargetLocked();
        }

        oldRetryTimer?.Dispose();
        var focusTask = Task.Run(() => FocusLoopAsync(cts.Token), cts.Token);
        var traceTask = Task.Run(() => TraceLoop(cts, sessionName));
        var flushTask = Task.Run(() => FlushLoopAsync(sessionName, cts.Token));
        lock (_gate)
        {
            if (ReferenceEquals(_cts, cts))
            {
                _focusTask = focusTask;
                _traceTask = traceTask;
                _flushTask = flushTask;
            }
        }
    }

    private void StopCapture(bool disposing = false)
    {
        CancellationTokenSource? cts;
        Task? focusTask;
        Task? traceTask;
        Task? flushTask;
        string? sessionName;
        ITimer? retryTimer;
        lock (_gate)
        {
            if (disposing)
                _disposed = true;

            retryTimer = _retryTimer;
            _retryTimer = null;
            cts = _cts;
            if (cts is null)
            {
                focusTask = null;
                traceTask = null;
                flushTask = null;
                sessionName = null;
            }
            else
            {
                _cts = null;
                focusTask = _focusTask;
                traceTask = _traceTask;
                flushTask = _flushTask;
                _focusTask = null;
                _traceTask = null;
                _flushTask = null;
                sessionName = _sessionName;
                _sessionName = null;
                ResetTargetLocked();
            }
        }

        retryTimer?.Dispose();
        if (cts is null)
            return;

        try { cts.Cancel(); } catch { }
        if (sessionName is not null)
            _runner.Stop(sessionName);

        _ = Task.WhenAll(IgnoreFaults(focusTask), IgnoreFaults(traceTask), IgnoreFaults(flushTask))
            .ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
    }

    // Tears a capture down when its trace or focus task finished without a
    // stop request. TraceLoop reports its own early exits; this catches any
    // path that ended a task without going through FailCapture.
    private void RecoverIfTasksEnded()
    {
        CancellationTokenSource? cts;
        bool ended;
        lock (_gate)
        {
            cts = _cts;
            ended = cts is not null
                && ((_traceTask?.IsCompleted ?? false) || (_focusTask?.IsCompleted ?? false));
        }

        if (ended)
            FailCapture(cts!, "capture task ended unexpectedly", cleanExit: true);
    }

    public HardwareComponent GetComponent()
    {
        lock (_gate)
        {
            if (_cts is null)
            {
                return new HardwareComponent
                {
                    Id = "fps",
                    Name = SensorName,
                    Sensors = new List<HardwareSensor>(),
                };
            }

            var parentName = string.IsNullOrWhiteSpace(_targetName)
                ? SensorName
                : $"{SensorName} ({_targetName})";
            var isFresh = _hasValue
                && (Now() - _lastPresentUtc).TotalMilliseconds <= StaleFrameMs;
            var fpsValue = isFresh ? (float)Math.Max(0, _fps) : 0f;
            var fpsFormatted = isFresh ? $"{fpsValue:F0}" : "-";
            var frameMs = isFresh && fpsValue > 0 ? 1000f / fpsValue : 0f;
            var frameMsFormatted = isFresh && fpsValue > 0 ? $"{frameMs:F1} ms" : "-";
            var parent = new SensorParent { Id = "fps", Name = parentName };

            return new HardwareComponent
            {
                Id = "fps",
                Name = parentName,
                Sensors = new List<HardwareSensor>
                {
                    new()
                    {
                        Id = "fps/current",
                        Name = SensorName,
                        Type = "Framerate",
                        Value = fpsValue,
                        Min = 0,
                        Max = fpsValue,
                        Average = fpsValue,
                        Usage = fpsValue,
                        TheoreticalMaximum = GaugeMaximumFps,
                        Units = "fps",
                        Formatted = fpsFormatted,
                        FormattedMin = "0",
                        FormattedMax = $"{GaugeMaximumFps:F0}",
                        FormattedAverage = fpsFormatted,
                        FormattedUsage = fpsFormatted,
                        Parent = parent,
                    },
                    new()
                    {
                        Id = "fps/frame-time",
                        Name = FrameTimeName,
                        Type = "FrameTime",
                        Value = frameMs,
                        Min = 0,
                        Max = frameMs,
                        Average = frameMs,
                        Usage = frameMs,
                        TheoreticalMaximum = GaugeMaximumFrameMs,
                        Units = "ms",
                        Formatted = frameMsFormatted,
                        FormattedMin = "0 ms",
                        FormattedMax = $"{GaugeMaximumFrameMs:F0} ms",
                        FormattedAverage = frameMsFormatted,
                        FormattedUsage = frameMsFormatted,
                        Parent = parent,
                    },
                },
            };
        }
    }

    public void Dispose() => StopCapture(disposing: true);

    private async Task FocusLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var target = GetForegroundTargetFromHelper();
                lock (_gate)
                {
                    if (_cts is null || token.IsCancellationRequested)
                        return;

                    if (_targetPid != target.Pid)
                    {
                        _targetPid = target.Pid;
                        _targetName = target.Name;
                        _calculator.Reset();
                        _timeline.Reset();
                        _fps = 0;
                        _hasValue = false;
                        _lastPresentUtc = DateTime.MinValue;
                    }
                }

                await Task.Delay(FocusScanDelayMs, token);
            }
        }
        catch (TaskCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogLimited($"[fps] foreground scan failed: {ex.Message}");
        }
    }

    private void TraceLoop(CancellationTokenSource cts, string sessionName)
    {
        var token = cts.Token;
        try
        {
            if (token.IsCancellationRequested)
                return;

            _runner.SweepStale(sessionName);

            _runner.Run(sessionName, (pid, ticks) => OnPresent(cts, pid, ticks), token);

            // Run only returns on its own when the logger was stopped from
            // outside (logman, another tool, the kernel). Capture is dead but
            // _cts is still set, so without this nothing would ever restart it.
            if (!token.IsCancellationRequested)
                FailCapture(cts, "ETW trace ended unexpectedly", cleanExit: true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            FailCapture(cts, ex.Message, cleanExit: false, accessDenied: ex is UnauthorizedAccessException);
        }
        finally
        {
            // The name is unique to this capture, so this can only ever stop
            // this task's own logger.
            _runner.Stop(sessionName);
            lock (_gate)
            {
                if (_sessionName == sessionName)
                    _sessionName = null;
            }
        }
    }

    private void OnPresent(CancellationTokenSource cts, int pid, long ticks)
    {
        var targetPid = Volatile.Read(ref _targetPid);
        if (targetPid <= 0 || pid != targetPid)
            return;

        lock (_gate)
        {
            if (!ReferenceEquals(_cts, cts) || pid != _targetPid)
                return;

            _cleanExitStreak = 0;
            _accessDeniedStreak = 0;
            _fps = _calculator.AddFrameTicks(ticks);
            _timeline.Add(ticks);
            _hasValue = _calculator.Count >= 2;
            _lastPresentUtc = Now();
        }
    }

    // Reads the same fields GetComponent()'s fps/current sensor reads, so
    // the stored history series and the live sensor always agree.
    public bool TryReadCurrentFps(out double fps)
    {
        lock (_gate)
        {
            var isFresh = _cts is not null && _hasValue
                && (Now() - _lastPresentUtc).TotalMilliseconds <= StaleFrameMs;
            if (isFresh)
            {
                fps = _fps;
                return true;
            }
        }
        fps = 0;
        return false;
    }

    public bool TryReadFramePacing(TimeSpan window, out FramePacing? pacing)
    {
        pacing = null;
        var stamps = System.Buffers.ArrayPool<long>.Shared.Rent(PresentTimeline.DefaultCapacity);
        try
        {
            double fps;
            int count;
            lock (_gate)
            {
                var isFresh = _cts is not null && _hasValue
                    && (Now() - _lastPresentUtc).TotalMilliseconds <= StaleFrameMs;
                if (!isFresh)
                    return false;
                fps = _fps;
                count = _timeline.CopyWindow(window.Ticks, stamps);
            }

            // Sorting for the stats runs outside the lock the ETW callback takes per present.
            var scratch = System.Buffers.ArrayPool<float>.Shared.Rent(Math.Max(1, count));
            try
            {
                var run = new ReadOnlySpan<long>(stamps, 0, count);
                var (avg, low1, median) = FramePacingMath.Stats(run, scratch);
                pacing = new FramePacing
                {
                    Fps = fps,
                    FrameMs = fps > 0 ? 1000.0 / fps : 0,
                    AvgFps = avg,
                    Low1Fps = low1,
                    MedianMs = median,
                };
                return true;
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(scratch);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<long>.Shared.Return(stamps);
        }
    }

    public bool TryReadFrameStats(TimeSpan window, out FrameStats? stats)
    {
        stats = null;
        var stamps = System.Buffers.ArrayPool<long>.Shared.Rent(PresentTimeline.DefaultCapacity);
        try
        {
            int count;
            lock (_gate)
            {
                var isFresh = _cts is not null && _hasValue
                    && (Now() - _lastPresentUtc).TotalMilliseconds <= StaleFrameMs;
                if (!isFresh)
                    return false;
                count = _timeline.CopyWindow(window.Ticks, stamps, withAnchor: true);
            }
            if (FramePacingMath.FrameTimes(new ReadOnlySpan<long>(stamps, 0, count)) is not { } t)
                return false;
            stats = new FrameStats { AvgMs = t.AvgMs, MaxMs = t.MaxMs };
            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<long>.Shared.Return(stamps);
        }
    }

    public bool TryReadFramesSince(long cursor, TimeSpan maxAge, out LiveFrames? frames)
    {
        frames = null;
        Volatile.Write(ref _liveUntilTicks, Now().Ticks + TimeSpan.FromSeconds(LiveHoldSeconds).Ticks);
        if (_liveWake.CurrentCount == 0)
        {
            try { _liveWake.Release(); }
            catch (SemaphoreFullException) { }
        }

        var stamps = System.Buffers.ArrayPool<long>.Shared.Rent(MaxLiveFrames + 1);
        try
        {
            int count;
            // Present stamps are local DateTime ticks (ETW TimeStamp).
            var nowLocal = _time.GetLocalNow().Ticks;
            lock (_gate)
            {
                var isFresh = _cts is not null && _hasValue
                    && (Now() - _lastPresentUtc).TotalMilliseconds <= StaleFrameMs;
                if (!isFresh)
                    return false;
                var ceiling = _timeline.Newest - TimeSpan.FromMilliseconds(LiveFlushMs * LiveReorderFlushes).Ticks;
                count = _timeline.CopySince(cursor, nowLocal - maxAge.Ticks, ceiling, stamps.AsSpan(0, MaxLiveFrames + 1));
            }

            var n = Math.Max(0, count - 1);
            var ago = new float[n];
            var ms = new float[n];
            for (var i = 0; i < n; i++)
            {
                ago[i] = (float)(Math.Max(0, nowLocal - stamps[i + 1]) / (double)TimeSpan.TicksPerMillisecond);
                ms[i] = (float)((stamps[i + 1] - stamps[i]) / (double)TimeSpan.TicksPerMillisecond);
            }
            frames = new LiveFrames
            {
                Cursor = count > 0 ? stamps[count - 1] : cursor,
                AgoMs = ago,
                FrameMs = ms,
            };
            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<long>.Shared.Return(stamps);
        }
    }

    // Idle on the semaphore until a live read; then flushes the logger until the reads stop for LiveHoldSeconds.
    private async Task FlushLoopAsync(string sessionName, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await _liveWake.WaitAsync(token).ConfigureAwait(false);
            if (Now().Ticks > Volatile.Read(ref _liveUntilTicks))
                continue;

            // The timer exists only while live, so an idle capture holds no periodic wakeups.
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(LiveFlushMs), _time);
            while (Now().Ticks <= Volatile.Read(ref _liveUntilTicks))
            {
                _runner.Flush(sessionName);
                await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
            }
        }
    }

    // Only the capture that is still current may fail it: a stale task's late
    // error must not tear down a newer capture. Access denied latches off
    // permanently only when not elevated; when elevated/LocalSystem it backs
    // off exponentially up to a cap and schedules a one-shot retry while demand
    // remains, so callers that only assert SetDemand once still recover.
    private void FailCapture(CancellationTokenSource cts, string reason, bool cleanExit, bool accessDenied = false)
    {
        string? sessionName;
        ITimer? oldRetryTimer = null;
        string? logLine = null;
        bool useAccessDeniedLogPolicy = false;
        bool shouldLogAccessDenied = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_cts, cts))
                return;

            _cts = null;
            _focusTask = null;
            _traceTask = null;
            _flushTask = null;
            sessionName = _sessionName;
            _sessionName = null;

            var now = Now();
            if ((now - _captureStartedUtc).TotalSeconds >= EtwRetryPolicy.HealthyRunSeconds)
            {
                _cleanExitStreak = 0;
                _accessDeniedStreak = 0;
            }

            bool permanent = false;
            double backoffSeconds = EtwRetryPolicy.FailureBackoffSeconds;
            if (accessDenied)
            {
                useAccessDeniedLogPolicy = true;
                var streakBefore = _accessDeniedStreak;
                var decision = EtwRetryPolicy.EvaluateAccessDenied(_isElevated, streakBefore);
                permanent = decision.Permanent;
                backoffSeconds = decision.BackoffSeconds;
                _accessDeniedStreak = decision.NextStreak;
                shouldLogAccessDenied = EtwRetryPolicy.ShouldLogAccessDenied(streakBefore, now - _lastErrorLoggedUtc);
                if (shouldLogAccessDenied)
                    _lastErrorLoggedUtc = now;

                logLine = permanent
                    ? $"[fps] ETW capture unavailable: {reason}"
                    : $"[fps] ETW capture unavailable: {reason} (elevated; retrying in {backoffSeconds:0}s)";
            }
            else if (cleanExit)
            {
                backoffSeconds = EtwRetryPolicy.ComputeExponentialBackoff(_cleanExitBaseSeconds, _cleanExitStreak);
                _cleanExitStreak = Math.Min(_cleanExitStreak + 1, EtwRetryPolicy.StreakCap);
                logLine = $"[fps] ETW capture unavailable: {reason}";
            }
            else
            {
                logLine = $"[fps] ETW capture unavailable: {reason}";
            }

            _nextStartAllowedUtc = permanent
                ? DateTime.MaxValue
                : now.AddSeconds(backoffSeconds);
            ResetTargetLocked();

            oldRetryTimer = _retryTimer;
            _retryTimer = null;
            if (!permanent && !_disposed && _demands.Count > 0)
            {
                _retryTimer = _time.CreateTimer(
                    OnRetryTimer,
                    null,
                    TimeSpan.FromSeconds(backoffSeconds),
                    Timeout.InfiniteTimeSpan);
            }
        }

        oldRetryTimer?.Dispose();
        try { cts.Cancel(); } catch { }
        if (sessionName is not null)
            _runner.Stop(sessionName);

        if (useAccessDeniedLogPolicy)
        {
            if (shouldLogAccessDenied && logLine is not null)
                Console.Error.WriteLine(logLine);
        }
        else if (logLine is not null)
        {
            LogLimited(logLine);
        }
    }

    private void OnRetryTimer(object? _)
    {
        lock (_transitionGate)
        {
            ITimer? oldTimer;
            bool shouldStart = false;
            lock (_gate)
            {
                oldTimer = _retryTimer;
                _retryTimer = null;
                if (!_disposed && _cts is null && _demands.Count > 0)
                {
                    var remaining = _nextStartAllowedUtc - Now();
                    if (remaining > TimeSpan.Zero)
                    {
                        _retryTimer = _time.CreateTimer(OnRetryTimer, null, remaining, Timeout.InfiniteTimeSpan);
                    }
                    else
                    {
                        shouldStart = true;
                    }
                }
            }

            oldTimer?.Dispose();
            if (shouldStart)
                StartCapture();
        }
    }

    // One shared limiter for every [fps] error line, so a persistently
    // failing environment logs at most once per interval.
    private void LogLimited(string line)
    {
        lock (_gate)
        {
            var now = Now();
            if ((now - _lastErrorLoggedUtc).TotalSeconds < LogIntervalSeconds)
                return;

            _lastErrorLoggedUtc = now;
        }

        Console.Error.WriteLine(line);
    }

    private void ResetTargetLocked()
    {
        _targetPid = 0;
        _targetName = "";
        _fps = 0;
        _hasValue = false;
        _lastPresentUtc = DateTime.MinValue;
        _calculator.Reset();
        _timeline.Reset();
    }

    private static async Task IgnoreFaults(Task? task)
    {
        if (task is null)
            return;

        try { await task.ConfigureAwait(false); }
        catch { }
    }

    private (int Pid, string Name) GetForegroundTargetFromHelper()
    {
        FocusSession? session;
        try { session = _screenTime.GetCurrentSession(); }
        catch { return (0, ""); }

        if (session is null) return (0, "");
        if (!int.TryParse(session.Id, out var pid) || pid <= 0) return (0, "");
        return (pid, session.Name ?? "");
    }
}
