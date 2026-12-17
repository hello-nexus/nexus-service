using System;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Update;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// macOS and Linux <see cref="ISessionEnvironmentMonitor"/>. Service stop and update come from the host lifetime and
/// <see cref="UpdateService"/>; Linux sleep comes from logind's PrepareForSleep (<see cref="Nexus.Service.Platform.Linux.LinuxResumeListener.Suspending"/>);
/// macOS lock is read from the window server session and macOS sleep is growth of the time the Mac has spent asleep (continuous minus absolute mach time), which a wall-clock change cannot fake.
/// </summary>
public sealed class PosixSessionEnvironmentMonitor : ISessionEnvironmentMonitor, IDisposable
{
    private static readonly TimeSpan PollPeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SleepGrowthThreshold = TimeSpan.FromSeconds(1);

    private readonly SessionEnvironmentMonitorCore _core = new();
    private readonly UpdateService? _updateService;
    private readonly CancellationTokenRegistration _stoppingReg;
    private readonly Func<bool?>? _isLocked;
    private Func<bool>? _isSessionActive;
    private readonly Timer? _timer;
    private readonly Func<long> _sleepNanoseconds;
    private long _lastSleepNanoseconds;
    private int _disposed;

    public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered
    {
        add => _core.EnvironmentTriggered += value;
        remove => _core.EnvironmentTriggered -= value;
    }

    /// <param name="isLocked">Screen lock reader; null on a platform with no lock source.</param>
    /// <param name="pollWake">True where slept time stands in for a sleep notification (macOS).</param>
    /// <param name="sleepNanoseconds">Total time spent asleep since boot; defaults to the mach clock difference.</param>
    public PosixSessionEnvironmentMonitor(
        IHostApplicationLifetime lifetime,
        UpdateService? updateService = null,
        Func<bool?>? isLocked = null,
        bool pollWake = false,
        Func<long>? sleepNanoseconds = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _updateService = updateService;
        _isLocked = isLocked;
        _sleepNanoseconds = sleepNanoseconds ?? Nexus.Service.Common.BootClock.MacSleepNanoseconds;
        _lastSleepNanoseconds = pollWake ? _sleepNanoseconds() : 0;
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

    internal void SetSessionActiveProbe(Func<bool> isSessionActive) =>
        Volatile.Write(ref _isSessionActive, isSessionActive);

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
        var sleptSincePoll = TimeSpan.Zero;
        if (pollWake)
        {
            var sleepNow = _sleepNanoseconds();
            sleptSincePoll = TimeSpan.FromTicks((sleepNow - _lastSleepNanoseconds) / 100);
            _lastSleepNanoseconds = sleepNow;
        }

        if (Volatile.Read(ref _isSessionActive) is not { } isActive || !isActive())
            return;
        if (pollWake && sleptSincePoll > SleepGrowthThreshold)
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
