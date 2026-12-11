using System;
using System.Collections.Generic;
using System.Threading;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>What the cooler last reported; duties are -1 until a duty reply has parsed.</summary>
public sealed record RyujinSnapshot(double LiquidTempC, int PumpRpm, int FanRpm, int PumpDuty, int FanDuty, bool StatusFresh)
{
    public static readonly RyujinSnapshot Empty = new(0, 0, 0, -1, -1, false);
}

/// <summary>Progress of the stored-media upload, read by the display route; State is idle, uploading, done or failed.</summary>
public sealed record RyujinUploadState(string State, int Sent, int Total, string Message, string Reason = "")
{
    public static readonly RyujinUploadState Idle = new("idle", 0, 0, "");
}

/// <summary>
/// Owns the cooler's own HID handle. It is separate from the LCD's handle so pump and fan work
/// whether or not the bulk side ever opens. Callers only record the duty they want; the worker
/// thread is the one writer and the one reader, so no caller waits on the LCD's write gate or on
/// a device read. Writes take <see cref="RyujinProtocol.HidWriteGate"/> so a duty report never
/// lands between the LCD's upload and its commit.
/// </summary>
public sealed class RyujinCoolingHub : IDisposable
{
    private const int ReplyTimeoutMs = 200;
    private const int MaxReadsPerRequest = 16;
    private const int MaxDrainedReports = 16;
    private const long ParseLogIntervalMs = 60_000;

    /// <summary>Status older than this many keepalive cycles no longer counts as a live reading.</summary>
    private const int StatusStaleCycles = 3;

    private readonly object _stateLock = new();
    private IHidDevice? _device;
    private volatile bool _connected;
    private volatile RyujinSnapshot _snapshot = RyujinSnapshot.Empty;
    private long _statusAtMs;
    private int _statusReplies;
    private int? _wantPump;
    private int? _wantFan;
    private string? _wantReason;
    private bool _dutySeen;
    private bool _statusSeen;
    private bool _fallback;
    private bool _pumpMoved;
    private int _pollsWithoutDuty;
    private long _lastParseLogMs = long.MinValue;

    public const string KeepaliveReason = "keepalive";

    internal Action<string> Info { get; set; } = ServiceLog.Info;
    internal Action<string> Warn { get; set; } = ServiceLog.Warn;

    /// <summary>Released when a duty is waiting to be written, so the worker sends it at once.</summary>
    public SemaphoreSlim Wake { get; } = new(0);

    // One conversation with the device at a time: a poll, an upload or a flush holds it from first write to last read.
    private readonly object _io = new();

    /// <summary>Held by the worker across each exchange that writes and reads the device outside Poll and Send: uploads and the White's display commands. It is re-entered on the same thread.</summary>
    internal object Io => _io;

    internal Func<long> NowMs { get; set; } = () => Environment.TickCount64;

    public bool IsConnected => _connected;

    private volatile bool _notResponding;

    /// <summary>The cooler is on USB but stopped answering; set and cleared by the worker.</summary>
    public bool NotResponding { get => _notResponding; set => _notResponding = value; }

    /// <summary>How long after a resume a status read that gets no answer is expected while the cooler re-enumerates.</summary>
    internal const long ResumeGraceMs = 30_000;

    private int _suspendCount;
    private long _resumeGraceUntilMs = long.MinValue;

    /// <summary>Counts system suspends; a session compares it with the value read at its start or at its last good status exchange to tell a sleep from a hang.</summary>
    public int SuspendCount => Volatile.Read(ref _suspendCount);

    /// <summary>The system is going to sleep: whatever fails from here until the next session predates the wake, not a hung cooler.</summary>
    public void OnSystemSuspending() => Interlocked.Increment(ref _suspendCount);

    /// <summary>The system woke: opens a window in which an unanswered first read is not yet a warning.</summary>
    public void OnSystemResumed() => Interlocked.Exchange(ref _resumeGraceUntilMs, NowMs() + ResumeGraceMs);

    /// <summary>True shortly after a resume, while the cooler may still be coming back on the bus.</summary>
    public bool InResumeGrace => NowMs() < Interlocked.Read(ref _resumeGraceUntilMs);

