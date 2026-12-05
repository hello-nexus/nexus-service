using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// The HydroShift II's pump, fan headers and ring, driven over the LCD's pipe between
/// frames. Every write here goes through <see cref="BulkPanelHub.Exchange{T}"/>, so this
/// loop is the only AIO writer and never interleaves with a frame.
/// </summary>
public sealed class HydroShift2Aio : BackgroundService
{
    private const int TickMs = 250;
    private const int ParamsPollMs = 1000;
    private const int SwitchPollMs = 2000;

    /// <summary>Settle before the overlay wipe after an unlock, so the push does not race the link coming back.</summary>
    public const int WakeOverlaySettleMs = 1500;

    /// <summary>L-Connect resends pump/fan on this cadence; a single low pump target drifted back up within seconds (measured).</summary>
    private const int PumpFanResendMs = 3600;

    /// <summary>
    /// The firmware acks nothing else while it applies a ring upload, so each upload hitches the glass for its own answer time
    /// (measured). Gap between changed still uploads: L-Connect sent stills as little as this far apart (captured), each hitching the
    /// glass only for the short time a still takes to answer.
    /// </summary>
    private const int RingMinIntervalMs = 500;

    /// <summary>
    /// A loop upload is far larger than a still and takes several times as long to answer, so it is not held to the still cadence:
    /// the next one waits this many times its own answer latency (at least <see cref="RingMinIntervalMs"/>), which bounds the share of
    /// time loop uploads hold the glass to one over this factor. The latest loop always goes out when the wait ends.
    /// </summary>
    private const int LoopGateLatencyFactor = 3;

    /// <summary>
    /// Gap between uploads that follow a live source with no configuration change. Nothing captured from the vendor sustains an
    /// upload this often for more than a few seconds, so a continuous stream keeps the gap that bounded its glass stalls.
    /// </summary>
    private const int RingStreamMinIntervalMs = 2000;

    /// <summary>
    /// L-Connect re-sent identical stills this far apart, more than once for some and not at all for others (captured). A customer's
    /// report of a still the cooler answered but did not show is the reason Nexus sends each still a second time. A loop is never repeated:
    /// the vendor sent its only loop once, and a copy would restart the animation.
    /// </summary>
    private const int RingRepeatMs = 500;

    /// <summary>Switch D: when the first repeat of a still goes out, counted from the send start of its first copy.</summary>
    internal const int StillRepeatFirstMs = 1000;

    /// <summary>Switch D: when the second repeat goes out, counted from the send start of the first copy.</summary>
    internal const int StillRepeatSecondMs = 2000;

    /// <summary>Switch C: the gap between distinct still uploads, the spacing L-Connect kept between distinct uploads (captured).</summary>
    internal const int StillSpacingMs = 1000;

    /// <summary>
    /// The firmware leaves ring uploads unanswered while bound to a dongle and for ~13 s after
    /// it is released (measured), and each unanswered upload stalls the glass for seconds.
    /// </summary>
    private const int RingAfterWirelessHoldMs = 20_000;

    /// <summary>First retry after an unanswered ring upload, past the few-second stall it causes (measured); doubles up to the cap.</summary>
    private const int RingRetryMs = 5000;
    private const int RingRetryMaxMs = 40_000;

    /// <summary>
    /// At a cold boot the firmware draws its coolant overlay after the connect-time wipe, so the
    /// wipe is sent once more this long after the unit is first read.
    /// </summary>
    internal const int ConnectRewipeMs = 5000;

    /// <summary>A unit that lost power in sleep reboots to its own screen behind an open pipe, so the wipe is sent again once it has settled.</summary>
    internal const int ResumeRewipeMs = 12_000;

    /// <summary>An unanswered scheduled wipe is retried this many times, spaced past the stall it causes.</summary>
    internal const int RewipeRetries = 3;
    internal const int RewipeRetryMs = RingRetryMs;

    /// <summary>Longest wait after a unit attaches for the dongle to report before its ring is uploaded anyway.</summary>
    internal const int OwnershipWaitMaxMs = 15_000;

    private readonly BulkPanelHub _hub;
    private readonly HydroShift2LcdDriver _driver;
    private readonly Func<string?, bool> _wirelessOwns;
    private readonly Func<string, bool> _nexusWidgets;
    private readonly Func<long> _ownershipMark;
    private readonly Func<long, bool> _ownershipSettledSince;

    private readonly object _lock = new();
    private HydroShift2Params? _params;
    private readonly bool[] _fanSeen = new bool[HydroShift2Protocol.FanSlots];
    private int? _pumpDuty;
    private readonly int?[] _fanDuty = new int?[HydroShift2Protocol.FanSlots];
    private byte[]? _sentFans;
    private bool _pumpFanDirty;
    private byte[]? _ring;
    private int _ringFrames;
    private bool _ringStill;
    private bool _ringKeepPhase;

    /// <summary>Where answered ring uploads are logged; tests own it.</summary>
    internal Action<string> UploadLog { get; set; } = message => ServiceLog.Info(message);

