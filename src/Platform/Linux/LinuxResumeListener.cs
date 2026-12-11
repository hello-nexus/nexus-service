using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Linux.DBus;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Linux equivalent of <see cref="PowerEventListener"/>: bounces the OpenRGB
/// subprocess on resume and forwards both edges to the Q-series watcher (sleep
/// the panel before suspend; on resume, mark the USB re-enumeration as a resume
/// so it is not read as a reseat and rebooted) via systemd-logind's
/// <c>PrepareForSleep(bool start)</c> signal on the SYSTEM bus. The shared session-bus <see cref="DBusConnection"/>
/// (tray, media) cannot see this signal, so this owns a private
/// <see cref="DBusBusKind.System"/> connection instead. Fail-soft: a
/// non-systemd distro (no logind on the bus) logs and leaves resume-bounce
/// off for the run; a mid-run bus drop (dbus-daemon restart) re-subscribes on
/// a bounded retry budget instead of ending the watch permanently.
/// </summary>
public sealed class LinuxResumeListener : IHostedService, IDisposable
{
    private const string LoginManagerPath = "/org/freedesktop/login1";
    private const string LoginManagerInterface = "org.freedesktop.login1.Manager";
    private const string LoginBusName = "org.freedesktop.login1";
    private const int MaxConsecutiveReconnectFailures = 5;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(10);

    private readonly RgbBridge _bridge;
    private readonly Nexus.Service.QSeries.QSeriesPortWatcher? _qseries;
    private readonly Nexus.Service.Peripherals.LianLi.LianLiHubSet? _lianLi;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? _hydroShift2;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? _hydroShift2Curve;
    private readonly Nexus.Service.Cooling.CurveEngine? _curveEngine;
    private readonly Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHub? _miniHub;
    private readonly Nexus.Service.Peripherals.Hyte.Np50.Np50Hub? _np50;
    private readonly Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub? _smartHub;
    private readonly Nexus.Service.Lighting.SleepBlackoutCoordinator? _blackout;
    private readonly Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? _ryujin;
    private readonly LinuxShutdownInhibitor _inhibitor = new();
    private DBusConnection? _dbus;
    private CancellationTokenSource? _cts;
    private volatile Task _shutdownBlank = Task.CompletedTask;

    /// <summary>Raised on logind's PrepareForSleep(true), before the machine suspends.</summary>
    public event Action? Suspending;

    public LinuxResumeListener(RgbBridge bridge, Nexus.Service.QSeries.QSeriesPortWatcher? qseries = null, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null,
        Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? hydroShift2 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? hydroShift2Curve = null,
        Nexus.Service.Cooling.CurveEngine? curveEngine = null, Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHub? miniHub = null,
        Nexus.Service.Peripherals.Hyte.Np50.Np50Hub? np50 = null, Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub? smartHub = null,
        Nexus.Service.Lighting.SleepBlackoutCoordinator? blackout = null, Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? ryujin = null)
    {
        _ryujin = ryujin;
        _blackout = blackout;
        AcquireShutdownDelay = _inhibitor.Acquire;
        ReleaseShutdownDelay = _inhibitor.Release;
        _curveEngine = curveEngine;
        _miniHub = miniHub;
        _np50 = np50;
        _smartHub = smartHub;
        _hydroShift2 = hydroShift2;
        _hydroShift2Curve = hydroShift2Curve;
        _bridge = bridge;
        _qseries = qseries;
        _lianLi = lianLi;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        _dbus?.Dispose();
        _dbus = null;
        // A shutdown blank that outlives logind's delay meets the SIGTERM here; the bridge is
        // disposed (OpenRGB stopped) only after every StopAsync, so waiting keeps its push whole.
        await Task.WhenAny(_shutdownBlank, Task.Delay(Nexus.Service.Lighting.SleepBlackoutCoordinator.ShutdownBudget, CancellationToken.None)).ConfigureAwait(false);
        ReleaseShutdownDelay();
    }