    /// <summary>What the last failed <see cref="Flush"/> or <see cref="Poll"/> could not do, with the device write error when there is one.</summary>
    public string LastFailure { get; private set; } = "";

    /// <summary>True once a write has moved the pump off the duty the cooler held, so a release knows to restore it.</summary>
    public bool PumpMoved { get { lock (_stateLock) { return _pumpMoved; } } }

    /// <summary>USB serial of the attached cooler, or null.</summary>
    public string? Serial { get { lock (_stateLock) { return _device?.Serial; } } }

    public RyujinSnapshot Snapshot => _snapshot;

    private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _stashedAcks = new();

    /// <summary>An upload acknowledgement a keepalive poll read before the uploader asked for it; null when none.</summary>
    internal byte[]? TakeStashedAck() => _stashedAcks.TryDequeue(out var ack) ? ack : null;

    private const int MaxStashedAcks = 64;
    private volatile bool _capturingAcks;

    /// <summary>Starts keeping acknowledgements that a keepalive poll reads; only an upload attempt wants them.</summary>
    internal void BeginAckCapture()
    {
        _stashedAcks.Clear();
        _capturingAcks = true;
    }

    internal void EndAckCapture()
    {
        _capturingAcks = false;
        _stashedAcks.Clear();
    }

    private volatile RyujinUploadState _upload = RyujinUploadState.Idle;

    public RyujinUploadState Upload
    {
        get => _upload;
        set => _upload = value;
    }

    /// <summary>The attached HID handle for the worker thread's upload, which reads its own acknowledgements.</summary>
    internal IHidDevice? Device
    {
        get
        {
            lock (_stateLock)
            {
                return _device;
            }
        }
    }

    /// <summary>Counts parsed status replies; a poll got an answer only if this moved across it, whatever the age of an earlier reply.</summary>
    public int StatusReplyCount
    {
        get
        {
            lock (_stateLock)
            {
                return _statusReplies;
            }
        }
    }

    /// <summary>True while the last status reply is recent enough to trust the temperature and speeds.</summary>
    public bool StatusFresh
    {
        get
        {
            RyujinSnapshot snap;
            long at;
            bool held;
            lock (_stateLock)
            {
                snap = _snapshot;
                at = _statusAtMs;
                held = _statusHeld;
            }
            return snap.StatusFresh && (held || NowMs() - at < (long)StatusStaleCycles * RyujinCoolingProtocol.KeepaliveMs);
        }
    }

    private bool _statusHeld;

    private volatile bool _stopping;

    /// <summary>Set by the service stop's hand-back so an upload holding <see cref="Io"/> ends within a read slice and the safe duty can be written.</summary>
    internal bool Stopping => _stopping;

    internal void RequestStop() => _stopping = true;

    /// <summary>
    /// Holds a reading that is live when the hold begins through a stretch of expected HID silence (a transfer),
    /// so it is not dropped as stale meanwhile. The reading keeps its own timestamp: when the hold ends its age
    /// is its real age, and the next poll replaces it.
    /// </summary>
    internal void HoldStatus(bool hold)
    {
        lock (_stateLock)
        {
            _statusHeld = hold && _snapshot.StatusFresh && NowMs() - _statusAtMs < (long)StatusStaleCycles * RyujinCoolingProtocol.KeepaliveMs;
        }
    }

    private int _brightnessRequested;

    /// <summary>A user asked for a brightness; the worker writes it once and the request is spent.</summary>
    public void NoteBrightnessRequest() => Volatile.Write(ref _brightnessRequested, 1);

    internal bool TakeBrightnessRequest()
    {
        return Interlocked.Exchange(ref _brightnessRequested, 0) == 1;
    }

    private int _readBackBrightness = -1;

    /// <summary>The brightness the screen last reported this session; null before it has reported one.</summary>
    public int? ReadBackBrightness
    {
        get
        {
            lock (_stateLock)
            {
                return _readBackBrightness < 0 ? null : _readBackBrightness;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _readBackBrightness = value ?? -1;
            }
        }
    }

    private volatile int _productId = RyujinCoolingProtocol.ProductId;
    private volatile string _firmware = "";

