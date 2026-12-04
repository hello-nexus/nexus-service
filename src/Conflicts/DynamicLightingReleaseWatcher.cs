using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Nexus.Service.Lifecycle;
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

/// <summary>
/// Raises <paramref name="onReleased"/> when the console user switches Windows Dynamic Lighting off.
/// Windows hands every LampArray back in autonomous mode at that moment, which no write to the
/// device reports, so owners of a LampArray must take it again. Driven by a registry change
/// notification on the user's Lighting key (or its parent while the key does not exist yet), never a poll.
/// </summary>
public sealed partial class DynamicLightingReleaseWatcher : BackgroundService
{
    private readonly Action _onReleased;

    public DynamicLightingReleaseWatcher(Action onReleased)
    {
        _onReleased = onReleased;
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

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void Run(CancellationToken ct)
    {
        using var sessionChanged = new AutoResetEvent(false);
        using var loggingOff = new AutoResetEvent(false);
        using var hivesChanged = new AutoResetEvent(false);
        void OnSession() => sessionChanged.Set();
        void OnLogoff() => loggingOff.Set();
        WindowsServiceHost.ConsoleSessionChanged += OnSession;
        WindowsServiceHost.SessionLogoff += OnLogoff;
        try
        {
            var tracker = new DynamicLightingReleaseTracker();
            while (!ct.IsCancellationRequested)
            {
                // Armed before the resolve, so a hive that loads in between still wakes the wait below.
                var armed = RegNotifyChangeKeyValue(Registry.Users.Handle, false, NotifyChangeName | NotifyThreadAgnostic, hivesChanged.SafeWaitHandle, true) == 0;
                var loggedOff = false;
                try { loggedOff = Watch(tracker, sessionChanged, loggingOff, ct); }
                catch (Exception ex) { ServiceLog.Warn($"[conflicts] dynamic lighting watch failed: {ex.Message}"); }
                if (ct.IsCancellationRequested) return;
                // The keys are closed now; only the unload that follows is worth waking for, not a load that signalled during the watch.
                if (loggedOff)
                {
                    hivesChanged.Reset();
                    armed = RegNotifyChangeKeyValue(Registry.Users.Handle, false, NotifyChangeName | NotifyThreadAgnostic, hivesChanged.SafeWaitHandle, true) == 0;
                }
                // The user's hive is not loaded yet, the watch broke, or a logoff closed it: a hive load or unload under HKEY_USERS or a console session event is what changes the answer.
                if (armed) WaitHandle.WaitAny(new WaitHandle[] { hivesChanged, sessionChanged, ct.WaitHandle });
                else WaitHandle.WaitAny(new WaitHandle[] { sessionChanged, ct.WaitHandle });
            }
        }
        finally
        {
            WindowsServiceHost.ConsoleSessionChanged -= OnSession;
            WindowsServiceHost.SessionLogoff -= OnLogoff;
        }
    }

    // Returns when the console session changed, a logoff began (the keys close on return so the hive can unload), or the key could not be watched.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private bool Watch(DynamicLightingReleaseTracker tracker, AutoResetEvent sessionChanged, AutoResetEvent loggingOff, CancellationToken ct)
    {
        var sid = ConsoleUserSid.Resolve(MicrosoftPath, quietIfHiveMissing: true);
        if (sid is null) return false;

        using var notify = new AutoResetEvent(false);
        while (!ct.IsCancellationRequested)
        {
            using var lighting = Registry.Users.OpenSubKey($@"{sid}\{LightingPath}");
            using var parent = lighting is null ? Registry.Users.OpenSubKey($@"{sid}\{MicrosoftPath}") : null;
            var key = lighting ?? parent;
            if (key is null) return false;

            var filter = NotifyChangeLastSet | NotifyThreadAgnostic | (lighting is null ? NotifyChangeName : 0u);
            if (RegNotifyChangeKeyValue(key.Handle, false, filter, notify.SafeWaitHandle, true) != 0) return false;

            // Read after arming, so a change between the last wait and the re-arm is still seen. A fast user switch from a DL-on user to a DL-off user also reads as a release, on purpose: the array may have been left autonomous.
            var state = WindowsDynamicLighting.ReadEnabled();
            if (tracker.Observe(state.Available ? state.Enabled : null))
            {
                try { _onReleased(); }
                catch (Exception ex) { ServiceLog.Warn($"[conflicts] dynamic lighting release handler failed: {ex.Message}"); }
            }

            var which = WaitHandle.WaitAny(new WaitHandle[] { notify, sessionChanged, loggingOff, ct.WaitHandle });
            if (which != 0) return which == 2;
        }
        return false;
    }
#else
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
#endif
}
