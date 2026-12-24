using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Assist.Session;
using Nexus.Service.Lifecycle;
#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Nexus.Service.Platform;
#endif

namespace Nexus.Service.Conflicts;

/// <summary>Turns successive reads of the Dynamic Lighting setting into one release signal per on-to-off change.</summary>
internal sealed class DynamicLightingReleaseTracker
{
    private bool? _enabled;

    /// <summary>Records a read (null when the setting is unavailable); true only when it went from on to off.</summary>
    public bool Observe(bool? enabled)
    {
        var released = _enabled == true && enabled == false;
        _enabled = enabled;
        return released;
    }
}

/// <summary>Why a watch ended.</summary>
public enum DynamicLightingWatchEnd { SessionChanged, LoggedOff, Refused, Failed, Cancelled }

/// <summary>What a session event asks of the running watch.</summary>
public enum DynamicLightingSessionWake { None, SessionChanged, LoggedOff }

/// <summary>What the run loop does next.</summary>
public enum DynamicLightingWatchPlan { Stop, Resolve, WaitSession, WaitSessionOrHive }

/// <summary>
/// The watcher's event decisions, kept free of Windows so they are testable. Session events arrive on the
/// service control thread while the watch runs on its own, so the latch and the published session share one lock.
/// </summary>
internal sealed class DynamicLightingWatchState
{
    private readonly object _lock = new();
    private uint? _watched;
    private uint? _loggedOff;

    /// <summary>
    /// A session is logging off. It is latched whether or not a watch is open, so a watch that starts
    /// afterwards refuses that session; true when it is the watched one, which must close its keys now.
    /// </summary>
    public bool OnLogoff(uint session)
    {
        lock (_lock)
        {
            _loggedOff = session;
            return _watched == session;
        }
    }

    /// <summary>A logon or console connect: the console may belong to a new session, so nothing is latched any more.</summary>
    public void OnConsoleChanged()
    {
        lock (_lock) _loggedOff = null;
    }

    /// <summary>
    /// One WTS session event. Only logon and console connect clear the logoff latch: a lock or disconnect after a
    /// logoff must not reopen keys in a hive that is unloading.
    /// </summary>
    public DynamicLightingSessionWake OnSessionEvent(uint eventType, int session)
    {
        if (eventType is ConsoleLockTracker.SessionLogon or ConsoleLockTracker.ConsoleConnect)
        {
            OnConsoleChanged();
            return DynamicLightingSessionWake.SessionChanged;
        }
        if (eventType == SessionEnvironmentMonitorCore.WtsSessionLogoff && session >= 0)
        {
            return OnLogoff((uint)session) ? DynamicLightingSessionWake.LoggedOff : DynamicLightingSessionWake.None;
        }
        return DynamicLightingSessionWake.None;
    }

    /// <summary>Publishes the console session being watched; false when it already logged off, and nothing is published.</summary>
    public bool TryBeginWatch(uint consoleSession)
    {
        lock (_lock)
        {
            if (_loggedOff == consoleSession) return false;
            _watched = consoleSession;
            return true;
        }
    }

    public void EndWatch()
    {
        lock (_lock) _watched = null;
    }

    /// <summary>
    /// A console change is answered by resolving again at once, since the wake that carried it is already
    /// consumed. After a logoff or a refusal only the next logon or console connect can change the answer;
    /// a hive change counts only when the hive was not loaded or the watch broke.
    /// </summary>
    public static DynamicLightingWatchPlan Plan(DynamicLightingWatchEnd end, bool hiveArmed) => end switch
    {
        DynamicLightingWatchEnd.Cancelled => DynamicLightingWatchPlan.Stop,
        DynamicLightingWatchEnd.SessionChanged => DynamicLightingWatchPlan.Resolve,
        DynamicLightingWatchEnd.Failed when hiveArmed => DynamicLightingWatchPlan.WaitSessionOrHive,
        _ => DynamicLightingWatchPlan.WaitSession,
    };
}

/// <summary>
/// Raises <paramref name="onReleased"/> when the console user switches Windows Dynamic Lighting off.
/// Windows hands every LampArray back in autonomous mode at that moment, which no write to the
/// device reports, so owners of a LampArray must take it again. Driven by a registry change
/// notification on the user's Lighting key (or its parent while the key does not exist yet), never a poll.
/// </summary>
public sealed partial class DynamicLightingReleaseWatcher : BackgroundService
{
    private readonly Action _onReleased;
    private readonly Task _start;
    private readonly Func<CancellationToken, Task> _watch;

    /// <summary>Nothing is watched until <paramref name="start"/> completes.</summary>
    public DynamicLightingReleaseWatcher(Action onReleased, Task start)
    {
        _onReleased = onReleased;
        _start = start;
        _watch = WatchSettingAsync;
    }

    internal DynamicLightingReleaseWatcher(Task start, Func<CancellationToken, Task> watch)
    {
        _onReleased = static () => { };
        _start = start;
        _watch = watch;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _start.WaitAsync(stoppingToken).ConfigureAwait(false);
        await _watch(stoppingToken).ConfigureAwait(false);
    }

#if WINDOWS
    private const string MicrosoftPath = @"Software\Microsoft";
    private const string LightingPath = MicrosoftPath + @"\Lighting";
    private const uint NotifyChangeName = 0x1;
    private const uint NotifyChangeLastSet = 0x4;
    private const uint NotifyThreadAgnostic = 0x10000000;