    /// <summary>Firmware string the cooler reported this session; empty when it has not given one.</summary>
    public string Firmware => _firmware;

    internal void SetFirmware(string firmware) => _firmware = firmware;

    /// <summary>USB product id of the attached cooler; the Extreme's while none has attached.</summary>
    public int ProductId => _productId;

    public void Attach(IHidDevice device, int productId = RyujinCoolingProtocol.ProductId)
    {
        lock (_stateLock)
        {
            _device?.Dispose();
            _device = device;
            if (_productId != productId)
            {
                // A result for the other model says nothing about this one.
                _upload = RyujinUploadState.Idle;
            }
            _productId = productId;
            Volatile.Write(ref _brightnessRequested, 0);
            _firmware = "";
            _readBackBrightness = -1;
            _statusHeld = false;
            EndAckCapture();
            _snapshot = RyujinSnapshot.Empty;
            ResetSession();
            _connected = true;
        }
    }

    private void ResetSession()
    {
        _wantPump = null;
        _wantFan = null;
        _wantReason = null;
        _dutySeen = false;
        _statusSeen = false;
        _fallback = false;
        _pumpMoved = false;
        _pollsWithoutDuty = 0;
    }

    public void Detach()
    {
        lock (_stateLock)
        {
            _connected = false;
            _firmware = "";
            EndAckCapture();
            _snapshot = RyujinSnapshot.Empty;
            ResetSession();
            _device?.Dispose();
            _device = null;
        }
    }

    /// <summary>
    /// Records the duty wanted for the channels given; a channel left null keeps the duty the
    /// cooler last reported or was last sent. False while disconnected. Without <paramref name="wake"/> the
    /// duty waits for <see cref="WakeIfPending"/> or the next cycle, so writes for both channels go out as one.
    /// </summary>
    public bool Request(int? pumpPercent, int? fanPercent, string reason, bool wake = true)
    {
        lock (_stateLock)
        {
            if (_device is null)
            {
                return false;
            }
            if (pumpPercent is { } p)
            {
                _wantPump = RyujinCoolingProtocol.ClampPump(p);
            }
            if (fanPercent is { } f)
            {
                _wantFan = RyujinCoolingProtocol.ClampFan(f);
            }
            if (_wantReason is null || reason != KeepaliveReason)
            {
                _wantReason = reason;
            }
        }
        if (wake)
        {
            Wake.Release();
        }
        return true;
    }

    /// <summary>Wakes the worker when a duty is waiting to be written.</summary>
    public void WakeIfPending()
    {
        lock (_stateLock)
        {
            if (_wantPump is null && _wantFan is null)
            {
                return;
            }
        }
        Wake.Release();
    }

    /// <summary>
    /// Writes the wanted duty if one is waiting and both channels are known. A channel nobody is
    /// driving and the cooler has not reported waits for its first duty reply; the safe duty is
    /// never written for it. Worker thread; the stop thread uses <see cref="FlushForShutdown"/>.
    /// </summary>
    public bool Flush()
    {
        lock (_io)
        {
            return FlushCore();
        }
    }

    /// <summary>
    /// Service stop: <see cref="Flush"/> from a thread other than the worker. The device is single-conversation, so it
    /// takes the same lock as a poll or an upload and never writes between a request and its reply; false when the
    /// worker still holds it after <paramref name="wait"/> (a long upload), and the duty is then not written.
    /// </summary>
    public bool FlushForShutdown(TimeSpan wait)
    {
        if (!Monitor.TryEnter(_io, wait))
        {
            return false;
        }
        try
        {
            return FlushCore();
        }
        finally
        {
            Monitor.Exit(_io);
        }
    }

