using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

#if WINDOWS
using Microsoft.Win32;
using Nexus.Service.Platform;
#endif

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Subscribes to OS power events: bounces the OpenRGB subprocess when the
/// system resumes from sleep so devices re-init after the USB stack
/// re-enumerates, and drives <see cref="SleepBlackoutCoordinator"/> across the
/// suspend/resume pair so devices that keep their bus powered (RAM over SMBus)
/// do not sit lit all night.
///
/// Windows: hooks <c>SystemEvents.PowerModeChanged</c> via Microsoft.Win32.
/// Linux has its own equivalent, <see cref="Nexus.Service.Platform.Linux.LinuxResumeListener"/>,
/// subscribed to logind over D-Bus. macOS is a no-op here (no resume hook wired yet).
/// </summary>
public sealed class PowerEventListener : IHostedService, IDisposable
{
    private readonly RgbBridge _bridge;
    private readonly SleepBlackoutCoordinator _blackout;
    private readonly Nexus.Service.Peripherals.LianLi.LianLiHubSet? _lianLi;
    private readonly Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? _slv3;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? _curve;
    private readonly Nexus.Service.Lifecycle.ResumeSelfRestart? _selfRestart;
    private readonly Nexus.Service.Cooling.CurveEngine? _curveEngine;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? _aio;
    private readonly Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHub? _miniHub;
    private readonly Nexus.Service.Peripherals.Hyte.Np50.Np50Hub? _np50;
    private readonly Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub? _smartHub;
#if WINDOWS
    private bool _subscribed;
#endif

    public PowerEventListener(RgbBridge bridge, SleepBlackoutCoordinator blackout, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null, Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? slv3 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? curve = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? aio = null, Nexus.Service.Lifecycle.ResumeSelfRestart? selfRestart = null, Nexus.Service.Cooling.CurveEngine? curveEngine = null,
        Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHub? miniHub = null, Nexus.Service.Peripherals.Hyte.Np50.Np50Hub? np50 = null, Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub? smartHub = null)
    {
        _miniHub = miniHub;
        _np50 = np50;
        _smartHub = smartHub;
        _curveEngine = curveEngine;
        _selfRestart = selfRestart;
        _curve = curve;
        _aio = aio;
        _slv3 = slv3;
        _bridge = bridge;
        _blackout = blackout;
        _lianLi = lianLi;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_selfRestart is not null)
        {
            _bridge.SelfRestart = _selfRestart.TryRestart;
            _selfRestart.LogStartMarker();
        }
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _subscribed = true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[power-events] failed to subscribe: {ex.Message}");
            }
        }
#endif
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

#if WINDOWS
    [SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // Suspend runs INLINE and the resume leg hands off, the same split
        // QSeriesPortWatcher uses: the machine stops once every subscriber
        // returns, so a blackout dispatched to the thread pool loses the race,
        // while a resume has no deadline. OnSuspending is budget-capped so it
        // cannot hold this shared pump thread open. The Lian Li wireless SaveCfg
        // follows the blackout: the pump waits only for its first attempt, capped.
        if (e.Mode == PowerModes.Suspend)
        {
            ServiceLog.Info($"[resume] suspend: devices={_bridge.Devices.Count}, smbus mutex={RgbBridge.ProbeSmbusMutex()}, {RgbBridge.LhmWalkSummary()}");
            _blackout.OnSuspending();
            // The SaveCfg sequence runs on a hub background task; this pump waits only for its first
            // attempt, hard-capped by the hub, so a stuck USB write cannot hold it.
            try { _ = _slv3?.OnSystemSuspending(); }
            catch (Exception ex) { ServiceLog.Warn($"[lianli-wireless] suspend SaveCfg failed: {ex.Message}"); }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            ServiceLog.Info("[power-events] system resumed - bouncing OpenRGB subprocess");
            // Arming touches no hardware; the next sensor walk repairs a Super I/O chip only if it reads dead.
            Nexus.Service.Sensors.SuperIoDeadChipWatch.Shared.Arm("resume");
            // First, ahead of the diagnostics and device work below: a call there that waits on a held lock must not keep the fans from being driven again.
            try { _curveEngine?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] curve engine resume failed: {ex.Message}"); }
            ServiceLog.Info($"[resume] resumed: devices before restart={_bridge.Devices.Count}, smbus mutex={RgbBridge.ProbeSmbusMutex()}, {RgbBridge.LhmWalkSummary()}");
            _blackout.OnResumed();
            _bridge.OnSystemResume();
            _lianLi?.OnSystemResumed();
            _slv3?.OnSystemResumed();
            try { _curve?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] HydroShift II Curve resume failed: {ex.Message}"); }
            try { _aio?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] HydroShift II resume failed: {ex.Message}"); }
            try { _miniHub?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] MiniHub resume failed: {ex.Message}"); }
            try { _np50?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] NP50 resume failed: {ex.Message}"); }
            try { _smartHub?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] SmartHub resume failed: {ex.Message}"); }
        }
    }
#endif

    private void Unsubscribe()
    {
#if WINDOWS
        if (_subscribed && OperatingSystem.IsWindows())
        {
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            _subscribed = false;
        }
#endif
    }

    public void Dispose() => Unsubscribe();
}
