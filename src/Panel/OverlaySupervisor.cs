using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Panel;

/// <summary>
/// The one place that decides whether the overlay host should be running and
/// starts it when it is not: a 5 s tick plus a wake on every settings change.
/// A host that will not stay up, or whose spawn fails after Start() returned
/// true, backs off to five minutes; a host seen running for <see cref="StableAfter"/>
/// and anything that newly wants one (a pinned widget, a panel appearing) clears that.
/// </summary>
public sealed class OverlaySupervisor : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(60);

    private readonly IOverlayHost _host;
    private readonly IConfigStore _store;
    private readonly Func<bool> _y70Present;
    private readonly Func<bool> _streamsWanted;
    private readonly Func<bool>? _identifyActive;
    private readonly Func<NexusSettings, bool>? _migrationCanAdvance;
    private readonly PerfOverlay.PerfOverlayEditing? _perfEditing;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private TimeSpan _backoff = MinBackoff;
    private TimeSpan _nextAttempt = TimeSpan.MinValue;
    private bool _wasDesired;
    private bool _lastStartDeclined;
    // Guards _backoff and _nextAttempt: resets arrive on the session-change thread, the loop writes them.
    private readonly object _backoffLock = new();
    private int _resetEpoch;
    private long? _pendingSinceMs;
    private TimeSpan? _runningSince;

    /// <summary>Monotonic, so a wall-clock jump neither shortens nor stretches the migration bound.</summary>
    internal Func<long> MonoMs { get; set; } = () => Environment.TickCount64;

    public OverlaySupervisor(IOverlayHost host, IConfigStore store, Func<bool> y70Present, Func<bool> streamsWanted, Func<bool>? identifyActive = null, Func<NexusSettings, bool>? migrationCanAdvance = null, IActiveSessionUserSource? consoleUserChanged = null, PerfOverlay.PerfOverlayEditing? perfEditing = null)
    {
        _migrationCanAdvance = migrationCanAdvance;
        _perfEditing = perfEditing;
        _host = host;
        _store = store;
        _y70Present = y70Present;
        _streamsWanted = streamsWanted;
        _identifyActive = identifyActive;
        // A host killed for the console moving to another user: decide now, not at the next tick.
        if (host is PanelOverlayHostLauncher launcher) launcher.HostReaped += OnHostReaped;
        consoleUserChanged?.Changed += OnConsoleUserChanged;
    }

    // A new user's overlay must not wait out a backoff earned by the previous user's rapid logons.
    // Only a lock and a wake, so it stays cheap on the shared session-change thread; the supervisor
    // subscribes in its constructor, which the host runs before the follower subscribes in StartAsync.
    internal void OnConsoleUserChanged(SessionUser? user)
    {
        ResetBackoff("console user changed");
        Wake();
    }

    private void OnHostReaped()
    {
        ResetBackoff("host reaped");
        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public static bool LegacyPending(NexusSettings s)
        => s.Overlay.Enabled == true && s.Overlay.HasWidgets && !s.Overlay.MigratedToPanels;

    // Pending legacy widgets need a host: the Windows migration waits for the monitor map it publishes.
    public static bool Desired(NexusSettings s, bool y70Present, bool streamsWanted, bool migrationWantsHost = true, bool perfOverlayWanted = false)
        => perfOverlayWanted
           || (LegacyPending(s) && migrationWantsHost)
           || (s.Panel.AutoLaunch && y70Present)
           || streamsWanted
           || s.PanelDevices.Values.Any(r => !string.IsNullOrEmpty(r.DisplayId) && PanelHosting.IsOn(r));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off the host's startup thread, so nothing here delays the bind.
        await Task.Yield();

        _store.OnChanged += Wake;
        _perfEditing?.Changed += Wake;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { Reconcile(Nexus.Service.Common.HostClock.MonotonicNow(Nexus.Service.Common.HostClock.Instance)); }
                catch (Exception ex) { ServiceLog.Error($"[overlay-supervisor] {ex.GetType().Name}: {ex.Message}"); }
                try { await _wake.WaitAsync(Tick, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            _store.OnChanged -= Wake;
            _perfEditing?.Changed -= Wake;
        }
    }

    internal void Reconcile(TimeSpan now)
    {
        var settings = _store.Load();
        var desired = Desired(settings, _y70Present(), _streamsWanted(), MigrationWantsHost(settings), PerfOverlayWanted(settings));
        if (desired && !_wasDesired) ResetBackoff("newly desired");
        _wasDesired = desired;

#if LINUX
        // The Linux host reports only the Y70. Other assignments can keep desired true while it is hidden.
        if (!settings.Panel.AutoLaunch && _host.IsRunning)
        {
            _host.Stop();
            ResetBackoff("Y70 hidden");
            return;
        }
#endif

        if (!desired)
        {
            _lastStartDeclined = false;
            // The macOS helper renders only widgets and has no teardown path of
            // its own. Windows self-exits when idle, and the Linux kiosks are
            // reconciled by their own host.
            if (OperatingSystem.IsMacOS() && _host.IsRunning && _identifyActive?.Invoke() != true) _host.Stop();
            return;
        }
        // Start() returns true once a spawn is in flight, so a spawn that fails later looks the same
        // as one that worked. Only a host process observed running for a while proves the last start good.
        if (_host.IsRunning)
        {
            if (_host.IsSpawning)
            {
                _runningSince = null;
                return;
            }
            _runningSince ??= now;
            if (now - _runningSince.Value >= StableAfter) ResetBackoff("host stable");
            return;
        }
        _runningSince = null;
        TimeSpan waited;
        int epoch;
        lock (_backoffLock)
        {
            if (now < _nextAttempt) return;
            waited = _backoff;
            epoch = _resetEpoch;
            _nextAttempt = now + _backoff;
        }
        // A host that declined (no console user yet) is retried at the base
        // interval; the backoff is for one that started and did not stay.
        var started = _host.Start();
        lock (_backoffLock)
        {
            // A reset while Start ran wins over the doubling computed from the old value.
            if (epoch == _resetEpoch)
            {
                _backoff = started ? TimeSpan.FromTicks(Math.Min(waited.Ticks * 2, MaxBackoff.Ticks)) : MinBackoff;
            }
        }
        // A declined start repeats at the base interval; log only the first of a run.
        if (started || !_lastStartDeclined) ServiceLog.Info($"[overlay-supervisor] start attempt started={started} session={ConsoleSessionLabel()} backoff={waited.TotalSeconds:0}s next in {(started ? waited : MinBackoff).TotalSeconds:0}s");
        _lastStartDeclined = !started;
    }

    // The performance overlay is drawn only by the Windows host; it needs the process while active or editing.
    private bool PerfOverlayWanted(NexusSettings settings)
        => OperatingSystem.IsWindows() && (PerfOverlay.PerfOverlayRules.IsActive(settings.PerfOverlay) || _perfEditing?.Active == true);

    // The term lapses after the migration's own grace, so an unresolvable target stops restarting the host.
    private bool MigrationWantsHost(NexusSettings settings)
    {
        if (!LegacyPending(settings))
        {
            _pendingSinceMs = null;
            return false;
        }
        var mono = MonoMs();
        _pendingSinceMs ??= mono;
        if (mono - _pendingSinceMs.Value >= DesktopWidgetsMigration.MissingMonitorGraceMs) return false;
        return _migrationCanAdvance?.Invoke(settings) ?? true;
    }

    private static string ConsoleSessionLabel()
        => OperatingSystem.IsWindows() ? PanelOverlayHostLauncher.ConsoleSessionId().ToString() : "n/a";

    private void ResetBackoff(string reason)
    {
        TimeSpan from;
        lock (_backoffLock)
        {
            from = _backoff;
            _backoff = MinBackoff;
            _nextAttempt = TimeSpan.MinValue;
            _resetEpoch++;
        }
        if (from != MinBackoff)
        {
            ServiceLog.Info($"[overlay-supervisor] backoff reset ({reason}) from {from.TotalSeconds:0}s");
        }
    }
}
