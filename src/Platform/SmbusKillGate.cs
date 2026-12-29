using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Platform;

/// <summary>
/// Coordinates SMBus-using conflict kills with OpenRGB daemon startup and rescan so OpenRGB never
/// starts or rescans while a conflict app is being hard-killed under the SMBus mutex.
/// Fast path when no conflict kill is active takes no lock and does not wait.
/// At boot <see cref="ArmStartup"/> holds the gate while it checks for an SMBus app, and keeps it only if one is running.
/// </summary>
internal sealed class SmbusKillGate
{
    internal static SmbusKillGate Shared { get; } = new();

    internal static readonly TimeSpan DefaultWaitBound = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly ManualResetEventSlim _idle = new(initialState: true);
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private int _activeKills;
    private static readonly TimeSpan LockReleaseBound = TimeSpan.FromMilliseconds(250);
    private readonly ManualResetEventSlim _stopping = new(initialState: false);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _unlocked = new(initialState: true);
    private int _mutexHolds;
    private readonly object _startupLock = new();
    private IDisposable? _startupHold;
    private volatile bool _startupCheckPending;
    private volatile bool _heldAtStartup;
    private volatile bool _endedAtStartup;

    /// <summary>How long a reclaim before the sensor open or the daemon spawn waits for the mutex. Longer once the startup sweep has ended an SMBus app, whose services can still be letting go of the bus.</summary>
    internal TimeSpan ReclaimWait => _endedAtStartup ? SmbusMutexReclaimer.StartupKillWait : SmbusMutexReclaimer.WaitTimeout;

    internal void NoteStartupKill() => _endedAtStartup = true;

    internal bool IsActive => Volatile.Read(ref _activeKills) > 0;

    /// <summary>Test hook: raised by a caller that has found the gate held and is about to block in <see cref="WaitIfActive"/>.</summary>
    internal Action? Blocking { get; set; }

    /// <summary>The boot check started by <see cref="ArmStartup"/>; completed when none was armed.</summary>
    internal Task StartupCheck { get; private set; } = Task.CompletedTask;

    /// <summary>What a cap on waiting for the sensor open has to add: the hold's bound when the boot held it back or may still, else nothing.</summary>
    internal TimeSpan StartupExtraWait => _heldAtStartup || _startupCheckPending ? DefaultWaitBound : TimeSpan.Zero;

    /// <summary>
    /// Holds the gate and runs <paramref name="targetRunning"/> on a thread of its own at once, so it is normally done
    /// before the sensor open and the daemon spawn get here. False opens the gate again; true keeps it held until
    /// <see cref="ReleaseStartup"/>.
    /// </summary>
    internal void ArmStartup(Func<bool> targetRunning)
    {
        lock (_startupLock)
        {
            _startupHold = Enter();
            _startupCheckPending = true;
        }
        // Not a pool thread: a starved pool at boot would delay every waiter.
        StartupCheck = Task.Factory.StartNew(
            () => RunStartupCheck(targetRunning),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>The startup sweep has ended its SMBus apps, or has none. Idempotent.</summary>
    internal void ReleaseStartup()
    {
        lock (_startupLock)
        {
            _startupHold?.Dispose();
            _startupHold = null;
        }
    }

    private void RunStartupCheck(Func<bool> targetRunning)
    {
        var started = Environment.TickCount64;
        var found = false;
        try
        {
            found = targetRunning();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[smbus] startup conflict check failed: {ex.GetType().Name}: {ex.Message}");
        }
        lock (_startupLock)
        {
            if (found && _startupHold is not null)
            {
                _heldAtStartup = true;
            }
            else
            {
                _startupHold?.Dispose();
                _startupHold = null;
            }
            _startupCheckPending = false;
        }
        ServiceLog.Info($"[smbus] startup conflict check: {(found ? "an SMBus app is running" : "none running")} ({Environment.TickCount64 - started} ms)");
    }

    /// <summary>Signalled once the service is stopping: no kill keeps or takes the SMBus mutex after that.</summary>
    internal WaitHandle Stopping => _stopping.WaitHandle;

    internal bool IsStopping => _stopping.IsSet;

    /// <summary>Records a kill that holds the mutex; false when the service is stopping and it must let go at once.</summary>
    internal bool TryHoldMutex()
    {
        lock (_lock)
        {
            if (_stopping.IsSet)
            {
                return false;
            }
            _mutexHolds++;
            _unlocked.Reset();
            return true;
        }
    }

    internal void MutexReleased()
    {
        lock (_lock)
        {
            if (--_mutexHolds == 0)
            {
                _unlocked.Set();
            }
        }
    }

    /// <summary>
    /// First step of a stop, without blocking: every kill lets go of the mutex and every caller held at the gate is
    /// released and told not to start. The kills themselves carry on, so the stop never waits for an app to exit.
    /// </summary>
    internal void BeginShutdown()
    {
        lock (_lock)
        {
            _stopping.Set();
        }
        _stopped.TrySetResult();
    }

    /// <summary>After <see cref="BeginShutdown"/>: returns once no kill holds the mutex, which is at once since their holding threads only wait.</summary>
    internal void WaitForMutexRelease()
    {
        if (!_unlocked.Wait(LockReleaseBound))
        {
            ServiceLog.Warn("[smbus] a conflict kill did not release the SMBus mutex before shutdown");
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

    /// <summary>False when the caller was held and the service began stopping, so it must not start on the bus now.</summary>
    internal bool WaitIfActive(TimeSpan? timeout = null)
    {
        if (!IsActive)
        {
            return true;
        }
        Blocking?.Invoke();
        WaitHandle.WaitAny(new[] { _idle.WaitHandle, _stopping.WaitHandle }, timeout ?? DefaultWaitBound);
        return !IsStopping;
    }

    /// <inheritdoc cref="WaitIfActive"/>
    internal Task<bool> WaitIfActiveAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (!IsActive)
        {
            return Task.FromResult(true);
        }
        Task waitTask;
        lock (_lock)
        {
            if (_activeKills == 0)
            {
                return Task.FromResult(true);
            }
            waitTask = Task.WhenAny(_idleTcs.Task, _stopped.Task);
        }
        return WaitBoundedAsync(waitTask, timeout ?? DefaultWaitBound, ct);
    }

    private async Task<bool> WaitBoundedAsync(Task waitTask, TimeSpan bound, CancellationToken ct)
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
        return !IsStopping;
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
