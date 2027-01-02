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
    private readonly Nexus.Service.Peripherals.Ibp.IbpPeripheralHub? _ibp;
    private readonly GalleonResumeGate _galleonResume = new();
    private readonly DeferredWatch _displayWatch = new();
#if WINDOWS
    private const uint DeviceNotifyCallback = 2;
    private bool _subscribed;
    private IntPtr _suspendResumeHandle;
    // The native callback is static; it reaches the Galleon handlers through the one registered listener.
    private static PowerEventListener? s_nativeOwner;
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

    public PowerEventListener(RgbBridge bridge, SleepBlackoutCoordinator blackout, Nexus.Service.Peripherals.LianLi.LianLiHubSet? lianLi = null, Nexus.Service.Peripherals.LianLiWireless.Slv3Hub? slv3 = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver? curve = null, Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio? aio = null, Nexus.Service.Lifecycle.ResumeSelfRestart? selfRestart = null, Nexus.Service.Cooling.CurveEngine? curveEngine = null, Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub? ryujin = null, Nexus.Service.Peripherals.Ibp.IbpPeripheralHub? ibp = null, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub? galleon = null, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub? galleonDials = null)
    {
        _ibp = ibp;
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
            if (FirstGalleonConnected(_galleon, _galleonDials) is { } galleonSeen)
            {
                _displayWatch.ArmWhen(galleonSeen, () => new Nexus.Service.Peripherals.LianLiWireless.WindowsDisplayStateWatch(state => HandleNativeDisplayState(
                    state == ConsoleDisplayOn, _galleonResume,
                    _galleon is null ? null : _galleon.OnSystemResumed,
                    _galleonDials is null ? null : _galleonDials.OnSystemResumed,
                    work => _ = Task.Run(work)),
                    "galleon-sd", "display on does not retake the Galleon after an unattended wake"));
            }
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
            _galleonResume.Arm();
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
            RunSystemEventsPeripheralResume(
                _galleonResume,
                _galleon is null ? null : _galleon.OnSystemResumed,
                _galleonDials is null ? null : _galleonDials.OnSystemResumed,
                _curve is null ? null : _curve.OnSystemResumed,
                _aio is null ? null : _aio.OnSystemResumed,
                _ryujin is null ? null : _ryujin.OnSystemResumed,
                work => _ = Task.Run(work),
                _ibp is null ? null : _ibp.OnSystemResumed);
        }
    }
