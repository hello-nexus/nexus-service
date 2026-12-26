using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Hyte.SmartHub;

/// <summary>
/// Background poller for the SmartHub. Mirrors
/// <see cref="Nexus.Service.Peripherals.Hyte.MiniHub.MiniHubHeartbeatWorker"/>.
/// Jobs: (a) keep trying to open the port until the device shows up,
/// (b) read the firmware version once on first connect, (c) make sure the
/// hub's onboard LED animation is ENABLED after a (re)connect: the flag is
/// flash-persisted (<c>FF CC 07</c> sets <c>Default_Off_FW_Animation</c> and
/// saves it), and streaming suppresses the animation anyway - every LED
/// frame resets the hub's 5 s <c>ARGB_NO_Activity</c> counter, and only when
/// that expires does the animation resume. (d) poll the per-channel tach + enabled state so the cooling
/// page shows live RPM and only surfaces populated ports, (e) assert fan
/// duty on (re)connect and RE-ASSERT it every tick: the firmware runs a
/// 5-second watchdog fed only by <c>FF CC 02</c> fan writes
/// (<c>USB_NO_Activity_Time = 50</c> × 100 ms in the Control_box source) -
/// when it expires the hub reloads <c>Default_FAN_Percent</c> from flash and
/// re-applies it to ALL four ports, silently undoing any one-shot duty.
/// This is why HYTE's legacy agent rewrites every port every second.
/// </summary>
public sealed class SmartHubHeartbeatWorker : BackgroundService
{
    /// <summary>
    /// Duty written to ports with no saved manual speed and no curve binding.
    /// The firmware's own fallback is the flash-saved <c>Default_FAN_Percent</c>
    /// (60% when flash is erased); without host writes the watchdog holds
    /// every port there forever.
    /// </summary>
    private const int DefaultDutyPercent = 50;

    private readonly SmartHubHub _hub;
    private readonly HardwarePresence _presence;
    private readonly IConfigStore _config;
    private readonly SmartHubCoolingProvider _cooling;
    private readonly DeviceControlGate _gate;
    private readonly FeatureGates _gates;
    private bool _animationEnabledAsserted;
    private bool _initialDutyAsserted;
    private readonly HubSkipLog _skipLog = new("smarthub");
    private int _tickCount;
    private const int TraceEveryNTicks = 15; // every ~30 s with the 2 s timer

