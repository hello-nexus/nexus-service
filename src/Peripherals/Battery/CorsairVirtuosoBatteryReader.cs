using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Battery and charging state of a Corsair Virtuoso SE headset, read through its USB dongle. One shared handle on the
/// vendor collection of interface 4 only, found by vendor, product and interface before anything is opened, so no other
/// Corsair device and no other interface of the dongle is touched. Get requests go out one at a time, at attach and on
/// a fixed cadence; charging also arrives as unsolicited events. Driven by <see cref="Step"/> from one thread.
/// </summary>
public sealed class CorsairVirtuosoBatteryReader : IBatteryReader
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    private const string Log = "corsair";
    private const int ConfirmGapMs = 1000;
    private const int MaxReadsPerProperty = 3;
    private const int IdleMs = 10_000;
    private const int EventReadMs = 1000;
    private const int MinWakeGapMs = 30_000;
    // The dongle re-enumerates around headset power changes and the first reads after a reopen often go unanswered.
    private const int FastRetryWindowMs = 5 * 60_000;
    private const int FastRetryMs = 30_000;
    private const int OtherReportLogCap = 20;

    private readonly IHidEnumerator _hid;
    private readonly PeripheralBatteryStore _store;
    private readonly PeripheralBatteryLog _log;
    private readonly Func<int, bool> _usbPresent;
    private readonly Func<long> _nowMs;
    private readonly Action<int> _sleep;
    private readonly AgreeingReadFilter _battery = new();
    private readonly AgreeingReadFilter _charging = new();
    private readonly FailureBackoff _backoff = new();
    private readonly byte[] _buffer = new byte[256];
    private IHidDevice? _device;
    private int _outLength;
    private bool _wasAbsent;
    private long _nextPollMs;
    private long _lastPollMs;
    private bool _quiet;
    private long _fastRetryUntilMs;
    private PeripheralBatteryState? _state;
    private int _otherReports;

    public CorsairVirtuosoBatteryReader(IHidEnumerator hid, PeripheralBatteryStore store, PeripheralBatteryLog log, Func<int, bool> usbPresent)
        : this(hid, store, log, usbPresent, () => Environment.TickCount64, Thread.Sleep)
    {
    }

    internal CorsairVirtuosoBatteryReader(
        IHidEnumerator hid,
        PeripheralBatteryStore store,
        PeripheralBatteryLog log,
        Func<int, bool> usbPresent,
        Func<long> nowMs,
        Action<int> sleep)
    {
        _hid = hid;
        _store = store;
        _log = log;
        _usbPresent = usbPresent;
        _nowMs = nowMs;
        _sleep = sleep;
    }

    public bool IsOpen => _device is not null;

    /// <summary>One unit of work. Returns how long the caller should wait before the next step (zero when this one already waited on the device).</summary>
    public TimeSpan Step()
    {
        var now = _nowMs();
        if (!_usbPresent(CorsairVirtuosoProtocol.ProductId))
        {
            if (_device is not null)
            {
                Detach("dongle no longer present", failure: false);
            }
            // The idle identity means the dongle is plugged in with the headset off, so the headset is listed even if never read.
            var idle = _usbPresent(CorsairVirtuosoProtocol.IdleProductId);
            SetState(PeripheralBatteryState.Off, create: idle, idle ? $"dongle idle (1B1C:{CorsairVirtuosoProtocol.IdleProductId:X4})" : "dongle absent");
            _wasAbsent = true;
            return TimeSpan.FromMilliseconds(IdleMs);
        }
        if (_wasAbsent)
        {
            // The dongle arrived again: a fresh start, whatever happened before.
            _wasAbsent = false;
            _backoff.Reset();
        }
        if (_device is null)
        {
            if (!_backoff.Due(now))
            {
                return TimeSpan.FromMilliseconds(IdleMs);
            }
            if (!TryOpen())
            {
                NoteFailure("open failed");
                return TimeSpan.FromMilliseconds(IdleMs);
            }
            _nextPollMs = now;
        }
        if (now >= _nextPollMs)
        {
            PollCycle();
            return TimeSpan.Zero;
        }
        ReadEvents((int)Math.Min(EventReadMs, _nextPollMs - now));
        return TimeSpan.Zero;
    }

    /// <summary>Closes the handle and drops the headset from the store (kill switch, shutdown); the only path that removes it.</summary>
    public void Shutdown()
    {
        _backoff.Reset();
        _wasAbsent = false;
        if (_device is not null)
        {
            _device.Dispose();
            _device = null;
            _log.Write(Log, "handle closed: reader stopped");
        }
        if (_store.Contains(CorsairVirtuosoProtocol.DeviceKey))
        {
            _store.Remove(CorsairVirtuosoProtocol.DeviceKey);
            _log.Write(Log, "store: headset removed (reader stopped)");
        }
        _state = null;
    }

    // Keeps the headset listed with a state instead of dropping it; creates the entry only when asked to.
    private void SetState(PeripheralBatteryState state, bool create, string why)
    {
        if (!_store.Contains(CorsairVirtuosoProtocol.DeviceKey))
        {
            if (!create)
            {
                return;
            }
            _store.Update(PeripheralBatteryStore.SourceCorsair, CorsairVirtuosoProtocol.DeviceKey, CorsairVirtuosoProtocol.ProductName, state: state);
            _log.Write(Log, $"store: headset created as {state} ({why})");
            _state = state;
            return;
        }
        if (_state == state)
        {
            return;
        }
        _store.MarkState(CorsairVirtuosoProtocol.DeviceKey, state);
        _log.Write(Log, $"store: headset {(_state?.ToString() ?? "unknown")} -> {state} ({why})");
        _state = state;
    }

    private void NoteFailure(string what)
    {
        if (_backoff.RecordFailure(_nowMs()))
        {
            _log.Write(Log, $"{what}: {FailureBackoff.MaxFailures} failures in a row, giving up until the dongle is plugged in again or the switch is toggled");
        }
        else
        {
            _log.Write(Log, $"{what}: failure {_backoff.Failures}, next attempt in {(_backoff.NextAttemptMs - _nowMs()) / 1000} s");
        }
    }

    private bool TryOpen()
    {
        const int pid = CorsairVirtuosoProtocol.ProductId;
        var info = _hid.Find(CorsairVirtuosoProtocol.VendorId, pid, CorsairVirtuosoProtocol.InterfaceMarker)
            .FirstOrDefault(i => i.UsagePage == CorsairVirtuosoProtocol.VendorUsagePage && i.OutputReportByteLength > 0);
        if (info is null)
        {
            _log.Write(Log, $"1B1C:{pid:X4} present but no vendor collection with an output report on the command interface");
            return false;
        }
        var device = _hid.Open(info.Path, forInput: true);
        if (device is null)
        {
            _log.Write(Log, $"1B1C:{pid:X4} vendor collection open failed (held exclusively by another app?)");
            return false;
        }
        _device = device;
        _outLength = info.OutputReportByteLength;
        _battery.Reset();
        _charging.Reset();
        _quiet = false;
        _fastRetryUntilMs = _nowMs() + FastRetryWindowMs;
        _log.Write(Log, $"matched 1B1C:{pid:X4} command interface, vendor page, in={info.InputReportByteLength} out={info.OutputReportByteLength}, shared handle opened");
        return true;
    }

    private void Detach(string reason, bool failure)
    {
        _device?.Dispose();
        _device = null;
        _log.Write(Log, $"handle closed: {reason}");
        SetState(failure ? PeripheralBatteryState.Unavailable : PeripheralBatteryState.Off, create: false, reason);
        if (failure)
        {
            NoteFailure(reason);
        }
    }

    private void PollCycle()
    {
        var now = _nowMs();
        _lastPollMs = now;
        _nextPollMs = now + (long)PollInterval.TotalMilliseconds;
        var level = ReadProperty(CorsairVirtuosoProtocol.PropBattery, _battery);
        if (_device is null)
        {
            return;
        }
        if (level is CorsairVirtuosoProtocol.Verdict.NoReply or CorsairVirtuosoProtocol.Verdict.BadStatus)
        {
            _quiet = true;
            if (now < _fastRetryUntilMs)
            {
                _nextPollMs = now + FastRetryMs;
            }
            SetState(PeripheralBatteryState.Asleep, create: true, $"no usable battery reply ({level})");
            _log.Write(Log, $"next poll in {(_nextPollMs - now) / 1000} s or when the dongle reports activity");
            return;
        }
        _quiet = false;
        if (level == CorsairVirtuosoProtocol.Verdict.Accepted)
        {
            ReadProperty(CorsairVirtuosoProtocol.PropCharging, _charging);
        }
    }

    // One property, repeated until two reads agree or the attempts run out. Returns the verdict of the last read.
    private CorsairVirtuosoProtocol.Verdict ReadProperty(byte property, AgreeingReadFilter filter)
    {
        var last = CorsairVirtuosoProtocol.Verdict.NoReply;
        for (var attempt = 0; attempt < MaxReadsPerProperty && _device is not null; attempt++)
        {
            var outcome = Exchange(property);
            last = outcome.Verdict;
            if (outcome.Verdict != CorsairVirtuosoProtocol.Verdict.Accepted)
            {
                return last;
            }
            // Any accepted read means the headset is awake, whether or not the value changed.
            SetState(PeripheralBatteryState.Connected, create: false, "reply accepted");
            var published = filter.Offer(outcome.Value, out var needsConfirm);
            if (published is { } value)
            {
                Publish(property, value);
            }
            if (!needsConfirm)
            {
                return last;
            }
            _sleep(ConfirmGapMs);
        }
        return last;
    }

    private void Publish(byte property, int value)
    {
        if (property == CorsairVirtuosoProtocol.PropBattery)
        {
            _store.Update(PeripheralBatteryStore.SourceCorsair, CorsairVirtuosoProtocol.DeviceKey, CorsairVirtuosoProtocol.ProductName, percent: value / 10f);
            _state = PeripheralBatteryState.Connected;
            _log.Write(Log, $"battery {value / 10f:F1}% ({value} per-mille) published");
            return;
        }
        var charging = CorsairVirtuosoProtocol.Charging(value);
        _store.Update(PeripheralBatteryStore.SourceCorsair, CorsairVirtuosoProtocol.DeviceKey, CorsairVirtuosoProtocol.ProductName, charging: charging);
        _state = PeripheralBatteryState.Connected;
        _log.Write(Log, $"charging value {value} published as {(charging is null ? "unchanged (unknown value)" : charging.Value ? "charging" : "discharging")}");
    }

    private CorsairVirtuosoProtocol.Outcome Exchange(byte property)
    {
        var device = _device!;
        Drain(device);
        var request = CorsairVirtuosoProtocol.GetProperty(property, _outLength);
        var start = _nowMs();
        if (!device.Write(request))
        {
            Detach("write failed", failure: true);
            return new CorsairVirtuosoProtocol.Outcome(CorsairVirtuosoProtocol.Verdict.NoReply, 0);
        }
        var window = new List<(byte[] Report, long AtMs)>();
        while (_device is not null)
        {
            var left = CorsairVirtuosoProtocol.ReplyWindowMs - (_nowMs() - start);
            if (left <= 0)
            {
                break;
            }
            var read = device.Read(_buffer, (int)left);
            if (read < 0)
            {
                Detach("read failed", failure: true);
                return new CorsairVirtuosoProtocol.Outcome(CorsairVirtuosoProtocol.Verdict.NoReply, 0);
            }
            if (read == 0)
            {
                continue;
            }
            var report = _buffer.AsSpan(0, read).ToArray();
            if (report[0] == CorsairVirtuosoProtocol.EventReportId)
            {
                HandleUnsolicited(report);
                continue;
            }
            window.Add((report, _nowMs() - start));
        }
        if (_device is not null)
        {
            _backoff.RecordSuccess();
        }
        var outcome = CorsairVirtuosoProtocol.Evaluate(property, window);
        var raw = window.Count == 0 ? "none" : string.Join(" | ", window.Select(w => Convert.ToHexString(w.Report.AsSpan(0, Math.Min(6, w.Report.Length)))));
        _log.Write(Log, $"get 0x{property:X2}: {outcome.Verdict} value {outcome.Value}, replies {raw}");
        return outcome;
    }

    // Leaves out whatever queued before our request, keeping the events among it.
    private void Drain(IHidDevice device)
    {
        for (var i = 0; i < 64; i++)
        {
            var read = device.Read(_buffer, 0);
            if (read <= 0)
            {
                return;
            }
            HandleUnsolicited(_buffer.AsSpan(0, read).ToArray());
        }
    }

    private void ReadEvents(int timeoutMs)
    {
        var device = _device;
        if (device is null)
        {
            return;
        }
        var read = device.Read(_buffer, timeoutMs);
        if (read < 0)
        {
            Detach("read failed", failure: true);
            return;
        }
        if (read > 0)
        {
            HandleUnsolicited(_buffer.AsSpan(0, read).ToArray());
        }
    }

    private void HandleUnsolicited(byte[] report)
    {
        if (CorsairVirtuosoProtocol.ChargingEventValue(report) is { } value)
        {
            var charging = CorsairVirtuosoProtocol.Charging(value);
            _log.Write(Log, $"event charging value {value}");
            if (charging is { } known)
            {
                _charging.Force(value);
                _store.Update(PeripheralBatteryStore.SourceCorsair, CorsairVirtuosoProtocol.DeviceKey, CorsairVirtuosoProtocol.ProductName, charging: known);
                _state = PeripheralBatteryState.Connected;
            }
            Wake();
            return;
        }
        if (report.Length > 0 && report[0] == CorsairVirtuosoProtocol.EventReportId)
        {
            if (_otherReports++ < OtherReportLogCap)
            {
                _log.Write(Log, $"event report 03 property 0x{(report.Length > 3 ? report[3] : 0):X2} ignored");
            }
            Wake();
        }
    }

    // A headset that was quiet has just said something, so ask for the level again soon.
    private void Wake()
    {
        var now = _nowMs();
        if (_quiet && now - _lastPollMs >= MinWakeGapMs)
        {
            _nextPollMs = now + 2000;
        }
    }
}
