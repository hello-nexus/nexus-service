using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Media;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Keeps the Ryujin III Extreme open while its Nexus Control toggle is on, and runs Armoury
/// Crate's cycle: resend the duty, request status, send the sensor text slots for the built-in
/// hardware-monitor screen, request duty. This thread is the one writer, so cooling, sensor and
/// display reports never interleave. Nothing goes out while Nexus Control is off.
/// </summary>
public sealed class RyujinCoolingWorker : BackgroundService
{
    private const int ConnectPollMs = 5000;
    /// <summary>How long a cooler still on the bus may fail every exchange before the session ends.</summary>
    internal const long SessionLossMs = 3L * RyujinCoolingProtocol.KeepaliveMs;

    private readonly IHidEnumerator _hid;
    private readonly RyujinCoolingHub _hub;
    private readonly RyujinCoolingProvider _cooling;
    private readonly DeviceControlGate _gate;
    private readonly HardwarePresence _presence;
    private readonly IConfigStore _store;
    private readonly ISensorProvider _sensors;
    private readonly IBulkUsbPipeFactory? _bulk;

    private int _appliedBrightness;
    private int _appliedRotation;
    private int _appliedCount = RyujinMonitorSensors.MaxCount;
    private string[] _appliedSlots = RyujinMonitorSensors.DefaultSlots;
    private string _appliedMode = ModeMonitor;

    public const string ModeMonitor = "monitor";
    public const string ModeImage = "image";

    /// <summary>The White Edition's counterpart of the monitor layout: Nexus has set nothing, or has put the built-in animation back.</summary>
    public const string ModeDefault = "default";
    public const string ReasonFailed = "failed";
    public const string ReasonControlOff = "controlOff";
    public const string ReasonBulkUnavailable = "bulkUnavailable";
    public const string ReasonBulkInUse = "bulkInUse";

    /// <summary>Where the encoded file of the picked media is kept: an AVI for the Extreme, a GIF for the White Edition, JPEG or AVI for the STRIX LC III.</summary>
    internal static string MediaPath(RyujinDisplayProfile profile, int? slot = null) =>
        Path.Combine(
            MediaLibrary.DeviceStoreDir("asus-ryujin-extreme"),
            profile.IsStrixLc3 && slot == StrixLc3Protocol.SlotAnimation ? "strix-media.avi" : profile.MediaFileName);

    /// <summary>Overrides <see cref="MediaPath"/>; a test points it at its own file.</summary>
    internal Func<string>? MediaFile { get; set; }

    /// <summary>Gate decisions made so far; a test waits on it instead of sleeping.</summary>
    internal int GateChecks => Volatile.Read(ref _gateChecks);

    private int _gateChecks;

    /// <summary>Session loop iterations so far; a test waits on it instead of sleeping.</summary>
    internal int Cycles => Volatile.Read(ref _cycles);

    private int _cycles;

    /// <summary>Overrides <see cref="RyujinCoolingProtocol.KeepaliveMs"/>; a test shortens it to exercise multiple ticks.</summary>
    internal int KeepaliveIntervalMs { get; set; } = RyujinCoolingProtocol.KeepaliveMs;

    /// <summary>Overrides <see cref="ConnectPollMs"/> after a session ends; a test shortens it to exercise reopen.</summary>
    internal int ReconnectDelayMs { get; set; } = ConnectPollMs;

