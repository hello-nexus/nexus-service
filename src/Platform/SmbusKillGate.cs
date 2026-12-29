using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Platform;

/// <summary>
/// Coordinates SMBus-using conflict kills with OpenRGB daemon startup and rescan so OpenRGB never
/// starts or rescans while a conflict app is being hard-killed under the SMBus mutex.
/// Fast path when no conflict kill is active is a single volatile read with no wait or allocation.
/// </summary>
internal sealed class SmbusKillGate
{
    internal static SmbusKillGate Shared { get; } = new();

    internal static readonly TimeSpan DefaultWaitBound = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly ManualResetEventSlim _idle = new(initialState: true);
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private int _activeKills;

    internal bool IsActive => Volatile.Read(ref _activeKills) > 0;

    internal IDisposable Enter()
    {
        lock (_lock)
        {
            if (_activeKills == 0)
            {
                _idle.Reset();
                _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            Volatile.Write(ref _activeKills, _activeKills + 1);
        }
        return new Scope(this);
    }

    internal void WaitIfActive(TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _activeKills) == 0)
        {
            return;
        }
        _idle.Wait(timeout ?? DefaultWaitBound);
    }

    internal Task WaitIfActiveAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _activeKills) == 0)
        {
            return Task.CompletedTask;
        }
        Task waitTask;
        lock (_lock)
        {
            if (_activeKills == 0)
            {
                return Task.CompletedTask;
            }
            waitTask = _idleTcs.Task;
        }
        return WaitBoundedAsync(waitTask, timeout ?? DefaultWaitBound, ct);
    }

    private static async Task WaitBoundedAsync(Task waitTask, TimeSpan bound, CancellationToken ct)
    {
        try
        {
            await waitTask.WaitAsync(bound, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }

    private void Exit()
    {
        lock (_lock)
        {
            var next = _activeKills - 1;
            if (next <= 0)
            {
                Volatile.Write(ref _activeKills, 0);
                _idle.Set();
                _idleTcs.TrySetResult();
            }
            else
            {
                Volatile.Write(ref _activeKills, next);
            }
        }
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    private sealed class Scope : IDisposable
    {
        private SmbusKillGate? _gate;

        internal Scope(SmbusKillGate gate) => _gate = gate;

        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref _gate, null);
            gate?.Exit();
        }
    }
}
