using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Peripherals.LianLi;

public sealed class LianLiHub : IDisposable
{
    private readonly object _lock = new();
    private readonly byte[] _colorReport = new byte[LianLiProtocol.OutputReportSize];
    private IHidDevice? _device;
    private LianLiFanProfile _profile = LianLiFanProfiles.Default;
    private volatile string _modelName = "";
    private bool _disposed;
    private int _resumeEpoch;

    public LianLiHub(string deviceId = LianLiHubSet.PrimaryId)
    {
        DeviceId = deviceId;
        Trace = new LianLiWireTrace(deviceId);
    }

    /// <summary>Service-log trace of the writes an SL V1 or V2 hub receives; idle for other families.</summary>
    public LianLiWireTrace Trace { get; }

    /// <summary>Hub id: the device id prefix of its zones and cooling channels.</summary>
    public string DeviceId { get; }

    /// <summary>HID path of the attached device; empty while detached.</summary>
    public string AttachedPath { get; private set; } = "";

    /// <summary>The hub pinned to this slot is on the bus, attached or not: one whose Nexus Control is off stays listed so it can be turned back on.</summary>
    public bool Present
    {
        get => Volatile.Read(ref _present);
        set => Volatile.Write(ref _present, value);
    }
    private bool _present;

    public LianLiState State { get; } = new();

    /// <summary>Minimum time between the starts of two hub writes, zero for none; the SL V2 drops a command that follows another too closely.</summary>
    public int MinWriteGapMs
    {
        get => Volatile.Read(ref _minWriteGapMs);
        set => Volatile.Write(ref _minWriteGapMs, value);
    }
    private int _minWriteGapMs;
    private long _lastWriteTs;

    // Caller holds _lock. Waits on a monotonic clock, since Thread.Sleep lasts as long as the process timer resolution allows.
    private void Pace()
    {
        var gap = MinWriteGapMs;
        if (gap <= 0)
        {
            return;
        }
        var until = _lastWriteTs + gap * Stopwatch.Frequency / 1000;
        while (true)
        {
            var left = until - Stopwatch.GetTimestamp();
            if (left <= 0) break;
            if (left > 3 * Stopwatch.Frequency / 1000) Thread.Sleep(1);
            else Thread.Yield();
        }
        _lastWriteTs = Stopwatch.GetTimestamp();
    }

    public bool IsConnected => State.IsConnected;

    /// <summary>Bumped on every system resume: the hub's commanded lighting and fan modes do not survive sleep, so readers re-send them when it moves.</summary>
    public int ResumeEpoch => Volatile.Read(ref _resumeEpoch);

    public void OnSystemResumed() => Interlocked.Increment(ref _resumeEpoch);

    /// <summary>Short model name for the attached device, or empty when not connected.</summary>
    public string ModelName => _modelName;

    /// <summary>Layout + register profile of the attached hub; the SL-Infinity row while detached.</summary>
    public LianLiFanProfile Profile
    {
        get { lock (_lock) { return _profile; } }
    }

    /// <param name="path">The enumerated HID path the device was opened from; the handle's own path when omitted.</param>
    public void Attach(IHidDevice device, LianLiFanProfile profile, string? path = null)
    {
        lock (_lock)
        {
            var traced = profile.Family is LianLiFanFamily.SlV2 or LianLiFanFamily.Sl;
            _device = traced ? new TracingHidDevice(device, Trace) : device;
            _profile = profile;
            AttachedPath = path ?? device.Path;
            _modelName = profile.ModelName ?? "";
            State.IsConnected = true;
            if (traced)
            {
                Trace.BeginAttachWindow();
            }
        }
    }

