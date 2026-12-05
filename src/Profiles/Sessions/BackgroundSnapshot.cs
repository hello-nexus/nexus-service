using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// A snapshot rebuilt on one dedicated thread, so a build that blocks on a domain controller stalls only that
/// thread. Readers never run a build: they get the latest snapshot, wait a bounded time only for a cold start
/// or for a rebuild their own call started, and a stale snapshot is served while the rebuild runs.
/// </summary>
public sealed class BackgroundSnapshot<T> : IDisposable where T : class
{
    private const long RetryAfterFailedFirstBuildMs = 5000;

    private readonly Func<Action<T>, T> _build;
    private readonly long _staleAfterMs;
    private readonly Func<long> _nowMs;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _pending;
    private TaskCompletionSource? _current;
    private TaskCompletionSource? _idleWaiters;
    private volatile T? _snapshot;
    private volatile bool _disposed;
    private bool _attempted;
    private long _lastAttemptMs;

    /// <param name="build">Builds the snapshot on the background thread; it may call the action to publish an interim snapshot early.</param>
    /// <param name="nowMs">Monotonic milliseconds; wall-clock steps must not move it.</param>
    public BackgroundSnapshot(Func<Action<T>, T> build, TimeSpan staleAfter, Func<long>? nowMs = null)
    {
        _build = build;
        _staleAfterMs = (long)staleAfter.TotalMilliseconds;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        new Thread(Loop) { IsBackground = true, Name = "account-snapshot" }.Start();
        RequestRefresh();
    }

    /// <summary>The latest snapshot without any waiting.</summary>
    public T? Current => _snapshot;

    /// <summary>
    /// The latest snapshot. With none yet, waits up to <paramref name="coldWait"/> for the first publish or for
    /// the running build to end. A stale snapshot starts a rebuild and waits up to <paramref name="staleWait"/>
    /// for it, only when this call started it.
    /// </summary>
    public T? Get(TimeSpan coldWait, TimeSpan staleWait = default)
    {
        var current = _snapshot;
        if (current is null)
        {
            Task? inFlight;
            lock (_gate)
            {
                inFlight = _current?.Task ?? _pending?.Task;
                if (inFlight is null)
                {
                    if (_attempted && _nowMs() - _lastAttemptMs < RetryAfterFailedFirstBuildMs)
                    {
                        return null;
                    }
                    inFlight = RequestLocked();
                }
            }
            Task.WaitAny(new[] { _first.Task, inFlight }, coldWait);
            return _snapshot;
        }

        if (_nowMs() - Volatile.Read(ref _lastAttemptMs) < _staleAfterMs)
        {
            return current;
        }
        Task? started = null;
        lock (_gate)
        {
            if (_current is null && _pending is null)
            {
                started = RequestLocked();
            }
        }
        if (started is not null && staleWait > TimeSpan.Zero)
        {
            started.Wait(staleWait);
            return _snapshot;
        }
        return current;
    }

    /// <summary>Completes once a build that started after this call has finished, whether it succeeded or not.</summary>
    public Task RequestRefresh()
    {
        lock (_gate)
        {
            return RequestLocked();
        }
    }

    /// <summary>Completes when no build is running or queued.</summary>
    public Task WhenIdle()
    {
        lock (_gate)
        {
            if (_current is null && _pending is null)
            {
                return Task.CompletedTask;
            }
            return (_idleWaiters ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _wake.Release();
    }

    private Task RequestLocked()
    {
        if (_pending is null)
        {
            _pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _wake.Release();
        }
        return _pending.Task;
    }

    private void Publish(T value)
    {
        _snapshot = value;
        _first.TrySetResult();
    }

    private void Loop()
    {
        while (true)
        {
            _wake.Wait();
            if (_disposed)
            {
                return;
            }
            TaskCompletionSource? run;
            lock (_gate)
            {
                run = _pending;
                _pending = null;
                _current = run;
            }
            try
            {
                Publish(_build(Publish));
            }
            catch { /* the previous snapshot stays; the attempt time paces the next first-build retry */ }
            finally
            {
                TaskCompletionSource? idle = null;
                lock (_gate)
                {
                    _attempted = true;
                    try { Interlocked.Exchange(ref _lastAttemptMs, _nowMs()); }
                    catch { /* a failing clock must not strand the waiters */ }
                    _current = null;
                    if (_pending is null)
                    {
                        idle = _idleWaiters;
                        _idleWaiters = null;
                    }
                }
                run?.SetResult();
                idle?.SetResult();
            }
        }
    }
}
