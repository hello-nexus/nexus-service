using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
public sealed partial class PowerEventListener : IHostedService, IDisposable
{
    private readonly RgbBridge _bridge;
    private readonly SleepBlackoutCoordinator _blackout;
    private readonly Nexus.Service.Peripherals.LianLi.LianLiHubSet? _lianLi;
    private readonly Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? _slv3;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? _curve;
    private readonly Nexus.Service.Lifecycle.ResumeSelfRestart? _selfRestart;
    private readonly Nexus.Service.Cooling.CurveEngine? _curveEngine;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? _aio;
    private readonly Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? _ryujin;
    private readonly Nexus.Service.Peripherals.Ibp.IbpPeripheralHub? _ibp;
#if WINDOWS
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeAutomatic = 0x0012;
    private bool _subscribed;
    private IntPtr _suspendResumeHandle;
    // The native callback is static; the SystemEvents leg calls the hub through _ryujin instead.
    private static Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? s_nativeSuspendRyujin;
#endif

#if WINDOWS
    /// <summary>
    /// Raised when the OS enters S3 sleep, hibernate, or Modern Standby (S0ix).
    /// May fire more than once per suspend transition (on S3 systems where both
    /// <c>SystemEvents.PowerModeChanged</c> and <c>PowerRegisterSuspendResumeNotification</c>
    /// deliver suspend) and may execute on a native power-callback thread.
    /// Subscribers MUST be idempotent, thread-safe, and non-blocking.
    /// </summary>
    public static event Action? SystemSuspending;

    /// <summary>
    /// Raised by the suspend/resume notification on <c>PBT_APMRESUMEAUTOMATIC</c>: the only resume signal on
    /// Modern Standby, and a second one on S3 next to <c>PowerModeChanged</c>. Subscribers MUST be idempotent.
    /// </summary>
    public static event Action? SystemStandbyResumed;
#endif

    public PowerEventListener(RgbBridge bridge, SleepBlackoutCoordinator blackout, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null, Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? slv3 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? curve = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? aio = null, Nexus.Service.Lifecycle.ResumeSelfRestart? selfRestart = null, Nexus.Service.Cooling.CurveEngine? curveEngine = null, Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? ryujin = null, Nexus.Service.Peripherals.Ibp.IbpPeripheralHub? ibp = null)
    {
        _ibp = ibp;
        _ryujin = ryujin;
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

            // Modern Standby (S0ix) does not deliver WM_POWERBROADCAST PBT_APMSUSPEND
            // to SystemEvents; register PowerRegisterSuspendResumeNotification on this
            // same listener so both S3 and S0ix suspend fire SystemSuspending without
            // triggering on plain display-off.
            RegisterModernStandbyNotification();
            if (_ryujin is not null)
            {
                Volatile.Write(ref s_nativeSuspendRyujin, _ryujin);
                SystemStandbyResumed += _ryujin.OnStandbyResumed;
            }
            if (_ibp is not null) SystemStandbyResumed += _ibp.OnSystemResumed;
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
            // The Ryujin screen darkens on its own worker while the blackout runs; its wait comes last.
            Task? ryujinDark = null;
            try { ryujinDark = _ryujin?.RequestSleepDark(); }
            catch (Exception ex) { ServiceLog.Warn($"[asus-ryujin-cooling] suspend request failed: {ex.Message}"); }
            try { SystemSuspending?.Invoke(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] suspend subscriber failed: {ex.Message}"); }
            _blackout.OnSuspending();
            // The SaveCfg sequence runs on a hub background task; this pump waits only for its first
            // attempt, hard-capped by the hub, so a stuck USB write cannot hold it.
            try { _ = _slv3?.OnSystemSuspending(); }
            catch (Exception ex) { ServiceLog.Warn($"[lianli-wireless] suspend SaveCfg failed: {ex.Message}"); }
            _ryujin?.WaitForSleepDark(ryujinDark);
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
            try { _ryujin?.OnSystemResumed(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] Ryujin resume failed: {ex.Message}"); }
            _ibp?.OnSystemResumed();
        }
    }
#endif

    private void Unsubscribe()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            if (_subscribed)
            {
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                _subscribed = false;
            }
            if (_ryujin is not null)
            {
                Interlocked.CompareExchange(ref s_nativeSuspendRyujin, null, _ryujin);
                SystemStandbyResumed -= _ryujin.OnStandbyResumed;
            }
            if (_ibp is not null) SystemStandbyResumed -= _ibp.OnSystemResumed;
            var handle = Interlocked.Exchange(ref _suspendResumeHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                try { _ = PowerUnregisterSuspendResumeNotification(handle); } catch { }
            }
        }
#endif
    }

    public void Dispose() => Unsubscribe();

#if WINDOWS
    [SupportedOSPlatform("windows")]
    private unsafe void RegisterModernStandbyNotification()
    {
        try
        {
            var recipient = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint>)&OnSuspendResumeNotification,
                Context = IntPtr.Zero,
            };
            var status = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref recipient, out var handle);
            if (status == 0 && handle != IntPtr.Zero)
            {
                _suspendResumeHandle = handle;
            }
            else
            {
                ServiceLog.Warn($"[power-events] PowerRegisterSuspendResumeNotification failed (status={status})");
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[power-events] modern standby registration failed: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint OnSuspendResumeNotification(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtApmSuspend)
        {
            try { SystemSuspending?.Invoke(); }
            catch { /* native callback must not throw */ }
            try { Volatile.Read(ref s_nativeSuspendRyujin)?.OnSystemSuspending(); }
            catch { /* native callback must not throw */ }
        }
        else if (type == PbtApmResumeAutomatic)
        {
            try { SystemStandbyResumed?.Invoke(); }
            catch { /* native callback must not throw */ }
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
#endif
}
