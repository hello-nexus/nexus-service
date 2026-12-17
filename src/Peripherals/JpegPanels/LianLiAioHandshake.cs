using System;
using System.Text;
using System.Threading;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.JpegPanels;

/// <summary>
/// Classification of incoming HID IN reports from a Lian Li AIO panel so control replies
/// and stale status packets are not blindly mistaken for frame acknowledgements.
/// </summary>
public enum LianLiAioReplyKind
{
    None = 0,
    TransportError = 1,
    FrameAck = 2,
    ControlAck = 3,
    Status = 4,
    Firmware = 5,
    LcdAvailable = 6,
    ResetAck = 7,
    Unknown = 8,
}

/// <summary>
/// Four-way outcome of a <c>0x17</c> LCD availability probe so transport failures and
/// silence timeouts are never conflated with an explicit "LCD unavailable" reply.
/// </summary>
internal enum LcdAvailabilityResult
{
    Available = 0,
    Unavailable = 1,
    TimeoutOrUnknown = 2,
    TransportError = 3,
}

/// <summary>
/// Session transport health for a Lian Li AIO LCD.
/// </summary>
public enum LianLiSessionHealth
{
    /// <summary>Normal streaming and keepalive operation.</summary>
    Healthy = 0,
    /// <summary>Frame transport failed; new frame pushes are paused pending bounded recovery in Tick().</summary>
    Degraded = 1,
    /// <summary>Bounded recovery (availability probe / soft reclaim / optional reset) is in progress.</summary>
    Recovering = 2,
    /// <summary>Handle is no longer viable; the hub will drop it so the connection worker re-attaches.</summary>
    Dead = 3,
}

/// <summary>
/// Puts a Lian Li AIO LCD into application mode - the state in which it renders pushed
/// frames instead of its own firmware UI - and hands the glass back on detach.
///
/// Shared by the HydroShift LCD and Galahad II families, which run one protocol over three
/// report ids: A (report 1, 64 bytes) for pump/fan/firmware, B (report 2, 1024 bytes) for
/// LCD control and frames, C (report 3, 512 bytes) for frames on newer firmware. Streaming
/// needs only the B-command, so only it is implemented here.
///
/// Without this the panel accepts every frame report and keeps showing its local UI, which
/// is why this family cannot be driven by fixed init reports the way ID-Cooling's is.
/// </summary>
public sealed class LianLiAioHandshake : IJpegPanelHandshake, IJpegPanelBrightness, IJpegPanelSession, IJpegPanelFrameOutcomeObserver
{
    /// <summary>B-command carrying control mode, brightness, rotation and frame rate.</summary>
    private const byte CmdLcdControl = 0x0C;

    /// <summary>A-command returning the firmware string, then a second date/time response.</summary>
    private const byte CmdGetFirmware = 0x86;

    /// <summary>Longest firmware string the 64-byte A-frame can carry.</summary>
    private const int AMaxPayload = 58;

    /// <summary>LcdControlMode: 0 leaves the firmware UI in charge, 1 takes the glass.</summary>
    private const byte ModeLocalUi = 0x00;
    private const byte ModeApplication = 0x01;

    /// <summary>
    /// Family-wide LcdSetting mode used for brightness-only control packets (reference
    /// driver: not Galahad-specific, HydroShift takes it too).
    /// </summary>
    internal const byte LcdSettingMode = 0x04;

    /// <summary>Backlight a panel runs at until the user sets one.</summary>
    public const byte DefaultBrightness = 100;

    private const byte Rotate0 = 0x00;

    /// <summary>A silent panel does not fail the attach; the frame path does not need the firmware.</summary>
    private const int FirmwareTimeoutMs = 1000;

    /// <summary>Short drain timeout for the second 0x86 firmware build-date packet sent by FW 1.3.</summary>
    private const int FirmwareDateDrainTimeoutMs = 100;

    /// <summary>Matches the reference driver's per-frame ack read; the ack is normally already queued.</summary>
    private const int AckTimeoutMs = 20;

    private const byte CmdFrameH264 = 0x0D;
    private const byte CmdFrameJpeg = 0x0E;
    private const byte ReportIdA = 0x01;
    private const byte ReportIdC = 0x03;

    /// <summary>A-command status poll; the reference driver's background reader also uses it as the keepalive.</summary>
    private const byte CmdHandshake = 0x81;

    /// <summary>A-command that resets the panel's MCU; the recovery step when the LCD reports unavailable.</summary>
    private const byte CmdResetDevice = 0x8E;

    /// <summary>B-command asking whether the LCD is available; the reply carries one data byte, 0 meaning available.</summary>
    private const byte CmdLcdAvailable = 0x17;

    /// <summary>The reference driver waits this long after the device opens before it talks to it.</summary>
    public const int SettleDelayMs = 10_000;

    /// <summary>Pause between the status handshake and the application-mode claim.</summary>
    private const int PostHandshakeDelayMs = 2000;

    private const int KeepaliveIntervalMs = 1000;

    /// <summary>Reads a keepalive spends looking for the status reply behind queued acks.</summary>
    private const int ObservedMaxReads = 4;

    /// <summary>Consecutive failed status writes before the handle counts as dead.</summary>
    private const int DeadHandleTicks = 3;

    /// <summary>Consecutive non-fatal frame write failures before pausing frames for bounded recovery.</summary>
    private const int FramePauseFailureThreshold = 2;

