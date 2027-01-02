using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Corsair.Galleon;

/// <summary>The open Galleon 100 SD keyboard interface, as the lighting stack sees it.</summary>
public sealed class GalleonSdAttached
{
    public GalleonSdAttached(string serial, string path)
    {
        Serial = serial;
        Path = path;
        DeviceId = GalleonSdProtocol.DeviceIdPrefix + serial;
    }

    public string Serial { get; }
    public string Path { get; }
    public string DeviceId { get; }
}

/// <summary>
/// Owns the Galleon 100 SD command interface and streams direct LED frames.
/// Probe build: every OUT frame and IN reply of the connect sequence and the
/// first frames is logged, then one summary line per window. Only the direct
/// lighting resource is ever opened; onboard layer and profile resources are
/// never touched. Handle IO is serialised on <c>_io</c>.
/// </summary>
public sealed partial class GalleonSdHub : IGalleonLightingHub, IDisposable
{
    private sealed class Slot
    {
        public Slot(GalleonSdAttached info, IHidDevice device)
        {
            Info = info;
            Device = device;
            Payload = new byte[GalleonSdProtocol.DirectPayloadLength];
            LastPayload = new byte[GalleonSdProtocol.DirectPayloadLength];
        }

        public GalleonSdAttached Info { get; }
        public IHidDevice Device { get; }
        public byte[] Payload { get; }
        public byte[] LastPayload { get; }
        public bool HasLast { get; set; }
        public bool ModeTouched { get; set; }
        public bool SoftwareMode { get; set; }
        public long NextReassertStamp { get; set; }
        public GalleonRetakeBackoff HandBack { get; } = new();
        public bool SavedMode { get; set; }
        /// <summary>Saving is on this toggle cycle and its onboard state was reset, even when the look went live first.</summary>
        public bool SavingCycle { get; set; }
        public bool HardwareHeld { get; set; }
        public bool ProbeDone { get; set; }
        public bool ForeignHandle { get; set; }
        public bool ForeignSeen { get; set; }
        /// <summary>An onboard transaction of Nexus's own is on the wire; its status-06 replies are not another app's.</summary>
        public bool OwnOnboardTx { get; set; }
        public bool ForeignYielded { get; set; }
        public long LastForeignStamp { get; set; }
        public long NextForeignCheckStamp { get; set; }
        public int EpisodeTriggerLogs { get; set; }
        public long LastUnsolicitedStamp { get; set; }
        public long LastStatus06Stamp { get; set; }
        public int Status06InWindow { get; set; }
        public int ModeCheckLogs { get; set; }
        public int LastModeCheck { get; set; } = int.MinValue;
        public OnboardState Ob { get; } = new();
        public byte[] ParsedReply { get; } = new byte[GalleonSdProtocol.WireLength + 1];
        public int ParsedReplyLength { get; set; }
        public byte Handle { get; set; }
        public bool HandleSettled { get; set; }
        public int Failures { get; set; }
        public long NextNegotiateStamp { get; set; }
        public int NegotiationFailures { get; set; }
        public int NegotiationRounds { get; set; }
        public string LastReplyHex { get; set; } = "";
        public int FramesSent { get; set; }
        public long LastSentStamp { get; set; }
        public long WindowStartStamp { get; set; }
        public int WindowFrames { get; set; }
        public int WindowSkipped { get; set; }
        public int WindowOk { get; set; }
        public int WindowErr { get; set; }
        public int WindowSilent { get; set; }
        public int WindowForeign { get; set; }
        public int WindowUnsolicited { get; set; }
        public int WindowStatus06 { get; set; }
        public int WindowLate { get; set; }
        public List<(byte Cmd, long Stamp)> TimedOutReplies { get; } = new(4);
        public int RepliesEver { get; set; }
        public int ErrorLogs { get; set; }
    }

    private const int ConsecutiveWriteFailureThreshold = 5;
    private const int ProbeFrames = 3;
    private const int MaxErrorLogs = 20;
    private const int MaxEpisodeTriggerLogs = 3;
    private const int ProbeNegotiations = 3;
    private const int HandbackAfterFailures = 3;
    private const double MinFrameGapMs = 50;
    private const double KeepAliveMs = 10_000;
    private const double StatsWindowSec = 30;
    private const double ReassertMinGapMs = 30_000;
    internal const double ForeignQuietMs = 5_000;
    // Long enough that the other app has likely closed, so a grown hand-back gap is not waited out.
    internal const double QuietRetakeMs = 60_000;
    internal const double Status06WindowMs = 3_000;
    internal const int Status06TriggerCount = 2;
    internal const double LateReplyWindowMs = 2_000;
    private const int MaxTimedOutReplies = 8;
    private const double ProbeBudgetMs = 1200;
    private const int OpenReplyMs = 300;
    private const int MinProbeWaitMs = 20;
    private const int ProbeReplyMs = 100;
    // The board goes quiet for a while after a hardware-mode switch and after a committed write; its replies still arrive, in order.
    private const int SlowReplyMs = 1500;
    private const int SettleQuietMs = 150;
    private const int MaxSettleReads = 10;
    private const int FrameReplyMs = 20;
    private const int FirstPacketReplyMs = 5;
    private const int InputBufferBytes = GalleonSdProtocol.WireLength + 1;
    private const int ContinuationPaceMs = 2;
    private const double RejectBackoffMs = 2000;
    private const double MaxRejectBackoffMs = 60_000;
    private const int MaxBackoffDoublings = 5;

    private readonly IHidEnumerator _hid;
    private readonly Func<long> _clock;
    private readonly Action<string>? _logSink;
    private readonly object _io = new();
    private Slot? _slot;
    private GalleonSdAttached? _snapshot;
    private int _version;
    private readonly TaskCompletionSource _firstConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;
    private volatile bool _stopRequested;
    private string? _openFailedPath;
    private volatile string? _savedBlocked;
    private bool _anotherAppActive;

    private readonly bool _matchOnLinux;

    /// <param name="matchOnLinux">Lets the interface match run on Linux. Off in production; tests turn it on so the sequencing is exercised on every OS.</param>
    /// <param name="store">Where the onboard backup and owned layer ids persist per serial; null keeps them in memory only.</param>
    public GalleonSdHub(IHidEnumerator hid, Func<long>? clock = null, bool matchOnLinux = false, Nexus.Service.Persistence.IConfigStore? store = null)
        : this(hid, clock, matchOnLinux, store, logSink: null)
    {
    }

    internal GalleonSdHub(IHidEnumerator hid, Func<long>? clock, bool matchOnLinux, Nexus.Service.Persistence.IConfigStore? store, Action<string>? logSink)
    {
        _onboard = new GalleonOnboardStore(store);
        _matchOnLinux = matchOnLinux;
        _hid = hid;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _logSink = logSink;
    }

    public GalleonSdAttached? Attached => Volatile.Read(ref _snapshot);

    public bool IsConnected => Attached is not null;

    public int Version => Volatile.Read(ref _version);