    public void Dispose()
    {
        _dbus?.Dispose();
        _inhibitor.Dispose();
    }

    /// <summary>Replaceable so a test need not spawn systemd-inhibit.</summary>
    internal Func<bool> AcquireShutdownDelay { get; set; }

    internal Action ReleaseShutdownDelay { get; set; }

    /// <summary>Replaceable so a test need not flip the process-wide flag or write the guard record.</summary>
    internal Action<bool> SetOsShutdown { get; set; } = start =>
    {
        Nexus.Service.Lifecycle.HostShutdown.IsOsShutdown = start;
        if (start)
        {
            Nexus.Service.Lifecycle.OsShutdownGuard.Record(Nexus.Service.Update.UpdateDownloader.StagingDir);
        }
        else
        {
            Nexus.Service.Lifecycle.OsShutdownGuard.Clear(Nexus.Service.Update.UpdateDownloader.StagingDir);
        }
    };

    /// <summary>
    /// logind's PrepareForShutdown, the Linux counterpart of the SCM preshutdown control: a reboot or
    /// power-off, never a plain service stop or restart. Runs the same lights-off as Windows while the
    /// delay inhibitor holds logind back, then releases it. A cancelled shutdown (false) re-arms.
    /// </summary>
    internal void HandlePrepareForShutdown(bool start)
    {
        if (!start)
        {
            ServiceLog.Info("[power-events] OS shutdown cancelled - restoring lighting");
            SetOsShutdown(false);
            _blackout?.OnHostShutdownCancelled();
            AcquireShutdownDelay();
            return;
        }
        ServiceLog.Info("[power-events] OS shutting down - turning lighting off");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shutdownBlank = done.Task;
        try
        {
            SetOsShutdown(true);
            _blackout?.OnHostShutdown();
        }
        finally
        {
            ReleaseShutdownDelay();
            done.TrySetResult();
        }
    }

    private void ResumeHydroShift2()
    {
        try { _hydroShift2Curve?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] HydroShift II Curve resume failed: {ex.Message}"); }
        try { _hydroShift2?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] HydroShift II resume failed: {ex.Message}"); }
    }

