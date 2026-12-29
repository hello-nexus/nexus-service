using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Platform;

/// <summary>
/// Coordinates SMBus-using conflict kills with OpenRGB daemon startup and rescan so OpenRGB never
/// starts or rescans while a conflict app is being hard-killed under the SMBus mutex.
/// Fast path when no conflict kill is active takes no lock and does not wait.
/// At boot <see cref="ArmStartup"/> also holds the sensor open back, only while an SMBus app is running and about to be ended.
/// </summary>
internal sealed class SmbusKillGate
{
    internal static SmbusKillGate Shared { get; } = new();

    internal static readonly TimeSpan DefaultWaitBound = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly ManualResetEventSlim _idle = new(initialState: true);
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private int _activeKills;
    private readonly object _startupLock = new();
    // Non-null until the boot check has run or the startup sweep is done.
    private Func<bool>? _startupTargetRunning;
    private IDisposable? _startupHold;
    private volatile bool _heldAtStartup;

    /// <summary>What a cap on waiting for the sensor open has to add: the hold's bound when the boot held it back, else nothing.</summary>
    internal TimeSpan StartupExtraWait
    {
        get
        {
            ResolveStartup();
            return _heldAtStartup ? DefaultWaitBound : TimeSpan.Zero;
        }
    }

    internal bool IsActive
    {
        get
        {
            ResolveStartup();
            return Volatile.Read(ref _activeKills) > 0;
        }
    }

    /// <summary>
    /// Arms the boot hold. <paramref name="targetRunning"/> runs once, on the first thread that reaches the gate and
    /// never on the caller's; the gate is held until <see cref="ReleaseStartup"/> only when it answers true.
    /// </summary>
    internal void ArmStartup(Func<bool> targetRunning) => Volatile.Write(ref _startupTargetRunning, targetRunning);

    /// <summary>The startup sweep has ended its SMBus apps, or has none. Idempotent.</summary>
    internal void ReleaseStartup()
    {
        lock (_startupLock)
        {
            Volatile.Write(ref _startupTargetRunning, null);
            _startupHold?.Dispose();
            _startupHold = null;
        }
    }

    private void ResolveStartup()
    {
        if (Volatile.Read(ref _startupTargetRunning) is null)
        {
            return;
        }
        lock (_startupLock)
        {
            if (_startupTargetRunning is not { } targetRunning)
            {
                return;
            }
            try
            {
                if (targetRunning())
                {
                    _startupHold = Enter();
                    _heldAtStartup = true;
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[smbus] startup conflict check failed: {ex.GetType().Name}: {ex.Message}");
            }
            // Cleared only now, so a second caller waits on the lock instead of passing before the gate is held.
            Volatile.Write(ref _startupTargetRunning, null);
        }
    }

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
        if (!IsActive)
        {
            return;
        }
        _idle.Wait(timeout ?? DefaultWaitBound);
    }

    internal Task WaitIfActiveAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (!IsActive)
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