    /// <summary>Overrides <see cref="RyujinWhiteDisplay.ReplyTimeoutMs"/>; a test shortens it to exercise reply timeouts quickly.</summary>
    internal int DisplayReplyTimeoutMs { get; set; } = 3000;

    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    public RyujinCoolingWorker(
        IHidEnumerator hid, RyujinCoolingHub hub, RyujinCoolingProvider cooling, DeviceControlGate gate, HardwarePresence presence,
        IConfigStore store, ISensorProvider sensors, IBulkUsbPipeFactory? bulk = null)
    {
        _bulk = bulk;
        _hid = hid;
        _hub = hub;
        _cooling = cooling;
        _gate = gate;
        _presence = presence;
        _store = store;
        _sensors = sensors;
        // A control change stops the writes at once instead of on the next keepalive.
        _gate.Changed += (handler, _) =>
        {
            if (string.Equals(handler, RyujinCoolingProtocol.HandlerId, StringComparison.OrdinalIgnoreCase))
            {
                _hub.Wake.Release();
            }
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Interlocked.Increment(ref _gateChecks);
                if (!_gate.IsEnabled(RyujinCoolingProtocol.HandlerId)
                    || !RyujinCoolingProtocol.ProductIds.Any(pid => _presence.UsbPresent(RyujinCoolingProtocol.VendorId, pid)))
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var device = FindAndOpen(out int productId);
                if (device is null)
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                _hub.Attach(device, productId);
                try
                {
                    await RunSessionAsync(stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    // Best effort: a pump Nexus drove goes back to the safe duty before the handle closes.
                    if (RyujinDisplayProfile.For(_hub.ProductId).HasCooling)
                    {
                        try
                        {
                            _cooling.ReleaseForDisconnect();
                            _hub.Flush();
                        }
                        catch (Exception ex) { ServiceLog.Warn($"[asus-ryujin-cooling] release on disconnect failed: {ex.Message}"); }
                    }
                    _hub.Detach();
                    ServiceLog.Info("[asus-ryujin-cooling] disconnected");
                }
                // A session that ends (a failed first exchange, a cooler that stopped answering) waits one poll
                // interval like every other path back to this loop, instead of reopening the handle at once.
                await Task.Delay(ReconnectDelayMs, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[asus-ryujin-cooling] worker error: {ex.Message}");
                await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        var display = _store.Load().Devices.RyujinDisplay;
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        _appliedBrightness = display.Brightness;
        _appliedRotation = profile.NormalizeRotation(display.Rotation);
        _appliedCount = RyujinMonitorSensors.NormalizeCount(display.SensorCount);
        _appliedSlots = RyujinMonitorSensors.NormalizeSlots(display.Slots);
        if (profile.UsesStoredDisplay)
        {
            bool started;
            lock (_hub.Io)
            {
                started = StartWhiteSession(display, profile);
            }
            if (!started)
            {
                return;
            }
        }
        else if (!profile.HasDisplay)
        {
            ServiceLog.Info($"[asus-ryujin-cooling] connected model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4}");
            _appliedMode = ModeDefault;
        }
        else
        {
            if (!_hub.Send(RyujinMonitorProtocol.EncodeStartup(Now(), _appliedRotation, display.Brightness, _appliedCount)))
            {
                ServiceLog.Warn($"[asus-ryujin-cooling] startup sequence write failed (Win32 error {_hub.Device?.LastWriteError ?? 0})");
                return;
            }
            ServiceLog.Info($"[asus-ryujin-cooling] connected model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4}");
            ServiceLog.Info("[asus-ryujin-cooling] hardware-monitor layout selected");
            _appliedMode = ModeMonitor;
        }

        long failingSince = -1;
        long nextCycle = 0;
        while (!ct.IsCancellationRequested)
        {
            if (!_gate.IsEnabled(RyujinCoolingProtocol.HandlerId))
            {
                _brightnessPending = false;
                _rotationPending = false;
                ServiceLog.Info("[asus-ryujin-cooling] session ends: Nexus control of the cooler was turned off");
                return;
            }
            if (!profile.HasCooling && _hub.TakeResumeRequest())
            {
                ServiceLog.Info("[asus-ryujin-cooling] session ends: host resumed from sleep; reopening handle");
                return;
            }
            Interlocked.Increment(ref _cycles);
            bool screenRan;
            bool displayChanged;
            bool linkFailed;
            // The White's display commands talk to the device outside Poll and Send, so they hold the same conversation lock.
            lock (_hub.Io)
            {
                _whiteHid?.ClearLinkFailed();
                _uploadDisplay = null;
                if (_hub.TakeDarkRequest() is { } darkRequest)
                {
                    // Alone in its cycle: the host is suspending, so nothing else may delay the dark writes.
                    try
                    {
                        DarkenForSleep();
                    }
                    finally
                    {
                        darkRequest.TrySetResult();
                    }
                    screenRan = false;
                    displayChanged = false;
                }
                else
                {
                    screenRan = ApplyScreenMode(ct);
                    displayChanged = ApplyDisplayChange();
                }
                linkFailed = (_whiteHid?.LinkFailed ?? false) || (_uploadDisplay?.LinkFailed ?? false);
            }
            if (screenRan | displayChanged)
            {
                nextCycle = 0;
            }
            if (_uploadSucceeded)
            {
                // The upload talked to the cooler for its whole length, so a failure run open before it starts over.
                _uploadSucceeded = false;
                if (failingSince >= 0)
                {
                    failingSince = Environment.TickCount64;
                }
            }
            bool ok;
            bool keepalive = Environment.TickCount64 >= nextCycle;
            if (!profile.HasCooling)
            {
                if (linkFailed)
                {
                    ServiceLog.Warn("[asus-ryujin-cooling] session ends: HID read/write failed; reopening handle");
                    return;
                }
                if (keepalive)
                {
                    nextCycle = Environment.TickCount64 + KeepaliveIntervalMs;
                    ok = CoolerOnUsb();
                }
                else
                {
                    ok = true;
                }
            }
            else if (keepalive)
            {
                _cooling.ReassertControl();
                nextCycle = Environment.TickCount64 + KeepaliveIntervalMs;
                ok = _hub.Flush() && _hub.Poll(BuildSensorFrames);
            }
            else
            {
                ok = _hub.Flush();
            }
            // Flush may succeed without any I/O, so only a full keepalive exchange proves the cooler answers again.
            if (ok && (keepalive || failingSince < 0))
            {
                if (failingSince >= 0)
                {
                    ServiceLog.Info($"[asus-ryujin-cooling] the cooler answers again after {Environment.TickCount64 - failingSince} ms of failed exchanges");
                }
                failingSince = -1;
            }
            else if (!ok)
            {
                string failure = profile.HasCooling ? _hub.LastFailure : "the cooler left the USB bus";
                long now = Environment.TickCount64;
                if (failingSince < 0)
                {
                    failingSince = now;
                    ServiceLog.Warn($"[asus-ryujin-cooling] exchange failed: {failure}");
                }
                if (SessionLost(failingSince, now, CoolerOnUsb()) is { } why)
                {
                    ServiceLog.Warn($"[asus-ryujin-cooling] session ends: {why}; last failure: {failure}");
                    return;
                }
            }
            int wait = (int)Math.Max(1, nextCycle - Environment.TickCount64);
            await _hub.Wake.WaitAsync(wait, ct).ConfigureAwait(false);
        }
    }

    private bool CoolerOnUsb() => _presence.UsbPresent(RyujinCoolingProtocol.VendorId, _hub.ProductId);

    /// <summary>
    /// Why a session whose exchanges have failed since <paramref name="failingSinceMs"/> should end, or null to keep it.
    /// A cooler that left the bus ends it at once; one still present ends it after failing for <see cref="SessionLossMs"/>.
    /// </summary>
    internal static string? SessionLost(long failingSinceMs, long nowMs, bool onUsb)
    {
        if (!onUsb)
        {
            return "the cooler left the USB bus";
        }
        long failingFor = nowMs - failingSinceMs;
        return failingFor >= SessionLossMs ? $"no successful exchange for {failingFor} ms" : null;
    }

    private RyujinWhiteDisplay? _whiteHid;
    private bool _uploadSucceeded;

    // Targets that failed this session; each is tried again only for a different target or a new session.
    private string _failedPlay = "";
    private bool _brightnessPending;
    private bool _rotationPending;

    /// <summary>
    /// The White Edition's first exchange: read its display status, mode and firmware, and change none of them.
    /// The session counts as connected only once the cooler has answered, so a handle that opens but does not
    /// talk (the cooler re-enumerating) ends here instead of looping through the connect log.
    /// </summary>
    private bool StartWhiteSession(RyujinDisplaySettings stored, RyujinDisplayProfile profile)
    {
        var device = _hub.Device;
        if (device is null)
        {
            return false;
        }
        _appliedMode = ModeDefault;
        _failedPlay = "";
        if (profile.HasCooling)
        {
            _brightnessPending = false;
            _rotationPending = false;
        }
        var white = _whiteHid = new RyujinWhiteDisplay(new RyujinHidBulkLink(device, null), ServiceLog.Info, ServiceLog.Warn, profile) { NowClock = Now, ReplyTimeoutMs = DisplayReplyTimeoutMs };
        var status = white.ReadStatus();
        if (status is null)
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] the cooler did not answer its display status read; not treating it as connected (HID write error {device.LastWriteError})");
            return false;
        }
        ServiceLog.Info($"[asus-ryujin-cooling] connected model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4}, display status {Convert.ToHexString(status)}");
        white.LogMode();
        if (white.ReadFirmware() is { } firmware)
        {
            _hub.SetFirmware(firmware);
            ServiceLog.Info($"[asus-ryujin-cooling] firmware {firmware}");
        }
        if (profile.HasBrightness)
        {
            int onScreen = profile.IsStrixLc3 ? StrixLc3Protocol.Brightness(status) : RyujinWhiteProtocol.Brightness(status);
            if (onScreen is >= RyujinMonitorProtocol.MinBrightness and <= RyujinMonitorProtocol.MaxBrightness)
            {
                // Shown as the screen's brightness; the setting is the user's and nothing is written at connect.
                _hub.ReadBackBrightness = onScreen;
            }
            else
            {
                ServiceLog.Warn($"[asus-ryujin-cooling] the screen reports brightness {onScreen}, outside the range Nexus sets; not shown as its setting");
            }
        }
        if (profile.HasRotation && profile.IsStrixLc3)
        {
            if (StrixLc3Protocol.Rotation(status) is { } onScreenRotation)
            {
                _hub.ReadBackRotation = onScreenRotation;
            }
            else
            {
                ServiceLog.Warn($"[asus-ryujin-cooling] the screen reports rotation {StrixLc3Protocol.RawRotation(status)}, outside the angles Nexus sets; not shown as its setting");
            }
        }
        if (profile.IsStrixLc3)
        {
            _hub.ScreenOffDuringSleep = stored.ScreenOffDuringSleep;
            // A reopen while the host is still suspended (Modern Standby keeps the service running) must not light the screen.
            if (stored.ScreenDarkForSleep && !_hub.HostSuspended)
            {
                RestoreAfterSleep(stored);
                if (white.LinkFailed)
                {
                    ServiceLog.Warn("[asus-ryujin-cooling] the link failed during the restore after sleep; reopening the handle");
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>True when a picked file is wanted on screen and was prepared for the attached cooler.</summary>
    private bool ImageWanted(RyujinDisplaySettings wanted) =>
        wanted.ScreenMode == ModeImage && wanted.MediaSha.Length > 0 && RyujinDisplayProfile.MediaPid(wanted) == _hub.ProductId;

    /// <summary>A just-uploaded file is played at once; otherwise only when the screen is not on it and this target has not failed this session.</summary>
    internal static bool ShouldPlayStored(bool uploaded, string appliedMode, string failedPlay, string target) =>
        uploaded || (appliedMode != ModeImage && failedPlay != target);

    /// <summary>True when a failed play leaves the screen on the built-in animation the upload moved it to.</summary>
    internal static bool ScreenOnBuiltInAfterFailedPlay(bool uploaded, RyujinWhiteDisplay? uploadDisplay) =>
        uploaded && uploadDisplay is { LeftBuiltIn: true };

    /// <summary>
    /// White Edition: plays the stored GIF when the user picked one for this cooler, and puts the built-in
    /// animation back only when Nexus had switched it to the GIF. Nothing else is sent, so a screen set up in the
    /// vendor app is left alone. Returns true when an upload ran, so the next cycle polls and flushes duty at once.
    /// </summary>
    private bool ApplyWhiteScreenMode(RyujinDisplaySettings wanted, CancellationToken ct)
    {
        var white = _whiteHid;
        if (white is null)
        {
            return false;
        }
        if (ImageWanted(wanted))
        {
            bool uploaded = false;
            bool uploadRan = false;
            if (wanted.UploadedSha != wanted.MediaSha)
            {
                if (wanted.MediaSha == wanted.UploadFailedSha || _hub.Stopping)
                {
                    return false;
                }
                uploadRan = true;
                if (!UploadMedia(wanted.MediaSha, ct))
                {
                    return true;
                }
                uploaded = true;
            }
            int slot = PlaySlot();
            string target = $"stored:{slot}:{wanted.MediaSha}";
            if (ShouldPlayStored(uploaded, _appliedMode, _failedPlay, target))
            {
                if (white.PlayStored(slot))
                {
                    _appliedMode = ModeImage;
                    _failedPlay = "";
                    int pid = _hub.ProductId;
                    _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = pid);
                    ServiceLog.Info($"[asus-ryujin-cooling] stored-media slot {slot} playing, held={(uploaded ? "after upload" : "from an earlier upload")}");
                }
                else
                {
                    _failedPlay = target;
                    var profile = RyujinDisplayProfile.For(_hub.ProductId);
                    if (profile.IsStrixLc3 && uploaded)
                    {
                        _store.Update(s => s.Devices.RyujinDisplay.UploadedSha = "");
                        RecordFailure(wanted.MediaSha, $"the cooler rejected playing slot {slot}");
                        bool restoredPrevious =
                            (slot == StrixLc3Protocol.SlotAnimation
                                && _uploadDisplay?.PreviousMode is { Mode: StrixLc3Protocol.ModePlayImage, Arg1: StrixLc3Protocol.SlotImage }
                                && white.PlayStored(StrixLc3Protocol.SlotImage))
                            || (slot == StrixLc3Protocol.SlotImage
                                && _uploadDisplay?.PreviousMode is { } prev && prev.PlaysStrixCustomAnimation()
                                && white.PlayStored(StrixLc3Protocol.SlotAnimation));
                        if (restoredPrevious)
                        {
                            _appliedMode = ModeImage;
                            int pid = _hub.ProductId;
                            _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = pid);
                            ServiceLog.Info($"[asus-ryujin-cooling] restored previous custom media after slot {slot} play failed");
                        }
                        else
                        {
                            white.PlayDefault();
                            _appliedMode = ModeDefault;
                            _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = 0);
                        }
                    }
                    else if (ScreenOnBuiltInAfterFailedPlay(uploaded, _uploadDisplay))
                    {
                        _appliedMode = ModeDefault;
                        _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = 0);
                    }
                }
            }
            return uploadRan;
        }
        if (wanted.ScreenMode != ModeImage && wanted.ImageModePid == _hub.ProductId && _failedPlay != ModeDefault)
        {
            if (white.PlayDefault())
            {
                _appliedMode = ModeDefault;
                _failedPlay = "";
                _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = 0);
            }
            else
            {
                _failedPlay = ModeDefault;
            }
        }
        return false;
    }