    /// <summary>Maximum bounded MCU reset cycles before dropping a wedged handle for fresh re-attach.</summary>
    private const int MaxRecoveryAttempts = 2;

    /// <summary>Maximum soft-reclaim cycles before dropping a persistently flaking handle.</summary>
    private const int MaxSoftReclaimAttempts = 3;

    /// <summary>Maximum silent/timeout availability probes during degraded recovery before dropping the handle without MCU reset.</summary>
    private const int MaxDegradedTimeoutProbes = 2;

    /// <summary>Continuous healthy streaming duration required before resetting recovery budgets.</summary>
    internal const long RecoveryBudgetResetMs = 30_000;

    private const int Win32ErrorAccessDenied = 5;
    private const int Win32ErrorInvalidHandle = 6;
    private const int Win32ErrorGenFailure = 31;
    private const int Win32ErrorOperationAborted = 995;
    private const int Win32ErrorDeviceNotConnected = 1167;
    private const int HandshakeTimeoutMs = 1000;
    private const int FirmwareAttempts = 3;
    private const int FirmwareRetryDelayMs = 2000;

    /// <summary>Minimum spacing of availability checks and recovery attempts.</summary>
    private const int RecoveryCooldownMs = 2000;
    private const int UnavailableThreshold = 3;
    private const int AvailabilityTimeoutMs = 1000;
    private const int ResetTimeoutMs = 1000;
    private const int ResetMaxReads = 20;
    private const int PostResetDelayMs = 500;
    private const int MaxStaleReads = 64;
    private const int InputBufferLength = 512;

    /// <summary>An availability check is skipped while frames flow, as the reference driver does for an active stream.</summary>
    private const int StreamActiveWindowMs = 2000;

    /// <summary>B-frame header length: the availability reply's data length sits in bytes 9 and 10, its data after them.</summary>
    private const int BHeaderLength = 11;

    private const byte ReportIdB = 0x02;

    /// <summary>Far enough back that a timestamp difference never wraps.</summary>
    private const long NeverMs = long.MinValue / 2;

    private readonly string _handlerId;
    private readonly byte _fps;
    private readonly bool _referenceSession;
    private readonly Action<int, CancellationToken> _sleep;
    private object? _gate;
    private CancellationToken _cancel;
    private int _tickWriteFailures;
    private readonly Func<long> _clock;
    private byte[]? _report;

    private Action<IHidDevice, byte[], LianLiAioStatus?>? _keepaliveObserver;
    private int _observedProductId;

    private long _lastKeepaliveMs = NeverMs;
    private long _lastRecoveryMs = NeverMs;
    private long _lastFrameAttemptMs = NeverMs;
    private long _lastFrameTransportSuccessMs = NeverMs;
    private long _lastValidFrameAckMs = NeverMs;
    private long _lastValidControlAckMs = NeverMs;
    private long _lastSuccessfulControlExchangeMs = NeverMs;
    private long _healthySinceMs = NeverMs;
    private int _consecutiveFrameFailures;
    private int _lastFrameWriteError;
    private int _consecutiveRecoveryAttempts;
    private int _softReclaimAttempts;
    private int _degradedTimeoutProbes;
    private int _unavailableCount;
    private bool _awaitingPostRecoveryFrame;
    private long _recoveryGeneration;
    private LianLiSessionHealth _sessionHealth = LianLiSessionHealth.Healthy;
    private long _validFrameAckCount;
    private long _ackTimeoutCount;
    private long _unexpectedReplyCount;
    private LianLiAioReplyKind _lastReplyKind = LianLiAioReplyKind.None;
    private string? _firmwareVersion;
    private string? _firmwareDate;

    public LianLiSessionHealth SessionHealth => _sessionHealth;
    public long LastFrameAttemptMs => _lastFrameAttemptMs;
    public long LastFrameTransportSuccessMs => _lastFrameTransportSuccessMs;
    public long LastValidFrameAckMs => _lastValidFrameAckMs;
    public long LastValidControlAckMs => _lastValidControlAckMs;
    public long LastSuccessfulControlExchangeMs => _lastSuccessfulControlExchangeMs;
    public int ConsecutiveFrameFailures => _consecutiveFrameFailures;
    public int LastFrameWriteError => _lastFrameWriteError;
    public int ConsecutiveRecoveryAttempts => _consecutiveRecoveryAttempts;
    public int SoftReclaimAttempts => _softReclaimAttempts;
    public bool AwaitingPostRecoveryFrame => _awaitingPostRecoveryFrame;
    public long RecoveryGeneration => Volatile.Read(ref _recoveryGeneration);
    public long ValidFrameAckCount => _validFrameAckCount;
    public long AckTimeoutCount => _ackTimeoutCount;
    public long UnexpectedReplyCount => _unexpectedReplyCount;
    public LianLiAioReplyKind LastReplyKind => _lastReplyKind;
    public string? FirmwareVersion => _firmwareVersion;
    public string? FirmwareDate => _firmwareDate;

    /// <summary>
    /// When true, drains and classifies the frame ACK immediately AFTER sending chunks
    /// (matching L-Connect's post-frame read) instead of before the next frame.
    /// Defaults to false to preserve existing pre-frame behavior unless enabled for testing.
    /// </summary>
    public bool PostFrameAckDrain { get; set; }