    private bool FlushCore()
    {
        IHidDevice? device;
        int pump;
        int fan;
        int? oldPump;
        int? oldFan;
        string reason;
        lock (_stateLock)
        {
            if (_device is null)
            {
                LastFailure = "no device attached";
                return false;
            }
            if (_wantPump is null && _wantFan is null)
            {
                return true;
            }
            var snap = _snapshot;
            int? knownPump = snap.PumpDuty >= 0 ? snap.PumpDuty : _fallback ? RyujinCoolingProtocol.FallbackDuty : null;
            int? knownFan = snap.FanDuty >= 0 ? snap.FanDuty : _fallback ? RyujinCoolingProtocol.FallbackDuty : null;
            if ((_wantPump ?? knownPump) is not { } p || (_wantFan ?? knownFan) is not { } f)
            {
                return true;
            }
            pump = p;
            fan = f;
            oldPump = snap.PumpDuty >= 0 ? snap.PumpDuty : null;
            oldFan = snap.FanDuty >= 0 ? snap.FanDuty : null;
            reason = _wantReason ?? KeepaliveReason;
            device = _device;
            _wantPump = null;
            _wantFan = null;
            _wantReason = null;
        }
        if (!WriteGated(device, RyujinCoolingProtocol.EncodeSetDuty(pump, fan)))
        {
            LastFailure = $"duty write failed (write error {device.LastWriteError})";
            lock (_stateLock)
            {
                _wantPump ??= pump;
                _wantFan ??= fan;
                _wantReason ??= reason;
            }
            return false;
        }
        lock (_stateLock)
        {
            _snapshot = _snapshot with { PumpDuty = pump, FanDuty = fan };
            // Any write that changes the pump from what the cooler held counts, a fallback included.
            _pumpMoved |= oldPump != pump;
        }
        if (oldPump != pump || oldFan != fan)
        {
            Info($"[asus-ryujin-cooling] duty pump {Show(oldPump)} -> {pump}, fan {Show(oldFan)} -> {fan} ({reason})");
        }
        return true;
    }

    /// <summary>
    /// One status request and one duty request, each with its reply read outside any lock.
    /// False only when a write fails or the device reads as gone; a silent device is not a failure.
    /// Worker thread, or the stop thread through <see cref="FlushForShutdown"/> alone.
    /// </summary>
    public bool Poll(Func<IReadOnlyList<byte[]>>? sensorFrames = null)
    {
        lock (_io)
        {
            return PollCore(sensorFrames);
        }
    }

    private bool PollCore(Func<IReadOnlyList<byte[]>>? sensorFrames)
    {
        IHidDevice? device;
        lock (_stateLock)
        {
            device = _device;
        }
        if (device is null)
        {
            LastFailure = "no device attached";
            return false;
        }
        if (!WriteGated(device, RyujinCoolingProtocol.EncodeStatusRequest()))
        {
            LastFailure = $"status request write failed (write error {device.LastWriteError})";
            return false;
        }
        if (!ReadReplies(device, status: true))
        {
            LastFailure = "status reply read failed";
            return false;
        }
        if (!SendAll(device, sensorFrames?.Invoke()))
        {
            LastFailure = $"sensor frame write failed (write error {device.LastWriteError})";
            return false;
        }
        if (!WriteGated(device, RyujinCoolingProtocol.EncodeDutyRequest()))
        {
            LastFailure = $"duty request write failed (write error {device.LastWriteError})";
            return false;
        }
        if (!ReadReplies(device, status: false))
        {
            LastFailure = "duty reply read failed";
            return false;
        }
        lock (_stateLock)
        {
            if (!_dutySeen && !_fallback && ++_pollsWithoutDuty >= RyujinCoolingProtocol.DutyReplyGraceCycles)
            {
                _fallback = true;
                Warn($"[asus-ryujin-cooling] no duty reply parsed in {_pollsWithoutDuty} polls; an undriven channel will ride at {RyujinCoolingProtocol.FallbackDuty}%");
            }
        }
        return true;
    }

    /// <summary>
    /// Writes display reports in order, pausing where Armoury Crate does, then drops anything the
    /// device answered so a stale reply cannot be mistaken for the next poll's. Worker thread only.
    /// </summary>
    public bool Send(IReadOnlyList<byte[]> frames)
    {
        lock (_io)
        {
            return SendCore(frames);
        }
    }

    private bool SendCore(IReadOnlyList<byte[]> frames)
    {
        IHidDevice? device;
        lock (_stateLock)
        {
            device = _device;
        }
        if (device is null || !SendAll(device, frames))
        {
            return false;
        }
        Span<byte> sink = stackalloc byte[RyujinCoolingProtocol.ReportLength];
        for (int i = 0; i < MaxDrainedReports && device.Read(sink, 0) > 0; i++)
        {
        }
        return true;
    }

