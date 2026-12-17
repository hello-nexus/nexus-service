using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Update;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// macOS and Linux <see cref="ISessionEnvironmentMonitor"/>. Service stop and update come from the host lifetime and
/// <see cref="UpdateService"/>; Linux sleep comes from logind's PrepareForSleep (<see cref="Nexus.Service.Platform.Linux.LinuxResumeListener.Suspending"/>);
/// macOS lock is read from the window server session and macOS sleep is the gap between the wall clock and the monotonic clock seen on wake.
/// </summary>
public sealed class PosixSessionEnvironmentMonitor : ISessionEnvironmentMonitor, IDisposable
{
    private static readonly TimeSpan PollPeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SleepGapThreshold = TimeSpan.FromSeconds(10);

    private readonly SessionEnvironmentMonitorCore _core = new();
    private readonly UpdateService? _updateService;
    private readonly CancellationTokenRegistration _stoppingReg;
    private readonly Func<bool?>? _isLocked;
    private Func<bool>? _isSessionActive;
    private readonly Timer? _timer;
    private DateTime _lastWallUtc = DateTime.UtcNow;
    private long _lastMonotonicTicks = Stopwatch.GetTimestamp();
    private int _disposed;

    public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered
    {
        add => _core.EnvironmentTriggered += value;
        remove => _core.EnvironmentTriggered -= value;
    }

    /// <param name="isLocked">Screen lock reader; null on a platform with no lock source.</param>
    /// <param name="pollWake">True where the wake gap stands in for a sleep notification (macOS).</param>
    public PosixSessionEnvironmentMonitor(
        IHostApplicationLifetime lifetime,
        UpdateService? updateService = null,
        Func<bool?>? isLocked = null,
        bool pollWake = false)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _updateService = updateService;
        _isLocked = isLocked;
        _updateService?.UpdateInstalling += OnUpdateInstalling;
        _stoppingReg = lifetime.ApplicationStopping.Register(OnServiceStopping);
        if (isLocked is not null || pollWake)
            _timer = new Timer(_ => Poll(pollWake), null, PollPeriod, PollPeriod);
    }

    public void AttachCoordinator(AssistSessionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        Volatile.Write(ref _isSessionActive, () => coordinator.State is not (AssistProtocolState.Off or AssistProtocolState.Ended));
    }

    /// <summary>Wired to the OS suspend notification where one exists.</summary>
    public void OnSuspending()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _core.OnPowerSuspend();
    }

    internal void Poll(bool pollWake)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var wallNow = DateTime.UtcNow;
        var monotonicNow = Stopwatch.GetTimestamp();
        var wallDelta = wallNow - _lastWallUtc;
        var monotonicDelta = Stopwatch.GetElapsedTime(_lastMonotonicTicks, monotonicNow);
        _lastWallUtc = wallNow;
        _lastMonotonicTicks = monotonicNow;

        if (Volatile.Read(ref _isSessionActive) is not { } isActive || !isActive())
            return;
        if (pollWake && wallDelta - monotonicDelta > SleepGapThreshold)
        {
            _core.OnPowerSuspend();
            return;
        }
        if (_isLocked?.Invoke() == true)
            _core.OnScreenLocked();
    }

    private void OnServiceStopping()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _core.OnServiceStopping();
    }

    private void OnUpdateInstalling()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _core.OnUpdateInstalling();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _updateService?.UpdateInstalling -= OnUpdateInstalling;
        try { _timer?.Dispose(); } catch { }
        try { _stoppingReg.Dispose(); } catch { }
    }
}