    // The panel forgets the backlight across a power cycle; holding it here is what lets
    // the attach packet carry it back.
    private byte _brightness = DefaultBrightness;

    /// <param name="referenceSession">
    /// Follows the reference driver's full session: settle before attach, firmware retries,
    /// status handshake before the claim, a status keepalive, and LCD availability recovery.
    /// Off keeps the bare firmware-then-claim attach the Galahad II family was verified with.
    /// </param>
    public LianLiAioHandshake(string handlerId, int fps, bool referenceSession = false)
        : this(handlerId, fps, referenceSession, WaitCancellable, () => Environment.TickCount64)
    {
    }

    internal LianLiAioHandshake(string handlerId, int fps, bool referenceSession, Action<int, CancellationToken> sleep, Func<long> clock)
    {
        _handlerId = handlerId;
        _fps = (byte)Math.Clamp(fps, 1, 60);
        _referenceSession = referenceSession;
        _sleep = sleep;
        _clock = clock;
    }

    private static void WaitCancellable(int ms, CancellationToken cancel)
    {
        if (cancel.WaitHandle.WaitOne(ms))
        {
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Waits without holding the hub's lock, so brightness and serial reads do not stall
    /// behind the settle pauses, and ends early with <see cref="OperationCanceledException"/>
    /// on shutdown.
    /// </summary>
    private void Pause(int ms)
    {
        _cancel.ThrowIfCancellationRequested();
        var gate = _gate;
        if (gate != null)
        {
            Monitor.Exit(gate);
        }
        try
        {
            _sleep(ms, _cancel);
        }
        finally
        {
            if (gate != null)
            {
                Monitor.Enter(gate);
            }
        }
        _cancel.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Hands the observer the status reply of each keepalive on <paramref name="productId"/>, under the
    /// hub lock. Other products keep the single drained read.
    /// </summary>
    public void SetKeepaliveObserver(int productId, Action<IHidDevice, byte[], LianLiAioStatus?> observer)
    {
        _observedProductId = productId;
        _keepaliveObserver = observer;
    }

    public int SettleMs => _referenceSession ? SettleDelayMs : 0;

    public int TickIntervalMs => _referenceSession ? KeepaliveIntervalMs : 0;

    public bool OnAttach(IHidDevice device, int reportLength) =>
        Attach(device, reportLength, null, CancellationToken.None);

    public bool Attach(IHidDevice device, int reportLength, object? gate, CancellationToken cancel)
    {
        _gate = gate;
        _cancel = cancel;
        try
        {
            return AttachCore(device, reportLength);
        }
        finally
        {
            _gate = null;
            _cancel = CancellationToken.None;
        }
    }

    private bool AttachCore(IHidDevice device, int reportLength)
    {
        var report = Buffer(reportLength);
        _tickWriteFailures = 0;
        _consecutiveFrameFailures = 0;
        _lastFrameWriteError = 0;
        _consecutiveRecoveryAttempts = 0;
        _softReclaimAttempts = 0;
        _degradedTimeoutProbes = 0;
        _unavailableCount = 0;
        _awaitingPostRecoveryFrame = false;
        _lastFrameAttemptMs = NeverMs;
        _lastFrameTransportSuccessMs = NeverMs;
        _lastValidFrameAckMs = NeverMs;
        _lastValidControlAckMs = NeverMs;
        _lastSuccessfulControlExchangeMs = NeverMs;
        _healthySinceMs = NeverMs;
        _validFrameAckCount = 0;
        _ackTimeoutCount = 0;
        _unexpectedReplyCount = 0;
        _lastReplyKind = LianLiAioReplyKind.None;
        _firmwareVersion = null;
        _firmwareDate = null;
        _sessionHealth = LianLiSessionHealth.Healthy;

        // The one two-way exchange this panel offers, so the only evidence the handle reaches
        // the panel rather than just the HID stack.
        string? firmware = null;
        int attempts = _referenceSession ? FirmwareAttempts : 1;
        for (int attempt = 1; attempt <= attempts && firmware == null; attempt++)
        {
            firmware = ReadFirmware(device, report);
            if (firmware == null && attempt < attempts)
            {
                Pause(FirmwareRetryDelayMs);
            }
        }
        if (firmware != null)
        {
            _lastSuccessfulControlExchangeMs = _clock();
            ServiceLog.Info($"[{_handlerId}] firmware: {firmware}");
        }
        else
        {
            ServiceLog.Warn($"[{_handlerId}] no firmware response; continuing to application mode");
        }

        // The reference driver polls status once before claiming the glass, then gives the
        // panel a moment; a panel claimed straight out of boot accepts the claim and stays blank.
        if (_referenceSession)
        {
            if (SendHandshake(device, report, readReply: true, out _))
            {
                _lastSuccessfulControlExchangeMs = _clock();
            }
            else
            {
                ServiceLog.Warn($"[{_handlerId}] status handshake not answered; continuing to application mode");
            }
            Pause(PostHandshakeDelayMs);
        }

        if (!SendLcdControl(device, report, ModeApplication, _brightness))
        {
            ServiceLog.Warn($"[{_handlerId}] application-mode command rejected; dropping the handle");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }
        _lastKeepaliveMs = _clock();
        _lastRecoveryMs = _lastKeepaliveMs;
        _unavailableCount = 0;
        Interlocked.Increment(ref _recoveryGeneration);
        _sessionHealth = LianLiSessionHealth.Healthy;
        return true;
    }

    public void OnDetach(IHidDevice device, int reportLength)
    {
        // On a dead handle, skip best-effort LocalUi write to avoid stalling teardown behind
        // a 1-second write timeout or issuing commands to a faulted transport.
        if (_sessionHealth == LianLiSessionHealth.Dead)
        {
            return;
        }
        // Best effort: leaving the panel in application mode would strand it on the last
        // frame Nexus pushed, with nothing driving it. Full brightness goes with it - a
        // firmware UI left dimmed cannot be undone once the handle is gone.
        SendLcdControl(device, Buffer(reportLength), ModeLocalUi, DefaultBrightness);
    }

    /// <summary>
    /// Drains the ack the panel posts for the previous frame. Application mode holds without
    /// re-asserting, but the IN endpoint must be emptied: left unread it backs up and the
    /// panel stops accepting output reports, so one chunk per frame blocks for the write
    /// timeout and the frame is dropped. The reference driver reads the same ack per frame.
    ///
    /// In reference sessions (HydroShift LCD), when the session is degraded/recovering after
    /// fatal, mid-frame, or repeated transport errors, new frame writes are refused immediately
    /// so partial frames do not flood a wedged panel and recovery in <see cref="Tick"/> is not masked.
    /// Non-reference sessions (Galahad II) have no periodic Tick() and therefore never latch into Degraded.
    /// </summary>
    public bool BeforeFrame(IHidDevice device, int reportLength, long nowMs)
    {
        if (_referenceSession && _sessionHealth != LianLiSessionHealth.Healthy)
        {
            return false;
        }
        if (PostFrameAckDrain)
        {
            _lastFrameAttemptMs = nowMs;
            return true;
        }
        Span<byte> ack = stackalloc byte[InputBufferLength];
        // Negative is a dead handle, distinct from 0 for "no ack queued"; writing a frame
        // into it would burn the write timeout per chunk.
        LianLiAioReplyKind kind = ReadAndClassifyReply(device, ack, AckTimeoutMs, nowMs);
        if (kind == LianLiAioReplyKind.TransportError)
        {
            _consecutiveFrameFailures++;
            if (_referenceSession)
            {
                _sessionHealth = LianLiSessionHealth.Degraded;
                _healthySinceMs = NeverMs;
            }
            return false;
        }
        _lastFrameAttemptMs = nowMs;
        return true;
    }

    public void OnFrameSucceeded(IHidDevice device, int reportLength, long nowMs, int frameBytes, int chunks)
    {
        _lastFrameTransportSuccessMs = nowMs;
        _consecutiveFrameFailures = 0;
        _lastFrameWriteError = 0;
        _degradedTimeoutProbes = 0;
        _awaitingPostRecoveryFrame = false;
        _sessionHealth = LianLiSessionHealth.Healthy;

        // Only reset recovery budgets after sustained healthy streaming, never after a single write.
        if (_healthySinceMs == NeverMs)
        {
            _healthySinceMs = nowMs;
        }
        else if (nowMs - _healthySinceMs >= RecoveryBudgetResetMs)
        {
            _consecutiveRecoveryAttempts = 0;
            _softReclaimAttempts = 0;
        }

        if (PostFrameAckDrain)
        {
            Span<byte> ack = stackalloc byte[InputBufferLength];
            LianLiAioReplyKind kind = ReadAndClassifyReply(device, ack, AckTimeoutMs, nowMs);
            if (kind == LianLiAioReplyKind.TransportError)
            {
                _consecutiveFrameFailures++;
                if (_referenceSession)
                {
                    _sessionHealth = LianLiSessionHealth.Degraded;
                    _healthySinceMs = NeverMs;
                }
            }
        }
    }

    internal static LianLiAioReplyKind ClassifyReply(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 2)
        {
            return LianLiAioReplyKind.None;
        }
        byte reportId = packet[0];
        byte cmd = packet[1];
        if (reportId == ReportIdA)
        {
            return cmd switch
            {
                CmdHandshake => LianLiAioReplyKind.Status,
                CmdGetFirmware => LianLiAioReplyKind.Firmware,
                CmdResetDevice => LianLiAioReplyKind.ResetAck,
                _ => LianLiAioReplyKind.Unknown,
            };
        }
        if (reportId == ReportIdB || reportId == ReportIdC)
        {
            return cmd switch
            {
                CmdFrameJpeg or CmdFrameH264 => LianLiAioReplyKind.FrameAck,
                CmdLcdControl => LianLiAioReplyKind.ControlAck,
                CmdLcdAvailable => LianLiAioReplyKind.LcdAvailable,
                _ => LianLiAioReplyKind.Unknown,
            };
        }
        return LianLiAioReplyKind.Unknown;
    }

    private LianLiAioReplyKind ReadAndClassifyReply(IHidDevice device, Span<byte> buffer, int timeoutMs, long nowMs)
    {
        buffer.Clear();
        int read = device.Read(buffer, timeoutMs);
        if (read < 0)
        {
            _lastReplyKind = LianLiAioReplyKind.TransportError;
            return LianLiAioReplyKind.TransportError;
        }
        if (read == 0)
        {
            _ackTimeoutCount++;
            _lastReplyKind = LianLiAioReplyKind.None;
            return LianLiAioReplyKind.None;
        }
        var kind = ClassifyReply(buffer[..read]);
        _lastReplyKind = kind;
        switch (kind)
        {
            case LianLiAioReplyKind.FrameAck:
                _validFrameAckCount++;
                _lastValidFrameAckMs = nowMs;
                break;
            case LianLiAioReplyKind.ControlAck:
                // ControlAck proves the control path responded, NOT that the frame pipeline
                // processed an image; keep its timestamp strictly separate from FrameAck.
                _lastValidControlAckMs = nowMs;
                _lastSuccessfulControlExchangeMs = nowMs;
                break;
            case LianLiAioReplyKind.Status:
            case LianLiAioReplyKind.Firmware:
            case LianLiAioReplyKind.LcdAvailable:
            case LianLiAioReplyKind.ResetAck:
                _lastSuccessfulControlExchangeMs = nowMs;
                _unexpectedReplyCount++;
                break;
            default:
                _unexpectedReplyCount++;
                break;
        }
        return kind;
    }

    public void OnFrameFailed(IHidDevice device, int reportLength, long nowMs, int failedChunkIndex, int writeError)
    {
        _consecutiveFrameFailures++;
        _lastFrameWriteError = writeError;
        _healthySinceMs = NeverMs;

        // Only reference sessions run periodic Tick() recovery; non-reference models (Galahad II)
        // must never latch into Degraded where BeforeFrame() would block frames forever.
        if (!_referenceSession)
        {
            return;
        }

        // Any mid-frame chunk failure (chunk > 0, even on ERROR_TIMEOUT 1460) leaves a partial
        // frame in the panel's reassembly buffer and must pause streaming for bounded recovery.
        // Likewise, if the first probe frame immediately after recovery fails, pause right away.
        bool midFrameFailure = failedChunkIndex > 0;
        bool pause = IsFatalTransportError(writeError)
            || midFrameFailure
            || _awaitingPostRecoveryFrame
            || _consecutiveFrameFailures >= FramePauseFailureThreshold;
        if (pause && _sessionHealth == LianLiSessionHealth.Healthy)
        {
            _awaitingPostRecoveryFrame = false;
            _sessionHealth = LianLiSessionHealth.Degraded;
            ServiceLog.Warn(
                $"[{_handlerId}] pausing frame stream after failure at chunk {failedChunkIndex} " +
                $"(err={writeError}, consecutive={_consecutiveFrameFailures}); waiting for bounded recovery");
        }
    }

    internal static bool IsFatalTransportError(int win32Error) =>
        win32Error is Win32ErrorGenFailure
            or Win32ErrorOperationAborted
            or Win32ErrorDeviceNotConnected
            or Win32ErrorAccessDenied
            or Win32ErrorInvalidHandle;

    public int Brightness => _brightness;

    public void SetBrightness(int percent) => _brightness = (byte)Math.Clamp(percent, 0, 100);

    /// <summary>Application mode, so the write that carries the backlight keeps the glass claimed.</summary>
    public bool ApplyBrightness(IHidDevice device, int reportLength)
    {
        var report = Buffer(reportLength);
        if (!SendLcdControl(device, report, LcdSettingMode, _brightness))
        {
            return false;
        }
        // The frame path drains one ack per frame, so a control write must drain its own or
        // the IN endpoint backs up until the panel stops taking output reports.
        Span<byte> ack = stackalloc byte[InputBufferLength];
        ReadAndClassifyReply(device, ack, AckTimeoutMs, _clock());
        return true;
    }

    /// <summary>
    /// LCD control payload: mode, brightness, rotation, four reserved bytes, frame rate.
    /// It rides the same 11-byte sequenced header as a frame chunk, so the frame builder
    /// composes it rather than a second hand-rolled copy of that layout.
    /// </summary>
    private bool SendLcdControl(IHidDevice device, byte[] report, byte mode, byte brightness)
    {
        Span<byte> payload = stackalloc byte[8];
        payload.Clear();
        payload[0] = mode;
        payload[1] = brightness;
        payload[2] = Rotate0;
        payload[7] = _fps;

        JpegPanelProtocol.FillChunk(
            report, JpegPanelHeaderStyle.LianLiSequenced, CmdLcdControl, payload, 0, 0);
        return device.Write(report);
    }

    /// <summary>
    /// The status poll the reference driver runs for the whole session, then the LCD
    /// availability check with bounded recovery. Both ride the hub's lock, so neither
    /// interleaves with a frame.
    /// </summary>
    public bool Tick(IHidDevice device, int reportLength, long nowMs)
    {
        if (!_referenceSession)
        {
            return true;
        }
        if (_sessionHealth == LianLiSessionHealth.Dead)
        {
            return false;
        }
        var report = Buffer(reportLength);
        if (nowMs - _lastKeepaliveMs >= KeepaliveIntervalMs)
        {
            _lastKeepaliveMs = nowMs;
            var observer = _keepaliveObserver;
            bool observed = observer != null && device.ProductId == _observedProductId;
            LianLiAioStatus? status = null;
            bool validatedReply;
            bool sent;
            if (observed)
            {
                sent = SendObservedHandshake(device, report, out status);
                validatedReply = status != null;
            }
            else
            {
                sent = SendHandshake(device, report, readReply: false, out validatedReply);
            }
            if (sent)
            {
                _tickWriteFailures = 0;
                if (validatedReply)
                {
                    _lastSuccessfulControlExchangeMs = nowMs;
                }
            }
            else
            {
                _tickWriteFailures++;
                // If both the frame transport failed with a fatal Win32 error AND the control
                // keepalive failed, the HID handle is dead; drop it cleanly without blasting
                // an MCU reset command into a broken handle.
                if (_sessionHealth == LianLiSessionHealth.Degraded && IsFatalTransportError(_lastFrameWriteError))
                {
                    ServiceLog.Warn($"[{_handlerId}] control keepalive failed after fatal frame error {_lastFrameWriteError}; dropping handle for clean re-attach");
                    _sessionHealth = LianLiSessionHealth.Dead;
                    return false;
                }
                if (_tickWriteFailures >= DeadHandleTicks)
                {
                    ServiceLog.Warn($"[{_handlerId}] status writes keep failing; dropping the handle to re-attach");
                    _sessionHealth = LianLiSessionHealth.Dead;
                    return false;
                }
            }
            if (observed && sent)
            {
                observer!(device, report, status);
            }
        }

        if (_sessionHealth == LianLiSessionHealth.Degraded)
        {
            if ((_consecutiveRecoveryAttempts > 0 || _softReclaimAttempts > 0 || _degradedTimeoutProbes > 0)
                && nowMs - _lastRecoveryMs < RecoveryCooldownMs)
            {
                return true;
            }
            return RecoverDegradedSession(device, report, nowMs);
        }

        bool streamHealthy = _consecutiveFrameFailures == 0
            && ((_lastFrameTransportSuccessMs != NeverMs && nowMs - _lastFrameTransportSuccessMs < StreamActiveWindowMs)
                || (_lastFrameTransportSuccessMs == NeverMs && nowMs - _lastFrameAttemptMs < StreamActiveWindowMs));

        if (nowMs - _lastRecoveryMs < RecoveryCooldownMs || streamHealthy)
        {
            return true;
        }
        return CheckAndRecover(device, report, nowMs);
    }

    /// <summary>
    /// Bounded recovery when frame transport failed and streaming was paused. Prefers a soft
    /// availability probe + application-mode reclaim (avoiding an MCU reset that can perturb
    /// pump/fan control), escalates to bounded reset only when the panel explicitly reports
    /// LCD unavailable, and drops the handle cleanly on transport errors or repeated silence.
    /// </summary>
    private bool RecoverDegradedSession(IHidDevice device, byte[] report, long nowMs)
    {
        _sessionHealth = LianLiSessionHealth.Recovering;
        _lastRecoveryMs = nowMs;

        // After a real frame transport fault, silence on 0x17 is NOT treated as available:
        // only an explicit available reply (0) permits a soft reclaim, and only an explicit
        // unavailable reply triggers an MCU reset.
        LcdAvailabilityResult availability = IsLcdAvailable(device, report, treatSilenceAsAvailable: false, out bool explicitReply);
        if (availability == LcdAvailabilityResult.TransportError)
        {
            ServiceLog.Warn($"[{_handlerId}] availability probe transport error during recovery; dropping handle without MCU reset");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }

        if (availability == LcdAvailabilityResult.TimeoutOrUnknown)
        {
            if (++_degradedTimeoutProbes < MaxDegradedTimeoutProbes)
            {
                ServiceLog.Warn($"[{_handlerId}] availability probe silent during recovery ({_degradedTimeoutProbes}/{MaxDegradedTimeoutProbes}); retrying after cooldown without MCU reset");
                _sessionHealth = LianLiSessionHealth.Degraded;
                return true;
            }
            ServiceLog.Warn($"[{_handlerId}] availability probe remained silent after {MaxDegradedTimeoutProbes} attempts; dropping handle without MCU reset");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }

        if (availability == LcdAvailabilityResult.Available)
        {
            if (explicitReply)
            {
                _lastSuccessfulControlExchangeMs = nowMs;
            }
            _degradedTimeoutProbes = 0;
            if (++_softReclaimAttempts > MaxSoftReclaimAttempts)
            {
                ServiceLog.Warn($"[{_handlerId}] frame transport kept failing after {MaxSoftReclaimAttempts} soft reclaims; dropping handle to re-attach");
                _sessionHealth = LianLiSessionHealth.Dead;
                return false;
            }
            if (!SendLcdControl(device, report, ModeApplication, _brightness))
            {
                ServiceLog.Warn($"[{_handlerId}] soft reclaim rejected during recovery; dropping handle to re-attach");
                _sessionHealth = LianLiSessionHealth.Dead;
                return false;
            }
            DrainAck(device);
            _consecutiveFrameFailures = 0;
            _lastFrameWriteError = 0;
            _unavailableCount = 0;
            _healthySinceMs = NeverMs;
            _awaitingPostRecoveryFrame = true;
            Interlocked.Increment(ref _recoveryGeneration);
            _sessionHealth = LianLiSessionHealth.Healthy;
            ServiceLog.Info($"[{_handlerId}] session recovered via soft reclaim ({_softReclaimAttempts}/{MaxSoftReclaimAttempts}); resuming frames");
            return true;
        }

        // Explicit LcdAvailabilityResult.Unavailable reply from the panel.
        _degradedTimeoutProbes = 0;
        if (explicitReply)
        {
            _lastSuccessfulControlExchangeMs = nowMs;
        }
        if (++_consecutiveRecoveryAttempts > MaxRecoveryAttempts)
        {
            ServiceLog.Warn($"[{_handlerId}] LCD still unavailable after {MaxRecoveryAttempts} recovery attempts; dropping handle to re-attach");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }

        ServiceLog.Warn($"[{_handlerId}] degraded session LCD reported unavailable; attempting bounded reset ({_consecutiveRecoveryAttempts}/{MaxRecoveryAttempts})");
        if (ResetDevice(device, report))
        {
            ServiceLog.Info($"[{_handlerId}] panel reset; reclaiming the glass");
            _sleep(PostResetDelayMs, CancellationToken.None);
        }
        else
        {
            ServiceLog.Warn($"[{_handlerId}] panel reset failed; trying reclaim anyway");
        }
        if (!SendLcdControl(device, report, ModeApplication, _brightness))
        {
            ServiceLog.Warn($"[{_handlerId}] reclaim after bounded reset rejected; dropping handle to re-attach");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }
        DrainAck(device);
        _consecutiveFrameFailures = 0;
        _lastFrameWriteError = 0;
        _unavailableCount = 0;
        _healthySinceMs = NeverMs;
        _awaitingPostRecoveryFrame = true;
        Interlocked.Increment(ref _recoveryGeneration);
        _sessionHealth = LianLiSessionHealth.Healthy;
        return true;
    }

    /// <summary>False when the handle can no longer reach the panel, so the hub must re-attach from scratch.</summary>
    private bool CheckAndRecover(IHidDevice device, byte[] report, long nowMs)
    {
        LcdAvailabilityResult availability = IsLcdAvailable(device, report, treatSilenceAsAvailable: true, out bool explicitReply);
        if (availability == LcdAvailabilityResult.Available)
        {
            _unavailableCount = 0;
            if (explicitReply)
            {
                _lastSuccessfulControlExchangeMs = nowMs;
            }
            return true;
        }
        if (availability == LcdAvailabilityResult.TransportError)
        {
            // Never blast an MCU reset command into a handle that failed HID read/write.
            if (++_unavailableCount < UnavailableThreshold)
            {
                return true;
            }
            _unavailableCount = 0;
            _lastRecoveryMs = nowMs;
            ServiceLog.Warn($"[{_handlerId}] availability probe transport failed; dropping handle without MCU reset");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }
        if (++_unavailableCount < UnavailableThreshold)
        {
            return true;
        }
        _unavailableCount = 0;
        _lastRecoveryMs = nowMs;
        if (availability == LcdAvailabilityResult.TimeoutOrUnknown)
        {
            ServiceLog.Warn($"[{_handlerId}] availability probe timed out; dropping handle without MCU reset");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }
        ServiceLog.Warn($"[{_handlerId}] LCD reported unavailable; resetting the panel");
        if (ResetDevice(device, report))
        {
            ServiceLog.Info($"[{_handlerId}] panel reset; reclaiming the glass");
            _sleep(PostResetDelayMs, CancellationToken.None);
        }
        else
        {
            ServiceLog.Warn($"[{_handlerId}] panel reset failed; reclaiming the glass anyway");
        }
        // A reset that re-enumerates USB leaves this handle dead: the claim write fails, and
        // only a fresh attach (settle included) reopens the panel.
        if (!SendLcdControl(device, report, ModeApplication, _brightness))
        {
            ServiceLog.Warn($"[{_handlerId}] reclaim after reset was rejected; dropping the handle to re-attach");
            _sessionHealth = LianLiSessionHealth.Dead;
            return false;
        }
        DrainAck(device);
        _awaitingPostRecoveryFrame = true;
        Interlocked.Increment(ref _recoveryGeneration);
        return true;
    }

    /// <summary>
    /// Four-way availability probe separating explicit available/unavailable replies,
    /// silence/timeout, and HID transport errors (failed write or read &lt; 0).
    /// </summary>
    private LcdAvailabilityResult IsLcdAvailable(
        IHidDevice device,
        byte[] report,
        bool treatSilenceAsAvailable,
        out bool explicitReply)
    {
        explicitReply = false;
        report.AsSpan().Clear();
        report[0] = ReportIdB;
        report[1] = CmdLcdAvailable;
        if (!device.Write(report))
        {
            return LcdAvailabilityResult.TransportError;
        }
        Span<byte> reply = stackalloc byte[InputBufferLength];
        for (int i = 0; i < MaxStaleReads; i++)
        {
            reply.Clear();
            int read = device.Read(reply, AvailabilityTimeoutMs);
            if (read < 0)
            {
                return LcdAvailabilityResult.TransportError;
            }
            if (read == 0)
            {
                return treatSilenceAsAvailable
                    ? LcdAvailabilityResult.Available
                    : LcdAvailabilityResult.TimeoutOrUnknown;
            }
            if (reply[1] != CmdLcdAvailable)
            {
                continue;
            }
            explicitReply = true;
            int length = (reply[9] << 8) | reply[10];
            return length == 1 && reply[BHeaderLength] == 0
                ? LcdAvailabilityResult.Available
                : LcdAvailabilityResult.Unavailable;
        }
        return treatSilenceAsAvailable
            ? LcdAvailabilityResult.Available
            : LcdAvailabilityResult.TimeoutOrUnknown;
    }

    private bool ResetDevice(IHidDevice device, byte[] report)
    {
        LianLiAioProtocol.FillACommand(report, CmdResetDevice, ReadOnlySpan<byte>.Empty);
        if (!device.Write(report))
        {
            return false;
        }
        Span<byte> reply = stackalloc byte[InputBufferLength];
        for (int i = 0; i < ResetMaxReads; i++)
        {
            reply.Clear();
            int read = device.Read(reply, ResetTimeoutMs);
            if (read <= 0)
            {
                return false;
            }
            if (read > LianLiAioProtocol.AHeaderLength && reply[1] == CmdResetDevice)
            {
                return reply[LianLiAioProtocol.AHeaderLength] == 1;
            }
        }
        return false;
    }

    private bool SendHandshake(IHidDevice device, byte[] report, bool readReply, out bool validatedReply)
    {
        validatedReply = false;
        LianLiAioProtocol.FillACommand(report, CmdHandshake, ReadOnlySpan<byte>.Empty);
        if (!device.Write(report))
        {
            return false;
        }
        Span<byte> reply = stackalloc byte[InputBufferLength];
        if (!readReply)
        {
            // Keepalive: drain the IN endpoint and only credit control exchange on a validated status reply.
            int read = device.Read(reply, AckTimeoutMs);
            validatedReply = read > 0 && ClassifyReply(reply[..read]) == LianLiAioReplyKind.Status;
            return true;
        }
        for (int attempt = 0; attempt < 4; attempt++)
        {
            reply.Clear();
            int read = device.Read(reply, HandshakeTimeoutMs);
            if (read <= 0)
            {
                return false;
            }
            if (ClassifyReply(reply[..read]) == LianLiAioReplyKind.Status)
            {
                validatedReply = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>The keepalive for an observed product: frame acks can queue ahead of the status reply, so a few reads look for it.</summary>
    private bool SendObservedHandshake(IHidDevice device, byte[] report, out LianLiAioStatus? status)
    {
        status = null;
        LianLiAioProtocol.FillACommand(report, CmdHandshake, ReadOnlySpan<byte>.Empty);
        if (!device.Write(report))
        {
            return false;
        }
        Span<byte> reply = stackalloc byte[InputBufferLength];
        for (int i = 0; i < ObservedMaxReads; i++)
        {
            reply.Clear();
            int read = device.Read(reply, AckTimeoutMs);
            if (read <= 0)
            {
                break;
            }
            status = LianLiAioProtocol.ParseStatus(reply[..read]);
            if (status != null)
            {
                break;
            }
        }
        return true;
    }

    private static void DrainAck(IHidDevice device)
    {
        Span<byte> ack = stackalloc byte[InputBufferLength];
        device.Read(ack, AckTimeoutMs);
    }

    /// <summary>
    /// Writes the firmware A-command and reads until the matching response arrives, since
    /// a stale reply from a previous session can still be queued. Returns null on timeout.
    /// In reference sessions (HydroShift LCD), drains the second 0x86 date/time packet that
    /// FW 1.3 always emits after the version string so it does not linger in the IN queue.
    /// </summary>
    private string? ReadFirmware(IHidDevice device, byte[] report)
    {
        LianLiAioProtocol.FillACommand(report, CmdGetFirmware, ReadOnlySpan<byte>.Empty);
        if (!device.Write(report))
        {
            return null;
        }

        Span<byte> reply = stackalloc byte[InputBufferLength];
        for (int attempt = 0; attempt < 4; attempt++)
        {
            reply.Clear();
            int read = device.Read(reply, FirmwareTimeoutMs);
            if (read <= 0)
            {
                return null;
            }
            if (reply[1] != CmdGetFirmware)
            {
                continue;
            }
            int length = Math.Min((int)reply[5], AMaxPayload);
            if (length <= 0)
            {
                return null;
            }
            string version = Encoding.ASCII.GetString(reply.Slice(LianLiAioProtocol.AHeaderLength, length)).TrimEnd('\0').Trim();
            _firmwareVersion = version;

            if (_referenceSession)
            {
                // HydroShift FW 1.3 emits two 0x86 replies: version string, then build date/time.
                // Drain up to two packets within a short timeout so a stale interleaved reply
                // is skipped without breaking older firmware that emits only one 0x86 packet.
                for (int drain = 0; drain < 2; drain++)
                {
                    reply.Clear();
                    int dateRead = device.Read(reply, FirmwareDateDrainTimeoutMs);
                    if (dateRead <= 0)
                    {
                        break;
                    }
                    if (ClassifyReply(reply[..dateRead]) == LianLiAioReplyKind.Firmware
                        && dateRead > LianLiAioProtocol.AHeaderLength)
                    {
                        int dateLen = Math.Min((int)reply[5], AMaxPayload);
                        if (dateLen > 0)
                        {
                            _firmwareDate = Encoding.ASCII.GetString(reply.Slice(LianLiAioProtocol.AHeaderLength, dateLen)).TrimEnd('\0').Trim();
                        }
                        break;
                    }
                    _unexpectedReplyCount++;
                }
            }
            return version;
        }
        return null;
    }

    private byte[] Buffer(int reportLength)
    {
        if (_report == null || _report.Length != reportLength)
        {
            _report = new byte[reportLength];
        }
        return _report;
    }
}