    internal void HandleResume()
    {
        ServiceLog.Info("[power-events] system resumed - bouncing OpenRGB subprocess");
        // Opens the cooler's not-responding grace window before any hook that can block.
        try { _ryujin?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] Ryujin resume failed: {ex.Message}"); }
        // Next, so a slow device hook below cannot keep the fans from being driven again.
        try { _curveEngine?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] curve engine resume failed: {ex.Message}"); }
        try { _bridge.OnSystemResume(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] OpenRGB bounce failed: {ex.Message}"); }
        try { _qseries?.OnHostResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] Q-series resume failed: {ex.Message}"); }
        try { _lianLi?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] Lian Li resume failed: {ex.Message}"); }
        ResumeHydroShift2();
        ResumeSerialHubs();
    }

    internal void ResumeSerialHubs()
    {
        try { _miniHub?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] MiniHub resume failed: {ex.Message}"); }
        try { _np50?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] NP50 resume failed: {ex.Message}"); }
        try { _smartHub?.OnSystemResumed(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] SmartHub resume failed: {ex.Message}"); }
    }

    private static async Task<string> GetLoginOwnerAsync(DBusConnection dbus)
    {
        var reply = await dbus.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
            "GetNameOwner", "s", w => w.WriteString(LoginBusName)).ConfigureAwait(false);
        return new DBusReader(reply.Body).ReadString();
    }

        private async Task RunAsync(CancellationToken ct)
    {
        // A local reference: StopAsync/Dispose null the field concurrently
        // with this loop's own use of the connection, which a field re-read
        // on the next iteration could race.
        var dbus = new DBusConnection(DBusBusKind.System);
        _dbus = dbus;
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await dbus.StartAsync().ConfigureAwait(false);
                // Sender-filtered, and checked against login1's owner below: any local user may emit a signal.
                await dbus.AddMatchAsync(
                    $"type='signal',sender='{LoginBusName}',interface='{LoginManagerInterface}',member='PrepareForSleep'").ConfigureAwait(false);
                await dbus.AddMatchAsync(
                    $"type='signal',sender='{LoginBusName}',interface='{LoginManagerInterface}',member='PrepareForShutdown'").ConfigureAwait(false);
                var loginOwner = await GetLoginOwnerAsync(dbus).ConfigureAwait(false);
                // After the match, so a shutdown that starts once logind is waiting on us is seen.
                var inhibited = AcquireShutdownDelay();
                Console.Error.WriteLine($"[power-events] subscribed to logind PrepareForSleep/PrepareForShutdown (shutdown delay {(inhibited ? "requested" : "unavailable")})");
                consecutiveFailures = 0;

                // Long waits, re-armed on each timeout; a signal landing in the re-arm gap is missed,
                // harmless for user-driven sleep/wake and a shutdown that is not repeated.
                var sleepWait = dbus.WaitForSignalAsync(LoginManagerPath, "PrepareForSleep", 600_000);
                var shutdownWait = dbus.WaitForSignalAsync(LoginManagerPath, "PrepareForShutdown", 600_000);
                while (!ct.IsCancellationRequested)
                {
                    var fired = await Task.WhenAny(sleepWait, shutdownWait).ConfigureAwait(false);
                    var isShutdown = fired == shutdownWait;
                    if (isShutdown)
                    {
                        shutdownWait = dbus.WaitForSignalAsync(LoginManagerPath, "PrepareForShutdown", 600_000);
                    }
                    else
                    {
                        sleepWait = dbus.WaitForSignalAsync(LoginManagerPath, "PrepareForSleep", 600_000);
                    }
                    DBusMessage signal;
                    try
                    {
                        signal = await fired.ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }
                    if (!string.Equals(signal.Sender, loginOwner, StringComparison.Ordinal))
                    {
                        // logind restarts under a new unique name without dropping our connection.
                        try { loginOwner = await GetLoginOwnerAsync(dbus).ConfigureAwait(false); }
                        catch (Exception ex) { Console.Error.WriteLine($"[power-events] login1 owner lookup failed: {ex.Message}"); }
                        if (!string.Equals(signal.Sender, loginOwner, StringComparison.Ordinal))
                        {
                            Console.Error.WriteLine($"[power-events] ignored {signal.Member} from {signal.Sender}, not logind");
                            continue;
                        }
                    }

                    // Contained here: an escape to the reconnect path would abandon the other pending wait.
                    try
                    {
                        var starting = new DBusReader(signal.Body).ReadBool();
                        if (isShutdown)
                        {
                            HandlePrepareForShutdown(starting);
                        }
                        else if (starting)
                        {
                            // PrepareForSleep(true) fires just before suspend; false fires on
                            // resume, the only edge that needs the bridge bounced.
                            // First: logind holds no sleep delay inhibitor here, so this signal may be read late, and a throwing hook below must not skip it.
                            try { _ryujin?.OnSystemSuspending(); }
                            catch (Exception ex) { Console.Error.WriteLine($"[power-events] Ryujin suspend failed: {ex.GetType().Name}"); }
                            try { Suspending?.Invoke(); }
                            catch (Exception ex) { Console.Error.WriteLine($"[power-events] suspend subscriber failed: {ex.GetType().Name}"); }
                            _qseries?.OnHostSuspending();
                        }
                        else
                        {
                            HandleResume();
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[power-events] {signal.Member} handling failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                if (consecutiveFailures > MaxConsecutiveReconnectFailures)
                {
                    Console.Error.WriteLine(
                        $"[power-events] resume-bounce watch stopped after repeated failures: {ex.Message}");
                    return;
                }
                Console.Error.WriteLine($"[power-events] system D-Bus connection lost, retrying: {ex.Message}");
                try { await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