    /// <summary>Completes at the first open of this run; OS watches that only serve a Galleon wait for it.</summary>
    public Task FirstConnected => _firstConnected.Task;

    /// <summary>True while another app (e.g. Corsair Web Hub) has been detected on the command interface and Nexus is stepping aside.</summary>
    public bool IsAnotherAppActive => Volatile.Read(ref _anotherAppActive);

    /// <summary>Raised outside the I/O lock when the quiet-time mode readback finds hardware mode and retakes the keyboard, so paired dial lamps can retake together.</summary>
    public event Action? RetakeAfterForeignQuiet;

    /// <summary>Why saved colors cannot be written right now (<see cref="SavedBlockedForeignHost"/>, <see cref="SavedBlockedWriteFailed"/>, <see cref="SavedBlockedWriteCap"/>, <see cref="SavedBlockedAnimated"/>), else null. Read lock-free; cleared when saving is turned off, for a foreign host once handle 0 opens again, for write-cap once the window frees (<see cref="TryClearWriteCap"/>), and for animated once a frame holds still (saved or streaming live), no frame is passed, or the hardware hold is lost.</summary>
    public string? SavedBlockedReason => _savedBlocked;

    /// <summary>Raised on a thread-pool thread after <see cref="SavedBlockedReason"/> changes, never under the hub's I/O lock; bursts coalesce into one raise, so subscribers read the current reason.</summary>
    public event Action? SavedBlockedChanged;

    private int _blockedNotifyQueued;

    private void SetBlocked(string? value, bool onlyIfClear = false)
    {
        var old = onlyIfClear ? Interlocked.CompareExchange(ref _savedBlocked, value, null) : Interlocked.Exchange(ref _savedBlocked, value);
        if (onlyIfClear ? old is not null : old == value) return;
        QueueBlockedNotify();
    }

    private void QueueBlockedNotify()
    {
        if (Interlocked.Exchange(ref _blockedNotifyQueued, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Volatile.Write(ref _blockedNotifyQueued, 0);
            try { SavedBlockedChanged?.Invoke(); } catch { /* subscriber failures shouldn't bubble */ }
        });
    }

    /// <summary>
    /// While the reason is write-cap, clears it once the transaction window has room again, so the writer resumes saved mode.
    /// Does not spend a slot; the next write pass does. Returns true when the reason is now clear.
    /// </summary>
    public bool TryClearWriteCap()
    {
        if (_savedBlocked != SavedBlockedWriteCap) return _savedBlocked is null;
        lock (_io)
        {
            var slot = _slot;
            if (slot is null || _savedBlocked != SavedBlockedWriteCap) return _savedBlocked is null;
            if (!CapAllows(slot.Ob, _clock(), record: false)) return false;
            SetBlocked(null);
            return true;
        }
    }

    public const string SavedBlockedForeignHost = "foreign-host";
    public const string SavedBlockedWriteFailed = "write-failed";
    public const string SavedBlockedWriteCap = "write-cap";
    /// <summary>The frame keeps changing, so nothing is written; unlike the other reasons it keeps saved mode on and clears once a frame holds still, no frame is passed, or the hardware hold is lost.</summary>
    public const string SavedBlockedAnimated = "animated";

    private void ClearAnimatedBlock()
    {
        if (Interlocked.CompareExchange(ref _savedBlocked, null, SavedBlockedAnimated) == SavedBlockedAnimated) QueueBlockedNotify();
    }