    public SmartHubHeartbeatWorker(SmartHubHub hub, HardwarePresence presence, IConfigStore config, SmartHubCoolingProvider cooling, DeviceControlGate gate, FeatureGates? gates = null)
    {
        _gates = gates ?? FeatureGates.AllEnabled;
        _hub = hub;
        _presence = presence;
        _config = config;
        _cooling = cooling;
        _gate = gate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex) { Console.Error.WriteLine($"[smarthub-heartbeat] tick exception: {ex.GetType().Name}: {ex.Message}"); }
            try { if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break; }
            catch (OperationCanceledException) { break; }
        }
        _hub.Disconnect();
    }

    public void Tick()
    {
        if (!_gate.IsEnabled(SmartHubHub.DeviceType))
        {
            _skipLog.Note("smart-hub control is off");
            if (_hub.IsConnected) _hub.Disconnect();
            return;
        }

        // Skip silently when disconnected and no SmartHub is on the bus; stay live
        // while connected so an unplug is still handled.
        if (_hub.IsConnected || _presence.UsbPresent(SmartHubProtocol.VendorId, SmartHubProtocol.ProductId))
        {
            _skipLog.MarkPresent();
        }
        else
        {
            _skipLog.NoteAbsent("no SmartHub on the USB bus");
            return;
        }

        var connectedBefore = _hub.IsConnected;
        if (!_hub.EnsureConnected())
        {
            _skipLog.Note("reconnect failed, retrying every tick");
            _animationEnabledAsserted = false;
            _initialDutyAsserted = false;
            return;
        }
        _skipLog.Note(null);
        if (!connectedBefore) { _initialDutyAsserted = false; _animationEnabledAsserted = false; }

        // First connect ⇒ read FW version. Cheap; no-op once populated.
        if (!connectedBefore || string.IsNullOrEmpty(_hub.State.FirmwareVersion))
        {
            _hub.PollFirmwareVersion();
        }

        // Once per connect, and only written when the readback says OFF: the
        // write is a flash erase + program on the hub whatever the byte, so a
        // hub only ever takes it once. Older nexus builds left this OFF, which
        // is why a hub that has seen one of them never falls back on its own.
        if (!_animationEnabledAsserted && _hub.ReadFirmwareAnimation(out var animationOn))
        {
            if (animationOn)
            {
                _animationEnabledAsserted = true;
            }
            else if (_hub.SetFirmwareAnimation(on: true))
            {
                _animationEnabledAsserted = true;
                ServiceLog.Info("[smarthub] firmware animation was disabled in flash; re-enabled");
            }
        }

        // Cooling off: no duty writes, so the hub's watchdog expires and it
        // runs its own flash-default duty. Re-armed so a later switch-on
        // restores the saved speeds.
        if (!_gates.Cooling)
            _initialDutyAsserted = false;
        else if (!_initialDutyAsserted)
            _initialDutyAsserted = ApplyInitialDuty();
        else
            ReassertDuty();

        var pollOk = _hub.PollChannelInfo();
        if (++_tickCount % TraceEveryNTicks == 1)
        {
            var s = _hub.State;
            ServiceLog.Info(
                $"[smarthub-cooling] poll#{_tickCount} ok={pollOk} serial={s.Serial} " +
                $"fans=[{string.Join(",", FanSummaries(s))}]");
        }
    }

    /// <summary>
    /// Bring every PWM port off the firmware's 100% power-on default: restore
    /// the user's saved manual speed where one exists (so it survives a service
    /// restart), otherwise write <see cref="DefaultDutyPercent"/>. Curve-bound
    /// ports are skipped - <see cref="CurveEngine"/> drives those within a tick.
    /// Returns false (retry next tick) if any write fails.
    /// The saved-speed write overlaps CurveEngine's manual replay (same value,
    /// harmless) but is kept: the replay writes nothing to ports WITHOUT a
    /// saved entry, so only this pass takes them off the 100% default, and
    /// only this pass seeds the SeenFan presence latch.
    /// </summary>
    private bool ApplyInitialDuty()
    {
        var serial = _hub.State.Serial;
        if (string.IsNullOrEmpty(serial)) return false;

        var manual = _config.Load().Cooling.ManualSpeeds;
        var curveBound = CurveModes.BoundFanIds(_config);
        var ok = true;
        var restored = 0;
        for (var ch = 0; ch < SmartHubProtocol.FanChannelCount; ch++)
        {
            var id = SmartHubCoolingProvider.FanId(serial, ch);
            var hasSaved = manual.TryGetValue(id, out var saved);
            // A saved manual speed or a curve binding means the user set this
            // port up - seed the presence latch so a fan parked at 0% duty
            // doesn't vanish from the cooling page across a restart (the tach
            // reads 0 and would never latch on its own).
            if (hasSaved || curveBound.Contains(id)) _hub.State.Fans[ch].SeenFan = true;
            if (curveBound.Contains(id)) continue; // CurveEngine drives these within a tick
            if (hasSaved)
            {
                if (_cooling.RestoreManualSpeed(id, saved)) restored++;
                else ok = false;
            }
            else
            {
                ok &= _hub.WriteFanSpeed(ch, DefaultDutyPercent);
            }
        }
        if (ok) ServiceLog.Info($"[smarthub-cooling] initial duty asserted (default={DefaultDutyPercent}%, restored {restored} saved manual speed(s))");
        return ok;
    }

    /// <summary>
    /// Rewrite each host-commanded port's last duty every tick (2 s, well
    /// inside the firmware's 5 s watchdog) so the hub never falls back to its
    /// flash default. Curve-bound ports also get fresh writes from
    /// <see cref="CurveEngine"/> every second; the duplicate here is harmless
    /// (6 bytes/port) and keeps the watchdog fed between curve ticks. Ports
    /// nothing has driven yet (curve bound but stalled) are skipped - their
    /// State duty is still 0, and feeding the watchdog 0% would defeat the
    /// firmware's own flash-default fallback.
    /// </summary>
    private void ReassertDuty()
    {
        var serial = _hub.State.Serial;
        foreach (var fan in _hub.State.Fans)
        {
            _hub.ReassertFanSpeed(fan.Index, () => !_cooling.IsSoftwareControlled(SmartHubCoolingProvider.FanId(serial, fan.Index)));
        }
    }

    private static System.Collections.Generic.IEnumerable<string> FanSummaries(SmartHubState s)
    {
        foreach (var f in s.Fans)
            yield return $"ch{f.Index}:en={f.Enabled},rpm={f.Rpm},duty={f.Duty}";
    }
}