    /// <summary>
    /// One user request is one attempt: a read, a write of the changed bytes and a read-back. The write is skipped
    /// when the screen already reports the wanted value. On STRIX LC III (!HasCooling), a link failure leaves the
    /// request pending so it runs once more after the handle reopens; every other outcome clears it.
    /// </summary>
    private void ApplyWhiteBrightness(RyujinDisplaySettings wanted, bool requested, RyujinDisplayProfile profile)
    {
        if (_whiteHid is not { } white)
        {
            return;
        }
        if (requested)
        {
            _brightnessPending = true;
        }
        if (!_brightnessPending)
        {
            return;
        }
        if (_hub.ReadBackBrightness == wanted.Brightness)
        {
            _brightnessPending = false;
            return;
        }
        _brightnessPending = false;
        _ = white.SetBrightness(wanted.Brightness, out int? actual);
        if (actual is { } reported)
        {
            _hub.ReadBackBrightness = reported;
        }
        if (!profile.HasCooling && white.LinkFailed)
        {
            _brightnessPending = true;
        }
    }

    private void ApplyStrixRotation(RyujinDisplaySettings wanted, bool requested, RyujinDisplayProfile profile)
    {
        if (_whiteHid is not { } white)
        {
            return;
        }
        if (requested)
        {
            _rotationPending = true;
        }
        if (!_rotationPending)
        {
            return;
        }
        int wantedRotation = profile.NormalizeRotation(wanted.Rotation);
        if (_hub.ReadBackRotation == wantedRotation)
        {
            _rotationPending = false;
            return;
        }
        _rotationPending = false;
        var writeResult = white.SetRotation(wantedRotation, out int? actual);
        if (actual is { } reported)
        {
            _hub.ReadBackRotation = reported;
        }
        else if (writeResult == RyujinWhiteWrite.Mismatch)
        {
            _hub.ReadBackRotation = null;
        }
        if (white.LinkFailed)
        {
            _rotationPending = true;
        }
    }