    private static bool SendAll(IHidDevice device, IReadOnlyList<byte[]>? frames)
    {
        if (frames is null)
        {
            return true;
        }
        foreach (var frame in frames)
        {
            if (!WriteGated(device, frame))
            {
                return false;
            }
            int gap = RyujinMonitorProtocol.GapAfterMs(frame[1]);
            if (gap > 0)
            {
                Thread.Sleep(gap);
            }
        }
        return true;
    }

    private static string Show(int? duty) => duty?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";

    private bool ReadReplies(IHidDevice device, bool status)
    {
        Span<byte> buffer = stackalloc byte[RyujinCoolingProtocol.ReportLength];
        for (int i = 0; i < MaxReadsPerRequest; i++)
        {
            int n = device.Read(buffer, ReplyTimeoutMs);
            if (n < 0)
            {
                return false;
            }
            if (n == 0)
            {
                return true;
            }
            var report = buffer[..n];
            // A reply to something else (a sensor text slot, say) is skipped without a mention.
            if (!RyujinCoolingProtocol.IsReplyTo(report, status))
            {
                if (_capturingAcks && RyujinUploadProtocol.AckKind(report) != 0 && _stashedAcks.Count < MaxStashedAcks)
                {
                    _stashedAcks.Enqueue(report.ToArray());
                }
                continue;
            }
            if (status && RyujinCoolingProtocol.TryParseStatus(report, out var temp, out var pump, out var fan))
            {
                bool first;
                lock (_stateLock)
                {
                    _snapshot = _snapshot with { LiquidTempC = temp, PumpRpm = pump, FanRpm = fan, StatusFresh = true };
                    _statusAtMs = NowMs();
                    _statusReplies++;
                    first = !_statusSeen;
                    _statusSeen = true;
                }
                if (first)
                {
                    Info($"[asus-ryujin-cooling] first status reply: liquid {temp:0.0} C, pump {pump} rpm, fan {fan} rpm, raw {Hex(report)}");
                }
                return true;
            }
            if (!status && RyujinCoolingProtocol.TryParseDuty(report, out var pumpDuty, out var fanDuty))
            {
                bool first;
                lock (_stateLock)
                {
                    // A duty waiting to be written is newer than what the cooler still reports.
                    if (_wantPump is null && _wantFan is null)
                    {
                        _snapshot = _snapshot with { PumpDuty = pumpDuty, FanDuty = fanDuty };
                    }
                    else
                    {
                        _snapshot = _snapshot with
                        {
                            PumpDuty = _snapshot.PumpDuty >= 0 ? _snapshot.PumpDuty : pumpDuty,
                            FanDuty = _snapshot.FanDuty >= 0 ? _snapshot.FanDuty : fanDuty,
                        };
                    }
                    first = !_dutySeen;
                    _dutySeen = true;
                }
                if (first)
                {
                    Info($"[asus-ryujin-cooling] first duty reply: pump {pumpDuty}%, fan {fanDuty}%, raw {Hex(report)}");
                }
                return true;
            }
            LogUnparsed(report, status);
            return true;
        }
        return true;
    }

    private void LogUnparsed(ReadOnlySpan<byte> report, bool status)
    {
        long now = NowMs();
        lock (_stateLock)
        {
            if (_lastParseLogMs != long.MinValue && now - _lastParseLogMs < ParseLogIntervalMs)
            {
                return;
            }
            _lastParseLogMs = now;
        }
        Warn($"[asus-ryujin-cooling] unparsed {(status ? "status" : "duty")} reply, raw {Hex(report)}");
    }

    private static string Hex(ReadOnlySpan<byte> report) => Convert.ToHexString(report[..Math.Min(report.Length, 24)]);

    private static bool WriteGated(IHidDevice device, byte[] report)
    {
        lock (RyujinProtocol.HidWriteGate)
        {
            return device.Write(report);
        }
    }

    public void Dispose() => Detach();
}