    [LibraryImport("advapi32.dll", SetLastError = false)]
    private static partial int RegNotifyChangeKeyValue(
        SafeRegistryHandle key,
        [MarshalAs(UnmanagedType.Bool)] bool watchSubtree,
        uint filter,
        SafeWaitHandle eventHandle,
        [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    private const uint NoSession = 0xFFFFFFFF;

    private Task WatchSettingAsync(CancellationToken stoppingToken)
    {
        return Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void Run(CancellationToken ct)
    {
        using var sessionChanged = new AutoResetEvent(false);
        using var loggingOff = new AutoResetEvent(false);
        using var hivesChanged = new AutoResetEvent(false);
        var state = new DynamicLightingWatchState();
        void OnSessionEvent(uint eventType, int session)
        {
            switch (state.OnSessionEvent(eventType, session))
            {
                case DynamicLightingSessionWake.SessionChanged: sessionChanged.Set(); break;
                case DynamicLightingSessionWake.LoggedOff: loggingOff.Set(); break;
            }
        }
        WindowsServiceHost.SessionEventReceived += OnSessionEvent;
        try
        {
            var tracker = new DynamicLightingReleaseTracker();
            var hiveArmed = false;
            while (!ct.IsCancellationRequested)
            {
                // Armed before the resolve, so a hive that loads in between still wakes the wait below. A registration fires once, so it is re-armed only after it has.
                if (!hiveArmed) hiveArmed = RegNotifyChangeKeyValue(Registry.Users.Handle, false, NotifyChangeName | NotifyThreadAgnostic, hivesChanged.SafeWaitHandle, true) == 0;
                var end = DynamicLightingWatchEnd.Failed;
                try { end = Watch(tracker, state, sessionChanged, loggingOff, ct); }
                catch (Exception ex) { ServiceLog.Warn($"[conflicts] dynamic lighting watch failed: {ex.Message}"); }
                state.EndWatch();
                switch (DynamicLightingWatchState.Plan(end, hiveArmed))
                {
                    case DynamicLightingWatchPlan.Stop:
                        return;
                    case DynamicLightingWatchPlan.WaitSession:
                        WaitHandle.WaitAny(new WaitHandle[] { sessionChanged, ct.WaitHandle });
                        break;
                    case DynamicLightingWatchPlan.WaitSessionOrHive:
                        if (WaitHandle.WaitAny(new WaitHandle[] { hivesChanged, sessionChanged, ct.WaitHandle }) == 0) hiveArmed = false;
                        break;
                }
            }
        }
        finally
        {
            WindowsServiceHost.SessionEventReceived -= OnSessionEvent;
        }
    }

    // The keys opened here close on return, so a logoff can unload the hive.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private DynamicLightingWatchEnd Watch(DynamicLightingReleaseTracker tracker, DynamicLightingWatchState state, AutoResetEvent sessionChanged, AutoResetEvent loggingOff, CancellationToken ct)
    {
        // The session id is read before the user resolves so the two belong together; the reset comes before the publish so a logoff after it is never lost.
        var session = WTSGetActiveConsoleSessionId();
        if (session == NoSession) return DynamicLightingWatchEnd.Failed;
        loggingOff.Reset();
        if (!state.TryBeginWatch(session)) return DynamicLightingWatchEnd.Refused;
        var sid = ConsoleUserSid.Resolve(MicrosoftPath, quietIfHiveMissing: true);
        if (sid is null) return DynamicLightingWatchEnd.Failed;

        using var notify = new AutoResetEvent(false);
        while (!ct.IsCancellationRequested)
        {
            using var lighting = Registry.Users.OpenSubKey($@"{sid}\{LightingPath}");
            using var parent = lighting is null ? Registry.Users.OpenSubKey($@"{sid}\{MicrosoftPath}") : null;
            var key = lighting ?? parent;
            if (key is null) return DynamicLightingWatchEnd.Failed;

            var filter = NotifyChangeLastSet | NotifyThreadAgnostic | (lighting is null ? NotifyChangeName : 0u);
            if (RegNotifyChangeKeyValue(key.Handle, false, filter, notify.SafeWaitHandle, true) != 0) return DynamicLightingWatchEnd.Failed;

            // Read after arming, so a change between the last wait and the re-arm is still seen. A fast user switch from a DL-on user to a DL-off user also reads as a release, on purpose: the array may have been left autonomous.
            var setting = WindowsDynamicLighting.ReadEnabled();
            if (tracker.Observe(setting.Available ? setting.Enabled : null))
            {
                try { _onReleased(); }
                catch (Exception ex) { ServiceLog.Warn($"[conflicts] dynamic lighting release handler failed: {ex.Message}"); }
            }

            switch (WaitHandle.WaitAny(new WaitHandle[] { notify, loggingOff, sessionChanged, ct.WaitHandle }))
            {
                case 1: return DynamicLightingWatchEnd.LoggedOff;
                case 2: return DynamicLightingWatchEnd.SessionChanged;
                case 3: return DynamicLightingWatchEnd.Cancelled;
            }
        }
        return DynamicLightingWatchEnd.Cancelled;
    }
#else
    private Task WatchSettingAsync(CancellationToken stoppingToken) => Task.CompletedTask;
#endif
}