    /// <summary>
    /// A STRIX LC III "Screen off during sleep" flip sends nothing, except that turning it off restores a screen
    /// still darkened for sleep.
    /// </summary>
    private void ApplyStrixScreenOffDuringSleep(RyujinDisplaySettings wanted, bool requested)
    {
        _hub.ScreenOffDuringSleep = wanted.ScreenOffDuringSleep;
        if (requested && !wanted.ScreenOffDuringSleep && wanted.ScreenDarkForSleep)
        {
            _hub.HostSuspended = false;
            RestoreAfterSleep(wanted);
        }
    }

    /// <summary>
    /// The host is suspending with "Screen off during sleep" on: reads the status, marks the screen as darkened
    /// (with the brightness it had) before any dark write, so a partial run is restored too, then darkens it.
    /// </summary>
    private void DarkenForSleep()
    {
        var wanted = _store.Load().Devices.RyujinDisplay;
        if (_whiteHid is not { } white || !RyujinDisplayProfile.For(_hub.ProductId).IsStrixLc3 || !wanted.ScreenOffDuringSleep
            || _hub.DarkSinceResume || !_hub.HostSuspended)
        {
            return;
        }
        var before = white.ReadStatus();
        if (before is null)
        {
            ServiceLog.Warn("[asus-ryujin-cooling] screen off during sleep: the status read failed; the screen stays as it is");
            return;
        }
        if (!wanted.ScreenDarkForSleep)
        {
            int brightness = StrixLc3Protocol.Brightness(before);
            _store.Update(s =>
            {
                s.Devices.RyujinDisplay.ScreenDarkForSleep = true;
                s.Devices.RyujinDisplay.BrightnessBeforeSleep = brightness;
            });
        }
        if (white.DarkenStrixScreen(before))
        {
            _hub.ReadBackBrightness = StrixLc3Protocol.ScreenDarkBrightness;
            _hub.DarkSinceResume = true;
        }
    }

