using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// A snapshot rebuilt on one dedicated thread, so a build that blocks on a domain controller stalls only that
/// thread. Readers never run or wait on a build beyond the cold-start wait: they get the latest snapshot, and a
/// stale one is served while a rebuild is requested.
/// </summary>
public sealed class BackgroundSnapshot<T> where T : class
{
    private readonly Func<T> _build;
    private readonly long _staleAfterMs;
    private readonly Func<long> _nowMs;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private TaskCompletionSource? _pending;
    private volatile T? _snapshot;
    private long _lastAttemptMs;

    /// <param name="nowMs">Monotonic milliseconds; wall-clock steps must not move it.</param>
    public BackgroundSnapshot(Func<T> build, TimeSpan staleAfter, Func<long>? nowMs = null)
    {
        _build = build;
        _staleAfterMs = (long)staleAfter.TotalMilliseconds;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        new Thread(Loop) { IsBackground = true, Name = "account-snapshot" }.Start();
        RequestRefresh();
    }

    /// <summary>The latest snapshot, or null when none exists after waiting up to <paramref name="coldWait"/>.</summary>
    public T? Get(TimeSpan coldWait)
    {
        var current = _snapshot;
        if (current is null)
        {
            RequestRefresh().Wait(coldWait);
            return _snapshot;
        }
        if (_nowMs() - Interlocked.Read(ref _lastAttemptMs) >= _staleAfterMs)
        {
            RequestRefresh();
        }
        return current;
    }

    /// <summary>Completes once a build that started after this call has finished, whether it succeeded or not.</summary>
    public Task RequestRefresh()
    {
        lock (_gate)
        {
            if (_pending is null)
            {
                _pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _wake.Release();
            }
            return _pending.Task;
        }
    }

    private void Loop()
    {
        while (true)
        {
            _wake.Wait();
            TaskCompletionSource? waiters;
            lock (_gate)
            {
                waiters = _pending;
                _pending = null;
            }
            try { _snapshot = _build(); }
            catch { /* the previous snapshot stays; the attempt time below paces the next try */ }
            Interlocked.Exchange(ref _lastAttemptMs, _nowMs());
            waiters?.SetResult();
        }
    }
}
