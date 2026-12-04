using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Nexus.Service.Lifecycle;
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
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        return Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void Run(CancellationToken ct)
    {
        using var sessionChanged = new AutoResetEvent(false);
        void OnSession() => sessionChanged.Set();
        WindowsServiceHost.ConsoleSessionChanged += OnSession;
        try
        {
            var tracker = new DynamicLightingReleaseTracker();
            while (!ct.IsCancellationRequested)
            {
                try { Watch(tracker, sessionChanged, ct); }
                catch (Exception ex) { Console.Error.WriteLine($"[conflicts] dynamic lighting watch failed: {ex.Message}"); }
                if (ct.IsCancellationRequested) return;
                // The hive is not loaded or the watch broke; the next console session event is the only thing worth waking for.
                WaitHandle.WaitAny(new[] { sessionChanged, ct.WaitHandle });
            }
        }
        finally
        {
            WindowsServiceHost.ConsoleSessionChanged -= OnSession;
        }
    }

    // Returns when the console session changed or the key could not be watched, so the caller re-resolves the user.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void Watch(DynamicLightingReleaseTracker tracker, AutoResetEvent sessionChanged, CancellationToken ct)
    {
        var sid = ConsoleUserSid.Resolve(MicrosoftPath, quietIfHiveMissing: true);
        if (sid is null) return;

        using var notify = new AutoResetEvent(false);
        while (!ct.IsCancellationRequested)
        {
            using var lighting = Registry.Users.OpenSubKey($@"{sid}\{LightingPath}");
            using var parent = lighting is null ? Registry.Users.OpenSubKey($@"{sid}\{MicrosoftPath}") : null;
            var key = lighting ?? parent;
            if (key is null) return;

            var filter = NotifyChangeLastSet | NotifyThreadAgnostic | (lighting is null ? NotifyChangeName : 0u);
            if (RegNotifyChangeKeyValue(key.Handle, false, filter, notify.SafeWaitHandle, true) != 0) return;

            // Read after arming, so a change between the last wait and the re-arm is still seen.
            var state = WindowsDynamicLighting.ReadEnabled();
            if (tracker.Observe(state.Available ? state.Enabled : null))
            {
                try { _onReleased(); }
                catch (Exception ex) { Console.Error.WriteLine($"[conflicts] dynamic lighting release handler failed: {ex.Message}"); }
            }

            if (WaitHandle.WaitAny(new WaitHandle[] { notify, sessionChanged, ct.WaitHandle }) != 0) return;
        }
    }
#else
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
#endif
}