    /// <summary>
    /// Brightness a screen darkened for sleep gets back: the user's Nexus setting, else what the screen reported
    /// before it was darkened, else the brightness Armoury Crate's "Standby Mode on" ends at.
    /// </summary>
    internal static int BrightnessAfterSleep(RyujinDisplaySettings settings) =>
        settings.BrightnessSet ? settings.Brightness
        : settings.BrightnessBeforeSleep is >= RyujinMonitorProtocol.MinBrightness and <= RyujinMonitorProtocol.MaxBrightness ? settings.BrightnessBeforeSleep
        : StrixLc3Protocol.StandbyOnBrightness;

    /// <summary>
    /// Content first, brightness last: the content writes (<c>EC 5D</c>/<c>EC 51</c>) carry no brightness, and the
    /// brightness writes re-send the status just read with only bytes 5/9/15 changed, so the last write leaves
    /// the content alone; Armoury Crate's recorded sequences also send <c>EC 51</c> before their final <c>EC 5C</c>.
    /// The mark is cleared only when both went through and the screen no longer reads the dark level, so a failed
    /// restore runs once more at the next session start.
    /// </summary>
    private void RestoreAfterSleep(RyujinDisplaySettings wanted)
    {
        if (_whiteHid is not { } white)
        {
            return;
        }
        bool contentOk = false;
        if (ImageWanted(wanted) && wanted.UploadedSha == wanted.MediaSha)
        {
            int slot = PlaySlot();
            if (white.PlayStored(slot))
            {
                _appliedMode = ModeImage;
                _failedPlay = "";
                contentOk = true;
            }
            else
            {
                _failedPlay = $"stored:{slot}:{wanted.MediaSha}";
            }
        }
        if (!contentOk)
        {
            // Nothing picked, a pick not uploaded (failed, or still pending: it replaces this once it lands), or a
            // stored pick that would not play: the built-in content, so the screen does not stay on the dark mode.
            contentOk = white.PlayStrixStandbyOnContent();
        }
        int level = BrightnessAfterSleep(wanted);
        var result = white.SetBrightness(level, out int? actual);
        if (actual is { } reported)
        {
            _hub.ReadBackBrightness = reported;
        }
        bool stillDark = result == RyujinWhiteWrite.Mismatch && level > StrixLc3Protocol.ScreenDarkBrightness
            && actual <= StrixLc3Protocol.ScreenDarkBrightness;
        if (contentOk && result != RyujinWhiteWrite.Failed && !stillDark)
        {
            _store.Update(s =>
            {
                s.Devices.RyujinDisplay.ScreenDarkForSleep = false;
                s.Devices.RyujinDisplay.BrightnessBeforeSleep = 0;
            });
            _hub.DarkSinceResume = false;
            ServiceLog.Info($"[asus-ryujin-cooling] screen restored after sleep at brightness {level} (set in Nexus: {wanted.BrightnessSet}, read before the dark: {wanted.BrightnessBeforeSleep})");
        }
        else
        {
            ServiceLog.Warn("[asus-ryujin-cooling] screen restore after sleep did not complete; it runs again at the next session start");
        }
    }

    /// <summary>
    /// Switches between the monitor layout and the stored picture. Flash is written only when the picked file
    /// differs from what the last successful upload left there; a failed upload is not retried until a new pick.
    /// Returns true after the monitor layout is selected again, so the next cycle sends the sensor frames at once.
    /// </summary>
    private bool ApplyScreenMode(CancellationToken ct)
    {
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        if (!profile.HasDisplay)
        {
            return false;
        }
        var wanted = _store.Load().Devices.RyujinDisplay;
        if (profile.UsesStoredDisplay)
        {
            return ApplyWhiteScreenMode(wanted, ct);
        }
        if (ImageWanted(wanted))
        {
            bool uploaded = false;
            if (wanted.UploadedSha != wanted.MediaSha)
            {
                if (_hub.Stopping)
                {
                    return false;
                }
                if (wanted.MediaSha == wanted.UploadFailedSha)
                {
                    return _appliedMode == ModeImage && SelectMonitor(wanted);
                }
                // A new pick starts from the monitor layout so the screen is not playing a file while it is rewritten.
                if (_appliedMode == ModeImage)
                {
                    SelectMonitor(wanted);
                }
                if (!UploadMedia(wanted.MediaSha, ct))
                {
                    return _appliedMode == ModeImage && _gate.IsEnabled(RyujinCoolingProtocol.HandlerId) && SelectMonitor(wanted);
                }
                uploaded = true;
            }
            if (uploaded || _appliedMode != ModeImage)
            {
                if (SelectStoredMedia(PlaySlot()))
                {
                    _appliedMode = ModeImage;
                    ServiceLog.Info($"[asus-ryujin-cooling] stored-media layout selected, held={(uploaded ? "after upload" : "from an earlier upload")}");
                }
            }
            return false;
        }
        return _appliedMode == ModeImage && SelectMonitor(wanted);
    }