    /// <summary>Opens the unit when <paramref name="allowed"/> and closes it (board back in hardware mode) when not. True when the attached state changed.</summary>
    public bool Reconcile(bool allowed)
    {
        if (!allowed && Volatile.Read(ref _slot) is not null) _stopRequested = true;
        lock (_io)
        {
            if (_disposed) return false;
            if (!allowed) return CloseLocked();
            if (_slot is not null) return false;
        }

        HidDeviceInfo? chosen = null;
        try
        {
            foreach (var info in _hid.Find(GalleonSdProtocol.VendorId, GalleonSdProtocol.ProductId))
            {
                // hidraw report lengths are unvalidated for this interface, so Linux units stay unopened.
                if (OperatingSystem.IsLinux() && !_matchOnLinux) continue;
                if (!GalleonSdProtocol.IsCommandInterface(info.OutputReportByteLength)) continue;
                if (chosen is null || info.UsagePage == GalleonSdProtocol.VendorUsagePage) chosen = info;
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Error($"[galleon-sd] HID enumeration failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        if (chosen is null) return false;

        IHidDevice? dev = null;
        try { dev = _hid.Open(chosen.Path, forInput: true); }
        catch (Exception ex)
        {
            ServiceLog.Error($"[galleon-sd] open threw: {ex.GetType().Name}: {ex.Message}");
        }
        if (dev is null)
        {
            if (_openFailedPath != chosen.Path)
            {
                _openFailedPath = chosen.Path;
                ServiceLog.Error($"[galleon-sd] open failed at {chosen.Path}");
            }
            return false;
        }
        _openFailedPath = null;

        lock (_io)
        {
            if (_disposed || _slot is not null)
            {
                try { dev.Dispose(); } catch { /* best effort */ }
                return false;
            }
            var serial = !string.IsNullOrWhiteSpace(chosen.Serial) ? chosen.Serial! : StableIdFromPath(chosen.Path);
            var slot = new Slot(new GalleonSdAttached(serial, chosen.Path), dev);
            _slot = slot;
            _stopRequested = false;
            Volatile.Write(ref _snapshot, slot.Info);
            Interlocked.Increment(ref _version);
            _firstConnected.TrySetResult();
            ServiceLog.Info($"[galleon-sd] connected serial={serial} path={chosen.Path} usage={chosen.UsagePage:X4}/{chosen.Usage:X2} rpt={chosen.InputReportByteLength}/{chosen.OutputReportByteLength}/{chosen.FeatureReportByteLength} layoutConfirmed={GalleonSdProtocol.ReportLayoutConfirmed(chosen.OutputReportByteLength)}");
            ProbeIdentityLocked(slot);
        }
        return true;
    }

    public void Disconnect()
    {
        _stopRequested = true;
        lock (_io) CloseLocked();
    }

    /// <summary>Streams one frame (<paramref name="leds"/> in <see cref="GalleonSdProtocol.KeyIds"/> order). False when not open or the write failed.</summary>
    public bool WriteFrame(ReadOnlySpan<RgbColor> leds)
    {
        var notifyRetake = false;
        try
        {
            lock (_io)
            {
                var slot = _slot;
                if (slot is null) return false;
                if (slot.SavedMode)
                {
                    ExpireForeignWhileSavedLocked(slot);
                    return true;
                }
                GalleonSdProtocol.EncodeDirect(leds, slot.Payload);
                try
                {
                    DrainInput(slot, detectUnsolicited: true);
                    var now = _clock();
                    if (slot.ForeignSeen)
                    {
                        var quietMs = StampsToMs(now - slot.LastForeignStamp);
                        // A check stamp ahead means a retake was refused.
                        var early = now < slot.NextForeignCheckStamp && now >= slot.NextReassertStamp && quietMs >= QuietRetakeMs && slot.HandBack.QuietRetakeLeft;
                        if (!early && (quietMs < ForeignQuietMs || now < slot.NextForeignCheckStamp))
                        {
                            if (!slot.ForeignYielded)
                            {
                                slot.ForeignYielded = true;
                                EmitInfo($"[galleon-sd] another app active, stepping aside until quiet for {ForeignQuietMs / 1000:F0}s");
                            }
                            slot.WindowSkipped++;
                            return true;
                        }
                        notifyRetake = CheckModeAfterForeignLocked(slot, now, early);
                        if (slot.ForeignSeen)
                        {
                            slot.WindowSkipped++;
                            return true;
                        }
                    }
                    var sinceSent = StampsToMs(now - slot.LastSentStamp);
                    if (slot.LastSentStamp != 0)
                    {
                        var unchanged = slot.HasLast && slot.Payload.AsSpan().SequenceEqual(slot.LastPayload);
                        if (sinceSent < MinFrameGapMs || (unchanged && slot.SoftwareMode && sinceSent < KeepAliveMs))
                        {
                            slot.WindowSkipped++;
                            return true;
                        }
                    }
                    var probe = slot.FramesSent < ProbeFrames;
                    if (!slot.SoftwareMode && now < slot.NextNegotiateStamp)
                    {
                        slot.WindowSkipped++;
                        return true;
                    }
                    if (!slot.SoftwareMode)
                    {
                        // Handle 0 was refused earlier; retried only when software mode is re-entered (failure, refused start or resume), so a healthy stream on a foreign handle does not retry it on its own.
                        if (slot.ForeignHandle && slot.HandleSettled && slot.Handle != 0) slot.HandleSettled = false;
                        if (!EnterSoftwareLocked(slot)) return RecordFailureLocked(slot, "software-mode");
                        if (slot.ForeignSeen)
                        {
                            slot.WindowSkipped++;
                            return true;
                        }
                    }
                    if (!SendDirectLocked(slot, probe, now, out var sent)) return RecordFailureLocked(slot, "frame");
                    if (!sent)
                    {
                        slot.WindowSkipped++;
                        return true;
                    }
                    slot.Payload.CopyTo(slot.LastPayload, 0);
                    slot.HasLast = true;
                    slot.Failures = 0;
                    Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteSuccess(slot.Info.DeviceId, GalleonSdProtocol.HandlerId);
                    slot.LastSentStamp = now;
                    slot.FramesSent++;
                    slot.WindowFrames++;
                    LogWindowLocked(slot, _clock());
                    return true;
                }
                catch (ObjectDisposedException) { return false; }
                catch (Exception ex)
                {
                    ServiceLog.Error($"[galleon-sd] frame write failed: {ex.GetType().Name}: {ex.Message}");
                    return RecordFailureLocked(slot, ex.GetType().Name);
                }
            }
        }
        finally
        {
            if (notifyRetake)
            {
                try { RetakeAfterForeignQuiet?.Invoke(); } catch { /* subscriber failures shouldn't bubble */ }
            }
        }
    }

    /// <summary>
    /// Applies the per-device "save colors to the keyboard" toggle. On: stop live frames, hand the
    /// board back to hardware mode (keys work) and hold it there. With a <paramref name="frame"/> (in
    /// <see cref="GalleonSdProtocol.KeyIds"/> order) the settled frame is written into onboard layers
    /// (see GalleonSdHub.Onboard.cs); without one the read-only onboard probe runs once per session.
    /// Off: Nexus-owned layers are undone (unless <paramref name="undo"/> is false, used when the device is only
    /// taken out of Nexus control), then live streaming resumes through <see cref="WriteFrame"/>.
    /// Idempotent, safe to call every writer tick.
    /// </summary>
    public void SetSavedToDevice(bool saved, ReadOnlySpan<RgbColor> frame = default, bool undo = true)
    {
        Slot? probe = null;
        lock (_io)
        {
            var slot = _slot;
            if (slot is null) return;
            if (!saved)
            {
                // A reassert gap the saved-mode hold set is dropped; another app's evidence is kept so the quiet check still runs.
                if (slot.SavedMode)
                {
                    slot.NextReassertStamp = 0;
                    slot.NextForeignCheckStamp = 0;
                    slot.HandBack.Reset();
                }
                slot.SavedMode = false;
                slot.SavingCycle = false;
                SetBlocked(null);
                if (undo) UndoOnboardIfNeededLocked(slot);
                return;
            }
            try
            {
                slot.SavingCycle = true;
                if (!slot.SavedMode)
                {
                    slot.SavedMode = true;
                    slot.HasLast = false;
                    slot.HandleSettled = false;
                    slot.Ob.BeginSaved();
                    SeedFromLiveLocked(slot, frame);
                }
                if (slot.ModeTouched)
                {
                    slot.HardwareHeld = ReleaseLocked(slot);
                    // ReleaseLocked counts each unconfirmed attempt; at the threshold the interface is dropped like a failing stream.
                    if (!slot.HardwareHeld && slot.Failures >= ConsecutiveWriteFailureThreshold) RecordFailureLocked(slot, "saved-hold");
                }
                else if (!slot.HardwareHeld)
                {
                    var reply = Exchange(slot, GalleonSdProtocol.SetMode(GalleonSdProtocol.ModeHardware), "mode->hardware (saved)", ProbeReplyMs, log: slot.ErrorLogs < MaxErrorLogs);
                    slot.HardwareHeld = RestoreConfirmed(reply);
                    if (slot.HardwareHeld)
                    {
                        slot.Failures = 0;
                    }
                    else
                    {
                        if (slot.ErrorLogs++ < MaxErrorLogs) ServiceLog.Warn($"[galleon-sd] saved-mode hardware hold answered status {reply.Status:X2}");
                        RecordFailureLocked(slot, "saved-hold");
                    }
                }
                if (!slot.ProbeDone && slot.HardwareHeld)
                {
                    slot.ProbeDone = true;
                    if (slot.NegotiationFailures > 0 || slot.ForeignHandle)
                    {
                        ServiceLog.Info($"[galleon-sd-onboard] probe skipped: another host holds the command interface (negotiationFailures={slot.NegotiationFailures} foreignHandle={slot.ForeignHandle})");
                    }
                    else if (frame.IsEmpty)
                    {
                        probe = slot;
                    }
                }
                if (!frame.IsEmpty && slot.HardwareHeld)
                {
                    ServiceOnboardLocked(slot, frame);
                }
                else
                {
                    // No frame, or no hardware hold, ends the changing run: nothing is being judged, so an animated reason would be stale.
                    slot.Ob.RunActive = false;
                    ClearAnimatedBlock();
                }
                ExpireForeignWhileSavedLocked(slot);
            }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                if (slot.ErrorLogs++ < MaxErrorLogs) ServiceLog.Warn($"[galleon-sd] saved-mode hold threw: {ex.GetType().Name}: {ex.Message}");
                RecordFailureLocked(slot, "saved-hold");
                return;
            }
        }
        if (probe is not null) RunProbe(probe);
    }

    /// <summary>
    /// Leaves saved mode without touching the onboard layers or the blocked reason, so live streaming resumes
    /// while the toggle is still on. Used when onboard writes cannot run (see <see cref="SavedBlockedReason"/>).
    /// </summary>
    public void FallBackToLive()
    {
        lock (_io)
        {
            var slot = _slot;
            if (slot is null) return;
            if (slot.SavedMode)
            {
                slot.NextReassertStamp = 0;
                slot.NextForeignCheckStamp = 0;
                slot.HandBack.Reset();
                _liveFrame = null;
            }
            slot.SavedMode = false;
            slot.HasLast = false;
        }
    }

    // A restore counts as confirmed unless the board answered with an error status; silence is accepted like the stream path does.
    private static bool RestoreConfirmed(GalleonReply reply) => !(reply.Parsed && reply.Status != 0);

    /// <summary>Returns the board to its onboard lighting. No-op unless Nexus took it.</summary>
    public void ReleaseToHardware()
    {
        lock (_io)
        {
            var slot = _slot;
            if (slot is null) return;
            ReleaseLocked(slot);
            // No frames follow a release, so no quiet check would ever end another app's episode.
            EndForeignEpisodeLocked(slot);
            slot.HandBack.Reset();
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        lock (_io)
        {
            if (_disposed) return;
            _disposed = true;
            CloseLocked();
        }
    }

    private bool CloseLocked()
    {
        var slot = _slot;
        if (slot is null) return false;
        ReleaseLocked(slot);
        try { slot.Device.Dispose(); } catch { /* best effort */ }
        _slot = null;
        Volatile.Write(ref _anotherAppActive, false);
        SetBlocked(null);
        ForgetStillLocked();
        Volatile.Write(ref _snapshot, null);
        Interlocked.Increment(ref _version);
        ServiceLog.Info($"[galleon-sd] released serial={slot.Info.Serial} frames={slot.FramesSent}");
        return true;
    }

    // True when the board is in hardware mode afterwards (or nothing was taken). An error-status reply counts like a throw:
    // ModeTouched stays armed so the next release retries, until the failure threshold gives up.
    private bool ReleaseLocked(Slot slot, int replyMs = ProbeReplyMs)
    {
        if (!slot.ModeTouched) return true;
        slot.SoftwareMode = false;
        slot.HasLast = false;
        var confirmed = false;
        try
        {
            var reply = Exchange(slot, GalleonSdProtocol.SetMode(GalleonSdProtocol.ModeHardware), "mode->hardware", replyMs, log: true);
            confirmed = RestoreConfirmed(reply);
            if (!confirmed && slot.ErrorLogs++ < MaxErrorLogs) ServiceLog.Warn($"[galleon-sd] hardware-mode handback not confirmed (parsed={reply.Parsed} status={reply.Status:X2})");
        }
        catch (Exception ex)
        {
            if (slot.ErrorLogs++ < MaxErrorLogs) ServiceLog.Warn($"[galleon-sd] hardware-mode handback threw: {ex.GetType().Name}");
        }
        if (confirmed) slot.Failures = 0;
        if (confirmed || ++slot.Failures >= ConsecutiveWriteFailureThreshold) slot.ModeTouched = false;
        return confirmed;
    }

    // Read-only property gets (OpenRGB identity reads, plus the one Web Hub polls) so a support bundle shows how the board answers.
    private void ProbeIdentityLocked(Slot slot)
    {
        try
        {
            DrainInput(slot);
            foreach (var prop in new byte[] { 0x12, 0x11, 0x41, 0x5F, 0xE1 })
            {
                Exchange(slot, GalleonSdProtocol.GetProperty(prop), $"get {prop:X2}", ProbeReplyMs, log: true);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[galleon-sd] identity probe threw: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Read-only walk of the onboard lighting objects, run once per session while saving is on. Mirrors Web Hub:
    // software mode, reads, hardware mode. Sends only mode sets, a property get and open(0D)/size(09)/read(08)/close(05);
    // never 06/07 (write), 0B or 0C. Raw replies are logged so the open/size/read reply formats can be learned.
    // The I/O lock is taken per step, not for the whole walk, and the walk stops at a total time budget.
    private void RunProbe(Slot slot)
    {
        ServiceLog.Info($"[galleon-sd-onboard] probe begin serial={slot.Info.Serial}");
        var deadline = _clock() + (long)(ProbeBudgetMs * Stopwatch.Frequency / 1000);
        try
        {
            var begun = WithSlot(slot, s =>
            {
                SettleInput(s);
                s.ModeTouched = true;
                s.HardwareHeld = false;
                Exchange(s, GalleonSdProtocol.SetMode(GalleonSdProtocol.ModeSoftware), "onboard mode->software", ProbeWait(deadline, ProbeReplyMs), log: true, drainFirst: true);
                Exchange(s, GalleonSdProtocol.GetProperty(GalleonSdProtocol.PropActiveProfile), "onboard get 6E", ProbeWait(deadline, ProbeReplyMs), log: true, drainFirst: true);
            });
            if (!begun) return;

            var budget = GalleonSdOnboardProbe.MaxResources;
            if (!ProbeRead(slot, GalleonSdOnboardProbe.RegistryResource, deadline, ref budget, out var registry)) return;
            if (!GalleonSdOnboardProbe.TryParseRegistry(registry, out var profiles))
            {
                ServiceLog.Info("[galleon-sd-onboard] registry not recognized in reply");
                return;
            }
            ServiceLog.Info($"[galleon-sd-onboard] registry refs={FormatRefs(profiles)}");
            for (var p = 0; p < Math.Min(profiles.Length, GalleonSdOnboardProbe.MaxProfiles); p++)
            {
                if (!ProbeRead(slot, profiles[p], deadline, ref budget, out var profile)) return;
                if (!GalleonSdOnboardProbe.TryParseProfileLayerList(profile, out var listRes))
                {
                    ServiceLog.Info($"[galleon-sd-onboard] profile {profiles[p]:X4} layer list slot not recognized");
                    continue;
                }
                ServiceLog.Info($"[galleon-sd-onboard] profile {profiles[p]:X4} layerList={listRes:X4}");
                if (!ProbeRead(slot, listRes, deadline, ref budget, out var list)) return;
                if (!GalleonSdOnboardProbe.TryParseLayerList(list, out var layers))
                {
                    ServiceLog.Info($"[galleon-sd-onboard] layer list {listRes:X4} not recognized");
                    continue;
                }
                ServiceLog.Info($"[galleon-sd-onboard] layer list {listRes:X4} layers={FormatRefs(layers)}");
                for (var l = 0; l < Math.Min(layers.Length, GalleonSdOnboardProbe.MaxLayers); l++)
                {
                    if (!ProbeRead(slot, layers[l], deadline, ref budget, out _)) return;
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[galleon-sd-onboard] probe threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            RestoreAfterProbe(slot, deadline);
            ServiceLog.Info("[galleon-sd-onboard] probe end");
        }
    }

    // A slot that was released or replaced in the meantime already had hardware mode written by its release, so there is nothing to restore.
    // The wait is clamped to the remaining budget (floor 20 ms), so an error reply that arrives later goes unseen and silence counts as confirmed.
    private void RestoreAfterProbe(Slot slot, long deadline)
    {
        lock (_io)
        {
            if (_disposed || _slot != slot) return;
            try
            {
                var reply = Exchange(slot, GalleonSdProtocol.SetMode(GalleonSdProtocol.ModeHardware), "onboard mode->hardware", SlowReplyMs, log: true, drainFirst: true);
                if (RestoreConfirmed(reply))
                {
                    slot.Failures = 0;
                    slot.ModeTouched = false;
                    slot.HardwareHeld = true;
                }
                else
                {
                    ServiceLog.Warn($"[galleon-sd-onboard] hardware-mode restore answered status {reply.Status:X2}; will retry");
                    RecordFailureLocked(slot, "probe-restore");
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[galleon-sd-onboard] hardware-mode restore threw: {ex.GetType().Name}");
                RecordFailureLocked(slot, "probe-restore");
            }
        }
    }

    // Runs one probe step under the I/O lock; false when the slot was released or replaced meanwhile. Saved mode cannot change underneath: only the writer thread that runs the probe toggles it.
    private bool WithSlot(Slot slot, Action<Slot> step)
    {
        lock (_io)
        {
            if (_disposed || _slot != slot) return false;
            step(slot);
            return true;
        }
    }

    private bool ProbeRead(Slot slot, ushort resource, long deadline, ref int budget, out byte[] body)
    {
        var read = Array.Empty<byte>();
        body = read;
        if (budget <= 0 || _clock() >= deadline)
        {
            ServiceLog.Info("[galleon-sd-onboard] probe budget reached");
            return false;
        }
        budget--;
        var completed = false;
        var held = WithSlot(slot, s => completed = ReadResourceLocked(s, resource, deadline, out read));
        body = read;
        return held && completed;
    }

    // Reply wait for a step: the usual window, clamped to what is left of the probe budget (never below a small floor).
    private int ProbeWait(long deadline, int maxMs)
    {
        var left = (int)Math.Min(int.MaxValue, (deadline - _clock()) * 1000.0 / Stopwatch.Frequency);
        return Math.Clamp(left, MinProbeWaitMs, maxMs);
    }

    // open, size, two reads (Web Hub reads big objects twice), close. The body is the first read reply that parses as an OK 08 reply.
    // Open outcomes: a parsed OK proceeds. A parsed refusal means no handle exists, so nothing more is sent. Without a parsed
    // reply the open is given up to OpenReplyMs in total while draining: a parsed OK arriving late is closed once (handle 0 is
    // ours), a late refusal sends nothing, and so does no parsed reply at all. Unparsed input can be another host's report on
    // this handle, so silence never justifies a close; a late open that never answers can leak handle 0 and that is accepted.
    // Steps past the deadline are skipped; the close of an opened handle never is. Waits are clamped to the remaining budget
    // (floor 20 ms), so a reply that comes later than that is not seen.
    private bool ReadResourceLocked(Slot slot, ushort resource, long deadline, out byte[] body)
    {
        const byte handle = 0;
        var tag = $"onboard {resource:X4}";
        body = Array.Empty<byte>();
        var open = Exchange(slot, GalleonSdProtocol.StartTransaction(handle, resource), $"{tag} open", ProbeWait(deadline, ProbeReplyMs), log: true, drainFirst: true);
        if (!open.Parsed) open = AwaitLateOpen(slot, tag, ProbeWait(deadline, OpenReplyMs - ProbeReplyMs));
        if (!open.IsOk)
        {
            ServiceLog.Info(open.Parsed
                ? $"[galleon-sd-onboard] {tag} open refused (status={open.Status:X2}); probe stops"
                : $"[galleon-sd-onboard] {tag} open unanswered; sending no close, a possible late-open leak is accepted; probe stops");
            return false;
        }
        if (open.Late)
        {
            ServiceLog.Info($"[galleon-sd-onboard] {tag} open answered late; closing it and stopping");
            Exchange(slot, GalleonSdProtocol.StopTransaction(handle), $"{tag} close (late open)", ProbeWait(deadline, ProbeReplyMs), log: true);
            return false;
        }
        try
        {
            if (_clock() < deadline) Exchange(slot, GalleonSdProtocol.ResourceSize(handle), $"{tag} size", ProbeWait(deadline, ProbeReplyMs), log: true);
            for (var i = 0; i < 2 && _clock() < deadline; i++)
            {
                var read = Exchange(slot, GalleonSdProtocol.ResourceRead(handle), $"{tag} read {i}", ProbeWait(deadline, ProbeReplyMs), log: true);
                if (body.Length == 0 && read.IsOk && slot.ParsedReplyLength > 0) body = slot.ParsedReply.AsSpan(0, slot.ParsedReplyLength).ToArray();
            }
        }
        finally
        {
            Exchange(slot, GalleonSdProtocol.StopTransaction(handle), $"{tag} close", ProbeWait(deadline, ProbeReplyMs), log: true);
        }
        return true;
    }

    // Keeps reading after an open went unparsed; only a parsed 0D reply ends the wait. Replies that do not parse are ignored.
    private GalleonReply AwaitLateOpen(Slot slot, string tag, int waitMs)
    {
        var end = _clock() + (long)(waitMs * Stopwatch.Frequency / 1000.0);
        var buf = new byte[InputBufferBytes];
        while (true)
        {
            var remaining = (int)Math.Max(0, (end - _clock()) * 1000.0 / Stopwatch.Frequency);
            if (remaining <= 0) return default;
            var n = slot.Device.Read(buf, remaining);
            if (n <= 0) return default;
            if (NoteForeign(slot, buf.AsSpan(0, n))) continue;
            slot.RepliesEver++;
            var reply = GalleonSdProtocol.ParseReply(GalleonSdProtocol.CmdStartTx, buf.AsSpan(0, n));
            ServiceLog.Info($"[galleon-sd] IN  {tag} open (late): {Hex(buf.AsSpan(0, n))} parsed={reply.Parsed} status={reply.Status:X2}");
            if (reply.Parsed) return reply with { Late = true };
        }
    }

    private static string FormatRefs(ushort[] refs)
    {
        var sb = new StringBuilder(refs.Length * 5);
        for (var i = 0; i < refs.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(refs[i].ToString("X4"));
        }
        return sb.ToString();
    }

    private bool EnterSoftwareLocked(Slot slot)
    {
        var probe = !slot.SoftwareMode && slot.FramesSent < ProbeFrames;
        slot.ModeTouched = true;
        slot.HardwareHeld = false;
        var reply = Exchange(slot, GalleonSdProtocol.SetMode(GalleonSdProtocol.ModeSoftware), "mode->software", ProbeReplyMs, log: probe, check: true);
        if (!reply.IsOk && reply.Parsed) ServiceLog.Warn($"[galleon-sd] software-mode set answered status {reply.Status:X2}; continuing");
        slot.SoftwareMode = true;
        return true;
    }

    // sent=false with a true return means the start was rejected and nothing was written.
    private bool SendDirectLocked(Slot slot, bool log, long now, out bool sent)
    {
        sent = false;
        var replyMs = log ? ProbeReplyMs : FrameReplyMs;
        if (slot.RepliesEver == 0 && slot.FramesSent >= ProbeFrames) replyMs = 0;
        if (!slot.HandleSettled && now < slot.NextNegotiateStamp) return true;

        if (slot.HandleSettled)
        {
            if (!TryStart(slot, slot.Handle, "start tx", replyMs, log, out var start))
            {
                slot.HandleSettled = false;
                NegotiationFailedLocked(slot, now, start);
                return true;
            }
        }
        else
        {
            var logRound = slot.NegotiationRounds++ < ProbeNegotiations;
            byte? accepted = null;
            GalleonReply last = default;
            var handle0Refused = false;
            for (byte handle = 0; handle <= GalleonSdProtocol.MaxHandle; handle++)
            {
                if (TryStart(slot, handle, $"start tx h={handle}", replyMs, logRound, out last))
                {
                    accepted = handle;
                    break;
                }
                // Only a parsed non-OK answer for handle 0 is a refusal; an unparsed or stale reply proves nothing.
                if (handle == 0) handle0Refused = last.Parsed && !last.IsOk;
            }
            if (accepted is null)
            {
                NegotiationFailedLocked(slot, now, last);
                return true;
            }
            slot.Handle = accepted.Value;
            slot.HandleSettled = true;
            slot.NegotiationFailures = 0;
            slot.ForeignHandle = accepted.Value != 0 && handle0Refused;
            if (!slot.ForeignHandle && _savedBlocked == SavedBlockedForeignHost) SetBlocked(null);
            ServiceLog.Info($"[galleon-sd] direct handle {slot.Handle} (start reply parsed={last.Parsed} status={last.Status:X2})");
        }

        var chunks = GalleonSdProtocol.BlockWrite(slot.Handle, slot.Payload);
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i == 0)
            {
                var ack = Exchange(slot, chunks[i], "block first", log ? ProbeReplyMs : Math.Min(replyMs, FirstPacketReplyMs), log, check: true);
                if (!ack.Parsed) PaceWait();
                continue;
            }
            if (!SendWire(slot, chunks[i], $"block next {i}", log)) return false;
            PaceWait();
        }
        Exchange(slot, GalleonSdProtocol.StopTransaction(slot.Handle), "stop tx", replyMs, log, check: true, expectedContinuationCmd: GalleonSdProtocol.CmdBlockNext);
        sent = true;
        return true;
    }

    // A start counts as accepted on an OK reply, or when the board never replies at all; a reply that arrives but never parses is a rejection.
    private bool TryStart(Slot slot, byte handle, string label, int replyMs, bool log, out GalleonReply reply)
    {
        DrainInput(slot);
        var before = slot.RepliesEver;
        reply = Exchange(slot, GalleonSdProtocol.StartTransaction(handle, GalleonSdProtocol.DirectResource), label, replyMs, log, check: true);
        var answered = slot.RepliesEver > before;
        return reply.IsOk || (!reply.Parsed && !answered);
    }

    private void NegotiationFailedLocked(Slot slot, long now, GalleonReply last)
    {
        if (slot.ForeignSeen) return;
        slot.NegotiationFailures++;
        // Past the handback threshold the wait doubles per further rejection, so a Web Hub that keeps every handle busy costs one mode round trip per minute at most, not one per backoff.
        var doublings = Math.Clamp(slot.NegotiationFailures - HandbackAfterFailures + 1, 0, MaxBackoffDoublings);
        var backoffMs = Math.Min(MaxRejectBackoffMs, RejectBackoffMs * (1 << doublings));
        slot.NextNegotiateStamp = now + (long)(backoffMs * Stopwatch.Frequency / 1000);
        // A refused start is the sign the board left software mode; re-enter it once the backoff ends.
        RequestReassertLocked(slot, now);
        if (slot.ErrorLogs++ < MaxErrorLogs)
        {
            ServiceLog.Error($"[galleon-sd] start tx rejected (parsed={last.Parsed} status={last.Status:X2} raw={(slot.LastReplyHex.Length == 0 ? "(no reply)" : slot.LastReplyHex)}); frame skipped, failures={slot.NegotiationFailures}");
        }
        if (slot.NegotiationFailures >= HandbackAfterFailures) ReleaseLocked(slot);
    }

    // OpenRGB CORSAIR_V2_WRITE_PACE: the K100 family drops back-to-back packets, and continuation packets are never acknowledged.
    private static void PaceWait() => Thread.Sleep(ContinuationPaceMs);

    private bool SendWire(Slot slot, byte[] wire, string label, bool log)
    {
        if (log) ServiceLog.Info($"[galleon-sd] OUT {label}: {Hex(wire)}");
        return slot.Device.Write(GalleonSdProtocol.ToHidBuffer(wire));
    }

    // drainFirst drops replies still queued from an earlier command, so a late answer is never taken for this command's answer.
    // expectedContinuationCmd names a command (e.g. CmdBlockNext before CmdStopTx) whose queued replies belong to this transaction, not another app.
    private GalleonReply Exchange(Slot slot, byte[] wire, string label, int replyTimeoutMs, bool log, bool check = false, bool drainFirst = false, byte expectedContinuationCmd = 0)
    {
        if (drainFirst) DrainInput(slot, log ? label : null);
        if (!SendWire(slot, wire, label, log)) throw new InvalidOperationException($"write failed: {label}");
        if (replyTimeoutMs <= 0)
        {
            DrainInput(slot);
            return default;
        }
        var cmd = wire[GalleonSdProtocol.CommandIndex];
        slot.LastReplyHex = "";
        slot.ParsedReplyLength = 0;
        var buf = new byte[InputBufferBytes];
        var deadline = _clock() + (long)(replyTimeoutMs * Stopwatch.Frequency / 1000.0);
        GalleonReply result = default;
        var gotAny = false;
        while (true)
        {
            var remaining = (int)Math.Max(0, (deadline - _clock()) * 1000.0 / Stopwatch.Frequency);
            var n = slot.Device.Read(buf, remaining);
            if (n <= 0) break;
            var span = buf.AsSpan(0, n);
            if (NoteForeign(slot, span))
            {
                if (_clock() >= deadline) break;
                continue;
            }
            // The board answers in order: inside an onboard transaction a reply owed to an earlier command, the same command
            // included, comes before this one's, and this one's window starts once it is in.
            if (GalleonSdProtocol.TryReadVendorReply(span, out var earlyCmd)
                && (earlyCmd != cmd || slot.OwnOnboardTx)
                && earlyCmd != expectedContinuationCmd
                && TryConsumeLateReplyLocked(slot, earlyCmd))
            {
                if (log) ServiceLog.Info($"[galleon-sd] IN  {label} (late {earlyCmd:X2}, dropped): {Hex(span)}");
                if (slot.OwnOnboardTx) deadline = Math.Max(deadline, _clock() + (long)(replyTimeoutMs * Stopwatch.Frequency / 1000.0));
                else if (_clock() >= deadline) break;
                continue;
            }
            gotAny = true;
            slot.RepliesEver++;
            slot.LastReplyHex = Hex(span);
            var reply = GalleonSdProtocol.ParseReply(cmd, span);
            if (log) ServiceLog.Info($"[galleon-sd] IN  {label}: {Hex(span)} parsed={reply.Parsed} status={reply.Status:X2}");
            if (reply.Parsed)
            {
                slot.ParsedReplyLength = Math.Min(n, slot.ParsedReply.Length);
                span.Slice(0, slot.ParsedReplyLength).CopyTo(slot.ParsedReply);
                if (check && reply.Status == GalleonSdProtocol.StatusHandleError && !slot.OwnOnboardTx)
                {
                    NoteStatus06(slot, span);
                }
                result = reply;
                break;
            }
            if (GalleonSdProtocol.TryReadVendorReply(span, out var replyCmd) && replyCmd != cmd && replyCmd != expectedContinuationCmd)
            {
                NoteUnsolicited(slot, span, $"unexpected-cmd:{replyCmd:X2}/expected:{cmd:X2}");
            }
            result = reply;
            if (_clock() >= deadline) break;
        }
        if (!gotAny) RecordTimedOutReplyLocked(slot, cmd);
        if (check) CountReply(slot, label, gotAny, result, log);
        return result;
    }

    private static void CountReply(Slot slot, string label, bool gotAny, GalleonReply reply, bool alreadyLogged)
    {
        if (!gotAny) { slot.WindowSilent++; return; }
        if (reply.IsOk) { slot.WindowOk++; return; }
        if (!reply.Parsed) return;
        slot.WindowErr++;
        if (!alreadyLogged && slot.ErrorLogs++ < MaxErrorLogs)
        {
            ServiceLog.Warn($"[galleon-sd] {label} answered error status {reply.Status:X2}");
        }
    }

    private void TriggerAnotherAppLocked(Slot slot, string reason, ReadOnlySpan<byte> report)
    {
        slot.ForeignSeen = true;
        slot.LastForeignStamp = _clock();
        Volatile.Write(ref _anotherAppActive, true);
        if (slot.EpisodeTriggerLogs++ < MaxEpisodeTriggerLogs)
        {
            EmitInfo($"[galleon-sd] another app detected ({reason}) raw={Hex(report)}");
        }
    }

    private bool NoteForeign(Slot slot, ReadOnlySpan<byte> report)
    {
        if (!GalleonSdProtocol.IsForeignReport(report)) return false;
        slot.WindowForeign++;
        TriggerAnotherAppLocked(slot, "foreign-host", report);
        return true;
    }

    private void NoteUnsolicited(Slot slot, ReadOnlySpan<byte> report, string reason)
    {
        slot.WindowUnsolicited++;
        slot.LastUnsolicitedStamp = _clock();
        TriggerAnotherAppLocked(slot, reason, report);
    }

    private void NoteStatus06(Slot slot, ReadOnlySpan<byte> report)
    {
        var now = _clock();
        slot.WindowStatus06++;
        if (slot.LastStatus06Stamp != 0 && StampsToMs(now - slot.LastStatus06Stamp) <= Status06WindowMs)
        {
            slot.Status06InWindow++;
        }
        else
        {
            slot.Status06InWindow = 1;
        }
        slot.LastStatus06Stamp = now;

        if (slot.Status06InWindow >= Status06TriggerCount)
        {
            TriggerAnotherAppLocked(slot, "repeated-status-06", report);
        }
        else if (slot.LastUnsolicitedStamp != 0 && StampsToMs(now - slot.LastUnsolicitedStamp) <= Status06WindowMs)
        {
            TriggerAnotherAppLocked(slot, "status-06+unsolicited", report);
        }
    }

    private void RecordTimedOutReplyLocked(Slot slot, byte cmd)
    {
        var now = _clock();
        PruneTimedOutRepliesLocked(slot, now);
        if (slot.TimedOutReplies.Count >= MaxTimedOutReplies)
        {
            slot.TimedOutReplies.RemoveAt(0);
        }
        slot.TimedOutReplies.Add((cmd, now));
    }

    private bool TryConsumeLateReplyLocked(Slot slot, byte replyCmd)
    {
        if (slot.TimedOutReplies.Count == 0) return false;
        PruneTimedOutRepliesLocked(slot, _clock());
        for (var i = 0; i < slot.TimedOutReplies.Count; i++)
        {
            if (slot.TimedOutReplies[i].Cmd != replyCmd) continue;
            slot.TimedOutReplies.RemoveAt(i);
            slot.WindowLate++;
            return true;
        }
        return false;
    }

    private static void PruneTimedOutRepliesLocked(Slot slot, long now)
    {
        while (slot.TimedOutReplies.Count > 0 && StampsToMs(now - slot.TimedOutReplies[0].Stamp) > LateReplyWindowMs)
        {
            slot.TimedOutReplies.RemoveAt(0);
        }
    }

    private void DrainInput(Slot slot, string? logLabel = null, bool detectUnsolicited = false)
    {
        var buf = new byte[InputBufferBytes];
        for (var i = 0; i < 32; i++)
        {
            var n = slot.Device.Read(buf, 0);
            if (n <= 0) break;
            var span = buf.AsSpan(0, n);
            if (!NoteForeign(slot, span) && GalleonSdProtocol.TryReadVendorReply(span, out var replyCmd))
            {
                if (TryConsumeLateReplyLocked(slot, replyCmd))
                {
                    if (logLabel is not null) ServiceLog.Info($"[galleon-sd] IN  {logLabel} (late {replyCmd:X2}, dropped): {Hex(span)}");
                    continue;
                }
                if (detectUnsolicited)
                {
                    NoteUnsolicited(slot, span, "unsolicited");
                }
            }
            if (logLabel is not null) ServiceLog.Info($"[galleon-sd] IN  {logLabel} (stale, dropped): {Hex(span)}");
        }
    }

    // Start of an onboard transaction or probe: drop queued replies, and after a failed run wait for the board to go quiet, because a reply
    // it still owes would otherwise be read as the answer to the first command of this run.
    private void SettleInput(Slot slot)
    {
        DrainInput(slot, "settle");
        if (!slot.Ob.Unsettled) return;
        slot.Ob.Unsettled = false;
        var buf = new byte[InputBufferBytes];
        for (var i = 0; i < MaxSettleReads; i++)
        {
            var n = slot.Device.Read(buf, SettleQuietMs);
            if (n <= 0) break;
            NoteForeign(slot, buf.AsSpan(0, n));
            ServiceLog.Info($"[galleon-sd] IN  settle (stale, dropped): {Hex(buf.AsSpan(0, n))}");
        }
    }

    private void LogWindowLocked(Slot slot, long now)
    {
        if (slot.WindowStartStamp == 0) slot.WindowStartStamp = now;
        var windowMs = StampsToMs(now - slot.WindowStartStamp);
        if (windowMs < StatsWindowSec * 1000) return;
        EmitInfo($"[galleon-sd] stream stats: frames={slot.WindowFrames} skipped={slot.WindowSkipped} replyOk={slot.WindowOk} replyErr={slot.WindowErr} noReply={slot.WindowSilent} foreign={slot.WindowForeign} unsolicited={slot.WindowUnsolicited} status06={slot.WindowStatus06} late={slot.WindowLate} handle={slot.Handle} window={windowMs / 1000:F0}s");
        slot.WindowStartStamp = now;
        slot.WindowFrames = 0;
        slot.WindowSkipped = 0;
        slot.WindowOk = 0;
        slot.WindowErr = 0;
        slot.WindowSilent = 0;
        slot.WindowForeign = 0;
        slot.WindowUnsolicited = 0;
        slot.WindowStatus06 = 0;
        slot.WindowLate = 0;
    }

    // Another app (Web Hub) can switch the board out of software mode while every write here still succeeds.
    // Once foreign traffic goes quiet for ForeignQuietMs, read the mode once; only a confirmed hardware-mode
    // readback retakes the board, while software or unanswered readbacks send no mode write.
    // Returns true when the quiet check is retaking from hardware mode.
    private bool CheckModeAfterForeignLocked(Slot slot, long now, bool early)
    {
        slot.ForeignSeen = false;
        slot.ForeignYielded = false;
        slot.NextForeignCheckStamp = 0;
        GalleonReply reply;
        try
        {
            reply = Exchange(slot, GalleonSdProtocol.GetProperty(GalleonSdProtocol.PropMode), "get mode (another app quiet)", ProbeReplyMs, log: slot.ModeCheckLogs < MaxErrorLogs, drainFirst: true);
        }
        catch
        {
            // The episode stays open, so a later quiet check can still end it and clear the flag.
            slot.ForeignSeen = true;
            throw;
        }
        if (slot.ForeignSeen)
        {
            slot.ForeignYielded = true;
            return false;
        }
        var mode = reply.IsOk ? GalleonSdProtocol.GetReplyValue(slot.ParsedReply.AsSpan(0, slot.ParsedReplyLength)) : null;
        // Logged on every change of outcome and every hardware readback, so a long Web Hub session cannot exhaust the log before a retake.
        var outcome = reply.Parsed ? (mode ?? -1) : -2;
        if (outcome != slot.LastModeCheck || mode == GalleonSdProtocol.ModeHardware)
        {
            slot.LastModeCheck = outcome;
            slot.ModeCheckLogs++;
            EmitInfo($"[galleon-sd] another app quiet, mode readback parsed={reply.Parsed} status={reply.Status:X2} mode={(mode is null ? "?" : mode.Value.ToString("X2"))}");
        }
        if (mode != GalleonSdProtocol.ModeHardware)
        {
            slot.EpisodeTriggerLogs = 0;
            Volatile.Write(ref _anotherAppActive, false);
            return false;
        }
        if (now >= slot.NextReassertStamp && (early ? slot.HandBack.TryTakeQuiet(now) : slot.HandBack.TryTake(now)))
        {
            RequestReassertLocked(slot, now);
            slot.HandleSettled = false;
            slot.EpisodeTriggerLogs = 0;
            Volatile.Write(ref _anotherAppActive, false);
            return true;
        }
        slot.ForeignSeen = true;
        slot.ForeignYielded = true;
        slot.NextForeignCheckStamp = Math.Max(slot.NextReassertStamp, slot.HandBack.NextStamp);
        if (slot.HandBack.TryNoteRefusal())
        {
            var sooner = slot.HandBack.QuietRetakeLeft ? $", or after {QuietRetakeMs / 1000:F0} s without the other app" : "";
            EmitInfo($"[galleon-sd] retake postponed: board back in hardware mode inside the hand-back gap; next attempt in {StampsToMs(slot.NextForeignCheckStamp - now) / 1000:F0} s{sooner}");
        }
        return false;
    }

    // Saved mode holds hardware mode on purpose, so another app's episode ends on quiet alone, with no mode readback or write.
    private void ExpireForeignWhileSavedLocked(Slot slot)
    {
        try { DrainInput(slot); }
        catch (Exception) { return; }
        if (!slot.ForeignSeen || StampsToMs(_clock() - slot.LastForeignStamp) < ForeignQuietMs) return;
        EndForeignEpisodeLocked(slot);
        EmitInfo($"[galleon-sd] another app quiet for {ForeignQuietMs / 1000:F0}s while saved to device, dials resume");
    }

    private void EndForeignEpisodeLocked(Slot slot)
    {
        slot.ForeignSeen = false;
        slot.ForeignYielded = false;
        slot.NextForeignCheckStamp = 0;
        slot.EpisodeTriggerLogs = 0;
        Volatile.Write(ref _anotherAppActive, false);
    }

    private void EmitInfo(string line)
    {
        ServiceLog.Info(line);
        _logSink?.Invoke(line);
    }

    // Each mode write reaches Windows as input, so evidence-driven re-entry is limited to one per gap.
    private bool RequestReassertLocked(Slot slot, long now)
    {
        if (now < slot.NextReassertStamp) return false;
        slot.SoftwareMode = false;
        slot.NextReassertStamp = now + (long)(ReassertMinGapMs * Stopwatch.Frequency / 1000);
        return true;
    }

    /// <summary>System resumed from sleep: the board may have reset to hardware mode without any error, so enter software mode again on the next frame.</summary>
    public void OnSystemResumed()
    {
        lock (_io)
        {
            var slot = _slot;
            if (slot is null) return;
            slot.SoftwareMode = false;
            slot.NextReassertStamp = 0;
            slot.NextForeignCheckStamp = 0;
            slot.HandBack.Reset();
        }
    }

    private bool RecordFailureLocked(Slot slot, string where)
    {
        var n = ++slot.Failures;
        RequestReassertLocked(slot, _clock());
        Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteFailure(slot.Info.DeviceId, GalleonSdProtocol.HandlerId);
        if (n >= ConsecutiveWriteFailureThreshold)
        {
            ServiceLog.Error($"[galleon-sd] {n} consecutive IO failures ({where}) - dropping interface");
            ReleaseLocked(slot);
            try { slot.Device.Dispose(); } catch { /* best effort */ }
            _slot = null;
            Volatile.Write(ref _anotherAppActive, false);
            Volatile.Write(ref _snapshot, null);
            Interlocked.Increment(ref _version);
        }
        return false;
    }

    private static double StampsToMs(long stamps) => stamps * 1000.0 / Stopwatch.Frequency;

    private static string Hex(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.Length;
        while (end > 0 && bytes[end - 1] == 0) end--;
        if (end == 0) return "(all zero)";
        var sb = new StringBuilder(end * 3);
        for (var i = 0; i < end; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static string StableIdFromPath(string path)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var c in path) { h ^= c; h *= 16777619; }
            return $"p-{h:x8}";
        }
    }
}