#endif

    /// <summary>Completes when either Galleon interface first opens; null without the hubs.</summary>
    internal static Task? FirstGalleonConnected(Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub? galleon, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub? dials)
    {
        if (galleon is null) return dials?.FirstConnected;
        return dials is null ? galleon.FirstConnected : Task.WhenAny(galleon.FirstConnected, dials.FirstConnected);
    }

    /// <summary>The SystemEvents resume runs every handler, a resume with no suspend before it (critical battery) included, except the Galleon handlers when the native path already ran them for this wake.
    /// The Galleon handlers can wait on the hub lock, so they go through <paramref name="dispatch"/>, off the shared SystemEvents thread.</summary>
    internal static void RunSystemEventsPeripheralResume(GalleonResumeGate gate, Action? galleon, Action? galleonDials, Action? curve, Action? aio, Action? ryujin, Action<Action> dispatch, Action? ibp = null)
    {
        var galleonDue = gate.TakeForSystemEvents();
        RunPeripheralResume(null, null, curve, aio, ryujin, ibp);
        if (galleonDue && (galleon is not null || galleonDials is not null))
            dispatch(() => RunPeripheralResume(galleon, galleonDials, curve: null, aio: null));
    }

    internal static void RunPeripheralResume(
        Action? galleon,
        Action? galleonDials,
        Action? curve,
        Action? aio,
        Action? ryujin = null,
        Action? ibp = null)
    {
        TryResume("HydroShift II Curve", curve);
        TryResume("HydroShift II", aio);
        TryResume("Ryujin", ryujin);
        TryResume("iBUYPOWER peripherals", ibp);
        // Galleon handlers take the HID I/O lock, which a stalled transfer can hold; run them last.
        TryResume("Galleon", galleon);
        TryResume("Galleon dials", galleonDials);
    }

    /// <summary>
    /// One native suspend/resume notification. Modern Standby delivers its wake only here, so a suspend arms the gate
    /// and a user-present resume (PBT_APMRESUMESUSPEND) runs the Galleon handlers off the callback thread, unless the
    /// SystemEvents resume of the same wake already took the gate. PBT_APMRESUMEAUTOMATIC comes with unattended wakes
    /// too, and a mode write reaches Windows as input, so it runs no Galleon handler.
    /// </summary>
    internal static void HandleNativePowerEvent(uint type, GalleonResumeGate gate, Action? onSuspend, Action? galleon, Action? galleonDials, Action<Action> dispatch)
    {
        if (type == NativePbtApmSuspend)
        {
            gate.Arm();
            try { onSuspend?.Invoke(); }
            catch { /* native callback must not throw */ }
        }
        else if (type == NativePbtApmResumeSuspend && (galleon is not null || galleonDials is not null) && gate.TryTakeNative())
        {
            dispatch(() => RunPeripheralResume(galleon, galleonDials, curve: null, aio: null));
        }
    }

    /// <summary>
    /// GUID_CONSOLE_DISPLAY_STATE. A Modern Standby exit turns the display on only for user input, so after a suspend a
    /// display-on retakes the Galleon when no PBT_APMRESUMESUSPEND or SystemEvents resume did; an unattended wake leaves it off.
    /// </summary>
    internal static void HandleNativeDisplayState(bool on, GalleonResumeGate gate, Action? galleon, Action? galleonDials, Action<Action> dispatch)
    {
        if (on && (galleon is not null || galleonDials is not null) && gate.TryTakeNative())
        {
            dispatch(() => RunPeripheralResume(galleon, galleonDials, curve: null, aio: null));
        }
    }

    // GUID_CONSOLE_DISPLAY_STATE data: 0 off, 1 on, 2 dimmed.
    internal const int ConsoleDisplayOn = 1;

    internal const uint NativePbtApmSuspend = 0x0004;
    internal const uint NativePbtApmResumeSuspend = 0x0007;
    internal const uint NativePbtApmResumeAutomatic = 0x0012;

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
            Interlocked.CompareExchange(ref s_nativeOwner, null, this);
            _displayWatch.Dispose();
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
            s_nativeOwner = this;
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
        try
        {
            var owner = Volatile.Read(ref s_nativeOwner);
            HandleNativePowerEvent(type, owner?._galleonResume ?? new GalleonResumeGate(), OnNativeSuspend,
                owner?._galleon is { } galleon ? galleon.OnSystemResumed : null,
                owner?._galleonDials is { } dials ? dials.OnSystemResumed : null,
                work => _ = Task.Run(work));
            if (type == NativePbtApmResumeAutomatic)
            {
                try { SystemStandbyResumed?.Invoke(); }
                catch { /* native callback must not throw */ }
            }
        }
        catch { /* native callback must not throw */ }
        return 0;
    }

    private static void OnNativeSuspend()
    {
        try { SystemSuspending?.Invoke(); }
        catch { /* native callback must not throw */ }
        try { Volatile.Read(ref s_nativeSuspendRyujin)?.OnSystemSuspending(); }
        catch { /* native callback must not throw */ }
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

/// <summary>Runs the Galleon resume once per wake across the SystemEvents resume, PBT_APMRESUMESUSPEND and display-on.</summary>
internal sealed class GalleonResumeGate
{
    private const int Idle = 0, Armed = 1, TakenByNative = 2;
    private int _state;

    /// <summary>A suspend was seen; the next native user-present signal may run the Galleon handlers.</summary>
    public void Arm() => Volatile.Write(ref _state, Armed);

    /// <summary>True once per armed suspend, for the first native user-present signal of the wake.</summary>
    public bool TryTakeNative() => Interlocked.CompareExchange(ref _state, TakenByNative, Armed) == Armed;

    /// <summary>The SystemEvents resume: true unless the native path already ran the Galleon handlers for this wake.</summary>
    public bool TakeForSystemEvents() => Interlocked.Exchange(ref _state, Idle) != TakenByNative;
}

/// <summary>A registration made once a signal completes, and never after <see cref="Dispose"/>.</summary>
internal sealed class DeferredWatch : IDisposable
{
    private readonly object _lock = new();
    private IDisposable? _watch;
    private bool _disposed;

    /// <summary>The returned task completes once <paramref name="create"/> has run or been refused.</summary>
    public Task ArmWhen(Task signal, Func<IDisposable> create) => signal.ContinueWith(_ =>
    {
        lock (_lock)
        {
            if (_disposed) return;
            try { _watch = create(); }
            catch (Exception ex) { ServiceLog.Warn($"[power-events] deferred watch registration failed: {ex.Message}"); }
        }
    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _watch?.Dispose();
            _watch = null;
        }
    }
}