    public void Detach()
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = null;
            AttachedPath = "";
            _profile = LianLiFanProfiles.Default;
            _modelName = "";
            State.FirmwareVersion = "";
            State.IsConnected = false;
            MinWriteGapMs = 0;
            Trace.Reset();
        }
    }

    public bool SetQuantity(int port, int qty)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildSetQuantity(_profile, port, qty));
        }
    }

    public bool SetReleaseMode(int port)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildReleaseMode(port, _profile.ManualRegister));
        }
    }

    public bool SetSpeed(int port, int duty)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            // Mode write then duty write: firmware drops the duty byte if it arrives
            // before the manual-mode transition settles (FanControl.LianLi / L-Connect 3).
            if (!_device.SetFeature(LianLiProtocol.BuildManualMode(port, _profile.ManualRegister))) return false;
            Thread.Sleep(LianLiProtocol.FanCommandSettleMs);
            if (!_device.SetFeature(LianLiProtocol.BuildSetSpeed(port, duty, _profile.FlooredDuty))) return false;
            State.Duty[port] = duty;
            return true;
        }
    }

    /// <summary>
    /// Refresh the duty on a port already in manual mode - the speed write only,
    /// no manual-mode re-entry and no settle. Re-entering manual mode resets the
    /// fan to its default, so the periodic re-assert must not call <see
    /// cref="SetSpeed"/> (which re-enters): that pins the fan at its default and
    /// the duty never takes. Use this for re-assertion; use SetSpeed to first
    /// take a port off mobo PWM.
    /// </summary>
    public bool SetDuty(int port, int duty)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            if (!_device.SetFeature(LianLiProtocol.BuildSetSpeed(port, duty, _profile.FlooredDuty))) return false;
            State.Duty[port] = duty;
            return true;
        }
    }

    // Pads a short E0 command into the OutputReportSize scratch buffer and sends
    // it interrupt-OUT. Caller holds _lock.
    private bool WriteCommand(ReadOnlySpan<byte> command)
    {
        // Feature report, matching L-Connect's SetEffectSetting. Same reason as
        // SendColorData: the interrupt-OUT path does not reach the LEDs.
        return _device!.SetFeature(command);
    }

    // Output-report scratch for the per-frame start/commit commands. Kept
    // separate from _colorReport so a command never clobbers an in-flight frame.
    private readonly byte[] _cmdReport = new byte[LianLiProtocol.OutputReportSize];

    /// <summary>
    /// Per-frame "start" announcing the port + fan count before its color push:
    /// the family's quantity command. The firmware applies the streamed colors
    /// per frame only when each push is framed by this start; without it the
    /// panel re-renders on its own slow internal cadence (~0.6 Hz).
    /// </summary>
    public bool SendStartAction(int port, int fans)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildSetQuantity(_profile, port, fans));
        }
    }

    public bool SendColorData(int ch, ReadOnlySpan<byte> leds)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            LianLiProtocol.WriteColorData(_colorReport, ch, leds);
            // SL-Infinity colours stay on the control pipe its lighting was
            // verified over; the SL v1 takes them on interrupt-OUT.
            return _profile.ColorViaInterruptOut
                ? _device.Write(_colorReport)
                : _device.SetOutputReport(_colorReport);
        }
    }

    /// <summary>
    /// Per-channel commit applying the just-streamed colors (STATIC_COLOR). Sent
    /// as an OUTPUT report (matches OpenRGB SendCommitAction); a feature-report
    /// commit applies, but only on the firmware's slow internal cadence.
    /// </summary>
    public bool SendEffectCommit(int ch) =>
        SendModeCommit(ch, LianLiProtocol.EffectStatic, LianLiProtocol.SpeedDefault,
            LianLiProtocol.DirectionDefault, LianLiProtocol.BrightnessDefault);

    /// <summary>
    /// Commit a firmware effect on channel ch. E0 (0x10|ch) effect speed dir
    /// brightness, OUTPUT report. Firmware-generated modes (rainbow, breathing,
    /// etc.) animate on-chip from this single commit - no per-LED streaming.
    /// </summary>
    public bool SendModeCommit(int ch, byte effect, byte speed, byte dir, byte brightness)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return WriteCommand(LianLiProtocol.BuildEffectCommit(ch, effect, speed, dir, brightness));
        }
    }

    /// <summary>
    /// Latches the just-committed effect settings. L-Connect sends this once
    /// after applying every port, and speed/brightness changes do not take on
    /// the hardware without it.
    /// </summary>
    public bool SendStopMerge()
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildStopMerge());
        }
    }

    public bool SendMergeOrder(IReadOnlyList<int> order)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildMergeOrder(order));
        }
    }

    /// <summary>
    /// Motherboard ARGB sync on or off. Off alone does not hand the ports back:
    /// the hub keeps playing its ARGB input until every channel takes a commit
    /// and the frame latches, the sequence L-Connect sends after it (seen on
    /// camera, SL-Infinity fw 1.4).
    /// </summary>
    public bool SendArgbSync(bool on)
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            if (!_device.SetFeature(LianLiProtocol.BuildArgbSync(_profile, on))) return false;
            if (on) return true;
            var ok = true;
            for (var ch = LianLiProtocol.PortCount * _profile.ChannelsPerPort - 1; ch >= 0; ch--)
            {
                LianLiProtocol.WriteColorData(_colorReport, ch, ReadOnlySpan<byte>.Empty);
                ok &= _profile.ColorViaInterruptOut ? _device.Write(_colorReport) : _device.SetOutputReport(_colorReport);
                ok &= WriteCommand(LianLiProtocol.BuildEffectCommit(ch, LianLiProtocol.EffectStatic,
                    LianLiProtocol.SpeedDefault, LianLiProtocol.DirectionDefault, LianLiProtocol.BrightnessDefault));
            }
            return ok && _device.SetFeature(LianLiProtocol.BuildFrameSync(_profile));
        }
    }

    public bool SendFrameSync()
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            return _device.SetFeature(LianLiProtocol.BuildFrameSync(_profile));
        }
    }

    /// <summary>Reads the firmware version into <see cref="LianLiState.FirmwareVersion"/>; false when the hub gave no valid reply. <paramref name="familyId"/> is the family byte the hub reports.</summary>
    public bool ReadFirmwareVersion(out byte familyId)
    {
        familyId = 0;
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            if (!_device.SetFeature(LianLiProtocol.BuildFirmwarePrimer())) return false;
            Span<byte> buf = stackalloc byte[LianLiProtocol.InputReportSize];
            buf[0] = LianLiProtocol.ReportId;
            if (!_device.GetInputReport(buf)) return false;
            if (!LianLiProtocol.TryDecodeFirmware(buf, _profile.Family, out var version, out familyId)) return false;
            State.FirmwareVersion = version;
            return true;
        }
    }

    public bool ReadRpm()
    {
        lock (_lock)
        {
            if (_device == null) return false;
            Pace();
            if (!_device.SetFeature(LianLiProtocol.BuildRpmPrimer())) return false;
            Span<byte> buf = stackalloc byte[LianLiProtocol.InputReportSize];
            buf[0] = LianLiProtocol.ReportId;
            if (!_device.GetInputReport(buf)) return false;
            for (var i = 0; i < LianLiProtocol.PortCount; i++)
            {
                var rpm = LianLiProtocol.DecodeRpm(buf, i, _profile.RpmOffset);
                if (rpm >= 0)
                {
                    State.Rpm[i] = rpm;
                }
            }
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _device?.Dispose();
            _device = null;
        }
    }
}
