using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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

    internal Action<string> Debug { get; set; } = ServiceLog.Debug;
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

    private int _rotationRequested;

    /// <summary>A user asked for a rotation on a stored-display cooler; the worker writes it once and the request is spent.</summary>
    public void NoteRotationRequest() => Volatile.Write(ref _rotationRequested, 1);

    internal bool TakeRotationRequest()
    {
        return Interlocked.Exchange(ref _rotationRequested, 0) == 1;
    }

    private int _screenOffDuringSleepRequested;

    /// <summary>A user flipped "Screen off during sleep" on a STRIX LC III; turning it off restores a screen darkened for sleep.</summary>
    public void NoteScreenOffDuringSleepRequest() => Volatile.Write(ref _screenOffDuringSleepRequested, 1);

    internal bool TakeScreenOffDuringSleepRequest()
    {
        return Interlocked.Exchange(ref _screenOffDuringSleepRequested, 0) == 1;
    }

    private volatile bool _screenOffDuringSleep;

    /// <summary>The stored "Screen off during sleep" switch, published by the worker so a suspend with it off waits for nothing.</summary>
    internal bool ScreenOffDuringSleep
    {
        get => _screenOffDuringSleep;
        set => _screenOffDuringSleep = value;
    }

    private int _darkSinceResume;
    private int _hostSuspended;
    private readonly object _sleepLock = new();
    private TaskCompletionSource? _darkRequest;
    private Task? _sleepDark;

    /// <summary>
    /// Upper bound on how long a suspend notification waits for the dark writes. On the SystemEvents pump the wait
    /// follows the lighting blackout, so both stay inside the time Windows gives a suspend handler.
    /// </summary>
    internal int SleepDarkTimeoutMs { get; set; } = 500;

    /// <summary>A suspend asked for the dark and no resume has followed; host state, so a session reopen keeps it.</summary>
    internal bool HostSuspended
    {
        get => Volatile.Read(ref _hostSuspended) == 1;
        set => Volatile.Write(ref _hostSuspended, value ? 1 : 0);
    }

    /// <summary>True while the screen the worker darkened since the last resume or attach has not been restored.</summary>
    internal bool DarkSinceResume
    {
        get => Volatile.Read(ref _darkSinceResume) == 1;
        set => Volatile.Write(ref _darkSinceResume, value ? 1 : 0);
    }

    /// <summary>
    /// Host is suspending: with "Screen off during sleep" on, a STRIX LC III is darkened by the worker before this
    /// returns, or after <see cref="SleepDarkTimeoutMs"/>. Called inline by the native suspend callback, so the
    /// writes go out before USB is suspended. Idempotent: Windows may deliver one suspend twice.
    /// </summary>
    public void OnSystemSuspending() => WaitForSleepDark(RequestSleepDark());

    /// <summary>
    /// Asks the worker to darken a STRIX LC III for the suspend without waiting. Returns the task that completes once
    /// the dark writes are done, the same one for every notification of one suspend, or null when nothing is asked.
    /// </summary>
    public Task? RequestSleepDark()
    {
        if (!_connected || !RyujinDisplayProfile.For(_productId).IsStrixLc3 || !_screenOffDuringSleep)
        {
            return null;
        }
        Task darkened;
        lock (_sleepLock)
        {
            if (Interlocked.Exchange(ref _hostSuspended, 1) == 1)
            {
                // The second notification of this suspend waits on the same writes, so neither returns before they are done.
                return _sleepDark;
            }
            _darkRequest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            darkened = _sleepDark = _darkRequest.Task;
        }
        Wake.Release();
        return darkened;
    }

    /// <summary>Waits for a <see cref="RequestSleepDark"/> task, at most <see cref="SleepDarkTimeoutMs"/>.</summary>
    public void WaitForSleepDark(Task? darkened)
    {
        if (darkened is not null && !darkened.Wait(SleepDarkTimeoutMs))
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] screen off during sleep: the cooler was not darkened within {SleepDarkTimeoutMs} ms; letting the suspend go on");
        }
    }

    /// <summary>The worker's half of <see cref="OnSystemSuspending"/>: the request to complete once the dark writes are done, or null.</summary>
    internal TaskCompletionSource? TakeDarkRequest()
    {
        lock (_sleepLock)
        {
            var request = _darkRequest;
            _darkRequest = null;
            return request;
        }
    }

    /// <summary>A resume reported only by the Modern Standby notification: acted on when this hub was asked to darken the screen for the sleep.</summary>
    public void OnStandbyResumed()
    {
        if (HostSuspended || DarkSinceResume)
        {
            OnSystemResumed();
        }
    }

    private int _resumePending;

    /// <summary>
    /// Host resumed from sleep: for non-cooling profiles (which skip periodic HID polls), wake the worker so it
    /// reopens a fresh HID handle and re-asserts stored media. No-op when disconnected or for cooling-capable Ryujin models.
    /// </summary>
    public void OnSystemResumed()
    {
        Volatile.Write(ref _darkSinceResume, 0);
        TaskCompletionSource? unserved;
        lock (_sleepLock)
        {
            Volatile.Write(ref _hostSuspended, 0);
            _sleepDark = null;
            // A dark request the worker did not reach before the suspend must not darken the screen after the wake.
            unserved = _darkRequest;
            _darkRequest = null;
        }
        unserved?.TrySetResult();
        if (!_connected || RyujinDisplayProfile.For(_productId).HasCooling)
        {
            return;
        }
        Volatile.Write(ref _resumePending, 1);
        Wake.Release();
    }

    internal bool TakeResumeRequest() => Interlocked.Exchange(ref _resumePending, 0) == 1;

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

    private int _readBackRotation = -1;

    /// <summary>The rotation the screen last reported this session; null before it has reported one.</summary>
    public int? ReadBackRotation
    {
        get
        {
            lock (_stateLock)
            {
                return _readBackRotation < 0 ? null : _readBackRotation;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _readBackRotation = value ?? -1;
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
            if (RyujinDisplayProfile.For(productId).HasCooling)
            {
                Volatile.Write(ref _brightnessRequested, 0);
                Volatile.Write(ref _rotationRequested, 0);
                Volatile.Write(ref _screenOffDuringSleepRequested, 0);
            }
            Volatile.Write(ref _resumePending, 0);
            Volatile.Write(ref _darkSinceResume, 0);
            // A pending dark request stays: the new session serves it, as a suspend during a reopen still wants the dark.
            _firmware = "";
            _readBackBrightness = -1;
            _readBackRotation = -1;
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
    /// cooler last reported or was last sent. False while disconnected.
    /// </summary>
    public bool Request(int? pumpPercent, int? fanPercent, string reason)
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
        Wake.Release();
        return true;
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
        int productId;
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
            productId = _productId;
            _wantPump = null;
            _wantFan = null;
            _wantReason = null;
        }
        if (!WriteGated(device, RyujinCoolingProtocol.EncodeSetDuty(pump, fan, productId)))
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
        else if (productId == RyujinCoolingProtocol.ProductIdRyujin2)
        {
            Debug($"[asus-ryujin-cooling] ryujin2 duty write pump={pump}% fan={fan}% ({reason})");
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
            if (status && RyujinCoolingProtocol.TryParseStatus(report, out var temp, out var pump, out var fan, _productId))
            {
                bool first;
                lock (_stateLock)
                {
                    _snapshot = _snapshot with { LiquidTempC = temp, PumpRpm = pump, FanRpm = fan, StatusFresh = true };
                    _statusAtMs = NowMs();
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
