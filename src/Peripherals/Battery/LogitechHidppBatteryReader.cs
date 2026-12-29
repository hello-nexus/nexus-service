using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Battery of the devices paired to one Logitech Lightspeed receiver, over HID++ 2.0 on the receiver's long collection,
/// under our own software id beside G HUB and OpenRGB. Each paired device index is asked for its battery features once,
/// then polled on a fixed cadence. Unified battery (0x1004) publishes percent and charging. Voltage-only (0x1001)
/// devices publish nothing: their millivolts go to the log only. A device that does not answer is left alone until
/// the next scheduled poll, so asking never keeps it awake. Driven by <see cref="Step"/> from one thread.
/// </summary>
public sealed class LogitechHidppBatteryReader : IBatteryReader
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    private const string Log = "logitech";
    private const int ReplyTimeoutMs = 500;
    private static readonly long EmptySlotRetryMs = (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
    private const int IdleMs = 10_000;
    private const int EventReadMs = 500;

    private sealed class Slot
    {
        public byte Index;
        public bool Discovered;
        public bool HasBattery;
        public byte Unified;
        public byte Voltage;
        public string Name = "";
        public string Key = "";
        public long NextActionMs;
        /// <summary>The feature indexes are stale or doubtful: look them up again before the next poll.</summary>
        public bool Rediscover;
        /// <summary>This slot has answered before, so a miss is a sleeping device, not an empty slot.</summary>
        public bool Known;
        /// <summary>The last failure line written for this slot; the same line is not written twice in a row.</summary>
        public string LastFailure = "";
    }

    private readonly int _productId;
    private readonly IHidEnumerator _hid;
    private readonly PeripheralBatteryStore _store;
    private readonly PeripheralBatteryLog _log;
    private readonly Func<int, bool> _usbPresent;
    private readonly Func<long> _nowMs;
    private readonly Slot[] _slots;
    private readonly byte[] _buffer = new byte[64];
    private IHidDevice? _device;
    private string? _serial;
    private readonly FailureBackoff _backoff = new();
    private bool _wasAbsent;

    public LogitechHidppBatteryReader(int productId, IHidEnumerator hid, PeripheralBatteryStore store, PeripheralBatteryLog log, Func<int, bool> usbPresent)
        : this(productId, hid, store, log, usbPresent, () => Environment.TickCount64)
    {
    }

    internal LogitechHidppBatteryReader(int productId, IHidEnumerator hid, PeripheralBatteryStore store, PeripheralBatteryLog log, Func<int, bool> usbPresent, Func<long> nowMs)
    {
        _productId = productId;
        _hid = hid;
        _store = store;
        _log = log;
        _usbPresent = usbPresent;
        _nowMs = nowMs;
        _slots = Enumerable.Range(1, LogitechHidppBatteryProtocol.MaxDeviceIndex).Select(i => new Slot { Index = (byte)i }).ToArray();
    }

    public bool IsOpen => _device is not null;

    private string Tag => $"{Log} {_productId:X4}";

    /// <summary>One unit of work. Returns how long the caller should wait before the next step (zero when this one already waited on the device).</summary>
    public TimeSpan Step()
    {
        var now = _nowMs();
        if (!_usbPresent(_productId))
        {
            if (_device is not null)
            {
                Detach("receiver no longer present", failure: false);
            }
            _wasAbsent = true;
            return TimeSpan.FromMilliseconds(IdleMs);
        }
        if (_wasAbsent)
        {
            // The receiver arrived again: a fresh start, whatever happened before.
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
        }
        var worked = false;
        foreach (var slot in _slots)
        {
            if (_device is null)
            {
                return TimeSpan.Zero;
            }
            if (!HasWork(slot) || _nowMs() < slot.NextActionMs)
            {
                continue;
            }
            worked = true;
            if (!slot.Discovered || slot.Rediscover)
            {
                Discover(slot);
            }
            else
            {
                Poll(slot);
            }
        }
        if (!worked && _device is not null)
        {
            var next = _slots.Where(HasWork).Select(s => s.NextActionMs).DefaultIfEmpty(_nowMs() + EventReadMs).Min();
            ReadEvents((int)Math.Clamp(next - _nowMs(), 1, EventReadMs));
        }
        return TimeSpan.Zero;
    }

    // A discovered slot without a battery has nothing left to ask. Counting it as due would return from Step without any I/O, so the caller would spin.
    private static bool HasWork(Slot slot) => !slot.Discovered || slot.Rediscover || slot.HasBattery;

    /// <summary>Closes the handle and drops this receiver's devices from the store (kill switch, shutdown).</summary>
    public void Shutdown()
    {
        _backoff.Reset();
        _wasAbsent = false;
        if (_device is not null)
        {
            Detach("reader stopped", failure: false);
        }
    }

    private void NoteFailure(string what)
    {
        if (_backoff.RecordFailure(_nowMs()))
        {
            _log.Write(Tag, $"{what}: {FailureBackoff.MaxFailures} failures in a row, giving up until the receiver is plugged in again or the switch is toggled");
        }
        else
        {
            _log.Write(Tag, $"{what}: failure {_backoff.Failures}, next attempt in {(_backoff.NextAttemptMs - _nowMs()) / 1000} s");
        }
    }

    private bool TryOpen()
    {
        var info = _hid.Find(LogitechHidppBatteryProtocol.VendorId, _productId)
            .FirstOrDefault(i => LogitechHidppBatteryProtocol.IsLongCollection(i.UsagePage, i.Usage, i.OutputReportByteLength));
        if (info is null)
        {
            _log.Write(Tag, "receiver present but no long HID++ collection found");
            return false;
        }
        var device = _hid.Open(info.Path, forInput: true);
        if (device is null)
        {
            _log.Write(Tag, "long HID++ collection open failed (held exclusively by another app?)");
            return false;
        }
        _device = device;
        _serial = info.Serial;
        foreach (var slot in _slots)
        {
            slot.Discovered = false;
            slot.HasBattery = false;
            slot.Rediscover = false;
            slot.Known = false;
            slot.LastFailure = "";
            slot.NextActionMs = 0;
        }
        _log.Write(Tag, $"matched receiver, long collection in={info.InputReportByteLength} out={info.OutputReportByteLength}, shared handle opened");
        return true;
    }

    private void Detach(string reason, bool failure)
    {
        _device?.Dispose();
        _device = null;
        foreach (var slot in _slots)
        {
            if (slot.Key.Length > 0)
            {
                _store.Remove(slot.Key);
                slot.Key = "";
            }
        }
        _log.Write(Tag, $"handle closed: {reason}");
        if (failure)
        {
            NoteFailure(reason);
        }
    }

    private void Discover(Slot slot)
    {
        var now = _nowMs();
        // A slot that never answered is rechecked rarely; a known device that went quiet keeps the poll cadence.
        slot.NextActionMs = now + (slot.Known ? (long)PollInterval.TotalMilliseconds : EmptySlotRetryMs);
        var unified = FeatureIndex(slot, LogitechHidppBatteryProtocol.FeatureUnifiedBattery, out var failed);
        if (failed)
        {
            return;
        }
        var voltage = FeatureIndex(slot, LogitechHidppBatteryProtocol.FeatureBatteryVoltage, out failed);
        if (failed)
        {
            return;
        }
        var nameFeature = FeatureIndex(slot, LogitechHidppBatteryProtocol.FeatureDeviceName, out failed);
        if (failed)
        {
            return;
        }
        slot.Discovered = true;
        slot.Rediscover = false;
        slot.Known = true;
        slot.Unified = unified;
        slot.Voltage = voltage;
        slot.HasBattery = unified != 0 || voltage != 0;
        slot.Name = nameFeature != 0 ? ReadName(slot, nameFeature) : "";
        slot.LastFailure = "";
        _log.Write(Tag, $"dev {slot.Index} '{slot.Name}': battery features {(unified != 0 ? "0x1004 " : "")}{(voltage != 0 ? "0x1001" : "")}{(slot.HasBattery ? "" : "none")}".TrimEnd());
        var previousKey = slot.Key;
        slot.Key = slot.HasBattery ? KeyFor(slot) : "";
        if (previousKey.Length > 0 && previousKey != slot.Key)
        {
            _store.Remove(previousKey);
        }
        if (slot.HasBattery)
        {
            slot.NextActionMs = 0;
        }
    }

    // Distinct per paired device even when two share a name: the later slot gets a counter.
    private string KeyFor(Slot slot)
    {
        var baseKey = LogitechHidppBatteryProtocol.DeviceKey(_productId, slot.Name, _serial);
        var key = baseKey;
        for (var n = 2; _slots.Any(s => s != slot && s.Key == key); n++)
        {
            key = baseKey + "-" + n;
        }
        return key;
    }

    private byte FeatureIndex(Slot slot, ushort featureId, out bool failed)
    {
        var reply = Exchange(LogitechHidppBatteryProtocol.GetFeature(slot.Index, featureId), out var kind);
        if (reply is null)
        {
            failed = true;
            LogFailureOnce(slot, slot.Known
                ? $"dev {slot.Index} '{slot.Name}': GetFeature 0x{featureId:X4} {Describe(kind)}; looking again on the normal cadence"
                : $"dev {slot.Index}: no answer (empty slot or asleep); checking again rarely");
            return 0;
        }
        failed = false;
        return reply[4];
    }

    // A failure line is written when it differs from the slot's last one, so a slot that stays empty or asleep is logged once.
    private void LogFailureOnce(Slot slot, string line)
    {
        if (slot.LastFailure == line)
        {
            return;
        }
        slot.LastFailure = line;
        _log.Write(Tag, line);
    }

    private string ReadName(Slot slot, byte nameFeature)
    {
        var count = Exchange(LogitechHidppBatteryProtocol.Request(slot.Index, nameFeature, 0, ReadOnlySpan<byte>.Empty), out _);
        if (count is null)
        {
            return "";
        }
        var length = Math.Min((int)count[4], 48);
        var name = new StringBuilder();
        while (name.Length < length)
        {
            var chunk = Exchange(LogitechHidppBatteryProtocol.Request(slot.Index, nameFeature, 1, new[] { (byte)name.Length }), out _);
            if (chunk is null)
            {
                break;
            }
            name.Append(Encoding.ASCII.GetString(chunk, 4, Math.Min(Math.Min(16, length - name.Length), chunk.Length - 4)));
        }
        return name.ToString().TrimEnd('\0');
    }

    private void Poll(Slot slot)
    {
        slot.NextActionMs = _nowMs() + (long)PollInterval.TotalMilliseconds;
        if (slot.Unified != 0)
        {
            var reply = Exchange(LogitechHidppBatteryProtocol.Request(slot.Index, slot.Unified, LogitechHidppBatteryProtocol.FnUnifiedStatus, ReadOnlySpan<byte>.Empty), out var kind);
            if (reply is null)
            {
                _store.MarkState(slot.Key, PeripheralBatteryState.Asleep);
                // The device may have re-paired or restarted with other feature indexes: look them up again next time.
                slot.Rediscover = true;
                LogFailureOnce(slot, $"dev {slot.Index} '{slot.Name}': 0x1004 GetStatus {Describe(kind)}; marked asleep, features looked up again on the next poll");
                return;
            }
            ApplyUnified(slot, reply, "poll");
        }
        if (_device is not null && slot.Voltage != 0)
        {
            var reply = Exchange(LogitechHidppBatteryProtocol.Request(slot.Index, slot.Voltage, LogitechHidppBatteryProtocol.FnVoltage, ReadOnlySpan<byte>.Empty), out var kind);
            if (reply is null)
            {
                slot.Rediscover = true;
                LogFailureOnce(slot, $"dev {slot.Index} '{slot.Name}': 0x1001 voltage {Describe(kind)}");
                return;
            }
            LogVoltage(slot, reply, "poll");
        }
    }

    private void ApplyUnified(Slot slot, byte[] report, string origin)
    {
        if (!LogitechHidppBatteryProtocol.TryParseUnifiedStatus(report, out var percent, out var status, out var external))
        {
            // An implausible answer may mean the cached index now points at another feature.
            slot.Rediscover = true;
            _log.Write(Tag, $"dev {slot.Index} '{slot.Name}': 0x1004 {origin} rejected, percent {report[4]} is not a usable reading; features looked up again");
            return;
        }
        slot.LastFailure = "";
        _store.Update(PeripheralBatteryStore.SourceLogitech, slot.Key, LogitechHidppBatteryProtocol.DisplayName(slot.Name), percent: percent, charging: LogitechHidppBatteryProtocol.Charging(status));
        _log.Write(Tag, $"dev {slot.Index} '{slot.Name}': 0x1004 {origin} {percent}% status {status} external {external}");
    }

    private void LogVoltage(Slot slot, byte[] report, string origin)
    {
        if (LogitechHidppBatteryProtocol.TryParseVoltage(report, out var millivolts, out var flags))
        {
            _log.Write(Tag, $"dev {slot.Index} '{slot.Name}': 0x1001 {origin} {millivolts} mV flags {flags:X2}");
        }
    }

    // Sends one request and returns the answering report, or null on an error reply, a timeout or a lost handle.
    private byte[]? Exchange(byte[] request, out LogitechHidppBatteryProtocol.ReplyKind kind)
    {
        kind = LogitechHidppBatteryProtocol.ReplyKind.Unrelated;
        var device = _device;
        if (device is null)
        {
            return null;
        }
        Drain(device);
        if (!device.Write(request))
        {
            Detach("write failed", failure: true);
            return null;
        }
        var deadline = _nowMs() + ReplyTimeoutMs;
        while (true)
        {
            var left = (int)(deadline - _nowMs());
            if (left <= 0)
            {
                return null;
            }
            var read = device.Read(_buffer, left);
            if (read < 0)
            {
                Detach("read failed", failure: true);
                return null;
            }
            if (read == 0)
            {
                continue;
            }
            var report = _buffer.AsSpan(0, read).ToArray();
            kind = LogitechHidppBatteryProtocol.Classify(request, report);
            switch (kind)
            {
                case LogitechHidppBatteryProtocol.ReplyKind.Answer:
                    _backoff.RecordSuccess();
                    return report;
                case LogitechHidppBatteryProtocol.ReplyKind.Error10:
                case LogitechHidppBatteryProtocol.ReplyKind.Error20:
                    return null;
                default:
                    HandleUnsolicited(report);
                    break;
            }
        }
    }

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

    // A device broadcast (software id zero) of a battery feature we know. Everything else, which can carry another
    // app's replies or diverted keys, is dropped without a trace.
    private void HandleUnsolicited(byte[] report)
    {
        if (report.Length < 8 || report[0] != 0x11 || report[1] is < 1 or > LogitechHidppBatteryProtocol.MaxDeviceIndex || (report[3] & 0x0F) != 0 || (report[3] >> 4) != 0)
        {
            return;
        }
        var slot = _slots[report[1] - 1];
        if (!slot.Discovered)
        {
            return;
        }
        if (slot.Unified != 0 && report[2] == slot.Unified)
        {
            ApplyUnified(slot, report, "broadcast");
        }
        else if (slot.Voltage != 0 && report[2] == slot.Voltage)
        {
            LogVoltage(slot, report, "broadcast");
        }
    }

    private static string Describe(LogitechHidppBatteryProtocol.ReplyKind kind) => kind switch
    {
        LogitechHidppBatteryProtocol.ReplyKind.Error10 => "answered with a HID++ 1.0 error (device asleep or slot empty)",
        LogitechHidppBatteryProtocol.ReplyKind.Error20 => "answered with a HID++ 2.0 error",
        _ => "timed out (device asleep or slot empty)",
    };
}