    private bool SelectStoredMedia(int slot)
    {
        ServiceLog.Info($"[ryujin-upload] selecting the stored media, slot {slot}");
        return _hub.Send(RyujinUploadProtocol.EncodeSelectStoredMedia(slot));
    }

    /// <summary>Size in KB of the file Nexus itself stored in <paramref name="slot"/>; 0 when it stored none there.</summary>
    private uint NexusStoredKb(int slot)
    {
        var d = _store.Load().Devices.RyujinDisplay;
        return d.StoredPid == _hub.ProductId && d.StoredFileSlot == slot && d.StoredBytes > 0 ? (uint)((d.StoredBytes + 1023) / 1024) : 0;
    }

    /// <summary>
    /// After an upload that may have erased the slot and did not finish, the file Nexus had there is gone: the
    /// record of it is cleared so the next free-space check does not count it.
    /// </summary>
    private void ForgetStoredFile()
    {
        _store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.StoredBytes = 0;
            d.StoredPid = 0;
            d.StoredFileSlot = 0;
            d.UploadedSha = "";
        });
    }

    private int PlaySlot()
    {
        int? stored = _store.Load().Devices.RyujinDisplay.StoredSlot;
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        if (profile.IsStrixLc3)
        {
            return stored == StrixLc3Protocol.SlotAnimation ? StrixLc3Protocol.SlotAnimation : StrixLc3Protocol.SlotImage;
        }
        return profile.IsWhite
            ? Math.Clamp(stored ?? RyujinWhiteProtocol.DefaultSlot, 0, RyujinWhiteProtocol.StoredSlots - 1)
            : Math.Clamp(stored ?? RyujinUploadProtocol.DefaultSlot, 0, 9);
    }

    private IRyujinUploadLink WhiteUploadLink(Nexus.Service.Peripherals.Hid.IHidDevice device, Nexus.Service.Peripherals.BulkPanels.IBulkUsbPipe pipe, RyujinDisplayProfile profile) =>
        new RyujinHidBulkLink(device, pipe, null, profile.BulkWritePipe);

    private bool SelectMonitor(RyujinDisplaySettings wanted)
    {
        int rotation = RyujinDisplayProfile.For(_hub.ProductId).NormalizeRotation(wanted.Rotation);
        if (!_hub.Send(RyujinMonitorProtocol.EncodeRotationChange(Now(), rotation, wanted.Brightness, _appliedCount)))
        {
            return false;
        }
        _appliedMode = ModeMonitor;
        ServiceLog.Info("[asus-ryujin-cooling] hardware-monitor layout selected again");
        return true;
    }

    private RyujinWhiteDisplay? _uploadDisplay;

    private bool UploadMedia(string sha, CancellationToken ct)
    {
        _uploadDisplay = null;
        try
        {
            return UploadMediaCore(sha, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_uploadDisplay is { Erased: true })
            {
                ForgetStoredFile();
            }
            NoteScreenAfterFailedUpload();
            RecordFailure(sha, $"{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>The upload moved the screen to the built-in animation and could not put the previous media back, so the applied mode is the built-in one.</summary>
    private void NoteScreenAfterFailedUpload()
    {
        if (_uploadDisplay is not { LeftBuiltIn: true })
        {
            return;
        }
        _appliedMode = ModeDefault;
        _store.Update(s => s.Devices.RyujinDisplay.ImageModePid = 0);
    }

    private void RecordFailure(string sha, string message, string reason = ReasonFailed)
    {
        _hub.Upload = new RyujinUploadState("failed", 0, 0, message, reason);
        ServiceLog.Warn($"[ryujin-upload] not uploaded: {message}");
        try
        {
            _store.Update(s => s.Devices.RyujinDisplay.UploadFailedSha = sha);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] failed upload not recorded: {ex.Message}");
        }
    }

    private bool UploadMediaCore(string sha, CancellationToken ct)
    {
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        var path = MediaFile?.Invoke() ?? MediaPath(profile, PlaySlot());
        if (!File.Exists(path))
        {
            RecordFailure(sha, "the encoded file is missing");
            return false;
        }
        var avi = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(avi)), sha, StringComparison.OrdinalIgnoreCase))
        {
            RecordFailure(sha, "the encoded file does not match the picked one");
            return false;
        }
        bool denied = false;
        using var pipe = _bulk?.Open(RyujinCoolingProtocol.VendorId, _hub.ProductId, profile.BulkWritePipe, profile.BulkReadPipe, out denied);
        var device = _hub.Device;
        if (device is null || pipe is null)
        {
            if (denied)
            {
                RecordFailure(sha, "another program has the cooler's bulk interface open (close Armoury Crate and try again)", ReasonBulkInUse);
            }
            else
            {
                RecordFailure(sha, "the cooler's bulk interface cannot be opened (WinUSB is not bound to it)", ReasonBulkUnavailable);
            }
            return false;
        }
        int total = RyujinUploadProtocol.ChunkCount(avi.Length);
        ServiceLog.Info(profile.UsesStoredDisplay
            ? $"[ryujin-upload] target model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4} frame={profile.Width}x{profile.Height} bulk out 0x{profile.BulkWritePipe:X2} in 0x{profile.BulkReadPipe:X2} bytes={avi.Length}"
            : $"[ryujin-upload] target model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4} frame={profile.Width}x{profile.Height} (assumed, the device does not report it) bytes={avi.Length}");
        _hub.Upload = new RyujinUploadState("uploading", 0, total, "");
        RyujinUploadResult result;
        Func<RyujinUploadAbort> abortCheck = () =>
            _hub.Stopping ? RyujinUploadAbort.Cancelled
            : _gate.IsEnabled(RyujinCoolingProtocol.HandlerId) ? RyujinUploadAbort.None
            : RyujinUploadAbort.ControlOff;
        Action<int, int> progress = (sent, count) => _hub.Upload = new RyujinUploadState("uploading", sent, count, "");
        int uploadSlot = profile.IsStrixLc3 ? StrixLc3Protocol.SlotForPayload(avi) : PlaySlot();
        // The device is single-conversation: held for the whole upload so a stop's duty write cannot land between a chunk and its ack.
        lock (_hub.Io)
        {
            if (profile.UsesStoredDisplay)
            {
                // Nothing else is written to the cooler for the length of the transfer: no keepalive, no polls.
                // The silence is expected, so the last status keeps counting as live for its length.
                var white = new RyujinWhiteDisplay(WhiteUploadLink(device, pipe, profile), ServiceLog.Info, ServiceLog.Warn, profile) { AbortCheck = abortCheck, NowClock = Now };
                _uploadDisplay = white;
                var window = System.Diagnostics.Stopwatch.StartNew();
                _hub.HoldStatus(true);
                try
                {
                    result = white.Upload(avi, uploadSlot, NexusStoredKb(uploadSlot), progress, ct);
                }
                finally
                {
                    _hub.HoldStatus(false);
                    ServiceLog.Info($"[ryujin-upload] HID was silent for {window.Elapsed.TotalSeconds:0.0} s while the file transferred");
                }
            }
            else
            {
                // The stored-media layout is selected after the upload: the screen must not be playing the file being rewritten, and a fresh select opens the new one.
                var uploader = new RyujinUploader(new RyujinHidBulkLink(device, pipe, _hub.TakeStashedAck), ServiceLog.Info, ServiceLog.Warn)
                {
                    Keepalive = KeepaliveDuringUpload,
                    AbortCheck = abortCheck,
                };
                _hub.BeginAckCapture();
                try
                {
                    result = uploader.Upload(avi, progress, ct);
                }
                finally
                {
                    _hub.EndAckCapture();
                }
            }
        }
        if (!result.Ok)
        {
            if (profile.UsesStoredDisplay && result.Erased)
            {
                ForgetStoredFile();
            }
            NoteScreenAfterFailedUpload();
            switch (result.Abort)
            {
                case RyujinUploadAbort.ControlOff:
                    _hub.Upload = new RyujinUploadState("failed", 0, 0, "Nexus control was turned off during the upload", ReasonControlOff);
                    ServiceLog.Warn("[ryujin-upload] stopped: Nexus control was turned off during the upload");
                    break;
                case RyujinUploadAbort.Cancelled:
                    _hub.Upload = RyujinUploadState.Idle;
                    ServiceLog.Info("[ryujin-upload] stopped: the service is shutting down");
                    break;
                default:
                    RecordFailure(sha, result.Message);
                    break;
            }
            return false;
        }
        int storedPid = _hub.ProductId;
        _store.Update(s =>
        {
            s.Devices.RyujinDisplay.UploadedSha = sha;
            s.Devices.RyujinDisplay.UploadFailedSha = "";
            if (profile.UsesStoredDisplay)
            {
                s.Devices.RyujinDisplay.StoredBytes = avi.Length;
                s.Devices.RyujinDisplay.StoredPid = storedPid;
                s.Devices.RyujinDisplay.StoredFileSlot = uploadSlot;
            }
        });
        _hub.Upload = new RyujinUploadState("done", total, total, result.Message);
        _uploadSucceeded = true;
        return true;
    }

    private void KeepaliveDuringUpload()
    {
        try
        {
            _cooling.ReassertControl();
            _hub.Flush();
            _hub.Poll();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] keepalive during the upload failed: {ex.Message}");
        }
    }

    /// <summary>Sends the settings the user changed since the last send: a rotation or sensor selection change re-selects the layout (and returns true so the next cycle sends the new sensor frames at once), a brightness change is the burst of three settings reports, each behind a DC.</summary>
    private bool ApplyDisplayChange()
    {
        // Taken before the settings are read: a request is noted after its setting is stored.
        bool requested = _hub.TakeBrightnessRequest();
        bool rotationRequested = _hub.TakeRotationRequest();
        bool screenOffDuringSleepRequested = _hub.TakeScreenOffDuringSleepRequest();
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        if (!profile.HasDisplay)
        {
            return false;
        }
        var wanted = _store.Load().Devices.RyujinDisplay;
        if (profile.UsesStoredDisplay)
        {
            if (profile.HasBrightness)
            {
                ApplyWhiteBrightness(wanted, requested, profile);
            }
            if (profile.HasRotation)
            {
                ApplyStrixRotation(wanted, rotationRequested, profile);
            }
            if (profile.IsStrixLc3)
            {
                ApplyStrixScreenOffDuringSleep(wanted, screenOffDuringSleepRequested);
            }
            return false;
        }
        int wantedRotation = profile.NormalizeRotation(wanted.Rotation);
        int wantedCount = RyujinMonitorSensors.NormalizeCount(wanted.SensorCount);
        var wantedSlots = RyujinMonitorSensors.NormalizeSlots(wanted.Slots);
        bool sensorsChanged = wantedCount != _appliedCount || !wantedSlots.AsSpan().SequenceEqual(_appliedSlots);
        if (wantedRotation != _appliedRotation || sensorsChanged)
        {
            if (_hub.Send(RyujinMonitorProtocol.EncodeRotationChange(Now(), wantedRotation, wanted.Brightness, wantedCount)))
            {
                ServiceLog.Info($"[asus-ryujin-cooling] display rotation {_appliedRotation} -> {wantedRotation}, brightness {_appliedBrightness} -> {wanted.Brightness}, sensors {_appliedCount} [{string.Join(",", _appliedSlots)}] -> {wantedCount} [{string.Join(",", wantedSlots)}]");
                _appliedRotation = wantedRotation;
                _appliedBrightness = wanted.Brightness;
                _appliedCount = wantedCount;
                _appliedSlots = wantedSlots;
                if (_appliedMode == ModeImage)
                {
                    _hub.Send(RyujinUploadProtocol.EncodeSelectStoredMedia(PlaySlot()));
                }
                return sensorsChanged;
            }
        }
        else if (wanted.Brightness != _appliedBrightness)
        {
            if (_hub.Send(RyujinMonitorProtocol.EncodeBrightnessBurst(_appliedRotation, _appliedBrightness, wanted.Brightness)))
            {
                ServiceLog.Info($"[asus-ryujin-cooling] display brightness {_appliedBrightness} -> {wanted.Brightness}");
                _appliedBrightness = wanted.Brightness;
            }
        }

        return false;
    }

    private IReadOnlyList<byte[]> BuildSensorFrames()
    {
        if (_appliedMode == ModeImage || !RyujinDisplayProfile.For(_hub.ProductId).HasHardwareMonitor)
        {
            return Array.Empty<byte[]>();
        }
        var snap = _hub.Snapshot;
        bool fresh = _hub.StatusFresh;
        return RyujinMonitorFrames.Build(
            _appliedCount,
            _appliedSlots,
            new RyujinReadings(
                ReadSummary(SummarySensorKind.CpuTemp),
                ReadSummary(SummarySensorKind.GpuTemp),
                fresh ? (float)snap.LiquidTempC : null,
                fresh ? snap.PumpRpm : null,
                fresh ? snap.FanRpm : null));
    }

    private float? ReadSummary(SummarySensorKind kind)
    {
        try
        {
            return SummarySensors.Value(_sensors, kind);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] sensor read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private bool _skippedLogged;
    private bool _ryujin2MismatchLogged;

    internal static bool IsRyujin2HidInterface(HidDeviceInfo info)
    {
        if (info.UsagePage != RyujinCoolingProtocol.Ryujin2UsagePage || info.Usage != RyujinCoolingProtocol.Ryujin2Usage)
        {
            return false;
        }
        int mi = BulkPanels.DesktopModeExit.InterfaceOf(info.Path);
        return mi < 0 || mi == RyujinCoolingProtocol.Ryujin2Interface;
    }

    private IHidDevice? FindAndOpen(out int productId)
    {
        productId = RyujinCoolingProtocol.ProductId;
        IHidDevice? opened = null;
        foreach (int pid in RyujinCoolingProtocol.ProductIds)
        {
            HidDeviceInfo? best = null;
            bool sawAny = false;
            foreach (var info in _hid.Find(RyujinCoolingProtocol.VendorId, pid))
            {
                sawAny = true;
                if (info.OutputReportByteLength < RyujinCoolingProtocol.ReportLength || info.InputReportByteLength <= 0)
                {
                    continue;
                }
                if ((pid == RyujinCoolingProtocol.ProductIdRyujin2 || pid == RyujinCoolingProtocol.ProductIdStrixLc3) && !IsRyujin2HidInterface(info))
                {
                    continue;
                }
                if (best is null || info.OutputReportByteLength > best.OutputReportByteLength)
                {
                    best = info;
                }
            }
            if (best is null)
            {
                if (sawAny && pid == RyujinCoolingProtocol.ProductIdRyujin2 && !_ryujin2MismatchLogged)
                {
                    _ryujin2MismatchLogged = true;
                    ServiceLog.Warn("[asus-ryujin-cooling] ROG Ryujin II HID collection MI_01 (up=FF72 u=00A1) not found; skipping");
                }
                continue;
            }
            if (opened is not null)
            {
                if (!_skippedLogged)
                {
                    _skippedLogged = true;
                    ServiceLog.Warn($"[asus-ryujin-cooling] a second cooler (pid=0x{pid:X4}) is present and left alone; only one is driven");
                }
                break;
            }
            // Overlapped so Read honors its timeout on Windows.
            opened = _hid.Open(best.Path, forInput: true);
            if (opened is not null)
            {
                productId = pid;
                if (pid == RyujinCoolingProtocol.ProductIdRyujin2)
                {
                    _ryujin2MismatchLogged = false;
                }
            }
        }
        return opened;
    }
}
