using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;
#endif
using Nexus.Service.Platform;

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
    private readonly Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub? _galleon;
    private readonly Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub? _galleonDials;
    private readonly Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? _aio;
    private readonly Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? _ryujin;
#if WINDOWS
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x0004;
    private bool _subscribed;
    private IntPtr _suspendResumeHandle;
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
#endif

    public PowerEventListener(RgbBridge bridge, SleepBlackoutCoordinator blackout, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null, Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? slv3 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? curve = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? aio = null, Nexus.Service.Lifecycle.ResumeSelfRestart? selfRestart = null, Nexus.Service.Cooling.CurveEngine? curveEngine = null, Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? ryujin = null, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub? galleon = null, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub? galleonDials = null)
    {
        _ryujin = ryujin;
        _curveEngine = curveEngine;
        _galleon = galleon;
        _galleonDials = galleonDials;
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
            try { SystemSuspending?.Invoke(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] suspend subscriber failed: {ex.Message}"); }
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
            RunPeripheralResume(
                _galleon is null ? null : _galleon.OnSystemResumed,
                _galleonDials is null ? null : _galleonDials.OnSystemResumed,
                _curve is null ? null : _curve.OnSystemResumed,
                _aio is null ? null : _aio.OnSystemResumed,
                _ryujin is null ? null : _ryujin.OnSystemResumed);
        }
    }
#endif

    internal static void RunPeripheralResume(
        Action? galleon,
        Action? galleonDials,
        Action? curve,
        Action? aio,
        Action? ryujin = null)
    {
        TryResume("HydroShift II Curve", curve);
        TryResume("HydroShift II", aio);
        TryResume("Ryujin", ryujin);
        // Galleon handlers take the HID I/O lock, which a stalled transfer can hold; run them last.
        TryResume("Galleon", galleon);
        TryResume("Galleon dials", galleonDials);
    }

    private static void TryResume(string label, Action? resume)
    {
        if (resume is null) return;
        try { resume(); }
        catch (Exception ex) { ServiceLog.Warn($"[power-events] {label} resume failed: {ex.Message}"); }
    }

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