    /// <summary>Millisecond clock the answer latency is measured with; tests replace it.</summary>
    internal Func<long> TickClock { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// Where a loop of this shape is in the unit's playback: the frame of the loop as the writer built it (before any rotation) that
    /// the unit was showing at <paramref name="at"/>, and the time the answered upload started playing. False unless the last answered upload belongs to <paramref name="lineage"/> and has this shape.
    /// </summary>
    internal bool TryGetLoopPhase(int lineage, int frames, int leds, byte interval, out int firstFrame, out long at)
    {
        lock (_lock)
        {
            firstFrame = _answeredFirst;
            at = _answeredAt;
            return _answeredAt != 0 && _answeredRoot == lineage && _answeredFrames == frames && _answeredLeds == leds && _answeredInterval == interval;
        }
    }

    /// <summary>The lineage of the upload most recently queued: a loop and the brightness re-uploads that continue it share one.</summary>
    internal int QueuedLineage { get { lock (_lock) { return _ringRoot; } } }

    /// <summary>Where the second copy of an upload is logged; tests own it.</summary>
    internal Action<string> RepeatLog { get; set; } = message => ServiceLog.Info(message);

    /// <summary>Where unanswered and refused ring uploads are reported; tests own it.</summary>
    internal Action<string> WarnLog { get; set; } = message => ServiceLog.Warn(message);

    /// <summary>A stream logs at most one upload per this interval, with a count of those it skipped.</summary>
    private const long StreamLogIntervalMs = 60_000;

    /// <summary>
    /// The last upload of a stream is logged once this long passes with no further one. Whether an upload belongs to a stream is
    /// decided by the writer: a still that follows a lighting configuration change is a user change and always logs.
    /// </summary>
    private const long StreamWindowMs = 10_000;
    private long _lastStillUploadAt;
    private bool _ringUserChange;
    private string? _pendingUploadLog;
    private int _suppressedUploads;
    private long _lastUploadLogAt = -StreamLogIntervalMs;
    private int _ringLeds = HydroShift2Protocol.RingLedCount;
    private byte _ringInterval;
    private bool _ringDirty;
    private bool _ringRefusedLogged;
    private bool _diagnosticFailureLogged;

    private long _lastParamsAt;
    private long _lastPumpFanAt;
    private long _lastRingAt;
    private long _lastDistinctStillAt = long.MinValue;

    private HydroShift2Switches? _switchesOverride;

    /// <summary>Where the unpinned switches come from; tests replace it so none touches the process-wide value.</summary>
    internal Func<HydroShift2Switches> SwitchSource { get; set; } = () => HydroShift2Switches.Current;

    /// <summary>The upload switches in force, read fresh each time so a reloaded file applies from the next upload; tests pin them.</summary>
    internal HydroShift2Switches Switches
    {
        get => _switchesOverride ?? SwitchSource();
        set => _switchesOverride = value;
    }
    private long _ringHoldUntil;
    private long _ringBackoffUntil;
    private bool _ringFresh;
    private bool _ringBypassLeft;
    private int _ringRetryMs;
    private bool _wirelessHeld;
    private bool _wasAvailable;
    private bool _driving;
    private volatile bool _overlayClear;
    private long _overlayClearNotBefore;
    private bool _rewipeArmed = true;
    private long _rewipeAt;
    private int _rewipeRetriesLeft;
    private volatile bool _resumed;
    private long _ringResendAt;
    private long _repeatAt;
    private long _repeatOriginAt;
    private int _repeatCopiesLeft;
    private bool _repeatPrecise;
    private byte[]? _repeatBuffer;
    private int _repeatFrames;
    private int _repeatLeds;
    private byte _repeatInterval;
    private long _answeredAt;
    private long _tickClockAtTick;
    private int _ringRoot;
    private int _queuedRoot;
    private int _answeredRoot;
    private int _answeredFrames;
    private int _answeredLeds;
    private byte _answeredInterval;
    private int _answeredFirst;
    private long _loopGateUntil;
    private long _attachedAt;
    private long _attachMark;

    /// <summary>Whether the glass showed the AIO's own screen at the last check; null until a reading after connect names the unit.</summary>
    private bool? _ownScreen;

    /// <param name="wirelessOwns">True while a wireless dongle Nexus drives has this unit (by radio MAC; null before the first reading) bound; that link then owns pump, fans and ring.</param>
    /// <param name="ownershipMark">The dongle's poll counter, recorded when the unit attaches; null counts as always settled.</param>
    /// <param name="ownershipSettledSince">True once the dongle has reported what it has bound since that mark, or is known absent. Until then (or the cap) no ring is uploaded, because a unit bound to the dongle stops answering for the session after one.</param>
    /// <param name="nexusWidgets">False for a unit (by radio MAC) whose glass the user gave to its own wireless screen; null keeps Nexus widgets on every unit.</param>
    public HydroShift2Aio(BulkPanelHub hub, HydroShift2LcdDriver driver, Func<string?, bool> wirelessOwns, Func<string, bool>? nexusWidgets = null, Func<long>? ownershipMark = null, Func<long, bool>? ownershipSettledSince = null)
    {
        _ownershipMark = ownershipMark ?? (() => 0);
        _ownershipSettledSince = ownershipSettledSince ?? (_ => true);
        _hub = hub;
        _driver = driver;
        _wirelessOwns = wirelessOwns;
        _nexusWidgets = nexusWidgets ?? (_ => true);
        driver.StreamResumed += ClearScreenOverlay;
    }

    /// <summary>The wireless link owns this unit and the user chose its own screen over Nexus widgets, so the glass is not streamed.</summary>
    public bool ShowsOwnScreen => Params?.Mac is { } mac && _wirelessOwns(mac) && !_nexusWidgets(mac);

    /// <summary>
    /// Raised from the loop with the unit's MAC and <see cref="ShowsOwnScreen"/> after a connect
    /// and on every change, so the panel stream stops or starts at once. The AIO's own screen
    /// then needs a switch to RF control sent after the stream stopped: the connect handshake
    /// and the frames wiped what an earlier switch drew.
    /// </summary>
    public event Action<string, bool>? ScreenOwnerChanged;

    /// <summary>Wipes what the firmware drew over the glass once the unit is read, unless it shows its own screen by then.</summary>
    public void ClearScreenOverlay() => ClearScreenOverlay(0);

    /// <summary>Same wipe, held back for a settle so the first push after an unlock does not land on a link still coming up.</summary>
    public void ClearScreenOverlay(int settleMs)
    {
        Volatile.Write(ref _overlayClearNotBefore, settleMs > 0 ? Environment.TickCount64 + settleMs : 0);
        _overlayClear = true;
    }

    /// <summary>Called on a system resume; the loop wipes the overlay again and re-sends the ring once the unit has settled.</summary>
    public void OnSystemResumed() => _resumed = true;

    /// <summary>Connected over USB and not handed to the wireless link.</summary>
    public bool IsAvailable => _hub.IsConnected && !_wirelessOwns(Params?.Mac);

    public HydroShift2Params? Params { get { lock (_lock) { return _params; } } }

    /// <summary>The connected head is the round LCD-C.</summary>
    public bool Round => _driver.Round;

    /// <summary>Raised from the loop when <see cref="IsAvailable"/> flips and when a fan slot first reports a speed, so lighting zones follow the fans.</summary>
    public event Action? AvailabilityChanged;

    /// <summary>A fan slot counts once it has reported a speed this connection, so a fan stopped at 0% keeps its channel.</summary>
    public bool FanPresent(int slot) { lock (_lock) { return _fanSeen[slot]; } }

    /// <summary>The highest fan slot that has reported a speed, or -1 when none has; any fan widens the ring upload to every fan slot.</summary>
    public int HighestFanSlot()
    {
        lock (_lock)
        {
            for (int i = _fanSeen.Length - 1; i >= 0; i--)
            {
                if (_fanSeen[i]) return i;
            }
            return -1;
        }
    }

    public int? PumpDuty { get { lock (_lock) { return _pumpDuty; } } }

    public int? FanDuty(int slot) { lock (_lock) { return _fanDuty[slot]; } }

    /// <summary>The duty percent last written to a fan slot, driven or default, or null before any write.</summary>
    public int? SentFanDuty(int slot) { lock (_lock) { return _sentFans is { } fans ? fans[slot] * 100 / 255 : null; } }

    /// <summary>Drives the pump at a duty percent, or lets go of it with null.</summary>
    public void SetPumpDuty(int? dutyPercent)
    {
        lock (_lock)
        {
            if (_pumpDuty == dutyPercent) return;
            _pumpDuty = dutyPercent;
            _pumpFanDirty = true;
        }
    }

    public void SetFanDuty(int slot, int? dutyPercent)
    {
        lock (_lock)
        {
            if (_fanDuty[slot] == dutyPercent) return;
            _fanDuty[slot] = dutyPercent;
            _pumpFanDirty = true;
        }
    }

    /// <summary>Sets the ring to one still frame of packed RGB; unchanged colours are not re-sent.</summary>
    public void SetRing(ReadOnlySpan<byte> rgb) => SetRingAnimation(rgb, 1, 1);

    /// <summary>A still as the vendor app sends it: the one frame repeated <see cref="HydroShift2Protocol.StillFrames"/> times at <see cref="HydroShift2Protocol.StillIntervalTicks"/>.</summary>
    internal static byte[] ExpandStill(ReadOnlySpan<byte> frame)
    {
        var bytes = new byte[frame.Length * HydroShift2Protocol.StillFrames];
        for (int f = 0; f < HydroShift2Protocol.StillFrames; f++)
        {
            frame.CopyTo(bytes.AsSpan(f * frame.Length));
        }
        return bytes;
    }

    /// <summary>One compact line for an answered ring upload: shape, latency and the first LED of the ring and of each fan.</summary>
    internal static string DescribeUpload(ReadOnlySpan<byte> frames, int frameCount, int leds, byte interval, long latencyMs, int compressedBytes, byte[]? replyStatus = null, bool repeat = false)
    {
        var line = new System.Text.StringBuilder()
            .Append(repeat ? "ring upload repeated and answered: " : "ring upload answered: ").Append(frameCount).Append(" frames x ").Append(leds).Append(" LEDs, interval ").Append(interval)
            .Append(", ").Append(compressedBytes).Append(" B, ").Append(latencyMs).Append(" ms, ");
        if (replyStatus is not null)
        {
            line.Append("reply ").Append(DescribeStatus(replyStatus)).Append(", ");
        }
        line.Append("first LED ring ");
        AppendColor(line, frames, 0);
        for (int fan = 0; fan < HydroShift2Protocol.FanSlots && leds > HydroShift2Protocol.RingLedCount; fan++)
        {
            line.Append(" fan").Append(fan + 1).Append(' ');
            AppendColor(line, frames, HydroShift2Protocol.RingLedCount + (fan * HydroShift2Protocol.FanLedCount));
        }
        return line.ToString();
    }

    /// <summary>The identifying part of an upload log line: stream shape, hashes of the frames and of the stream, and the switches in force.</summary>
    internal static string Fingerprint(HydroShift2Protocol.RingUpload upload, int frameCount, byte interval, HydroShift2Switches switches) =>
        $"uz {upload.Compressed.Length} B hdr {upload.Stats.HeaderDictSize} maxdist {upload.Stats.MaxDistance} frames {frameCount} interval {interval} raw {upload.RawHash} stream {upload.CompressedHash} switches {switches}";

    internal HydroShift2UploadKeeper Keeper { get; } = new(() => Diagnostics.DeviceIncidentLog.SharedDirectoryOverride?.Invoke() ?? ServiceLog.LogsDirectory);

    private static string DescribeStatus(byte[] status) => string.Join(' ', Array.ConvertAll(status, b => b.ToString("X2")));

    private static void AppendColor(System.Text.StringBuilder line, ReadOnlySpan<byte> frames, int led)
    {
        var at = led * 3;
        line.Append('#').Append(frames[at].ToString("X2")).Append(frames[at + 1].ToString("X2")).Append(frames[at + 2].ToString("X2"));
    }

    /// <summary>
    /// Sets the ring, and the fans after it, to an animation the firmware loops (packed RGB frames
    /// of the ring's LEDs, then every fan slot's when any fan is known; interval in firmware
    /// ticks); an unchanged one is not re-sent. Returns true when a new animation was queued.
    /// <paramref name="userChange"/> is false only for a still that follows a live source without any lighting configuration change.
    /// <paramref name="keepPhase"/> marks a loop that is the one already playing at a different brightness: it is sent rotated to
    /// the frame the unit has reached, so it does not restart.
    /// </summary>
    public bool SetRingAnimation(ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, bool userChange = true, bool keepPhase = false)
    {
        var ledCount = frameCount > 0 ? frames.Length / frameCount / 3 : HydroShift2Protocol.RingLedCount;
        var still = frameCount == 1;
        lock (_lock)
        {
            // A still is kept as its one frame and expanded to the vendor format when the upload is built.
            // A still has no animation, so its interval does not make two identical frames different.
            if (_ring is not null && _ringStill == still && _ringFrames == frameCount && (still || _ringInterval == intervalTicks) && _ringLeds == ledCount && frames.SequenceEqual(_ring))
            {
                _ringUserChange |= userChange && _ringDirty;
                return false;
            }
            _ringUserChange |= userChange || !still;
            _ring = frames.ToArray();
            _ringStill = still;
            _ringLeds = ledCount;
            _ringFrames = frameCount;
            _ringInterval = intervalTicks;
            _ringKeepPhase = keepPhase;
            // A loop that continues the one playing keeps its lineage; any other upload starts a new one.
            _ringRoot = keepPhase && _ringRoot != 0 ? _ringRoot : ++_queuedRoot;
            _ringDirty = true;
            _ringFresh = true;
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] upload experiments: {Switches} (file: {HydroShift2Switches.CurrentSource ?? "none"})");
        _ = WatchSwitchesAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick(Environment.TickCount64);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] aio tick failed: {ex.Message}");
            }
            try
            {
                var next = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                var earlyFor = 0L;
                while (!next.IsCompleted && RepeatDueInMs(Environment.TickCount64, out var repeatAt) is { } due && repeatAt != earlyFor)
                {
                    // A copy due between ticks gets its own wake, once, so it is not up to a tick late.
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var won = await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(due + 1), wake.Token)).ConfigureAwait(false);
                    wake.Cancel();
                    if (won == next || stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    earlyFor = repeatAt;
                    try
                    {
                        Tick(Environment.TickCount64);
                    }
                    catch (Exception ex)
                    {
                        ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] aio tick failed: {ex.Message}");
                    }
                }
                if (!await next.ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        ReleaseUploadLog(Environment.TickCount64);
    }

    /// <summary>Polls the switch file on its own timer so the device tick never touches the disk for it.</summary>
    private static async Task WatchSwitchesAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SwitchPollMs));
        try
        {
            var failureLogged = false;
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    HydroShift2Switches.Watcher.Poll();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!failureLogged)
                    {
                        failureLogged = true;
                        ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] switch file poll failed: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The held upload line is written once no tick can still be running. When the host's shutdown timeout passes with a tick still
    /// in flight, the loop writes it itself as it exits, instead of this thread racing the tick.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (ExecuteTask is null || ExecuteTask.IsCompleted)
        {
            ReleaseUploadLog(Environment.TickCount64);
        }
    }

    /// <summary>Milliseconds until a precisely scheduled still copy is due, or null when none is waiting; <paramref name="at"/> is its due time.</summary>
    internal long? RepeatDueInMs(long now, out long at)
    {
        lock (_lock)
        {
            at = _repeatAt;
            return _repeatPrecise && _repeatAt != 0 && _repeatBuffer is not null && !_ringDirty ? Math.Max(0, _repeatAt - now) : null;
        }
    }

    internal void Tick(long now)
    {
        _tickClockAtTick = TickClock();
        if (!_hub.IsConnected)
        {
            // Cleared even while the dongle owns the unit, so a reconnect starts without a hold.
            _ringHoldUntil = 0;
            _ringBackoffUntil = 0;
            _ringBypassLeft = false;
            _ringRetryMs = 0;
            _wirelessHeld = false;
            _overlayClear = false;
            _rewipeArmed = true;
            _rewipeAt = 0;
            _rewipeRetriesLeft = 0;
            _resumed = false;
            _ringResendAt = 0;
            _repeatAt = 0;
            _answeredAt = 0;
            _loopGateUntil = 0;
            _ownScreen = null;
            _attachedAt = 0;
            // A reconnect reads the unit again, even while the dongle owns it and OnDisconnected is skipped.
            lock (_lock)
            {
                _params = null;
                // Fans are found again on the next connection, also when the dongle owned the unit at unplug.
                Array.Clear(_fanSeen);
                _ringKeepPhase = false;
            }
            _lastParamsAt = 0;
            ReleaseUploadLog(now);
            if (_wasAvailable)
            {
                OnDisconnected();
                RaiseAvailabilityChanged();
            }
            return;
        }

        if (_attachedAt == 0)
        {
            _attachedAt = now;
            _attachMark = _ownershipMark();
        }

        if (now - _lastParamsAt >= ParamsPollMs)
        {
            _lastParamsAt = now;
            var reading = _hub.Exchange(pipe => _driver.ReadParams(pipe), (HydroShift2Params?)null);
            if (reading is not null)
            {
                var fanAppeared = false;
                lock (_lock)
                {
                    _params = reading;
                    for (int i = 0; i < _fanSeen.Length; i++)
                    {
                        if (reading.FanRpm[i] > 0 && !_fanSeen[i])
                        {
                            _fanSeen[i] = true;
                            fanAppeared = true;
                        }
                    }
                }
                if (fanAppeared)
                {
                    // Lighting zones follow the fans that report a speed; the writer then queues a wider upload.
                    RaiseAvailabilityChanged();
                }
            }
        }

        if (Params is { } current)
        {
            var own = ShowsOwnScreen;
            if (_rewipeArmed)
            {
                _rewipeArmed = false;
                _rewipeAt = now + ConnectRewipeMs;
                _rewipeRetriesLeft = RewipeRetries;
            }
            if (_resumed)
            {
                _resumed = false;
                _rewipeAt = now + ResumeRewipeMs;
                _rewipeRetriesLeft = RewipeRetries;
                _ringResendAt = now + ResumeRewipeMs;
                _loopGateUntil = 0;
                _answeredAt = 0;
                ServiceLog.Info($"[{HydroShift2LcdDriver.Id}] resumed; wiping the firmware overlay again once the display settles");
            }
            if (own != _ownScreen)
            {
                // Nexus widgets taking the glass back wipe the AIO's screen; after a connect the handshake already did.
                if (!own && _ownScreen is not null)
                {
                    _overlayClear = true;
                }
                _ownScreen = own;
                RaiseScreenOwnerChanged(current.Mac, own);
            }
            var rewipe = _rewipeAt != 0 && now >= _rewipeAt;
            if (rewipe)
            {
                _rewipeAt = 0;
            }
            var clearDue = _overlayClear && now >= Volatile.Read(ref _overlayClearNotBefore);
            if (clearDue || rewipe)
            {
                if (clearDue)
                {
                    _overlayClear = false;
                }
                var attempted = false;
                if (!own && !_hub.Exchange(pipe => { attempted = true; return _driver.ClearOverlay(pipe); }, false) && attempted)
                {
                    ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] overlay wipe unanswered");
                    if (_ringResendAt != 0)
                    {
                        // An upload right behind an unanswered wipe would eat the spacing its retry relies on.
                        _ringResendAt = Math.Max(_ringResendAt, now + RewipeRetryMs);
                    }
                    if (rewipe && _rewipeRetriesLeft > 0)
                    {
                        _rewipeRetriesLeft--;
                        _rewipeAt = now + RewipeRetryMs;
                    }
                }
            }
            if (_ringResendAt != 0 && now >= _ringResendAt && _rewipeAt == 0)
            {
                _ringResendAt = 0;
                lock (_lock)
                {
                    _ringDirty = _ring is not null;
                    _ringKeepPhase = false;
                }
            }
        }

        var available = IsAvailable;
        if (available != _wasAvailable)
        {
            _wasAvailable = available;
            if (available)
            {
                // Back from the wireless link, which may have repainted the ring.
                lock (_lock)
                {
                    _ringDirty = _ring is not null;
                    _ringKeepPhase = false;
                }
                if (_wirelessHeld)
                {
                    _wirelessHeld = false;
                    _ringHoldUntil = now + RingAfterWirelessHoldMs;
                }
            }
            RaiseAvailabilityChanged();
        }
        if (!available)
        {
            ReleaseUploadLog(now);
            _repeatAt = 0;
            _answeredAt = 0;
            _loopGateUntil = 0;
            _wirelessHeld = true;
            return;
        }

        SendPumpFanIfDue(now);
        SendRingIfDue(now);
    }

    private void SendPumpFanIfDue(long now)
    {
        int pumpRpm;
        bool driven;
        var fans = new byte[HydroShift2Protocol.FanSlots];
        lock (_lock)
        {
            driven = _pumpDuty is not null || Array.Exists(_fanDuty, d => d is not null);
            if (!driven)
            {
                if (!_driving) return;
                _driving = false;
                _pumpFanDirty = false;
                pumpRpm = HydroShift2Protocol.DefaultPumpRpm;
                Array.Fill(fans, HydroShift2Protocol.DefaultFanByte);
            }
            else
            {
                if (!_pumpFanDirty && now - _lastPumpFanAt < PumpFanResendMs) return;
                _driving = true;
                _pumpFanDirty = false;
                pumpRpm = _pumpDuty is { } pump ? HydroShift2Protocol.PumpRpmForDuty(pump, _driver.Round) : HydroShift2Protocol.DefaultPumpRpm;
                for (int i = 0; i < fans.Length; i++)
                {
                    fans[i] = _fanDuty[i] is { } duty ? (byte)(Math.Clamp(duty, 0, 100) * 255 / 100) : HydroShift2Protocol.DefaultFanByte;
                }
            }
            _sentFans = fans;
        }
        _lastPumpFanAt = now;
        if (!_hub.Exchange(pipe => _driver.SyncPumpFan(pipe, pumpRpm, fans, driven), false))
        {
            ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] pump/fan write unanswered");
        }
    }

    private void SendRingIfDue(long now)
    {
        byte[] source;
        int frames;
        int leds;
        byte interval;
        bool bypassed = false;
        bool streaming = false;
        bool still = false;
        bool keepPhase = false;
        bool repeating = false;
        var root = 0;
        string? settled = null;
        lock (_lock)
        {
            // Both the quiet period and the per-minute cap must have passed, so a slow source stays bounded too.
            if (_pendingUploadLog is not null && now - _lastStillUploadAt >= StreamWindowMs && now - _lastUploadLogAt >= StreamLogIntervalMs)
            {
                // The stream the last upload belonged to has settled, so that final upload is the one worth keeping.
                settled = _pendingUploadLog;
                _pendingUploadLog = null;
                _suppressedUploads = Math.Max(0, _suppressedUploads - 1);
            }
        }
        if (settled is not null)
        {
            LogUpload(settled, now);
        }
        lock (_lock)
        {
            if (!_ringDirty)
            {
                // Nothing newer is waiting, so the copy of the last upload that is due goes out instead.
                if (_repeatBuffer is null || _repeatAt == 0 || now < _repeatAt || now - _lastRingAt < RingMinIntervalMs
                    || now < _ringHoldUntil || now < _ringBackoffUntil)
                {
                    return;
                }
                repeating = true;
            }
            else
            {
                var gate = _ringStill && _ringFresh && !_ringUserChange ? RingStreamMinIntervalMs : RingMinIntervalMs;
                if (_ring is null || now - _lastRingAt < gate
                    || (Switches.StillSpacing && _ringStill && _lastDistinctStillAt != long.MinValue && now - _lastDistinctStillAt < StillSpacingMs) || now < _ringHoldUntil || (!_ringStill && now < _loopGateUntil)
                    || (now < _ringBackoffUntil && !(_ringFresh && _ringBypassLeft)))
                {
                    return;
                }
            }
            if (!repeating)
            {
                // A ring upload sent before the dongle's chain list names this unit wedges a bound
                // unit for the session. Only the ring waits; pump and fan writes are never held.
                if (now - _attachedAt < OwnershipWaitMaxMs && !_ownershipSettledSince(_attachMark))
                {
                    return;
                }
                source = _ring!;
                frames = _ringStill ? HydroShift2Protocol.StillFrames : _ringFrames;
                leds = _ringLeds;
                interval = _ringStill ? HydroShift2Protocol.StillIntervalTicks : _ringInterval;
                still = _ringStill;
                keepPhase = _ringKeepPhase;
                root = _ringRoot;
                streaming = still && _ringFresh && !_ringUserChange;
                _ringUserChange = false;
                _ringDirty = false;
                bypassed = now < _ringBackoffUntil;
                if (bypassed)
                {
                    _ringBypassLeft = false;
                }
                _ringFresh = false;
            }
            else
            {
                source = _repeatBuffer!;
                frames = _repeatFrames;
                leds = _repeatLeds;
                interval = _repeatInterval;
            }
            _repeatAt = 0;
        }
        _lastRingAt = now;
        if (!repeating && still)
        {
            _lastDistinctStillAt = now;
        }
        var ring = repeating ? source : still ? ExpandStill(source) : source;
        var first = 0;
        if (keepPhase && frames > 1 && _answeredAt != 0 && _answeredFrames == frames && _answeredLeds == leds && _answeredInterval == interval)
        {
            // The unit plays the answered upload, itself rotated by its own start, so the new base loop continues from both.
            first = (_answeredFirst + LoopFrameAt(now - _answeredAt, interval, frames)) % frames;
            ring = RotateLoop(ring, frames, leds * 3, first);
        }
        var sent = false;
        var attempted = false;
        var switches = Switches;
        var started = TickClock();
        try
        {
            sent = _hub.Exchange(pipe => { attempted = true; return _driver.PushRing(pipe, ring, frames, interval, leds, switches); }, false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // The encoder refused this upload (too large to compress). Retrying it unchanged cannot work, and the unit was never asked, so no backoff either.
            if (!_ringRefusedLogged)
            {
                _ringRefusedLogged = true;
                WarnLog($"[{HydroShift2LcdDriver.Id}] ring upload dropped: {ex.Message}");
            }
            return;
        }
        _ringRefusedLogged = false;
        var latency = TickClock() - started;
        var fingerprint = attempted ? SafeFingerprint(frames, interval, switches) : string.Empty;
        if (sent)
        {
            lock (_lock)
            {
                // The loop starts playing when the send began, which is later than the tick's start by however long the tick had already run.
                _answeredAt = now + (started - _tickClockAtTick) + latency;
                _answeredFrames = frames;
                _answeredLeds = leds;
                _answeredInterval = interval;
                _answeredFirst = first;
                if (!repeating)
                {
                    _answeredRoot = root;
                }
            }
            if (!still && !repeating)
            {
                _loopGateUntil = _answeredAt + Math.Max(RingMinIntervalMs, LoopGateLatencyFactor * latency);
            }
            if (repeating)
            {
                RepeatLog($"[{HydroShift2LcdDriver.Id}] " + DescribeUpload(ring, frames, leds, interval, latency, _driver.LastRingCompressedBytes, _driver.LastRingReplyStatus, repeat: true) + LcdNote() + ", " + fingerprint);
                _ringRetryMs = 0;
                _ringBackoffUntil = 0;
                if (_repeatPrecise && --_repeatCopiesLeft > 0)
                {
                    _repeatAt = _repeatOriginAt + StillRepeatSecondMs;
                }
                return;
            }
            _lastStillUploadAt = still ? now : 0;
            // A live source replaces its own frame within moments, and a loop must not restart, so only a still that has to stay on the glass is sent twice.
            if (!streaming && still)
            {
                _repeatBuffer = ring;
                _repeatFrames = frames;
                _repeatLeds = leds;
                _repeatInterval = interval;
                if (Switches.StillRepeatSpacing)
                {
                    // Counted from when this send began rather than from the tick, so a slow tick does not shift the copies.
                    _repeatOriginAt = now + (started - _tickClockAtTick);
                    _repeatCopiesLeft = 2;
                    _repeatPrecise = true;
                    _repeatAt = _repeatOriginAt + StillRepeatFirstMs;
                }
                else
                {
                    _repeatPrecise = false;
                    _repeatAt = now + RingRepeatMs;
                }
            }
            var line = DescribeUpload(ring, frames, leds, interval, latency, _driver.LastRingCompressedBytes, _driver.LastRingReplyStatus) + LcdNote() + ", " + fingerprint;
            if (!streaming || now - _lastUploadLogAt >= StreamLogIntervalMs)
            {
                LogUpload(line, now);
            }
            else
            {
                lock (_lock)
                {
                    _pendingUploadLog = line;
                    _suppressedUploads++;
                }
            }
            _ringRetryMs = 0;
            _ringBackoffUntil = 0;
            KeepUpload(attempted, sent, fingerprint);
            return;
        }
        // A refused reply is held to the same backoff as silence: retrying while the firmware is not taking uploads keeps the glass stalled.
        var refused = attempted && _driver.LastRingReplyStatus is not null;
        _ringRetryMs = _ringRetryMs == 0 ? RingRetryMs : Math.Min(_ringRetryMs * 2, RingRetryMaxMs);
        _ringBackoffUntil = now + _ringRetryMs;
        var nextAt = Math.Max(Math.Max(_ringBackoffUntil, _ringHoldUntil), now + RingMinIntervalMs);
        var what = repeating ? "repeated ring upload" : "ring write";
        var detail = refused ? $"refused with reply status {DescribeStatus(_driver.LastRingReplyStatus!)}" : "unanswered";
        WarnLog($"[{HydroShift2LcdDriver.Id}] {what} {detail} ({frames} frames x {leds} LEDs, {latency} ms); retrying in {(nextAt - now) / 1000} s");
        if (repeating)
        {
            return;
        }
        lock (_lock)
        {
            // Only the first changed upload after a failure skips the backoff; a stream of changes still backs off.
            _ringBypassLeft = !bypassed;
            // A ring effect is set once, so an unanswered upload would never be tried again.
            _ringDirty |= ReferenceEquals(_ring, source);
        }
        KeepUpload(attempted, sent, fingerprint);
    }

    /// <summary>Where the upload sat in the LCD stream and when it ended, so a later "write stalled" warning can be matched to it: the log time of a held line is not the upload's.</summary>
    private string LcdNote() =>
        $", ended {DateTime.UtcNow:HH:mm:ss.fff}Z, lcd idle before {(_driver.LastRingLcdIdleMs is { } idle ? idle + " ms" : "n/a")}, waited {_driver.LastRingLcdWaitedMs} ms";

    private string SafeFingerprint(int frames, byte interval, HydroShift2Switches switches)
    {
        try
        {
            return Fingerprint(_driver.LastRingUpload, frames, interval, switches);
        }
        catch (Exception ex)
        {
            NoteDiagnosticFailure(ex);
            return string.Empty;
        }
    }

    /// <summary>Keeps the stream of an upload that was actually attempted; a repeat only appears in its log line. Diagnostics never affect the tick.</summary>
    private void KeepUpload(bool attempted, bool sent, string fingerprint)
    {
        if (!attempted)
        {
            return;
        }
        try
        {
            Keeper.Keep($"{DateTimeOffset.UtcNow:O} {(sent ? "answered" : "unanswered")} {fingerprint}", _driver.LastRingUpload.Compressed);
        }
        catch (Exception ex)
        {
            NoteDiagnosticFailure(ex);
        }
    }

    private void NoteDiagnosticFailure(Exception ex)
    {
        if (!_diagnosticFailureLogged)
        {
            _diagnosticFailureLogged = true;
            UploadLog($"[{HydroShift2LcdDriver.Id}] upload diagnostics failed: {ex.Message}");
        }
    }

    /// <summary>Loop frame the unit has reached <paramref name="elapsedMs"/> after a loop started playing.</summary>
    internal static int LoopFrameAt(long elapsedMs, byte intervalTicks, int frameCount) =>
        (int)(Math.Max(0, elapsedMs) / (intervalTicks * HydroShift2Protocol.RingTickMs) % frameCount);

    /// <summary>The loop starting at <paramref name="first"/>: frame <paramref name="first"/> becomes frame 0 and the earlier ones follow the last.</summary>
    internal static byte[] RotateLoop(byte[] frames, int frameCount, int frameBytes, int first)
    {
        var rotated = new byte[frames.Length];
        for (int i = 0; i < frameCount; i++)
        {
            Array.Copy(frames, ((i + first) % frameCount) * frameBytes, rotated, i * frameBytes, frameBytes);
        }
        return rotated;
    }

    /// <summary>The unit went away or the wireless link took it: the held line describes an upload that did happen, so it is logged now and a later session starts a fresh stream.</summary>
    private void ReleaseUploadLog(long now)
    {
        string? held;
        lock (_lock)
        {
            held = _pendingUploadLog;
            _lastStillUploadAt = 0;
            _suppressedUploads = held is null ? 0 : _suppressedUploads - 1;
        }
        if (held is not null)
        {
            LogUpload(held, now);
        }
    }

    private void LogUpload(string line, long now)
    {
        int skipped;
        lock (_lock)
        {
            skipped = _suppressedUploads;
            _suppressedUploads = 0;
            _pendingUploadLog = null;
            _lastUploadLogAt = now;
        }
        UploadLog($"[{HydroShift2LcdDriver.Id}] {line}" + (skipped > 0 ? $", {skipped} earlier stream uploads not logged" : ""));
    }

    private void RaiseAvailabilityChanged()
    {
        try
        {
            AvailabilityChanged?.Invoke();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] availability subscriber failed: {ex.Message}");
        }
    }

    private void RaiseScreenOwnerChanged(string mac, bool ownScreen)
    {
        try
        {
            ScreenOwnerChanged?.Invoke(mac, ownScreen);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[{HydroShift2LcdDriver.Id}] screen owner subscriber failed: {ex.Message}");
        }
    }

    /// <summary>Forgets readings and forces the next connection to resend every driven target.</summary>
    private void OnDisconnected()
    {
        _wasAvailable = false;
        lock (_lock)
        {
            _params = null;
            _sentFans = null;
            Array.Clear(_fanSeen);
            _pumpFanDirty = true;
            _ringDirty = _ring is not null;
            _ringKeepPhase = false;
        }
        _repeatAt = 0;
        _answeredAt = 0;
        _loopGateUntil = 0;
        _lastParamsAt = 0;
        _lastPumpFanAt = 0;
        _lastRingAt = 0;
        _lastDistinctStillAt = long.MinValue;
    }
}
