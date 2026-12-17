using System;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Update;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Platform-independent translation core for OS session, power, service-stop, and update
/// lifecycle signals into <see cref="ISessionEnvironmentMonitor.EnvironmentTriggered"/>
/// (Spec Section 7.3, PLAN Section 4.8).
/// </summary>
public sealed class SessionEnvironmentMonitorCore : ISessionEnvironmentMonitor
{
    public const uint WtsConsoleConnect = 0x1;
    public const uint WtsConsoleDisconnect = 0x2;
    public const uint WtsRemoteDisconnect = 0x4;
    public const uint WtsSessionLogoff = 0x6;
    public const uint WtsSessionLock = 0x7;

    private Func<int?>? _getActiveOwnerSessionId;

    public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered;

    /// <summary>
    /// Optional filter returning the WTS session id of the currently active Assist session owner.
    /// When set, lock/logoff/disconnect events from unrelated sessions are ignored, while a
    /// console connect by a different session is treated as a user switch.
    /// </summary>
    public void SetActiveOwnerSessionSource(Func<int?>? getActiveOwnerSessionId)
    {
        _getActiveOwnerSessionId = getActiveOwnerSessionId;
    }

    public void OnWtsSessionEvent(uint eventType, int sessionId)
    {
        var ownerSession = _getActiveOwnerSessionId?.Invoke();
        switch (eventType)
        {
            case WtsSessionLock:
                if (MatchesOwnerOrUnfiltered(ownerSession, sessionId))
                {
                    EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.Lock, $"wts_lock_session_{sessionId}");
                }
                break;

            case WtsSessionLogoff:
                if (MatchesOwnerOrUnfiltered(ownerSession, sessionId))
                {
                    EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.Logoff, $"wts_logoff_session_{sessionId}");
                }
                break;

            case WtsConsoleDisconnect:
            case WtsRemoteDisconnect:
                if (MatchesOwnerOrUnfiltered(ownerSession, sessionId))
                {
                    EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.UserSwitch, $"wts_disconnect_session_{sessionId}");
                }
                break;

            case WtsConsoleConnect:
                // Fast user switch: another session took over the console while the owner session was active.
                if (ownerSession.HasValue && ownerSession.Value >= 0 && sessionId >= 0 && sessionId != ownerSession.Value)
                {
                    EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.UserSwitch, $"wts_console_switch_to_{sessionId}");
                }
                break;
        }
    }

    public void OnPowerSuspend()
    {
        EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.Sleep, "power_suspend");
    }

    public void OnScreenLocked()
    {
        EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.Lock, "screen_locked");
    }

    public void OnServiceStopping()
    {
        EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.ServiceStopping, "service_stop");
    }

    public void OnUpdateInstalling()
    {
        EnvironmentTriggered?.Invoke(SessionEnvironmentEvent.ServiceUpdating, "service_update");
    }

    private static bool MatchesOwnerOrUnfiltered(int? ownerSession, int eventSessionId)
    {
        if (!ownerSession.HasValue || ownerSession.Value < 0)
            return true;
        return eventSessionId < 0 || eventSessionId == ownerSession.Value;
    }
}

#if WINDOWS
/// <summary>
/// Windows <see cref="ISessionEnvironmentMonitor"/> wired directly to the service's
/// existing SCM session-change watcher (<see cref="Nexus.Service.Lifecycle.WindowsServiceHost"/>),
/// existing power listener (<see cref="Nexus.Service.Lighting.Rgb.PowerEventListener"/>),
/// <see cref="IHostApplicationLifetime.ApplicationStopping"/>, and <see cref="UpdateService"/>.
/// Does not register duplicate OS listeners.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsSessionEnvironmentMonitor : ISessionEnvironmentMonitor, IDisposable
{
    private readonly SessionEnvironmentMonitorCore _core = new();
    private readonly UpdateService? _updateService;
    private readonly CancellationTokenRegistration _stoppingReg;
    private int _disposed;

    public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered
    {
        add => _core.EnvironmentTriggered += value;
        remove => _core.EnvironmentTriggered -= value;
    }

    public WindowsSessionEnvironmentMonitor(
        IHostApplicationLifetime lifetime,
        UpdateService? updateService = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _updateService = updateService;

        Nexus.Service.Lifecycle.WindowsServiceHost.SessionEventReceived += OnWtsEvent;
        Nexus.Service.Lighting.Rgb.PowerEventListener.SystemSuspending += OnPowerSuspend;
        if (_updateService is not null)
        {
            _updateService.UpdateInstalling += OnUpdateInstalling;
        }
        _stoppingReg = lifetime.ApplicationStopping.Register(OnServiceStopping);
    }

    public void AttachCoordinator(AssistSessionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _core.SetActiveOwnerSessionSource(() =>
            coordinator.TryGetActiveSessionOwner(out _, out var sessionId) ? sessionId : null);
    }

    private void OnWtsEvent(uint eventType, int sessionId)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _core.OnWtsSessionEvent(eventType, sessionId);
    }

    private void OnPowerSuspend()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _core.OnPowerSuspend();
    }

    private void OnServiceStopping()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _core.OnServiceStopping();
    }

    private void OnUpdateInstalling()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _core.OnUpdateInstalling();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Nexus.Service.Lifecycle.WindowsServiceHost.SessionEventReceived -= OnWtsEvent;
        Nexus.Service.Lighting.Rgb.PowerEventListener.SystemSuspending -= OnPowerSuspend;
        if (_updateService is not null)
        {
            _updateService.UpdateInstalling -= OnUpdateInstalling;
        }
        try { _stoppingReg.Dispose(); } catch { }
    }
}
#endif
