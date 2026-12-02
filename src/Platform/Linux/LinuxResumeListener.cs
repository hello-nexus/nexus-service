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
    private DBusConnection? _dbus;
    private CancellationTokenSource? _cts;

    /// <summary>Raised on logind's PrepareForSleep(true), before the machine suspends.</summary>
    public event Action? Suspending;

    public LinuxResumeListener(RgbBridge bridge, Nexus.Service.QSeries.QSeriesPortWatcher? qseries = null, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null,
        Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? hydroShift2 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? hydroShift2Curve = null,
        Nexus.Service.Cooling.CurveEngine? curveEngine = null, Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHub? miniHub = null,
        Nexus.Service.Peripherals.Hyte.Np50.Np50Hub? np50 = null, Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub? smartHub = null)
    {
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

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        _dbus?.Dispose();
        _dbus = null;
        return Task.CompletedTask;
    }

    public void Dispose() => _dbus?.Dispose();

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
        // First, so a slow device hook below cannot keep the fans from being driven again.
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
                await dbus.AddMatchAsync(
                    $"type='signal',interface='{LoginManagerInterface}',member='PrepareForSleep'").ConfigureAwait(false);
                Console.Error.WriteLine("[power-events] subscribed to logind PrepareForSleep for resume-bounce");
                consecutiveFailures = 0;

                while (!ct.IsCancellationRequested)
                {
                    DBusMessage signal;
                    try
                    {
                        // Long wait, re-armed on each timeout; a suspend/resume cycle
                        // landing in the re-arm gap is missed, harmless for a
                        // user-driven sleep/wake that will not repeat that fast.
                        signal = await dbus.WaitForSignalAsync(LoginManagerPath, "PrepareForSleep", 600_000)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }

                    // PrepareForSleep(true) fires just before suspend; false fires on
                    // resume, the only edge that needs the bridge bounced.
                    if (new DBusReader(signal.Body).ReadBool())
                    {
                        try { Suspending?.Invoke(); }
                        catch (Exception ex) { Console.Error.WriteLine($"[power-events] suspend subscriber failed: {ex.GetType().Name}"); }
                        _qseries?.OnHostSuspending();
                    }
                    else
                    {
                        HandleResume();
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
