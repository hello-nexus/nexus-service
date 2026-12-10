using System;
using Nexus.Service.Lighting;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Fps;
using Nexus.Service.Media;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>Normalized (0..1) crop rectangle plus optional orientation (mirror + CW
/// rotation) the dashboard cropper produced, applied in the ffmpeg transcode so the
/// user's framing fills the panel without letterboxing.</summary>
public readonly record struct TryxVideoCrop(double X, double Y, double W, double H, int Rotate = 0, bool Mirror = false);

/// <summary>
/// Singleton coordinator for a Tryx Panorama AIO device. Owns the open transport,
/// the shared <see cref="TryxPanoramaState"/> snapshot, and the high-level
/// operations the heartbeat worker and REST routes call into.
/// Hot-plug is self-healing: each <see cref="EnsureConnected"/> re-runs port discovery.
/// </summary>
public sealed class TryxPanoramaHub : IDisposable
{
    private const string FpsDemandSource = "tryx-overlay";

    private readonly ITryxPanoramaPanelDiscovery _discovery;
    private readonly Func<TryxPanoramaPortInfo, ITryxPanoramaTransport> _transportFactory;
    private readonly ISensorProvider _sensors;
    private readonly Func<Nexus.Service.Cooling.IFanControlProvider?>? _fans;
    private readonly IFpsProvider _fps;
    private readonly IConfigStore _configStore;
    private readonly object _lock = new();
    private ITryxPanoramaTransport? _transport;
    private bool _disposed;
    // Set while EnsureLocalCopyAsync holds the adb pull, so the heartbeat does not
    // issue a concurrent adb command against the same device.
    private volatile bool _importInProgress;
    private readonly TryxOverlayConfig _overlay;
    private readonly TryxSlideshow _slideshow = new(TryxThumbnailCache.ReadDuration);
    // One pacer per split area (left, right): the same hold/interval/shuffle logic as full screen, each
    // cycling the shared 1:1 gallery from its own current clip.
    private readonly TryxSlideshow[] _splitShows = [new(TryxThumbnailCache.ReadDuration), new(TryxThumbnailCache.ReadDuration)];

    public TryxPanoramaHub(
        ITryxPanoramaPanelDiscovery discovery,
        Func<TryxPanoramaPortInfo, ITryxPanoramaTransport> transportFactory,
        ISensorProvider sensors,
        IFpsProvider fps,
        IConfigStore configStore,
        Func<Nexus.Service.Cooling.IFanControlProvider?>? fans = null)
    {
        _fans = fans;
        _discovery = discovery;
        _transportFactory = transportFactory;
        _sensors = sensors;
        _fps = fps;
        _configStore = configStore;

        var saved = configStore.Load().Tryx;
        _overlay = new TryxOverlayConfig { Docked = saved.OverlayDocked };
        State.Brightness = saved.Brightness;
        State.Rotation = TryxRkProtocol.NormalizeRotation(saved.ScreenRotation);
        LoadContent(saved, Array.Empty<string>());
        TryxUserClockFormat.Warm();
    }

    private void LoadContent(TryxSettings saved, IReadOnlyList<string> customMedia)
    {
        _overlay.Items = ToRuntimeItems(saved.OverlayItems);
        _overlay.Color = saved.OverlayColor;
        _overlay.Align = saved.OverlayAlign;
        _overlay.Filter = saved.OverlayFilter;
        _overlay.Opacity = saved.OverlayOpacity;
        _overlay.Font = saved.OverlayFont;
        _overlay.Size = saved.OverlaySize;
        State.CurrentMedia = saved.CurrentMedia;
        State.CurrentMediaIsCustom = saved.CurrentMediaIsCustom;
        _lastPresetMedia = saved.LastPresetMedia;
        _lastCustomMedia = saved.LastCustomMedia;
        if (saved.CurrentMedia.Length > 0)
        {
            if (saved.CurrentMediaIsCustom) _lastCustomMedia = saved.CurrentMedia;
            else _lastPresetMedia = saved.CurrentMedia;
        }
        _split = NormalizeSplit(saved.Split);
        ConfigureSplitShows(_split);
        _playMode = PlayModeFromName(saved.PlayMode);
        _slideshow.Configure(new TryxSlideshowConfig
        {
            Enabled = saved.SlideshowEnabled,
            IntervalSec = saved.SlideshowIntervalSec,
            Shuffle = saved.SlideshowShuffle,
            FinishVideos = saved.SlideshowFinishVideos,
        }, State.CurrentMedia, customMedia, NowMs());
    }

    /// <summary>
    /// Re-reads the persisted content after a profile switch or Panels apply and pushes it to a
    /// connected panel: the wallpaper (a custom clip only when the panel still holds it) and the overlay.
    /// Brightness and the docked flag stay as they are.
    /// </summary>
    public void ReloadFromSettings()
    {
        var saved = _configStore.Load().Tryx;
        lock (_txGate)
        {
            var wasSplit = _split.Enabled;
            LoadContent(saved, ListCustomMedia());
            if (!IsConnected || _importInProgress)
            {
                return;
            }
            // A custom clip the panel does not hold cannot be selected; the preset-only fallback is no media.
            if (State.CurrentMediaIsCustom && !AvailableCustomMediaFilenames.Contains(State.CurrentMedia))
            {
                State.CurrentMedia = "";
                State.CurrentMediaIsCustom = false;
            }
            if (!string.IsNullOrEmpty(State.CurrentMedia) || _split.Enabled || wasSplit)
            {
                SendReliable(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled)));
            }
            SendReliable(OverlayFrame());
            _fps.SetDemand(FpsDemandSource, OverlayUsesFps());
        }
    }

    // The split holds restart wherever the full-screen one does: screen back on, unlock ramp, reconnect.
    private void RearmSplitShows()
    {
        var split = _split;
        _splitShows[0].Rearm(split.LeftMedia, NowMs());
        _splitShows[1].Rearm(split.RightMedia, NowMs());
    }

    internal Func<long>? TestNowMs { get; set; }

    private long NowMs() => TestNowMs?.Invoke() ?? Environment.TickCount64;

    // Session lock. State.ScreenEnabled stays the user's choice; only what goes on the wire
    // is forced off while the lock holds the panel, so unlock puts back exactly that choice.
    private const string LockKey = "screen";
    private LcdLockSleepSet? _lockSleep;
    private volatile bool _lockDimmed;

    private bool LockSetting() => _configStore.Load().Tryx.SleepWhenLocked;

    private bool Wire(bool screenOn) => screenOn && !_lockDimmed;

    /// <summary>The persisted Sleep-when-locked choice.</summary>
    public bool SleepWhenLocked => LockSetting();

    /// <summary>Wires the session lock; the setting is read once per lock.</summary>
    public void BindLockSleep(LcdLockState state)
    {
        _lockSleep = new LcdLockSleepSet(state);
        state.Changed += OnLockChanged;
    }

    // Lock order: _txGate, then _lock, then _lockGate, then _fadeGate. The two gates are leaves: nothing
    // holding either sends, takes _txGate or takes _lock, so they cannot invert with the send path.
    private readonly object _lockGate = new();

    /// <summary>Test seam: runs between the lock's decision and the start of its fade.</summary>
    internal Action? TestHookAfterLockDecision { get; set; }

    /// <summary>True while the lock holds the screen off on the wire.</summary>
    internal bool LockDimmed => _lockDimmed;

    /// <summary>
    /// Brightness steps a lock fade takes. Every step is a full config frame through the same
    /// serialized write path as any other command, and the panel re-enumerates on its own every
    /// so often, so this stays well under the other devices' step count.
    /// </summary>
    internal const int FadeSteps = 8;

    // The fade, sampled by one runner loop: a new or reversed fade is just new state for the same
    // loop, so steps never queue up behind each other, and a step that blocks on a slow write is
    // simply skipped over because the level is read off the clock.
    private readonly object _fadeGate = new();
    private LcdFade? _fade;
    private int _fadeLastSent = -1;
    // The panel was last told the screen is off (the end of a fade down or an instant off).
    private bool _offOnWire;
    private LcdFadeRunner? _fadeRunner;

    /// <summary>Millisecond clock the fade reads; tests replace it.</summary>
    internal Func<long> FadeClock { get; set; } = () => Environment.TickCount64;

    internal LcdFadeRunner FadeRunner => _fadeRunner ??= new LcdFadeRunner(StepFade, onFault: FaultFade);

    /// <summary>True while a lock fade is in flight; the slideshow holds still meanwhile.</summary>
    internal bool FadeActive
    {
        get { lock (_fadeGate) { return _fade is not null; } }
    }

    /// <summary>Test seam: runs inside the fade gate in the done branch, before it decides what to resend.</summary>
    internal Action? TestHookInFadeDoneGate { get; set; }

    /// <summary>Test seam: the unlock handler is about to take the lock gate.</summary>
    internal Action? TestHookUnlockHandlerEntered { get; set; }

    /// <summary>Test seam: the unlock handler has left the lock gate.</summary>
    internal Action? TestHookUnlockHandlerCleared { get; set; }

    /// <summary>Test seam: runs in a fade step between reading the ramp and writing the frame.</summary>
    internal Action? TestHookBeforeStepSend { get; set; }

    /// <summary>Test seam: runs in ApplyInitialConfig between the lock decision and the flag it sets.</summary>
    internal Action? TestHookInInitialConfigDecision { get; set; }

    // Caller holds _lockGate. Only records the ramp and wakes the loop; nothing is sent here.
    private void BeginFadeLocked(int from, int to, TimeSpan duration)
    {
        lock (_fadeGate)
        {
            _fade = new LcdFade(from, to, duration, FadeClock(), FadeSteps);
            _fadeLastSent = -1;
        }
        FadeRunner.Kick();
    }

    private void CancelFade()
    {
        lock (_fadeGate) { _fade = null; }
    }

    private int CurrentWireLevel()
    {
        lock (_fadeGate)
        {
            if (_fade is { } running)
            {
                return running.LevelAt(FadeClock());
            }
        }
        return _offOnWire ? 0 : State.Brightness;
    }

    /// <summary>One sample of the fade: sends the stepped level when it changed, and the final state when it lands.</summary>
    internal bool StepFade()
    {
        LcdFade? fade;
        int lastSent;
        lock (_fadeGate)
        {
            fade = _fade;
            lastSent = _fadeLastSent;
        }
        if (fade is null)
        {
            return false;
        }
        var now = FadeClock();
        var level = fade.LevelAt(now);
        TestHookBeforeStepSend?.Invoke();
        if (!fade.IsDoneAt(now))
        {
            if (level != lastSent && IsConnected)
            {
                bool sent;
                // Under the send gate, with the ramp and the screen choice read again inside it: a
                // step that was decided before an explicit change must not land after that change.
                lock (_txGate)
                {
                    sent = IsCurrentFade(fade) && SendOnly(TryxRkProtocol.BuildConfig(State.ScreenEnabled, level));
                }
                if (sent)
                {
                    lock (_fadeGate)
                    {
                        if (ReferenceEquals(_fade, fade)) { _fadeLastSent = level; }
                    }
                    ResendSettledIfCancelled(fade);
                }
            }
            return true;
        }
        // The end of the ramp: off for a fade down, the user's brightness for a fade up. Reliable,
        // because this is the state the panel keeps. The frames carry the user's own enabled choice,
        // so a screen switched off during the ramp is never relit by it.
        bool endSent;
        bool screenOn;
        lock (_txGate)
        {
            screenOn = State.ScreenEnabled;
            endSent = IsConnected && IsCurrentFade(fade) && SendReliable(fade.Down
                ? TryxRkProtocol.BuildConfig(false, State.Brightness)
                : TryxRkProtocol.BuildConfig(screenOn, State.Brightness));
        }
        var sentFinal = endSent;
        bool resend;
        bool more;
        lock (_fadeGate)
        {
            TestHookInFadeDoneGate?.Invoke();
            if (!ReferenceEquals(_fade, fade))
            {
                // Replaced by a reversal: the new ramp owns the screen. Cancelled by a reconnect: the
                // settled state goes out again, after the gate is released, since that is a send.
                resend = _fade is null;
                more = _fade is not null;
            }
            else
            {
                _fade = null;
                if (sentFinal)
                {
                    _offOnWire = fade.Down || !screenOn;
                }
                resend = false;
                more = false;
            }
        }
        if (resend)
        {
            ResendSettled();
        }
        return more;
    }

    /// <summary>A step threw: the ramp is dropped and the settled state goes out, so the screen is not left on a half step.</summary>
    internal void FaultFade()
    {
        bool had;
        lock (_fadeGate)
        {
            had = _fade is not null;
            _fade = null;
        }
        if (!had)
        {
            return;
        }
        try { ResendSettled(); }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[tryx] settling after a failed fade step: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // A reconnect's initial config writes without the send gate, so a step already in flight can
    // land after it. When the ramp was cancelled under a step, the settled state goes out again.
    private void ResendSettledIfCancelled(LcdFade fade)
    {
        lock (_fadeGate)
        {
            // Replaced by a reversal is not cancelled: resending then would flash the old state.
            if (_fade is not null)
            {
                return;
            }
        }
        ResendSettled();
    }

    private bool IsCurrentFade(LcdFade fade)
    {
        lock (_fadeGate) { return ReferenceEquals(_fade, fade); }
    }

    /// <summary>Test seam: runs in a resend after the frame is built, inside the send gate.</summary>
    internal Action? TestHookInResend { get; set; }

    // Built and sent under the send gate, so an explicit screen change cannot slip between reading
    // the state and the write and then be overwritten by it.
    private void ResendSettled()
    {
        lock (_txGate)
        {
            if (!IsConnected)
            {
                return;
            }
            var screenOn = Wire(State.ScreenEnabled);
            var frame = TryxRkProtocol.BuildConfig(screenOn, State.Brightness);
            TestHookInResend?.Invoke();
            if (SendOnly(frame))
            {
                _offOnWire = !screenOn;
            }
        }
    }

    internal void OnLockChanged(bool locked)
    {
        if (_lockSleep is null)
        {
            return;
        }
        if (locked)
        {
            // Decided under the gate: a handler that ran after its unlock sees the unlock here.
            lock (_lockGate)
            {
                if (!_lockSleep.IsSleeping(LockKey, LockSetting) || _lockDimmed)
                {
                    return;
                }
                _lockDimmed = true;
            }
            TestHookAfterLockDecision?.Invoke();
            lock (_lockGate)
            {
                // The unlock may have run since; then there is nothing to fade out.
                if (!_lockDimmed || !IsConnected || !State.ScreenEnabled)
                {
                    return;
                }
                ServiceLog.Info("[lcd-lock] tryx screen fading out");
                BeginFadeLocked(CurrentWireLevel(), 0, SleepBlackoutCoordinator.LockFadeDuration);
            }
            return;
        }
        bool wasDimmed;
        TestHookUnlockHandlerEntered?.Invoke();
        try
        {
            lock (_lockGate)
            {
                _lockSleep.Drain();
                wasDimmed = _lockDimmed;
                _lockDimmed = false;
                if (!wasDimmed || !IsConnected || !State.ScreenEnabled)
                {
                    return;
                }
                ServiceLog.Info("[lcd-lock] tryx screen fading in");
                // Screen on at brightness 0, then up to the user's level: from 0 when the panel is off,
                // or from the step a fade down was caught on.
                BeginFadeLocked(CurrentWireLevel(), State.Brightness, SleepBlackoutCoordinator.UnlockFadeDuration);
                // The clip that comes back with the screen gets a full hold from the start of the ramp,
                // so the heartbeat inside it cannot select a clip at full brightness.
                _slideshow.Rearm(State.CurrentMedia, NowMs());
                RearmSplitShows();
            }
        }
        finally
        {
            TestHookUnlockHandlerCleared?.Invoke();
        }
    }

    public TryxPanoramaState State { get; } = new();

    /// <summary>True while an import holds the port; the heartbeat skips STATE-all then.</summary>
    public bool ImportInProgress => _importInProgress;

    public bool IsConnected => _transport is { IsOpen: true };

    private long _linkDroppedMs = long.MinValue;
    private const long LinkDropGraceMs = 30_000;

    /// <summary>The panel is connected, or its link has just dropped. The panel re-enumerates on its own and every write
    /// reopens the link, so a panel in that gap is still there for a caller that is about to write; unlike a discovery
    /// pass, asking costs no device I/O.</summary>
    public bool PanelPresent
    {
        get
        {
            // Lock-free: the connect path holds _lock across discovery and writes, and this is only a hint.
            if (Volatile.Read(ref _transport) is not null) return true;
            var dropped = Interlocked.Read(ref _linkDroppedMs);
            return dropped != long.MinValue && NowMs() - dropped < LinkDropGraceMs;
        }
    }

    public TryxOverlayConfig Overlay => _overlay;

    public TryxSlideshowConfig Slideshow => _slideshow.Config;

    /// <summary>The custom-upload library the media list shows and the slideshow cycles on
    /// RK firmware: the panel's reported /userdata/user/ files once it has answered this
    /// connection (so Kanali uploads and deletes show as-is), else the local thumbnail record;
    /// minus cloud downloads, which Nexus's own install also lands in /userdata/user/. The
    /// legacy adb firmware's /sdcard/pcMedia listing is not part of it.</summary>
    public List<string> ListCustomMedia()
        => (MediaListReceived ? AvailableCustomMediaFilenames : TryxThumbnailCache.ListCustomMedia())
            .Where(n => !IsCloudDownload(n) && !TryxRkProtocol.IsSplitMediaFile(n))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The square-ratio clips on the panel, which only the split areas play; kept out of
    /// <see cref="ListCustomMedia"/> so full screen and the slideshow never pick one.</summary>
    public List<string> ListSplitMedia()
    {
        var gone = DeletedAwaitingList();
        return (MediaListReceived ? AvailableCustomMediaFilenames : TryxThumbnailCache.ListCustomMedia())
            .Where(n => TryxRkProtocol.IsSplitMediaFile(n) && !gone.Contains(n))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    // Clips removed on the panel whose file list has not been re-read yet, with the list version they
    // were removed at: until a newer list arrives the stale one must not offer them to a slideshow tick.
    private readonly Dictionary<string, int> _deletedAtVersion = new(StringComparer.Ordinal);

    // Lifted when a newer list no longer contains the name (a late reply to a request sent before the
    // remove still does), or on disconnect.
    private HashSet<string> DeletedAwaitingList()
    {
        var transport = _transport;
        var version = transport?.MediaListVersion ?? 0;
        lock (_deletedAtVersion)
        {
            if (_deletedAtVersion.Count > 0 && transport is not null && version > 0)
            {
                var listed = new HashSet<string>(transport.AvailableCustomMediaFilenames, StringComparer.Ordinal);
                foreach (var kv in _deletedAtVersion.ToList())
                {
                    if (kv.Value != version && !listed.Contains(kv.Key)) _deletedAtVersion.Remove(kv.Key);
                }
            }
            return new HashSet<string>(_deletedAtVersion.Keys, StringComparer.Ordinal);
        }
    }

    /// <summary>The 1:1 clips one area's section holds (1 = left, 2 = right): those tagged to it plus the untagged ones.</summary>
    public List<string> ListSplitMediaFor(int area)
    {
        var want = area == 1 ? "left" : "right";
        var tags = _split.MediaAreas;
        return ListSplitMedia().Where(n => !tags.TryGetValue(n, out var t) || t == want).ToList();
    }

    private bool MediaListReceived => _transport is { MediaListVersion: > 0 };

    // Cloud themes are named download_<materialId> by both Kanali's and Nexus's install paths.
    public static bool IsCloudDownload(string name)
        => name.StartsWith("download_", StringComparison.Ordinal)
           && name.Length > 9 && char.IsAsciiDigit(name[9]);

    // A built-in preset on screen holds the slideshow: it only moves on once a clip is picked. The one exception is
    // the user turning the slideshow on while a preset shows, which starts the cycle on the next tick. Nothing else
    // is stored: after a restart the saved current media says whether a preset is showing, and the kick is not.
    private volatile bool _startFromPreset;

    private bool PresetHoldsSlideshow => !State.CurrentMediaIsCustom && State.CurrentMedia.Length > 0 && !_startFromPreset;

    public void SetSlideshow(TryxSlideshowConfig config)
    {
        var wasEnabled = _slideshow.Config.Enabled;
        _slideshow.Configure(config, State.CurrentMedia, ListCustomMedia(), NowMs());
        var applied = _slideshow.Config;
        _startFromPreset = applied.Enabled && !wasEnabled && !State.CurrentMediaIsCustom;
        if (applied.Enabled && State.CurrentMediaIsCustom) QueueDuration(State.CurrentMedia);
        _configStore.Update(s =>
        {
            s.Tryx.SlideshowEnabled = applied.Enabled;
            s.Tryx.SlideshowIntervalSec = applied.IntervalSec;
            s.Tryx.SlideshowShuffle = applied.Shuffle;
            s.Tryx.SlideshowFinishVideos = applied.FinishVideos;
        });
    }

    /// <summary>Wallpaper preset ids the connected panel reported as on-device
    /// (see <see cref="ITryxPanoramaTransport.AvailableMediaIds"/>); empty before
    /// the panel's media-list push arrives or when disconnected.</summary>
    public IReadOnlyList<string> AvailableMediaIds => _transport?.AvailableMediaIds ?? Array.Empty<string>();

    /// <summary>Filenames the panel reported it has stored (device truth), or empty if it
    /// has not pushed its list this session (it does so only on a cold boot / re-enumeration).</summary>
    public IReadOnlyList<string> AvailableMediaFilenames => _transport?.AvailableMediaFilenames ?? Array.Empty<string>();

    /// <summary>Custom user uploads the panel reported (/userdata/user/), excluding presets and
    /// cloud downloads; the library shown in the custom-media list. Empty when disconnected.</summary>
    public IReadOnlyList<string> AvailableCustomMediaFilenames => _transport?.AvailableCustomMediaFilenames ?? Array.Empty<string>();

    // Fixed per-model on-panel storage; the panel's media-list push carries only
    // per-file sizes, never a device total, so this is a hardcoded spec value.
    public const long MediaCapacityBytes = 2L * 1024 * 1024 * 1024;

    // Headroom a transfer must clear below MediaCapacityBytes: MediaUsedBytes reflects
    // this session's last-synced count, not a live on-device query, so this absorbs
    // filesystem overhead and any push still in flight.
    public const long MediaCapacityPaddingBytes = 64L * 1024 * 1024;

    private const string InsufficientSpaceMsg = "insufficient_space";

    private readonly object _mediaSizesLock = new();
    private readonly Dictionary<string, long> _mediaSizes = new(StringComparer.Ordinal);
    private int _syncedMediaListVersion = -1;
    // Set once the media-list request has been sent for the current connection (after the panel
    // serial is known); reset on each connect so a reconnect re-fetches.
    private volatile bool _fileListRequested;

    /// <summary>The panel's serial_number (needed as the sn on get_file_list / file_remove);
    /// empty until the device_info reply (from the connect-time CMD_Get_DeviceInfo) is parsed.</summary>
    public string PanelSerial => _transport?.PanelSerial ?? "";

    /// <summary>The panel's firmware_version from the same device_info reply; empty until it is parsed.</summary>
    public string PanelFirmwareVersion => _transport?.PanelFirmwareVersion ?? "";

    /// <summary>Bytes stored on the panel's /userdata: this session's own per-file map,
    /// re-synced from the transport's media-list push on each version bump and adjusted
    /// locally for uploads/deletes made since, until the next list reply replaces them.</summary>
    public long MediaUsedBytes
    {
        get
        {
            lock (_mediaSizesLock)
            {
                SyncMediaSizesLocked();
                long total = 0;
                foreach (var size in _mediaSizes.Values)
                {
                    total += size;
                }
                return total;
            }
        }
    }

    // Re-syncs from the transport only on a version bump (a fresh panel push), so local
    // deltas recorded between pushes are not overwritten by re-reading the same push twice.
    private void SyncMediaSizesLocked()
    {
        var transport = _transport;
        if (transport is null)
        {
            return;
        }
        var version = transport.MediaListVersion;
        if (version == _syncedMediaListVersion)
        {
            return;
        }
        _mediaSizes.Clear();
        foreach (var kv in transport.MediaFileSizes)
        {
            _mediaSizes[kv.Key] = kv.Value;
        }
        _syncedMediaListVersion = version;
    }

    private void RecordMediaUpload(string deviceFileName, long containerBytes)
    {
        lock (_mediaSizesLock)
        {
            SyncMediaSizesLocked();
            _mediaSizes[deviceFileName] = containerBytes;
        }
    }

    /// <summary>Removes <paramref name="deviceFileName"/> from the used-bytes accounting
    /// after a delete; the caller has already removed the on-device file (or, for the RK
    /// usbprint transport, its local record - the panel exposes no confirmed remove wire
    /// frame, so this local delta is corrected by the next real device push if wrong).</summary>
    public void RecordMediaDeleted(string deviceFileName)
    {
        lock (_mediaSizesLock)
        {
            SyncMediaSizesLocked();
            _mediaSizes.Remove(deviceFileName);
        }
    }

    private bool HasSpaceFor(long transferBytes)
        => MediaUsedBytes + transferBytes + MediaCapacityPaddingBytes <= MediaCapacityBytes;

    /// <summary>Deletes a stored media file on the panel via the file_remove command (the RK
    /// firmware exposes no adb), then drops it from the used-bytes accounting so the freed
    /// space is immediately available to the next upload's space check.</summary>
    public bool RemoveDeviceMedia(string deviceFileName)
    {
        if (string.IsNullOrEmpty(deviceFileName)) return false;
        var sn = PanelSerial;
        // file_remove is a locked command the panel silently ignores without the serial, and
        // SendReliable only confirms the bytes left the host - so a serial-less send would report
        // success while the file survives (and the caller would then drop the local thumbnail).
        // Fail instead until the connect-time device_info reply has given us the serial.
        if (string.IsNullOrEmpty(sn)) return false;
        var ok = SendReliable(TryxRkProtocol.BuildFileRemove(deviceFileName, sn));
        if (ok)
        {
            lock (_deletedAtVersion) _deletedAtVersion[deviceFileName] = _transport?.MediaListVersion ?? 0;
            RecordMediaDeleted(deviceFileName);
            ForgetSplitMedia(deviceFileName);
            if (TryxKanaliData.DataDir() is { } kanaliDir) TryxKanaliStore.Unregister(kanaliDir, deviceFileName);
            // Re-fetch so the panel's list (and the per-file sizes) drop the removed file
            // authoritatively, not just via the local delta.
            SendReliable(TryxRkProtocol.BuildGetFileList(sn));
        }
        return ok;
    }

    // A file_list reply measured ~25 ms on the bench unit; this bounds the wait when the panel
    // is busy or silent.
    private const int MediaListRefreshTimeoutMs = 1000;

    /// <summary>Re-reads the panel's file list and waits for the reply, so media added or removed
    /// by another app (Kanali) shows on the next read. Skipped while a transfer holds the send
    /// gate or before the panel serial is known.</summary>
    public void RefreshMediaList() => RefreshMediaList(waitForGate: false);

    private void RefreshMediaList(bool waitForGate)
    {
        var transport = _transport;
        var sn = PanelSerial;
        if (transport is not { IsOpen: true } || string.IsNullOrEmpty(sn) || _importInProgress) return;
        if (waitForGate) Monitor.Enter(_txGate);
        else if (!Monitor.TryEnter(_txGate)) return;
        var before = transport.MediaListVersion;
        bool sent;
        try { sent = SendOnly(TryxRkProtocol.BuildGetFileList(sn)); }
        finally { Monitor.Exit(_txGate); }
        // A panel that has not answered a list on this transport is not waited on, so firmware
        // without get_file_list never stalls the caller.
        if (sent && before > 0) SpinWait.SpinUntil(() => transport.MediaListVersion != before, MediaListRefreshTimeoutMs);
    }

    // A 2240x1080 IDR measured 30-105 KB on the bench unit; past this head size a file is
    // treated as having no decodable first frame.
    private const int MaxThumbnailHeadBytes = 2 * 1024 * 1024;
    // A 64 KiB pull chunk measured ~40 ms on the bench unit.
    private const int FilePullTimeoutMs = 1000;

    // Link failures a file may hit before it is left without a thumbnail or duration until restart.
    private const int MaxThumbnailTransientFailures = 3;

    private readonly object _thumbLock = new();
    private readonly Queue<(string Name, string Key)> _thumbQueue = new();
    // name|size of files already tried, so one that yields no frame is not re-pulled on every
    // media poll; a transient pull failure removes its key so a later poll retries.
    private readonly HashSet<string> _thumbAttempted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _thumbTransientFailures = new(StringComparer.Ordinal);
    private bool _thumbWorkerRunning;
    private readonly HashSet<string> _durAttempted = new(StringComparer.Ordinal);

    /// <summary>Queues a thumbnail for a panel-stored file that has none, decoded from its first
    /// frame pulled off the panel. Runs in the background; the next media read returns it.</summary>
    public void QueueThumbnail(string deviceFileName)
    {
        if (!TryxThumbnailCache.IsSafeDeviceName(deviceFileName) || FfmpegResolver.Path is null) return;
        lock (_thumbLock)
        {
            var key = ThumbKey(deviceFileName);
            if (!_thumbAttempted.Add(key)) return;
            _thumbQueue.Enqueue((deviceFileName, key));
            if (_thumbWorkerRunning) return;
            _thumbWorkerRunning = true;
        }
        _ = Task.Run(DrainThumbnailQueue);
    }

    /// <summary>Fills the missing duration of a panel-stored clip (one Kanali uploaded has no
    /// sidecar) from its container header pulled off the panel, then lets the slideshow
    /// stretch the current hold. Runs in the background on the thumbnail worker, once per
    /// file and size; a link failure is retried a few times.</summary>
    internal Action<string>? TestOnQueueDuration { get; set; }

    public void QueueDuration(string deviceFileName)
    {
        if (TestOnQueueDuration is { } spy)
        {
            spy(deviceFileName);
            return;
        }
        if (!TryEnqueueDuration(deviceFileName, out _)) return;
        lock (_thumbLock)
        {
            if (_thumbWorkerRunning) return;
            _thumbWorkerRunning = true;
        }
        _ = Task.Run(DrainThumbnailQueue);
    }

    internal bool TryEnqueueDuration(string deviceFileName, out string key)
    {
        key = "";
        if (!TryxThumbnailCache.IsSafeDeviceName(deviceFileName)
            || _transport is not { SupportsFilePull: true }
            || TryxThumbnailCache.ReadDuration(deviceFileName) > 0)
        {
            return false;
        }
        lock (_thumbLock)
        {
            key = "dur|" + ThumbKey(deviceFileName);
            if (!_durAttempted.Add(key)) return false;
            _thumbQueue.Enqueue((deviceFileName, key));
            return true;
        }
    }

    // Seams for the Kanali-original fallback: the original upload for a panel name, and the
    // probed duration of a file (0 when unknown).
    internal Func<string, string?> KanaliOriginalPath { get; set; } = TryxKanaliData.VideoPath;
    internal Func<string, double> ProbeOriginalDuration { get; set; } = path
        => FfmpegResolver.Path is { } ffmpeg ? TryxThumbnailCache.ProbeDuration(ffmpeg, path) : 0;

    internal void FillDuration(string deviceFileName, string key)
    {
        if (_disposed || TryxThumbnailCache.ReadDuration(deviceFileName) > 0) return;
        var headHex = "";
        var found = PullHeader(
            deviceFileName,
            (buf, len) =>
            {
                var d = TryxMediaHead.ParseDuration(buf.AsSpan(0, len));
                if (d is not null) headHex = Convert.ToHexString(buf.AsSpan(0, Math.Min(16, len)));
                return d is { } v ? (object)v : null;
            },
            out var boxed,
            out var transient);
        if (!found)
        {
            ServiceLog.Info($"[tryx] duration {deviceFileName}: {(transient ? "transient pull failure" : "head unreadable")}");
            if (!transient) return;
            lock (_thumbLock)
            {
                _thumbTransientFailures.TryGetValue(key, out var failures);
                _thumbTransientFailures[key] = ++failures;
                if (failures < MaxThumbnailTransientFailures) _durAttempted.Remove(key);
            }
            return;
        }
        var seconds = (double)boxed!;
        if (seconds > 0)
        {
            RecordDuration(deviceFileName, seconds);
            return;
        }
        ServiceLog.Info($"[tryx] duration {deviceFileName}: none in the panel head, head bytes {headHex}");
        var original = KanaliOriginalPath(deviceFileName);
        if (original is null)
        {
            ServiceLog.Info($"[tryx] duration {deviceFileName}: no Kanali original to probe");
            return;
        }
        double probed;
        try { probed = ProbeOriginalDuration(original); }
        catch (Exception ex)
        {
            ServiceLog.Info($"[tryx] duration {deviceFileName}: probing the Kanali original failed: {ex.GetType().Name}");
            return;
        }
        RecordDuration(deviceFileName, probed);
    }

    private void RecordDuration(string deviceFileName, double durationSec)
    {
        if (durationSec <= 0 || TryxThumbnailCache.ReadDuration(deviceFileName) > 0) return;
        TryxThumbnailCache.WriteDuration(deviceFileName, durationSec);
        ServiceLog.Info($"[tryx] duration {deviceFileName}: recorded {durationSec:0.###}s");
        _slideshow.DurationLearned(deviceFileName, NowMs());
        foreach (var show in _splitShows) show.DurationLearned(deviceFileName, NowMs());
    }

    private string ThumbKey(string deviceFileName)
        => _transport?.MediaFileSizes.TryGetValue(deviceFileName, out var size) == true
            ? $"{deviceFileName}|{size}"
            : deviceFileName;

    private void DrainThumbnailQueue()
    {
        while (true)
        {
            (string Name, string Key) item;
            lock (_thumbLock)
            {
                if (!_thumbQueue.TryDequeue(out item))
                {
                    _thumbWorkerRunning = false;
                    return;
                }
            }
            try
            {
                if (item.Key.StartsWith("dur|", StringComparison.Ordinal)) FillDuration(item.Name, item.Key);
                else GeneratePanelThumbnail(item.Name, item.Key);
            }
            catch (Exception ex) { ServiceLog.Warn($"[tryx] thumbnail or duration for {item.Name} failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void GeneratePanelThumbnail(string deviceFileName, string key)
    {
        var ffmpeg = FfmpegResolver.Path;
        if (ffmpeg is null || _disposed) return;
        var head = PullMediaHead(deviceFileName, out var transient);
        if (head is null)
        {
            if (transient)
            {
                lock (_thumbLock)
                {
                    _thumbTransientFailures.TryGetValue(key, out var failures);
                    _thumbTransientFailures[key] = ++failures;
                    if (failures < MaxThumbnailTransientFailures) _thumbAttempted.Remove(key);
                }
                return;
            }
            ServiceLog.Info($"[tryx] no thumbnail for {deviceFileName}: first frame not readable from the panel");
            return;
        }
        var mkv = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nexus-tryx-thumb-{Guid.NewGuid():N}.mkv");
        try
        {
            File.WriteAllBytes(mkv, TryxMediaHead.BuildMatroska(head.Keyframe, head.Width, head.Height));
            TryxThumbnailCache.Write(ffmpeg, mkv, deviceFileName);
            RecordDuration(deviceFileName, head.DurationSec);
        }
        finally
        {
            try { File.Delete(mkv); } catch { /* best effort */ }
        }
    }

    /// <summary>Pulls <paramref name="deviceFileName"/> off the panel chunk by chunk until its first
    /// keyframe is complete; null if the panel refuses the pull or no keyframe fits the head cap.
    /// <paramref name="transient"/> is true when the link, not the file, failed. Takes the send
    /// gate per chunk so the heartbeat keeps running between chunks.</summary>
    internal TryxMediaHead.Head? PullMediaHead(string deviceFileName, out bool transient)
    {
        PullHeader(deviceFileName, (buf, len) => TryxMediaHead.Parse(buf.AsSpan(0, len)), out var head, out transient);
        return head;
    }

    /// <summary>Pulls the head of a file until <paramref name="parse"/> returns a result for the
    /// bytes so far, so a caller needing only the container header stops after the first chunk.</summary>
    private bool PullHeader<T>(string deviceFileName, Func<byte[], int, T?> parse, out T? result, out bool transient)
        where T : class
    {
        result = null;
        transient = true;
        var head = new MemoryStream();
        while (head.Length < MaxThumbnailHeadBytes)
        {
            var chunk = PullChunk(deviceFileName, head.Length);
            // One retry: a late error reply to an unrelated frame also ends a pending pull.
            if (chunk is not { Ok: true }) chunk = PullChunk(deviceFileName, head.Length);
            if (chunk is null) return false;
            transient = false;
            var c = chunk.Value;
            if (!c.Ok || c.Data.Length == 0 || c.Offset != head.Length) return false;
            TryxRkProtocol.UnmaskPulledData(c.Data, c.Offset);
            head.Write(c.Data);
            result = parse(head.GetBuffer(), (int)head.Length);
            if (result is not null) return true;
            if (head.Length >= c.FileSize) return false;
            transient = true;
        }
        transient = false;
        return false;
    }

    private TryxMediaList.FilePullChunk? PullChunk(string deviceFileName, long offset)
    {
        lock (_txGate)
        {
            var transport = _transport;
            if (_disposed || transport is not { IsOpen: true }) return null;
            try { return transport.PullFileChunk(deviceFileName, offset, FilePullTimeoutMs); }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[tryx] pull {deviceFileName} failed: {ex.GetType().Name}: {ex.Message}");
                Disconnect();
                return null;
            }
        }
    }

    public bool EnsureConnected()
    {
        if (_disposed) return false;
        if (IsConnected) return true;
        lock (_lock)
        {
            if (IsConnected) return true;
            foreach (var port in _discovery.Discover())
            {
                try
                {
                    var t = _transportFactory(port);
                    _transport = t;
                    // File-list versions count from zero on every transport, so what was tracked against the old
                    // one means nothing now; until this connection's first report the saved record covers installs.
                    _installedThisRun.Clear();
                    _prunedCloudListVersion = 0;
                    State.Serial = port.Serial;
                    State.AdbSerial = port.AdbSerial;
                    State.PortName = port.PortName;
                    State.ProductId = port.ProductId;
                    State.ModelName = TryxPanoramaProtocol.GetModelName(port.ProductId);
                    State.LastConnectedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    ServiceLog.Info($"[tryx] connected to {port.PortName} (serial={port.Serial}, adb={port.AdbSerial})");
                    if (ApplyInitialConfig(t)) return true;
                    // The panel opened but its first writes stalled - present on the bus
                    // but not draining (mid re-enumeration). Drop this handle, and with it
                    // the timed-out write's abandoned overlapped I/O, so the next tick's
                    // discovery retries a clean transport instead of a second write
                    // colliding with the in-flight one on the same handle.
                    try { t.Dispose(); } catch { /* best effort */ }
                    _transport = null;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[tryx] open {port.PortName} failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return false;
        }
    }

    // Sends the persisted brightness on fresh connect so the panel picks it up
    // without requiring a dashboard interaction. Called only from inside the
    // EnsureConnected lock after _transport is set; uses the transport reference
    // directly to avoid re-entering EnsureConnected.
    // Returns false if any initial write stalled or failed: the panel opened but is not
    // write-ready (mid re-enumeration). The caller drops the transport then, so a timed-out
    // write's abandoned overlapped I/O is aborted by the handle close instead of left in
    // flight for the next write to collide with on the same handle.
    private bool ApplyInitialConfig(ITryxPanoramaTransport transport)
    {
        try
        {
            // A panel that attaches or re-enumerates while locked joins the sleep before its
            // first write, so the remembered enabled state never reaches the wire.
            lock (_lockGate)
            {
                var sleeping = _lockSleep?.IsSleeping(LockKey, LockSetting) == true;
                TestHookInInitialConfigDecision?.Invoke();
                if (sleeping)
                {
                    _lockDimmed = true;
                }
                // A reconnect starts from the settled state, not from half a ramp.
                CancelFade();
                _offOnWire = !Wire(State.ScreenEnabled);
            }
            transport.Write(TryxRkProtocol.BuildConfig(Wire(State.ScreenEnabled), State.Brightness));
            // Bootstrap the device serial: get_file_list needs the panel's serial_number (locked),
            // which we only learn from device_info. Request it here; once the drain parses the
            // reply, the heartbeat sends get_file_list so the media list + used-bytes populate
            // (a warm reconnect doesn't re-trigger the unprompted cold-boot list push).
            _fileListRequested = false;
            ResetCoolerSession();
            transport.Write(TryxRkProtocol.BuildGetDeviceInfo());
            // Re-assert the last preset wallpaper so a reconnect (service restart, or the
            // panel's own re-enumeration) restores the picture instead of leaving the panel
            // black. A custom clip lives only on the panel / behind a re-transfer, so it is
            // not re-pushed here - only built-in presets, which are one cheap selection.
            // Split clips are always on the panel, so an active split re-selects them whatever the full-screen clip is.
            if (SplitActive || (!string.IsNullOrEmpty(State.CurrentMedia) && !State.CurrentMediaIsCustom))
            {
                transport.Write(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled)));
            }
            if (OverlayActive || SplitActive)
            {
                transport.Write(OverlayFrame());
            }
            _slideshow.Rearm(State.CurrentMedia, NowMs());
            RearmSplitShows();
            if (State.CurrentMediaIsCustom) QueueDuration(State.CurrentMedia);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tryx] initial config apply failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public void Disconnect()
    {
        lock (_deletedAtVersion) _deletedAtVersion.Clear();
        lock (_lock)
        {
            if (_transport is not null) Interlocked.Exchange(ref _linkDroppedMs, NowMs());
            try { _transport?.Dispose(); } catch { /* best effort */ }
            _transport = null;
        }
        _fps.SetDemand(FpsDemandSource, false);
    }

    public bool SendConn()
        => SendOnly(TryxRkProtocol.BuildHeartbeat());

    /// <summary>One heartbeat tick. Skips entirely if a file transfer holds the send gate,
    /// so no control frame lands between the transfer's BEGIN/DATA/COMMIT frames.</summary>
    public void SendHeartbeatTick()
    {
        _fps.SetDemand(FpsDemandSource, OverlayUsesFps());
        if (!Monitor.TryEnter(_txGate)) return;
        try
        {
            SendConn();
            if (!_importInProgress)
            {
                SendStateAll();
                PruneInstalledCloudIds();
                AdvanceSlideshowIfDue();
                AdvanceSplitSlideshowIfDue();
            }
            // Once the connect-time device_info reply has given us the panel serial, request the
            // media list once for this connection (the panel only pushes it unprompted on a cold
            // boot). SendOnly re-enters _txGate (reentrant).
            if (!_fileListRequested && !_importInProgress)
            {
                var sn = PanelSerial;
                if (!string.IsNullOrEmpty(sn))
                {
                    _fileListRequested = true;
                    SendOnly(TryxRkProtocol.BuildGetFileList(sn));
                }
            }
            if (!_importInProgress) TickCooler();
            State.LastFrameMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        finally
        {
            Monitor.Exit(_txGate);
        }
    }

    private bool OverlayUsesFps()
        => SplitActive
            ? _split.Left.Overlay.Items.Concat(_split.Right.Overlay.Items).Any(i => i.Device == "fps")
            : _overlay.Items.Any(i => i.Device == "fps");

    // Runs on the heartbeat under _txGate. SelectCustomMedia re-arms the hold on success;
    // on failure the pacer has already pushed the deadline out one interval. A select turns
    // the screen on, so a screen the user switched off is left alone.
    private void AdvanceSlideshowIfDue()
    {
        if (!State.ScreenEnabled || _lockDimmed || FadeActive || _split.Enabled || _playMode != TryxRkProtocol.PlayModeSingle) return;
        if (PresetHoldsSlideshow) return;
        var next = _slideshow.Tick(ListCustomMedia, NowMs());
        if (next is null) return;
        if (!SelectCustomMedia(next))
        {
            ServiceLog.Warn($"[tryx] slideshow: select {next} failed");
            return;
        }
        _startFromPreset = false;
    }

    // Runs on the heartbeat under _txGate. Both areas are ticked first and their picks go out as one
    // f200 through CommitSplit, which also re-arms each area's hold. A tick that finds the panel off,
    // locked or fading leaves the holds alone, like the full-screen slideshow.
    private void AdvanceSplitSlideshowIfDue()
    {
        if (!SplitActive || !State.ScreenEnabled || _lockDimmed || FadeActive) return;
        var cur = _split;
        if (!cur.Left.SlideshowEnabled && !cur.Right.SlideshowEnabled) return;
        var now = NowMs();
        var dueLeft = _splitShows[0].IsDue(now);
        var dueRight = _splitShows[1].IsDue(now);
        if (!dueLeft && !dueRight) return;
        // Every select redraws both areas on the panel, so when one area is due the other one, if its
        // slideshow is on and has shown its clip for half its interval, moves in the same f200.
        var both = cur.Left.SlideshowEnabled && cur.Right.SlideshowEnabled;
        var pullLeft = both && !dueLeft && _splitShows[0].HeldHalfInterval(now);
        var pullRight = both && !dueRight && _splitShows[1].HeldHalfInterval(now);
        var left = dueLeft || (dueRight && pullLeft) ? PickSplitClip(1, cur.LeftMedia, cur.RightMedia, now, force: true) : null;
        // The right pick sees the left's new clip, so a tick never puts one clip on both areas.
        var right = dueRight || (dueLeft && pullRight) ? PickSplitClip(2, cur.RightMedia, left ?? cur.LeftMedia, now, force: true) : null;
        if (left is null && right is null) return;
        // Committed only once the panel took the f200, so a failed send leaves the state matching the screen;
        // the pacer has already pushed its deadline out, so the next try is a full interval later (under
        // shuffle it is the next pick of the lap).
        if (!CommitSplit(n =>
            {
                if (left is not null) n.LeftMedia = left;
                if (right is not null) n.RightMedia = right;
            }, keepOldStateOnFailure: true))
        {
            ServiceLog.Warn("[tryx] split slideshow: select failed");
            return;
        }
        if (left is not null) QueueDuration(left);
        if (right is not null) QueueDuration(right);
    }

    // The next clip for one area, or null while it holds. The pacer walks the area's whole section (a stable
    // set, so a shuffle lap stays whole) and steps over the clip the other area shows when that leaves a
    // choice; a clip outside the section moves to the section's first clip even when that is the only one.
    private string? PickSplitClip(int area, string current, string otherCurrent, long now, bool force = false)
    {
        IReadOnlyList<string>? library = null;
        var pick = _splitShows[area - 1].Tick(() => library = ListSplitMediaFor(area), now, otherCurrent, force);
        if (library is { Count: > 0 } && !library.Contains(current))
        {
            // The section's first clip that the other area is not showing; none left means stay put.
            var first = library.FirstOrDefault(n => n != otherCurrent);
            return first;
        }
        return pick;
    }

    public bool SendStateAll()
    {
        if (!OverlayActive)
        {
            return true;
        }
        return SendOnly(OverlayFrame());
    }

    public bool SetEnabled(bool enable)
    {
        // Screen on/off rides the same f200.f5 config as brightness (f5.f1 = enable);
        // carry the current brightness so turning the screen back on restores it.
        // An explicit choice ends any lock ramp: its next step must not undo it.
        // The send and the state update stay under the send gate, so a ramp step or a resend cannot
        // land between them and undo the choice.
        lock (_txGate)
        {
            CancelFade();
            var wasOn = State.ScreenEnabled;
            var ok = SendReliable(TryxRkProtocol.BuildConfig(Wire(enable), State.Brightness));
            if (ok)
            {
                _offOnWire = !Wire(enable);
                State.ScreenEnabled = enable;
                // The clip that comes back with the screen gets a full hold.
                if (enable)
                {
                    // The panel drops its wallpaper while it is off, so the screen-on config alone brings it back
                    // black. Select what was showing again, as a reconnect does, and push the overlay with it. A
                    // screen that was already on has nothing to bring back.
                    var reselect = !wasOn
                        && (SplitActive || State.CurrentMedia.Length > 0)
                        && !(State.CurrentMediaIsCustom && MediaListReceived && !AvailableCustomMediaFilenames.Contains(State.CurrentMedia));
                    // The screen is on once the config went out; a refused select is logged, not reported as a failed toggle.
                    if (reselect && !SendReliable(PresetFrame(State.CurrentMedia, Wire(true))))
                    {
                        ServiceLog.Warn($"[tryx] screen on: selecting {State.CurrentMedia} failed");
                    }
                    if (!wasOn && (OverlayActive || SplitActive))
                    {
                        SendOnly(OverlayFrame());
                    }
                    _slideshow.Rearm(State.CurrentMedia, NowMs());
                    RearmSplitShows();
                }
            }
            return ok;
        }
    }

    /// <summary>Sets the screen rotation (any multiple of 90), persists it and pushes the overlay in the
    /// rotated frame. Succeeds once the value is stored: a failed push is not an error here because the
    /// heartbeat re-sends the overlay. New uploads pick it up on their next transcode; clips already on
    /// the panel and on-panel themes keep their orientation.</summary>
    public bool SetRotation(int degrees)
    {
        var rotation = TryxRkProtocol.NormalizeRotation(degrees);
        State.Rotation = rotation;
        _configStore.Update(s => s.Tryx.ScreenRotation = rotation);
        if (SplitActive)
        {
            SendReliable(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled)));
        }
        if (OverlayActive)
        {
            SendReliable(OverlayFrame(rotation));
        }
        return true;
    }

    public bool SetBrightness(int brightness)
    {
        var clamped = Math.Clamp(brightness, 0, 100);
        var ok = SendReliable(TryxRkProtocol.BuildConfig(Wire(State.ScreenEnabled), clamped));
        if (ok)
        {
            State.Brightness = clamped;
            _configStore.Update(s => s.Tryx.Brightness = clamped);
        }
        return ok;
    }

    /// <summary><paramref name="wallpaperMedia"/> is the panel's built-in wallpaper
    /// filename (TryxRkProtocol.PresetMediaFile). Screen state and brightness ride
    /// along so the panel keeps them.</summary>
    public bool SetPreset(string wallpaperMedia)
    {
        // Send, state and re-arm stay under the gate so a heartbeat slideshow advance
        // cannot land between them and leave State pointing at a clip the panel left.
        lock (_txGate)
        {
            var ok = SendReliable(PresetFrame(wallpaperMedia, Wire(State.ScreenEnabled)));
            if (ok)
            {
                State.CurrentMedia = wallpaperMedia;
                State.CurrentMediaIsCustom = false;
                RememberCurrent();
                _startFromPreset = false;
                _configStore.Update(s =>
                {
                    s.Tryx.CurrentMedia = wallpaperMedia;
                    s.Tryx.CurrentMediaIsCustom = false;
                });
                _slideshow.Rearm(wallpaperMedia, NowMs());
            }
            return ok;
        }
    }

    // Screen Splitting. The settings object is replaced whole on every change and never mutated in
    // place, so the heartbeat reads a consistent snapshot without taking the send gate.
    private volatile TryxSplitSettings _split = new();

    /// <summary>The current Screen Splitting state; treat as read-only.</summary>
    public TryxSplitSettings Split => _split;

    // Full-screen play mode the panel runs itself (wallpaper f2); split plays single only.
    private volatile int _playMode;

    private static int PlayModeFromName(string? name) => name switch
    {
        "loop" => TryxRkProtocol.PlayModeLoop,
        "shuffle" => TryxRkProtocol.PlayModeShuffle,
        _ => TryxRkProtocol.PlayModeSingle,
    };

    /// <summary>"single", "loop" or "shuffle".</summary>
    public string PlayMode => _playMode switch
    {
        TryxRkProtocol.PlayModeLoop => "loop",
        TryxRkProtocol.PlayModeShuffle => "shuffle",
        _ => "single",
    };

    /// <summary>Sets the full-screen play mode and pushes f200 + f201 together; false for an unknown name.</summary>
    public bool SetPlayMode(string mode)
    {
        if (mode is not ("single" or "loop" or "shuffle")) return false;
        lock (_txGate)
        {
            var previous = _playMode;
            _playMode = PlayModeFromName(mode);
            // The mode rides the f200: a failed send puts the previous one back and stores nothing. Once the f200
            // went out the panel runs the mode, so a failed overlay resend keeps it; the heartbeat resends the overlay.
            if (!SendReliable(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled))))
            {
                _playMode = previous;
                return false;
            }
            if (!SendReliable(OverlayFrame())) ServiceLog.Warn("[tryx] play mode: overlay resend failed after the select");
            _configStore.Update(s => s.Tryx.PlayMode = mode);
            // The host slideshow sat paused while the panel ran its own mode; back on single it gets a fresh hold.
            if (_playMode == TryxRkProtocol.PlayModeSingle) _slideshow.Rearm(State.CurrentMedia, NowMs());
            return true;
        }
    }

    // The panel only shows split once both areas hold a clip; until then it stays on full screen.
    private bool SplitActive => SplitReady(_split);

    internal static bool SplitReady(TryxSplitSettings s)
        => s.Enabled && s.LeftMedia.Length > 0 && s.RightMedia.Length > 0;

    private bool OverlayActive
        => SplitActive
            ? SplitAreaHasOverlay(_split.Left) || SplitAreaHasOverlay(_split.Right)
            : _overlay.Items.Count > 0;

    private static bool SplitAreaHasOverlay(TryxSplitAreaSettings a) => a.Overlay.Items.Count > 0 || a.CpuBadge || a.GpuBadge;

    // The f200 select for the current mode. The split files always ride along (Kanali keeps sending the
    // last f4/f5 after returning to full screen); the f1 flag is what picks split, and it is never sent
    // without both clips. Split needs an f3, so with no full-screen clip the first built-in stands in.
    // Inferred, no capture: a 180 degree mount swaps the two areas on the wire.
    private byte[] PresetFrame(string fullMedia, bool screenOn, TryxSplitSettings? from = null)
    {
        var split = from ?? _split;
        var full = string.IsNullOrEmpty(fullMedia) ? TryxRkProtocol.PresetMediaFile(1) : fullMedia;
        var (left, right) = State.Rotation == 180 ? (split.RightMedia, split.LeftMedia) : (split.LeftMedia, split.RightMedia);
        return TryxRkProtocol.BuildPreset(
            full, SplitReady(split), left, right, screenOn, State.Brightness, SplitReady(split) ? TryxRkProtocol.PlayModeSingle : _playMode);
    }

    private byte[] OverlayFrame(int? rotation = null)
        => SplitActive
            ? BuildSplitOverlayFrame(_split, rotation ?? State.Rotation)
            : TryxRkProtocol.BuildOverlay(
                BuildOverlayLines(), BuildOverlayPositions(), ParseHexColorRgb(_overlay.Color),
                _overlay.Font, _overlay.Size, _overlay.Align, rotation ?? State.Rotation);

    private byte[] BuildSplitOverlayFrame(TryxSplitSettings split, int rotation)
    {
        // One read of the sensor snapshots serves both areas' items.
        var leftItems = ToRuntimeItems(split.Left.Overlay.Items);
        var rightItems = ToRuntimeItems(split.Right.Overlay.Items);
        var sources = GatherOverlaySources([.. leftItems, .. rightItems]);
        var cpu = split.Left.CpuBadge || split.Right.CpuBadge ? _sensors.GetCpuModel() : "";
        var gpu = split.Left.GpuBadge || split.Right.GpuBadge ? PrimaryGpuName() : "";
        return TryxRkProtocol.BuildSplitOverlay(
            BuildSplitArea(split.Left, leftItems, sources, cpu, gpu),
            BuildSplitArea(split.Right, rightItems, sources, cpu, gpu),
            rotation);
    }

    private TryxSplitAreaOverlay BuildSplitArea(
        TryxSplitAreaSettings area, List<TryxOverlaySensorItem> items, SensorSnapshotSources sources, string cpuName, string gpuName)
    {
        var positions = new List<(double, double)>(items.Count);
        foreach (var item in items) positions.Add((item.X, item.Y));
        var o = area.Overlay;
        return new TryxSplitAreaOverlay(
            BuildOverlayLines(items, sources), positions, ParseHexColorRgb(o.Color), o.Font, o.Size, o.Align,
            area.CpuBadge ? cpuName : null, area.GpuBadge ? gpuName : null,
            area.BadgeSize == "large");
    }

    /// <summary>Cleans a stored or requested split state: only split clip names and tags, and per area the
    /// full-screen overlay rules (item cap, clamped positions, known align and font, size range) with the
    /// badge and slideshow options. An old-shape area is folded into an overlay.</summary>
    internal static TryxSplitSettings NormalizeSplit(TryxSplitSettings? s)
    {
        s ??= new TryxSplitSettings();
        return new TryxSplitSettings
        {
            Enabled = s.Enabled,
            LeftMedia = TryxRkProtocol.IsSplitMediaFile(s.LeftMedia) ? s.LeftMedia : "",
            RightMedia = TryxRkProtocol.IsSplitMediaFile(s.RightMedia) ? s.RightMedia : "",
            Left = NormalizeSplitArea(s.Left),
            Right = NormalizeSplitArea(s.Right),
            MediaAreas = (s.MediaAreas ?? new Dictionary<string, string>())
                .Where(kv => TryxRkProtocol.IsSplitMediaFile(kv.Key) && kv.Value is "left" or "right")
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
        };
    }

    internal static TryxSplitAreaSettings NormalizeSplitArea(TryxSplitAreaSettings? a)
    {
        a ??= new TryxSplitAreaSettings();
        var overlay = a.Overlay ?? new TryxSplitOverlaySettings();
        // An old alpha file holds the fixed sensor menu directly on the area; fold it in once.
        if (a.Sensors is not null || a.Color is not null || a.Align is not null || a.Font is not null)
        {
            overlay = overlay.IsUntouched ? FromLegacySplitArea(a) : overlay;
        }
        var items = new List<TryxOverlaySensorItemSettings>();
        foreach (var item in overlay.Items ?? new List<TryxOverlaySensorItemSettings>())
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SensorId)) continue;
            items.Add(new TryxOverlaySensorItemSettings
            {
                SensorId = item.SensorId,
                Device = item.Device ?? "",
                Label = item.Label ?? "",
                X = Math.Clamp(item.X, 0.0, 1.0),
                Y = Math.Clamp(item.Y, 0.0, 1.0),
                ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(item.ExtensionData),
            });
            if (items.Count >= MaxSplitOverlayItems) break;
        }
        return new TryxSplitAreaSettings
        {
            Overlay = new TryxSplitOverlaySettings
            {
                Items = items,
                Color = string.IsNullOrWhiteSpace(overlay.Color) ? "#ffffff" : overlay.Color,
                Align = overlay.Align is "center" or "right" ? overlay.Align : "left",
                Font = TryxRkProtocol.IsValidOverlayFont(overlay.Font) ? overlay.Font : "roboto-regular",
                Size = Math.Clamp(overlay.Size, 50, 150),
                Docked = overlay.Docked,
                ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(overlay.ExtensionData),
            },
            ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(a.ExtensionData),
            CpuBadge = a.CpuBadge,
            GpuBadge = a.GpuBadge,
            BadgeSize = a.BadgeSize == "large" ? "large" : "normal",
            SlideshowEnabled = a.SlideshowEnabled,
            SlideshowIntervalSec = TryxSlideshowConfig.ClampInterval(a.SlideshowIntervalSec),
            SlideshowShuffle = a.SlideshowShuffle,
            SlideshowFinishVideos = a.SlideshowFinishVideos,
        };
    }

    // The item limit of the full-screen overlay.
    internal const int MaxSplitOverlayItems = 4;

    // The first split builds' fixed menu, by the quick-summary sensor each entry meant. Entries with no
    // summary equivalent (power, memory clock) are dropped.
    private static readonly Dictionary<string, (string Device, string SensorId, string Label)> LegacySplitSensors = new(StringComparer.Ordinal)
    {
        ["cpu-temp"] = ("quick", "summary/cpu-temp", "CPU TEMP"),
        ["cpu-freq"] = ("quick", "summary/cpu-clock", "CPU Frequency"),
        ["cpu-usage"] = ("quick", "summary/cpu-usage", "CPU Usage"),
        ["gpu-temp"] = ("quick", "summary/gpu-temp", "GPU TEMP"),
        ["gpu-freq"] = ("quick", "summary/gpu-clock", "GPU Frequency"),
        ["gpu-usage"] = ("quick", "summary/gpu-usage", "GPU Usage"),
        ["mem-usage"] = ("quick", "summary/memory-usage", "Memory Usage"),
        ["datetime"] = (ClockDevice, "datetime", "Date & Time"),
    };

    private static TryxSplitOverlaySettings FromLegacySplitArea(TryxSplitAreaSettings a)
    {
        var align = a.Align is "center" or "right" ? a.Align : "left";
        var x = align switch { "center" => 0.5, "right" => 0.94, _ => 0.06 };
        var items = new List<TryxOverlaySensorItemSettings>();
        foreach (var id in a.Sensors ?? new List<string>())
        {
            if (id is null || !LegacySplitSensors.TryGetValue(id, out var m) || items.Count >= MaxSplitOverlayItems) continue;
            items.Add(new TryxOverlaySensorItemSettings
            {
                SensorId = m.SensorId,
                Device = m.Device,
                Label = m.Label,
                X = x,
                Y = TryxRkProtocol.OverlayDefaultPosY + items.Count * TryxRkProtocol.OverlayDefaultPosYStep,
            });
        }
        return new TryxSplitOverlaySettings
        {
            Items = items,
            Color = a.Color == "black" ? "#000000" : "#ffffff",
            Align = align,
            Docked = items.Count > 0,
        };
    }

    private static TryxSplitSettings CloneSplit(TryxSplitSettings s) => NormalizeSplit(s);

    // Reads, changes and stores the state under the send gate, so concurrent edits and uploads cannot
    // lose each other's change, then pushes f200 + f201 together as Kanali does. With split off before
    // and after, nothing goes to the panel: the choice is only remembered for the next switch.
    // keepOldStateOnFailure: the slideshow tick publishes its change only once the f200 (built from the new
    // state, which nothing else sees yet) went out; a failed send leaves everything as it was. Edits from
    // the UI keep their stored-anyway behavior.
    private bool CommitSplit(Action<TryxSplitSettings> change, bool keepOldStateOnFailure = false)
    {
        lock (_txGate)
        {
            var cur = _split;
            var next = CloneSplit(cur);
            change(next);
            next = NormalizeSplit(next);
            var presetSent = false;
            if (keepOldStateOnFailure)
            {
                if (!SendReliable(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled), next))) return false;
                presetSent = true;
            }
            _split = next;
            SyncSplitShows(cur, next);
            _configStore.Update(s => s.Tryx.Split = CloneSplit(next));
            _fps.SetDemand(FpsDemandSource, OverlayUsesFps() && IsConnected);
            if (!cur.Enabled && !next.Enabled)
            {
                return true;
            }
            var presetOk = presetSent || SendReliable(PresetFrame(State.CurrentMedia, Wire(State.ScreenEnabled)));
            var overlayOk = SendReliable(OverlayFrame());
            if (keepOldStateOnFailure)
            {
                // The change is on the panel and stored; the heartbeat resends the overlay.
                if (!overlayOk) ServiceLog.Warn("[tryx] split slideshow: overlay resend failed after the select");
                return true;
            }
            return presetOk && overlayOk;
        }
    }

    /// <summary>Full Screen / Split switch. Both directions send f200 + f201; leaving split resends the
    /// full-screen overlay, which is the empty f201 when it has no items. Split shows on the panel once
    /// both areas hold a clip.</summary>
    public bool SetSplitEnabled(bool enabled) => CommitSplit(n => n.Enabled = enabled);

    /// <summary>Assigns a 1:1 clip to area 1 (left) or 2 (right); empty clears it.</summary>
    public bool SetSplitMedia(int area, string name) => CommitSplit(n =>
    {
        if (area == 1) n.LeftMedia = name; else n.RightMedia = name;
    });

    /// <summary>Exchanges the two clips (f4 and f5). The overlay and the slideshow settings stay with their
    /// area; both areas cycle the same gallery, so there is no per-area playlist to exchange.</summary>
    public bool SwapSplitMedia() => CommitSplit(n =>
    {
        (n.LeftMedia, n.RightMedia) = (n.RightMedia, n.LeftMedia);
        // The sections trade contents: a clip tagged to one side moves to the other.
        foreach (var name in n.MediaAreas.Keys.ToList())
        {
            n.MediaAreas[name] = n.MediaAreas[name] == "left" ? "right" : "left";
        }
    });

    // A deleted clip leaves its area empty instead of pointing at a file the panel no longer holds.
    internal void ForgetSplitMedia(string name)
    {
        var cur = _split;
        if (cur.MediaAreas.ContainsKey(name))
        {
            // Dropping a tag changes no clip on the panel, so it is stored without a send.
            lock (_txGate)
            {
                var next = CloneSplit(_split);
                next.MediaAreas.Remove(name);
                _split = next;
                _configStore.Update(s => s.Tryx.Split = CloneSplit(next));
            }
            cur = _split;
        }
        if (cur.LeftMedia != name && cur.RightMedia != name) return;
        CommitSplit(n =>
        {
            if (n.LeftMedia == name) n.LeftMedia = "";
            if (n.RightMedia == name) n.RightMedia = "";
        });
    }

    /// <summary>Replaces one area's overlay (1 = left, 2 = right) after normalizing it. The area's slideshow
    /// settings are not part of an overlay and are kept.</summary>
    public bool SetSplitOverlay(int area, TryxSplitAreaSettings overlay) => CommitSplit(n =>
    {
        var clean = NormalizeSplitArea(overlay);
        var old = area == 1 ? n.Left : n.Right;
        clean.SlideshowEnabled = old.SlideshowEnabled;
        clean.SlideshowIntervalSec = old.SlideshowIntervalSec;
        clean.SlideshowShuffle = old.SlideshowShuffle;
        clean.SlideshowFinishVideos = old.SlideshowFinishVideos;
        if (area == 1) n.Left = clean; else n.Right = clean;
    });

    /// <summary>Sets one area's clip cycle (1 = left, 2 = right). Only the panel's 1:1 gallery is cycled;
    /// it applies while split is showing and is stored otherwise.</summary>
    public bool SetSplitSlideshow(int area, TryxSlideshowConfig config) => CommitSplit(n =>
    {
        var a = area == 1 ? n.Left : n.Right;
        a.SlideshowEnabled = config.Enabled;
        a.SlideshowIntervalSec = TryxSlideshowConfig.ClampInterval(config.IntervalSec);
        a.SlideshowShuffle = config.Shuffle;
        a.SlideshowFinishVideos = config.FinishVideos;
    });

    internal static TryxSlideshowConfig SplitSlideshowConfig(TryxSplitAreaSettings a) => new()
    {
        Enabled = a.SlideshowEnabled,
        IntervalSec = a.SlideshowIntervalSec,
        Shuffle = a.SlideshowShuffle,
        FinishVideos = a.SlideshowFinishVideos,
    };

    // The two areas keep to a shared grid only while both cycle; with one on, its timing is the plain hold.
    private void AlignSplitShows(TryxSplitSettings s)
    {
        var both = s.Left.SlideshowEnabled && s.Right.SlideshowEnabled;
        foreach (var show in _splitShows) show.SetAligned(both);
    }

    private void ConfigureSplitShows(TryxSplitSettings s)
    {
        _splitShows[0].Configure(SplitSlideshowConfig(s.Left), s.LeftMedia, ListSplitMediaFor(1), NowMs());
        _splitShows[1].Configure(SplitSlideshowConfig(s.Right), s.RightMedia, ListSplitMediaFor(2), NowMs());
        AlignSplitShows(s);
    }

    // After every split commit: a changed slideshow setting reconfigures that area's pacer; otherwise a
    // changed clip (manual pick, swap, a cycle step, a deleted clip) or split switching on re-arms the
    // hold, so the cycle continues from what is on screen with a full interval.
    private void SyncSplitShows(TryxSplitSettings cur, TryxSplitSettings next)
    {
        SyncArea(0, cur.Left, next.Left, cur.LeftMedia, next.LeftMedia);
        SyncArea(1, cur.Right, next.Right, cur.RightMedia, next.RightMedia);
        AlignSplitShows(next);

        void SyncArea(int i, TryxSplitAreaSettings c, TryxSplitAreaSettings n, string curMedia, string nextMedia)
        {
            var cc = SplitSlideshowConfig(c);
            var nc = SplitSlideshowConfig(n);
            if (cc.Enabled != nc.Enabled || cc.IntervalSec != nc.IntervalSec || cc.Shuffle != nc.Shuffle || cc.FinishVideos != nc.FinishVideos)
            {
                _splitShows[i].Configure(nc, nextMedia, ListSplitMediaFor(i + 1), NowMs());
            }
            else if (curMedia != nextMedia || (next.Enabled && !cur.Enabled))
            {
                _splitShows[i].Rearm(nextMedia, NowMs());
            }
        }
    }

    public bool SetOverlay(TryxOverlayConfig overlay)
    {
        _overlay.Items = overlay.Items;
        // Only assert fps demand while connected: the heartbeat re-asserts it each
        // tick once a panel attaches, so a disconnected edit here must not start ETW
        // capture that nothing on the panel consumes. Disconnect() clears it.
        _fps.SetDemand(FpsDemandSource, OverlayUsesFps() && IsConnected);
        _overlay.Color = overlay.Color;
        _overlay.Align = overlay.Align;
        _overlay.Filter = overlay.Filter;
        _overlay.Opacity = overlay.Opacity;
        _overlay.Font = overlay.Font;
        _overlay.Size = overlay.Size;
        _overlay.Docked = overlay.Docked;
        _configStore.Update(s =>
        {
            s.Tryx.OverlayItems = ToSettingsItems(overlay.Items);
            s.Tryx.OverlayColor = overlay.Color;
            s.Tryx.OverlayAlign = overlay.Align;
            s.Tryx.OverlayFilter = overlay.Filter;
            s.Tryx.OverlayOpacity = overlay.Opacity;
            s.Tryx.OverlayFont = overlay.Font;
            s.Tryx.OverlaySize = overlay.Size;
            s.Tryx.OverlayDocked = overlay.Docked;
        });
        return SendReliable(OverlayFrame());
    }

    internal static TryxOverlayConfig ToOverlayConfig(TryxSplitOverlaySettings o) => new()
    {
        Items = ToRuntimeItems(o.Items),
        Color = o.Color,
        Align = o.Align,
        Font = o.Font,
        Size = o.Size,
        Docked = o.Docked,
    };

    internal static TryxSplitOverlaySettings ToSplitOverlaySettings(TryxOverlayConfig c) => new()
    {
        Items = ToSettingsItems(c.Items),
        Color = c.Color,
        Align = c.Align,
        Font = c.Font,
        Size = c.Size,
        Docked = c.Docked,
    };

    private static List<TryxOverlaySensorItem> ToRuntimeItems(List<TryxOverlaySensorItemSettings> saved)
    {
        var items = new List<TryxOverlaySensorItem>(saved.Count);
        foreach (var s in saved)
        {
            items.Add(new TryxOverlaySensorItem { SensorId = s.SensorId, Device = s.Device, Label = s.Label, X = s.X, Y = s.Y });
        }
        return items;
    }

    private static List<TryxOverlaySensorItemSettings> ToSettingsItems(List<TryxOverlaySensorItem> items)
    {
        var saved = new List<TryxOverlaySensorItemSettings>(items.Count);
        foreach (var i in items)
        {
            saved.Add(new TryxOverlaySensorItemSettings { SensorId = i.SensorId, Device = i.Device, Label = i.Label, X = i.X, Y = i.Y });
        }
        return saved;
    }

    // Panel surface is a fixed-size 2:1 display; every custom clip is transcoded to it.
    private const int PanelWidth = 2240;
    private const int PanelHeight = 1080;
    private const int PanelFps = 60;
    private const int SplitFps = 30;
    private static readonly TimeSpan TranscodeTimeout = TimeSpan.FromMinutes(5);

    private int _transferSession = 600000;
    // Held for the whole BEGIN..COMMIT burst; the heartbeat acquires the same gate so
    // no control frame lands mid-transfer (a per-frame transport lock is not enough).
    private readonly object _txGate = new();
    // Serializes imports so two concurrent uploads can't interleave transfers or race
    // the transfer flag on the single shared transport.
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private readonly TryxCloudCatalog _cloud = new();

    /// <summary>Transcodes <paramref name="localPath"/> to the panel's H.264 format, wraps it
    /// in the Tryx media container, streams it over the RK file-transfer protocol, and selects
    /// it. RK custom media is a directly playable "media" file (no encryption). Returns
    /// (ok, message); message is empty on success or on a pre-existing failure mode, and
    /// carries the stable <see cref="InsufficientSpaceMsg"/> marker when the capacity check
    /// rejects the transfer. <paramref name="label"/> is the name the library shows for it.</summary>
    public Task<(bool Ok, string Msg)> ImportAndPlayVideoAsync(
        string localPath, string label, TryxVideoCrop? crop, int targetWidth, int targetHeight, CancellationToken ct)
        => ImportClipAsync(
            localPath, label, crop, PanelWidth, PanelHeight, State.Rotation,
            deviceFileName =>
            {
                // Same f200 config that selects a built-in preset; wallpaper = the pushed file.
                if (!SendReliable(PresetFrame(deviceFileName, Wire(State.ScreenEnabled))))
                {
                    return false;
                }
                State.CurrentMedia = deviceFileName;
                State.CurrentMediaIsCustom = true;
                State.ScreenEnabled = true;
                RememberCurrent();
                _configStore.Update(s => { s.Tryx.CurrentMedia = deviceFileName; s.Tryx.CurrentMediaIsCustom = true; });
                return true;
            },
            fullScreen: true, ct);

    /// <summary>Same pipeline for a split clip (one area's size): encodes it, registers it in Kanali's library
    /// with the 1:1 ratio and assigns it to <paramref name="area"/> (1 = left, 2 = right), applying the
    /// split immediately when split mode is on. Rotation is applied as for full screen (inferred, not captured).</summary>
    public Task<(bool Ok, string Msg)> ImportSplitClipAsync(
        int area, string localPath, string label, TryxVideoCrop? crop, CancellationToken ct)
        => ImportClipAsync(
            localPath, label, crop, TryxRkProtocol.SplitAreaWidth, PanelHeight, State.Rotation,
            deviceFileName => AssignUploadedSplitClip(area, deviceFileName),
            fullScreen: false, ct);

    /// <summary>Puts a freshly uploaded 1:1 clip on <paramref name="area"/> and files it under that area's
    /// gallery section. A manual pick of a clip from the other section through the API keeps its tag.</summary>
    internal bool AssignUploadedSplitClip(int area, string name) => CommitSplit(n =>
    {
        if (area == 1) n.LeftMedia = name; else n.RightMedia = name;
        n.MediaAreas[name] = area == 1 ? "left" : "right";
    });

    // The source's own type names a split clip: a picture or GIF keeps its extension, anything else is a video.
    private static string SplitSourceExtension(string path)
    {
        var e = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return e is "png" or "jpg" or "jpeg" or "gif" ? e : "mp4";
    }

    private async Task<(bool Ok, string Msg)> ImportClipAsync(
        string localPath, string label, TryxVideoCrop? crop, int width, int height, int rotation,
        Func<string, bool> select, bool fullScreen, CancellationToken ct)
    {
        var ffmpegPath = FfmpegResolver.Path;
        if (ffmpegPath is null)
        {
            ServiceLog.Error("[tryx] ffmpeg not found; cannot import video");
            return (false, "");
        }
        if (!EnsureConnected())
        {
            ServiceLog.Warn("[tryx] import failed: panel not connected");
            return (false, "");
        }

        // Kanali's naming: <local timestamp>.<ext> for the clip, + .h264_WxH on the panel.
        var stamp = TryxKanaliStore.Timestamp(DateTime.Now);
        // A split clip is named for its source type (picture or video) at the split frame rate, and a picture is one
        // frame with its own media type; both as Kanali does. Full screen keeps the existing mp4 naming.
        var ext = fullScreen ? "mp4" : SplitSourceExtension(localPath);
        var isPicture = !fullScreen && ext is "png" or "jpg" or "jpeg";
        var fps = fullScreen ? PanelFps : SplitFps;
        var deviceFileName = $"{stamp}.{ext}.h264_{width}x{height}";
        var mp4Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nexus-tryx-{Guid.NewGuid():N}.mp4");
        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await TranscodeToPanelMp4Async(ffmpegPath, localPath, crop, mp4Path, width, height, rotation, fps, isPicture, ct))
            {
                return (false, "");
            }
            // Bundled ffmpeg has only the mp4 muxer; extract the Annex-B stream ourselves.
            var mp4 = await File.ReadAllBytesAsync(mp4Path, ct);
            byte[] h264;
            try { h264 = Mp4AnnexB.Convert(mp4); }
            catch (Exception ex)
            {
                ServiceLog.Error($"[tryx] MP4->Annex-B conversion failed: {ex.GetType().Name}: {ex.Message}");
                return (false, "");
            }
            var frames = CountH264Frames(h264);
            var container = TryxRkProtocol.WrapMediaContainer(
                h264, fps, width, height, frames, TryxRkProtocol.MediaHeaderMagic,
                isPicture ? TryxRkProtocol.MediaTypePicture : TryxRkProtocol.MediaTypeMp4);

            if (!HasSpaceFor(container.Length))
            {
                ServiceLog.Warn($"[tryx] import failed: {container.Length} bytes do not fit, {MediaUsedBytes} of {MediaCapacityBytes} used");
                return (false, InsufficientSpaceMsg);
            }
            if (!SendFileTransfer(deviceFileName, container, fileType: "media", ct, out _, fullScreen ? null : Crc32C.Compute(container)))
            {
                ServiceLog.Warn($"[tryx] import failed: transfer of {deviceFileName} ({container.Length} bytes) did not complete");
                return (false, "");
            }
            RecordMediaUpload(deviceFileName, container.Length);
            // Stored before the panel switch is published, so the preview never asks for a missing clip.
            TryxMediaStore.SaveCopy(mp4Path, deviceFileName);
            TryxThumbnailCache.WriteLabel(deviceFileName, label);
            // The library lists the panel's own file list once received; re-read it so the new
            // file joins it (and the slideshow) without waiting for a media poll.
            RefreshMediaList(waitForGate: true);
            if (!select(deviceFileName))
            {
                ServiceLog.Warn($"[tryx] import failed: panel did not accept {deviceFileName} as the current media");
                return (false, "");
            }

            // Thumbnail from the cropped transcode, so it matches what the panel plays.
            try { TryxThumbnailCache.Write(ffmpegPath, mp4Path, deviceFileName); } catch { }
            var durationSec = 0.0;
            try { durationSec = TryxThumbnailCache.ProbeDuration(ffmpegPath, localPath); } catch { }
            try { TryxThumbnailCache.WriteDuration(deviceFileName, durationSec); } catch { }
            if (TryxKanaliData.DataDir() is { } kanaliDir)
            {
                RegisterWithKanali(kanaliDir, ffmpegPath, localPath, mp4Path, durationSec, stamp, deviceFileName, fullScreen ? "2:1" : "1:1");
            }
            // After the duration sidecar exists, so a "finish videos" hold is computed from it.
            if (fullScreen) _slideshow.Rearm(deviceFileName, NowMs());
            return (true, "");
        }
        finally
        {
            try { File.Delete(mp4Path); } catch { /* best effort */ }
            _importGate.Release();
        }
    }

    // Kanali's upload bookkeeping: clip in kanali\media, a full-size PNG of the source's middle
    // frame in media\thumb, then the store.json entry that stops Kanali deleting the panel file.
    private void RegisterWithKanali(
        string kanaliDir, string ffmpegPath, string sourcePath, string clipMp4, double durationSec,
        string stamp, string deviceFileName, string ratio)
    {
        try
        {
            var mediaPath = System.IO.Path.Combine(TryxKanaliStore.MediaDir(kanaliDir), stamp + ".mp4");
            Directory.CreateDirectory(TryxKanaliStore.MediaDir(kanaliDir));
            File.Copy(clipMp4, mediaPath, overwrite: true);
            var thumbDir = TryxKanaliStore.ThumbDir(kanaliDir);
            Directory.CreateDirectory(thumbDir);
            string? thumbPath = System.IO.Path.Combine(thumbDir, TryxKanaliStore.Timestamp(DateTime.Now) + ".png");
            if (!TryxThumbnailCache.ExtractFullFrameTo(ffmpegPath, sourcePath, durationSec / 2, thumbPath)) thumbPath = null;
            TryxKanaliStore.Register(kanaliDir, new TryxKanaliStore.Upload(
                mediaPath, thumbPath, new FileInfo(mediaPath).Length, deviceFileName, PanelSerial, ratio));
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[tryx] Kanali library copy of {deviceFileName} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Installs a cloud wallpaper the way Kanali does: the still-encrypted download is sent as
    /// a "tmp" file and the panel decrypts it into its preset storage (/userdata/default/), which
    /// Kanali never prunes. Returns (ok, message).</summary>
    public async Task<(bool Ok, string Msg)> InstallCloudMaterialAsync(int id, CancellationToken ct)
    {
        if (!EnsureConnected()) return (false, "Tryx Panorama not connected");
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nexus-tryx-cloud-{id}-{Guid.NewGuid():N}.bin");
        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string installName;
            string wrappedKey;
            try
            {
                installName = await _cloud.DownloadEncryptedAsync(id, tmp, ct);
                wrappedKey = await _cloud.GetPanelWrappedSm4KeyAsync(ct);
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[tryx] cloud download failed for {id}: {ex.GetType().Name}: {ex.Message}");
                return (false, "download failed");
            }
            if (!HasSpaceFor(new FileInfo(tmp).Length))
            {
                return (false, InsufficientSpaceMsg);
            }
            if (!await InstallEncryptedPresetAsync(tmp, installName, wrappedKey, ct)) return (false, "install failed");
            RecordInstalledThisRun(id, installName);
            _configStore.Update(s =>
            {
                if (!s.Tryx.InstalledCloudIds.Contains(id)) s.Tryx.InstalledCloudIds.Add(id);
            });
            return (true, "");
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            _importGate.Release();
        }
    }

    public Task<List<TryxCloudMaterial>> GetCloudCatalogAsync(CancellationToken ct)
        => _cloud.GetCatalogAsync("PANO_1011", ct);

    /// <summary>Whether cloud material <paramref name="id"/> is on the panel. The panel is the
    /// source of truth when it has reported its media list (a "download_{id}." file); otherwise
    /// falls back to our persisted record, so a fresh install self-heals once the panel lists it.</summary>
    public bool IsCloudInstalled(int id) => CloudThemeFile(id) is not null;

    /// <summary>The wallpaper file a cloud theme has on the panel, or null when it is not there. Once the panel has
    /// reported its files they are the only truth; the saved record stands in only until then, with the usual name.</summary>
    private string? CloudThemeFile(int id)
    {
        var prefix = $"download_{id}.";
        foreach (var name in AvailableMediaFilenames)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                _installedThisRun.TryRemove(id, out _);
                return name;
            }
        }
        // An install made this run is on the panel before any file report can show it. A report newer than the install
        // that still lacks it means the theme is gone again (deleted, or a factory reset), so the panel's list rules.
        if (_installedThisRun.TryGetValue(id, out var installed))
        {
            if ((_transport?.MediaListVersion ?? 0) <= installed.ListVersion) return installed.File;
            _installedThisRun.TryRemove(id, out _);
        }
        if (MediaListReceived) return null;
        return _configStore.Load().Tryx.InstalledCloudIds.Contains(id) ? TryxRkProtocol.PresetMediaFile($"download_{id}") : null;
    }

    // Cloud themes installed since the service started, until a file report from the panel names them.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string File, int ListVersion)> _installedThisRun = new();

    internal void RecordInstalledThisRun(int id, string file)
        => _installedThisRun[id] = (file, _transport?.MediaListVersion ?? 0);

    // Themes deleted on the panel, or lost to a factory reset, leave the saved record once a report shows them gone.
    private int _prunedCloudListVersion;

    private void PruneInstalledCloudIds()
    {
        var version = _transport?.MediaListVersion ?? 0;
        if (version == 0 || version == _prunedCloudListVersion) return;
        _prunedCloudListVersion = version;
        var gone = _configStore.Load().Tryx.InstalledCloudIds.Where(id => CloudThemeFile(id) is null).ToList();
        if (gone.Count > 0) _configStore.Update(s => s.Tryx.InstalledCloudIds.RemoveAll(id => gone.Contains(id)));
    }

    public Task<System.IO.Stream?> OpenCloudCoverAsync(int id, CancellationToken ct)
        => _cloud.OpenCoverAsync(id, ct);

    // Kanali's interval between decrypt-job status queries.
    internal TimeSpan DecryptPollInterval { get; set; } = TimeSpan.FromSeconds(3);
    // Kanali polls without a bound; this caps a job the panel never finishes.
    private static readonly TimeSpan DecryptJobTimeout = TimeSpan.FromMinutes(5);
    private const int DecryptReplyTimeoutMs = 2000;

    /// <summary>Sends <paramref name="encryptedPath"/> (IV + SM4-CBC, as downloaded) as a "tmp" file,
    /// runs the panel's decrypt job into preset storage under <paramref name="deviceFileName"/>,
    /// then selects it. Caller holds the import gate.</summary>
    internal async Task<bool> InstallEncryptedPresetAsync(
        string encryptedPath, string deviceFileName, string wrappedSm4Key, CancellationToken ct)
    {
        if (!TryxThumbnailCache.IsSafeDeviceName(deviceFileName)) return false;
        if (!EnsureConnected()) return false;
        var bytes = await File.ReadAllBytesAsync(encryptedPath, ct);
        if (!HasSpaceFor(bytes.Length))
        {
            ServiceLog.Warn($"[tryx] install of {deviceFileName} rejected, insufficient panel space");
            return false;
        }
        if (!SendFileTransfer(deviceFileName, bytes, fileType: "tmp", ct, out var trackId)) return false;

        // The panel forgets a running job when it re-enumerates, so the job is tied to this transport.
        var jobTransport = _transport;
        var start = Request(
            TryxRkProtocol.BuildFileDecryptJobStart(trackId, deviceFileName, deviceFileName, "preset", wrappedSm4Key),
            replyField: 803, r => TryxMediaList.ParseDecryptJobStartStatus(r));
        if (start is not { Status: 0 } accepted)
        {
            ServiceLog.Error($"[tryx] decrypt job for {deviceFileName} not accepted (status {start?.Status.ToString(CultureInfo.InvariantCulture) ?? "no reply"})");
            return false;
        }
        var deadline = Environment.TickCount64 + (long)DecryptJobTimeout.TotalMilliseconds;
        while (true)
        {
            await Task.Delay(DecryptPollInterval, ct).ConfigureAwait(false);
            if (!ReferenceEquals(_transport, jobTransport) || jobTransport is not { IsOpen: true })
            {
                ServiceLog.Error($"[tryx] decrypt job for {deviceFileName} lost: the panel disconnected");
                return false;
            }
            var status = Request(
                TryxRkProtocol.BuildFileDecryptJobQuery(trackId, accepted.SessionId),
                replyField: 804, r => TryxMediaList.ParseDecryptJobStatus(r));
            if (status is { DecryptStatus: not 0 } failed)
            {
                ServiceLog.Error($"[tryx] decrypt of {deviceFileName} failed (decrypt status {failed.DecryptStatus})");
                return false;
            }
            if (status is { JobStatus: 0 }) break;
            if (status is { JobStatus: 1 } || Environment.TickCount64 > deadline)
            {
                ServiceLog.Error($"[tryx] decrypt job for {deviceFileName} lost (job status {status?.JobStatus.ToString(CultureInfo.InvariantCulture) ?? "no reply"})");
                return false;
            }
        }
        RecordMediaUpload(deviceFileName, bytes.Length);
        RefreshMediaList(waitForGate: true);
        lock (_txGate)
        {
            if (!SendReliable(PresetFrame(deviceFileName, Wire(State.ScreenEnabled)))) return false;
            State.CurrentMedia = deviceFileName;
            State.CurrentMediaIsCustom = false;
            _startFromPreset = false;
            RememberCurrent();
            _configStore.Update(s => { s.Tryx.CurrentMedia = deviceFileName; s.Tryx.CurrentMediaIsCustom = false; });
            _slideshow.Rearm(deviceFileName, NowMs());
        }
        return true;
    }

    // One request/reply exchange under the send gate; null when the panel does not answer.
    private T? Request<T>(byte[] frame, int replyField, Func<byte[], T?> parse, int timeoutMs = DecryptReplyTimeoutMs) where T : struct
    {
        var transport = _transport;
        if (transport is not { IsOpen: true }) return null;
        byte[]? reply;
        lock (_txGate)
        {
            try { reply = transport.Request(frame, replyField, timeoutMs); }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[tryx] request {replyField} failed: {ex.GetType().Name}: {ex.Message}");
                Disconnect();
                return null;
            }
        }
        return reply is null ? null : parse(reply);
    }

    // Streams a full file: BEGIN (f400 name+size) -> DATA (f401 chunks) -> COMMIT (f402 type).
    // Holds _txGate so the heartbeat skips its whole tick for the burst (Kanali sends none
    // mid-transfer; the receiving panel will not standby). Any failure or cancellation drops
    // the transport, because a partial transfer leaves the panel awaiting more chunks - a
    // re-enumeration resyncs it, and a stray control frame into a half-open session is worse
    // than a reconnect.
    private bool SendFileTransfer(
        string deviceFileName, byte[] payload, string fileType, CancellationToken ct, out uint session, uint? crc32c = null)
    {
        session = unchecked((uint)Interlocked.Increment(ref _transferSession));
        lock (_txGate)
        {
            var completed = false;
            try
            {
                if (!SendOnly(TryxRkProtocol.BuildFileBegin(session, deviceFileName, payload.Length))) return false;
                for (var offset = 0; offset < payload.Length; offset += TryxRkProtocol.FileChunkSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var len = Math.Min(TryxRkProtocol.FileChunkSize, payload.Length - offset);
                    if (!SendOnly(TryxRkProtocol.BuildFileChunk(session, payload.AsSpan(offset, len)))) return false;
                }
                completed = SendOnly(TryxRkProtocol.BuildFileCommit(session, fileType, crc32c));
                return completed;
            }
            finally
            {
                if (!completed) Disconnect();
            }
        }
    }

    private async Task<bool> TranscodeToPanelMp4Async(
        string ffmpegPath, string input, TryxVideoCrop? crop, string outputMp4, int width, int height, int rotation,
        int fps, bool singleFrame, CancellationToken ct)
    {
        var source = TryxKanaliEncode.ProbeSource(ffmpegPath, input);
        var vf = BuildTranscodeFilter(crop, rotation, width, height, fps);
        var frameLimit = singleFrame ? "-frames:v 1 " : "";
        var args = $"-nostdin -hide_banner -loglevel error -y -i \"{input}\" -an {frameLimit}" +
                   $"-vf \"{vf}\" -c:v libx264 {TryxKanaliEncode.X264Options(source, width, height, fps)} " +
                   $"-movflags +faststart \"{outputMp4}\"";
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        });
        if (p is null)
        {
            ServiceLog.Error("[tryx] transcode failed: ffmpeg did not start");
            return false;
        }
        // Bound the run and kill the child on cancel/timeout so it can't orphan (leaving
        // the output file locked); WaitForExitAsync/ReadToEnd only observe, they don't kill.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TranscodeTimeout);
        try
        {
            var err = await p.StandardError.ReadToEndAsync(timeoutCts.Token);
            await p.WaitForExitAsync(timeoutCts.Token);
            if (p.ExitCode != 0 || !File.Exists(outputMp4) || new FileInfo(outputMp4).Length == 0)
            {
                ServiceLog.Error($"[tryx] transcode failed (exit {p.ExitCode}): {err.Trim()}");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            ServiceLog.Error("[tryx] transcode cancelled or timed out");
            return false;
        }
    }

    /// <summary>The ffmpeg -vf chain for an upload. Rotation 0 is MediaX's graph unchanged (lanczos
    /// scale to full range, yuv420p, fps). For 90/270 the crop is scaled to the portrait viewer
    /// frame and then turned clockwise onto the landscape panel; 180 scales landscape and turns it.
    /// The rotation stacks after the crop, so the cropper's own orientation (<see cref="TryxVideoCrop.Rotate"/>)
    /// still applies to the source first.</summary>
    internal static string BuildTranscodeFilter(
        TryxVideoCrop? crop, int rotation, int panelWidth = PanelWidth, int panelHeight = PanelHeight, int fps = PanelFps)
    {
        rotation = TryxRkProtocol.NormalizeRotation(rotation);
        var (w, h) = rotation is 90 or 270 ? (panelHeight, panelWidth) : (panelWidth, panelHeight);
        var turn = rotation switch
        {
            90 => ",transpose=1",
            180 => ",hflip,vflip",
            270 => ",transpose=2",
            _ => "",
        };
        var scale = $"scale={w}:{h}:flags=lanczos+accurate_rnd+full_chroma_inp:out_range=pc{turn},format=yuv420p,fps={fps}";
        return crop is { } c
            ? $"{CropRect.OrientationFilter(c.Rotate, c.Mirror)}crop=in_w*{F(c.W)}:in_h*{F(c.H)}:in_w*{F(c.X)}:in_h*{F(c.Y)},{scale}"
            : scale;
    }

    private static string F(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);

    // Counts H.264 access units by VCL NAL units (type 1 non-IDR, 5 IDR). x264 emits one
    // slice per frame by default, so this equals the frame count; used for the container's
    // frame-count header field.
    private static int CountH264Frames(ReadOnlySpan<byte> h264)
    {
        var frames = 0;
        for (var i = 0; i + 3 < h264.Length; i++)
        {
            if (h264[i] == 0 && h264[i + 1] == 0 && h264[i + 2] == 1)
            {
                var nalType = h264[i + 3] & 0x1f;
                if (nalType is 1 or 5) frames++;
            }
        }
        return frames;
    }

    /// <summary>Ensures a local copy of <paramref name="deviceFileName"/> exists in the media store,
    /// pulling from the device via adb if necessary. Holds the import-pause for the duration
    /// of the pull so the heartbeat does not issue concurrent adb commands.</summary>
    public Task<bool> EnsureLocalCopyAsync(string deviceFileName, CancellationToken ct)
    {
        if (TryxMediaStore.Exists(deviceFileName))
        {
            return Task.FromResult(true);
        }

        var adbSerial = State.AdbSerial;
        if (string.IsNullOrEmpty(adbSerial))
        {
            return Task.FromResult(false);
        }

        var adbPath = AdbLocator.ResolveAdbPath();
        if (adbPath is null)
        {
            return Task.FromResult(false);
        }

        ct.ThrowIfCancellationRequested();

        var destPath = TryxMediaStore.Path(deviceFileName);
        _importInProgress = true;
        try
        {
            Directory.CreateDirectory(TryxMediaStore.StoreDir);
            RunAdb(adbPath, $"-s {adbSerial} pull /sdcard/pcMedia/{deviceFileName} \"{destPath}\"",
                60_000, out _, out _);

            if (!File.Exists(destPath))
            {
                return Task.FromResult(false);
            }

            var ffmpegPath = FfmpegResolver.Path;
            if (ffmpegPath is not null && !File.Exists(TryxThumbnailCache.ThumbPath(deviceFileName)))
            {
                try { TryxThumbnailCache.Write(ffmpegPath, destPath, deviceFileName); } catch { }
                try
                {
                    var dur = TryxThumbnailCache.ProbeDuration(ffmpegPath, destPath);
                    TryxThumbnailCache.WriteDuration(deviceFileName, dur);
                }
                catch { }
            }

            return Task.FromResult(true);
        }
        finally
        {
            _importInProgress = false;
        }
    }

    /// <summary>Selects an already-on-device custom file without re-pushing it. The RK
    /// firmware selects any on-panel media (preset or custom) with the same f200 config.</summary>
    public bool SelectCustomMedia(string deviceFileName)
    {
        if (!TryxThumbnailCache.IsSafeDeviceName(deviceFileName)) return false;
        lock (_txGate)
        {
            if (!SendReliable(PresetFrame(deviceFileName, Wire(true)))) return false;
            State.CurrentMedia = deviceFileName;
            State.CurrentMediaIsCustom = true;
            State.ScreenEnabled = true;
            RememberCurrent();
            _configStore.Update(s => { s.Tryx.CurrentMedia = deviceFileName; s.Tryx.CurrentMediaIsCustom = true; });
            _slideshow.Rearm(deviceFileName, NowMs());
        }
        QueueDuration(deviceFileName);
        return true;
    }

    // The last clip and built-in wallpaper put on the panel, so a Deck key can return to either; seeded from the
    // saved settings, then the first in the list when none was ever shown.
    private volatile string _lastCustomMedia = "";
    private volatile string _lastPresetMedia = "";

    // Whatever puts media on screen (device page, route, Deck, cloud install, an upload) calls this, so the Deck source
    // key's "last used" does not depend on which path was taken. Saved with the Tryx settings, so a restart keeps it.
    private void RememberCurrent()
    {
        var media = State.CurrentMedia;
        if (media.Length == 0) return;
        if (State.CurrentMediaIsCustom)
        {
            if (_lastCustomMedia == media) return;
            _lastCustomMedia = media;
            _configStore.Update(s => s.Tryx.LastCustomMedia = media);
        }
        else
        {
            if (_lastPresetMedia == media) return;
            _lastPresetMedia = media;
            _configStore.Update(s => s.Tryx.LastPresetMedia = media);
        }
    }

    /// <summary>Deck "source" key: target is gallery, presets or toggle (flips on the current kind).
    /// <paramref name="itemId"/> is a clip name or preset id; absent or unknown falls back to the last one
    /// shown, then the first in the list. False when no panel is connected or the target list is empty.</summary>
    public bool ApplyDeckSource(string? target, string? itemId)
    {
        if (!IsConnected) return false;
        var gallery = target switch
        {
            "gallery" => true,
            "presets" => false,
            _ => !State.CurrentMediaIsCustom,
        };
        if (gallery)
        {
            var clips = ListCustomMedia();
            var name = !string.IsNullOrEmpty(itemId) && clips.Contains(itemId) ? itemId
                : State.CurrentMediaIsCustom && clips.Contains(State.CurrentMedia) ? State.CurrentMedia
                : clips.Contains(_lastCustomMedia) ? _lastCustomMedia
                : clips.Count > 0 ? clips[0] : "";
            return name.Length > 0 && SelectCustomMedia(name);
        }
        var presets = TryxPresetCatalog.Resolve(AvailableMediaIds);
        var remembered = !State.CurrentMediaIsCustom && State.CurrentMedia.Length > 0 ? State.CurrentMedia : _lastPresetMedia;
        // The device page's Presets section lists the built-in wallpapers and the installed cloud themes, so a key can
        // name either; a name the panel does not hold falls back to the one last shown, then the first built-in.
        var file = DeckPresetFile(itemId, presets)
            ?? DeckPresetFile(IdOfMedia(remembered), presets)
            ?? (presets.Count > 0 ? TryxRkProtocol.PresetMediaFile(presets[0].Id) : null);
        return file is not null && SetPreset(file);
    }

    private string? DeckPresetFile(string? id, List<(string Id, string Name)> presets)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (presets.Any(p => p.Id == id)) return TryxRkProtocol.PresetMediaFile(id);
        return IsCloudDownload(id) && TryxThumbnailCache.IsSafeDeviceName(id)
            && int.TryParse(id.AsSpan(9), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var material)
                ? CloudThemeFile(material)
                : null;
    }

    // The id a wallpaper file is named by: everything before the first dot.
    private static string IdOfMedia(string media)
    {
        var cut = media.IndexOf('.');
        return cut > 0 ? media[..cut] : media;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }

    // ── Internals ──

    /// <summary>
    /// Builds the STATE-all sensor JSON from live ISensorProvider reads.
    /// Sensor name patterns match LHM's naming conventions (Windows path);
    /// Mac/Linux providers return subsets - missing sensors produce 0.
    /// </summary>
    internal string BuildLiveSensorJsonForTest() => BuildLiveSensorJson();

    /// <summary>Sensor values read for the STATE-all JSON and the overlay stat mapper,
    /// so both consume the same derivation instead of duplicating sensor lookups.</summary>
    private readonly struct TryxSensorReadout
    {
        public int CpuTemp { get; init; }
        public int CpuLoad { get; init; }
        public int CpuClock { get; init; }
        public int CpuPower { get; init; }
        public int CpuVoltage { get; init; }
        public int GpuTemp { get; init; }
        public int GpuLoad { get; init; }
        public int GpuClock { get; init; }
        public int GpuPower { get; init; }
        public int GpuVoltage { get; init; }
        public int MemTotal { get; init; }
        public int MemUsed { get; init; }
        public int MemLoad { get; init; }
        public int MemClock { get; init; }
        public int MoboTemp { get; init; }
        public int PchTemp { get; init; }
    }

    private TryxSensorReadout ReadSensors()
    {
        var cpuSensors = _sensors.GetCpuSensors();
        var gpuSensors = GetPrimaryGpuSensors();
        var memSensors = _sensors.GetMemorySensors();
        var moboSensors = _sensors.GetMotherboardSensors();

        // Shared with the summary, AW5 and Lian Li so AMD's Tctl is picked.
        var cpuTemp = (int)Math.Round(SummarySensors.PickCpuTemp(cpuSensors)?.Value ?? 0f);
        var cpuLoad = RoundSensor(cpuSensors, "Load", "CPU Total");
        var cpuClock = RoundSensor(cpuSensors, "Clock", "Core Max");
        if (cpuClock == 0) cpuClock = MaxClock(cpuSensors, "Core");
        var cpuPower = RoundSensor(cpuSensors, "Power", "Package");
        var cpuVoltage = RoundSensor(cpuSensors, "Voltage", "VCore");

        // "Core" matches "GPU Core" on NVIDIA/AMD; fall back to first Temperature
        // sensor for GPUs that name the die temperature differently.
        var gpuTemp = (int)Math.Round(
            (FindSensor(gpuSensors, "Temperature", "Core")
             ?? FindSensor(gpuSensors, "Temperature", null))?.Value ?? 0f);
        var gpuLoad = RoundSensor(gpuSensors, "Load", "Core");
        var gpuClock = RoundSensor(gpuSensors, "Clock", "Core");
        var gpuPower = RoundSensor(gpuSensors, "Power", null);
        var gpuVoltage = (int)Math.Round(
            (FindSensor(gpuSensors, "Voltage", "Core")
             ?? FindSensor(gpuSensors, "Voltage", null))?.Value ?? 0f);

        // Memory Used/Available are Data type in GB; convert to integer GB.
        var memUsed = (int)Math.Round(FindSensor(memSensors, "Data", "Used")?.Value ?? 0f);
        var memAvail = (int)Math.Round(FindSensor(memSensors, "Data", "Available")?.Value ?? 0f);
        var memTotal = memUsed + memAvail;
        var memLoad = RoundSensor(memSensors, "Load", null);
        // AMD exposes RAM clock as "Memory" under CPU Clock sensors; Intel/other
        // may expose it under motherboard sensors. Fall back to 0 when unavailable.
        var memClock = (int)Math.Round(
            (FindSensor(cpuSensors, "Clock", "Memory")
             ?? FindSensor(moboSensors, "Clock", "Memory"))?.Value ?? 0f);

        var moboTemp = RoundSensor(moboSensors, "Temperature", null);
        var pchTemp = RoundSensor(moboSensors, "Temperature", "PCH");

        return new TryxSensorReadout
        {
            CpuTemp = cpuTemp,
            CpuLoad = cpuLoad,
            CpuClock = cpuClock,
            CpuPower = cpuPower,
            CpuVoltage = cpuVoltage,
            GpuTemp = gpuTemp,
            GpuLoad = gpuLoad,
            GpuClock = gpuClock,
            GpuPower = gpuPower,
            GpuVoltage = gpuVoltage,
            MemTotal = memTotal,
            MemUsed = memUsed,
            MemLoad = memLoad,
            MemClock = memClock,
            MoboTemp = moboTemp,
            PchTemp = pchTemp,
        };
    }

    private string BuildLiveSensorJson()
    {
        var r = ReadSensors();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var sb = new StringBuilder(512);
        sb.Append("{\"network\":{\"upload\":0,\"download\":0},");
        sb.Append("\"memory\":{\"total\":").Append(r.MemTotal)
          .Append(",\"used\":").Append(r.MemUsed)
          .Append(",\"load\":").Append(r.MemLoad)
          .Append(",\"temperature\":0,\"speed\":").Append(r.MemClock).Append("},");
        sb.Append("\"cpu\":{\"load\":").Append(r.CpuLoad)
          .Append(",\"usage\":").Append(r.CpuLoad)
          .Append(",\"temperature\":").Append(r.CpuTemp)
          .Append(",\"speedAverage\":").Append(r.CpuClock)
          .Append(",\"power\":").Append(r.CpuPower)
          .Append(",\"voltage\":").Append(r.CpuVoltage).Append("},");
        sb.Append("\"gpu\":{\"load\":").Append(r.GpuLoad)
          .Append(",\"temperature\":").Append(r.GpuTemp)
          .Append(",\"fan\":0,\"speed\":").Append(r.GpuClock)
          .Append(",\"power\":").Append(r.GpuPower)
          .Append(",\"voltage\":").Append(r.GpuVoltage).Append("},");
        sb.Append("\"disk\":{\"total\":0,\"used\":0,\"load\":0,\"activity\":0,\"temperature\":0,\"readSpeed\":0,\"writeSpeed\":0},");
        sb.Append("\"fans\":[{\"onBoard\":true,\"type\":\"Fan\",\"name\":\"Fan CPU\",\"value\":0}],");
        sb.Append("\"motherboard\":{\"temperature\":").Append(r.MoboTemp)
          .Append(",\"pchTemperature\":").Append(r.PchTemp).Append("},");
        sb.Append("\"timestamp\":").Append(ts).Append('}');
        return sb.ToString();
    }

    private List<TryxOverlayLine> BuildOverlayLines()
    {
        var items = _overlay.Items;
        return BuildOverlayLines(items, GatherOverlaySources(items));
    }

    private List<TryxOverlayLine> BuildOverlayLines(IReadOnlyList<TryxOverlaySensorItem> items, SensorSnapshotSources sources)
    {
        var units = _configStore.Load().Units;
        var wholeNumbers = units.MonitoringWholeNumbers == true;
        var now = DateTime.Now;
        var lines = new List<TryxOverlayLine>(items.Count);
        foreach (var item in items)
        {
            var value = item.Device == ClockDevice
                ? FormatClockValue(item.SensorId, now, units.TimeFormat, units.DateFormat,
                    units.TimeFormat == "system" && TryxUserClockFormat.SystemUses12Hour())
                : ResolveSensorValue(item.Device, item.SensorId, wholeNumbers, sources);
            lines.Add(new TryxOverlayLine(item.Label, value));
        }
        return lines;
    }

    /// <summary>Gathers the extras snapshot and network aggregate once per frame, only when an item reads a category that needs them.</summary>
    private SensorSnapshotSources GatherOverlaySources(IReadOnlyList<TryxOverlaySensorItem> items)
    {
        var needExtras = false;
        var needNetwork = false;
        var needHub = false;
        foreach (var item in items)
        {
            needHub |= Nexus.Service.Monitoring.HubCoolerSensors.UsesHubSensors(item.Device);
            if (SensorSnapshotResolver.CategoryUsesExtras(item.Device))
            {
                needExtras = true;
                needNetwork |= item.Device == "network";
            }
        }
        if (!needExtras)
        {
            return default;
        }
        var extras = _sensors.GetSensorExtras();
        if (needHub)
        {
            Nexus.Service.Monitoring.HubCoolerSensors.Merge(extras, _fans);
        }
        return new SensorSnapshotSources(
            extras,
            NetworkSensors: needNetwork ? SensorSnapshotResolver.BuildNicNetworkSensors(extras.Nics) : null);
    }

    private List<(double X, double Y)> BuildOverlayPositions()
    {
        var positions = new List<(double, double)>(_overlay.Items.Count);
        foreach (var item in _overlay.Items)
        {
            positions.Add((item.X, item.Y));
        }
        return positions;
    }

    /// <summary>Looks up <paramref name="sensorId"/> within <paramref name="device"/>'s
    /// live sensor group and formats it by its <see cref="HardwareSensor.Type"/>; "--"
    /// if the group is unknown or the id isn't currently reported.</summary>
    private string ResolveSensorValue(string device, string sensorId, bool wholeNumbers, SensorSnapshotSources sources = default)
    {
        // "fps" needs IFpsProvider, which SensorSnapshotResolver does not depend
        // on, so it stays resolved here directly; every other device routes
        // through the shared resolver (also used by the deck monitoring tiles).
        var sensor = device == "fps"
            ? FindById(_fps.GetComponent().Sensors, sensorId)
            : SensorSnapshotResolver.Resolve(_sensors, device, sensorId, sources);
        return sensor is null ? "--" : FormatSensorValue(sensor, wholeNumbers);
    }

    internal const string ClockDevice = "clock";

    // Each heartbeat resends the overlay, so a clock line needs no extra trigger. Under
    // invariant globalization "system" time follows the signed-in user's own 12/24 hour
    // choice (TryxUserClockFormat), passed in as systemUses12Hour; date falls back to the
    // dashboard's system shape in English. Date patterns are the client-owned keys in
    // nexus-web src/lib/units.ts.
    private static readonly string[] ClockDatePatterns =
    [
        "ddd, d mmm", "ddd d mmm", "ddd, mmm d", "d mmm", "mmm d",
        "ddd, d mmm yyyy", "d mmm yyyy", "mmm d, yyyy",
        "dd/mm/yy", "dd/mm/yyyy", "mm/dd/yy", "mm/dd/yyyy", "dd-mm-yy", "dd-mm-yyyy", "dd.mm.yy", "dd.mm.yyyy",
        "yyyy-mm-dd", "yyyy/mm/dd", "yyyy. m. d.", "yyyy年m月d日",
    ];

    internal static string FormatClockValue(string sensorId, DateTime now, string timeFormat, string dateFormat, bool systemUses12Hour = false)
    {
        switch (sensorId)
        {
            case "time":
                return FormatClockTime(now, timeFormat, systemUses12Hour);
            case "date":
                return FormatClockDate(now, dateFormat);
            case "datetime":
                return FormatClockDate(now, dateFormat) + "  " + FormatClockTime(now, timeFormat, systemUses12Hour);
            default:
                return "--";
        }
    }

    private static string FormatClockTime(DateTime now, string timeFormat, bool systemUses12Hour)
    {
        var twelve = timeFormat == "12h" || (timeFormat != "24h" && systemUses12Hour);
        return now.ToString(twelve ? "h:mm tt" : "HH:mm", CultureInfo.InvariantCulture);
    }

    private static string FormatClockDate(DateTime now, string dateFormat)
    {
        var pattern = Array.IndexOf(ClockDatePatterns, dateFormat) >= 0 ? dateFormat : "ddd, mmm d";
        return ApplyDatePattern(pattern, now);
    }

    private static string ApplyDatePattern(string pattern, DateTime now)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(pattern.Length + 8);
        var i = 0;
        while (i < pattern.Length)
        {
            if (StartsAt(pattern, i, "yyyy")) { sb.Append(now.Year.ToString("0000", inv)); i += 4; }
            else if (StartsAt(pattern, i, "yy")) { sb.Append((now.Year % 100).ToString("00", inv)); i += 2; }
            else if (StartsAt(pattern, i, "mmm")) { sb.Append(inv.DateTimeFormat.GetAbbreviatedMonthName(now.Month)); i += 3; }
            else if (StartsAt(pattern, i, "mm")) { sb.Append(now.Month.ToString("00", inv)); i += 2; }
            else if (pattern[i] == 'm') { sb.Append(now.Month.ToString(inv)); i++; }
            else if (StartsAt(pattern, i, "ddd")) { sb.Append(inv.DateTimeFormat.GetAbbreviatedDayName(now.DayOfWeek)); i += 3; }
            else if (StartsAt(pattern, i, "dd")) { sb.Append(now.Day.ToString("00", inv)); i += 2; }
            else if (pattern[i] == 'd') { sb.Append(now.Day.ToString(inv)); i++; }
            else { sb.Append(pattern[i]); i++; }
        }
        return sb.ToString();
    }

    private static bool StartsAt(string s, int i, string token)
        => string.CompareOrdinal(s, i, token, 0, token.Length) == 0;

    private static HardwareSensor? FindById(IReadOnlyList<HardwareSensor> sensors, string id)
    {
        for (var i = 0; i < sensors.Count; i++)
        {
            if (sensors[i].Id == id)
            {
                return sensors[i];
            }
        }
        return null;
    }

    // Units match the monitoring widgets' own formatting for each LHM sensor type
    // (LibreHardwareSensorProvider.MapSensorType/MapUnits); unmapped types fall
    // back to the unformatted value with no unit. Data (e.g. memory used/available)
    // is GB-scale; SmallData (e.g. GPU VRAM) is MB-scale - these are distinct LHM
    // units, not interchangeable formatting of the same magnitude. Framerate/FrameTime
    // come from IFpsProvider, not LHM; the web Tryx overlay picker formats "fps"
    // sensors identically, so these two cases must match it exactly.
    // Linux and peripheral ids start "battery/", Windows LHM ids "/battery/"; health and wear levels keep their decimals.
    private static bool IsBatteryChargeLevel(HardwareSensor sensor) =>
        sensor.Type == "Level"
        && (sensor.Id.StartsWith("battery/", StringComparison.Ordinal) || sensor.Id.StartsWith("/battery/", StringComparison.Ordinal))
        && !NotChargeLevel.IsMatch(sensor.Id) && !NotChargeLevel.IsMatch(sensor.Name);

    private static readonly System.Text.RegularExpressions.Regex NotChargeLevel = new("health|degrad|wear", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string FormatSensorValue(HardwareSensor sensor, bool wholeNumbers = false)
    {
        // A peripheral level carries a word instead of a number while charging or coarse.
        if (sensor.Charging == true || sensor.Coarse == true)
        {
            return sensor.Formatted;
        }
        if (IsBatteryChargeLevel(sensor))
        {
            return $"{MathF.Round(sensor.Value, MidpointRounding.AwayFromZero).ToString("F0", CultureInfo.InvariantCulture)}%";
        }
        var number = MonitoringDecimals.FormatNumber(sensor.Value, sensor.Type, wholeNumbers)
            ?? sensor.Value.ToString(CultureInfo.InvariantCulture);
        return sensor.Type switch
        {
            "Temperature" => $"{number}°C",
            "Load" or "Control" or "Level" => $"{number}%",
            "Clock" or "Frequency" => $"{number}MHz",
            "Voltage" => $"{number}V",
            "Current" => $"{number}A",
            "Data" => $"{sensor.Value.ToString("0.0", CultureInfo.InvariantCulture)}GB",
            "SmallData" => $"{(int)Math.Round(sensor.Value)}MB",
            "Power" => $"{number}W",
            "Flow" => $"{number}L/h",
            "Noise" => $"{number}dBA",
            "Fan" => $"{number}RPM",
            "Throughput" or "Rate" => FormatThroughput(sensor.Value),
            "Framerate" => $"{number}fps",
            "FrameTime" => $"{number}ms",
            _ => sensor.Value.ToString(CultureInfo.InvariantCulture),
        };
    }

    // LHM Throughput sensors (network up/down) report bytes/sec; appending "MB/s" to the raw
    // value misreads it by orders of magnitude. Scale to the largest fitting unit, matching the
    // web monitoring widgets' formatter (panel/widgets/monitoring/page/shared.ts); no space
    // before the unit, like the other overlay values.
    private static string FormatThroughput(float bytesPerSec) =>
        bytesPerSec >= 1024f * 1024f
            ? $"{(bytesPerSec / 1024f / 1024f).ToString("0.0", CultureInfo.InvariantCulture)}MB/s"
            : bytesPerSec >= 1024f
                ? $"{(bytesPerSec / 1024f).ToString("0.0", CultureInfo.InvariantCulture)}KB/s"
                : $"{(int)Math.Round(bytesPerSec)}B/s";

    private static int ParseHexColorRgb(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length < 6)
        {
            return 0;
        }
        if (!byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, null, out var r)) { r = 0; }
        if (!byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, null, out var g)) { g = 0; }
        if (!byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, null, out var b)) { b = 0; }
        return (r << 16) | (g << 8) | b;
    }

    private IReadOnlyList<HardwareSensor> GetPrimaryGpuSensors()
        => SummarySensors.PrimaryGpu(_sensors)?.Sensors ?? (IReadOnlyList<HardwareSensor>)Array.Empty<HardwareSensor>();

    // The chosen adapter's own name, so the badge never names the iGPU; empty when it has none.
    private string PrimaryGpuName() => SummarySensors.PrimaryGpu(_sensors)?.Name ?? "";

    private static int RoundSensor(IReadOnlyList<HardwareSensor> sensors, string type, string? nameContains)
        => (int)Math.Round(FindSensor(sensors, type, nameContains)?.Value ?? 0f);

    // Cores park independently; max is the headline clock across all matching sensors.
    private static int MaxClock(IReadOnlyList<HardwareSensor> sensors, string nameContains)
    {
        var max = 0f;
        for (var i = 0; i < sensors.Count; i++)
        {
            var s = sensors[i];
            if (string.Equals(s.Type, "Clock", StringComparison.OrdinalIgnoreCase)
                && s.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0
                && s.Value > max)
            {
                max = s.Value;
            }
        }
        return (int)Math.Round(max);
    }

    private static HardwareSensor? FindSensor(IReadOnlyList<HardwareSensor> sensors, string type, string? nameContains)
    {
        for (var i = 0; i < sensors.Count; i++)
        {
            var s = sensors[i];
            if (!string.Equals(s.Type, type, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (nameContains is null ||
                s.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
        }
        return null;
    }

    // ── Cooler: the small fan on the pump head ──
    // Writes ride the heartbeat and go out only when the target changes, as Kanali's Smart Mode
    // does, so a curve engine driving every second costs one frame per change. The panel's own fan
    // config is read before Nexus first writes and is written back on release. The cooler fields
    // below are touched under _txGate, except the target and baseline, which take _coolerLock.

    // Kanali reads the speeds every 1.5 s; one request per 2 s keeps the heartbeat tick short.
    internal TimeSpan CoolerPollInterval { get; set; } = TimeSpan.FromSeconds(2);
    // Kanali waits 300 ms for the status notification before reading its cache.
    private const int CoolerReplyTimeoutMs = 300;
    // Unanswered status requests before polling stops for this connection, so a firmware without
    // the cooler does not cost a reply timeout on every poll. Unanswered config reads before the
    // fan is driven without the panel's own config to hand back.
    private const int CoolerMaxMisses = 3;
    // How long a release waits for a tick or a control write in flight to let go of _txGate.
    private const int CoolerReleaseGateWaitMs = 2000;

    private readonly object _coolerLock = new();
    private int? _coolerTarget;
    private TryxMediaList.CoolerFanConfig? _coolerBaseline;
    private bool _coolerWritten;
    private bool _coolerRestorePending;
    private int _coolerConfigMisses;
    private int? _coolerSentPower;
    private int _coolerMisses;
    private long _coolerPollDueMs;

    /// <summary>True when the connected model has the software-driven small fan.</summary>
    public bool HasCooler => TryxPanoramaProtocol.HasCoolerFan(State.ProductId);

    /// <summary>The fixed power Nexus drives the small fan at, or null while the panel keeps its own config.</summary>
    public int? CoolerFanTarget
    {
        get { lock (_coolerLock) return _coolerTarget; }
    }

    /// <summary>Drives the small fan at <paramref name="percent"/> from the next heartbeat tick on.</summary>
    public void SetCoolerFanTarget(int percent)
    {
        lock (_coolerLock) _coolerTarget = Math.Clamp(percent, 0, 100);
    }

    /// <summary>Hands the small fan back the config the panel had before Nexus drove it. Sent at once
    /// rather than on the next tick: ReleaseAll also runs at shutdown, after the last tick. Waits a
    /// bounded time for a write in flight instead of skipping, since at shutdown no tick follows.</summary>
    public void ReleaseCoolerFan()
    {
        lock (_coolerLock) _coolerTarget = null;
        if (!IsConnected) return;
        if (!Monitor.TryEnter(_txGate, CoolerReleaseGateWaitMs))
        {
            ServiceLog.Warn("[tryx] panel busy, VRM fan release left to the next heartbeat tick");
            return;
        }
        try { ApplyCoolerTarget(); }
        finally { Monitor.Exit(_txGate); }
    }

    /// <summary>
    /// Service stop: like <see cref="ReleaseCoolerFan"/>, but waits up to <paramref name="gateWait"/> for the panel, and a
    /// panel whose own fan config was never read (no baseline) is given <paramref name="safePower"/> instead of keeping the last power.
    /// </summary>
    public void ReleaseCoolerFanForShutdown(TimeSpan gateWait, int safePower)
    {
        lock (_coolerLock) _coolerTarget = null;
        if (!IsConnected) return;
        if (!Monitor.TryEnter(_txGate, gateWait))
        {
            ServiceLog.Warn("[tryx] panel busy at stop, VRM fan hand-back not sent");
            return;
        }
        try
        {
            bool noBaseline;
            lock (_coolerLock) noBaseline = _coolerBaseline is null;
            if (_coolerRestorePending && noBaseline)
            {
                if (SendOnly(TryxRkProtocol.BuildCoolerFixedPower(safePower)))
                {
                    _coolerSentPower = safePower;
                    State.CoolerFanPower = safePower;
                }
                return;
            }
            ApplyCoolerTarget();
        }
        finally { Monitor.Exit(_txGate); }
    }

    // A fresh connection asks for the speeds again and re-sends the target, since the panel may
    // have reset its fan while it re-enumerated. The last readings stay until new ones arrive.
    private void ResetCoolerSession()
    {
        _coolerConfigMisses = 0;
        _coolerSentPower = null;
        _coolerMisses = 0;
        _coolerPollDueMs = 0;
    }

    private void TickCooler()
    {
        if (!HasCooler) return;
        // Both reads carry the panel serial from the connect-time device_info reply. No write goes
        // out while the config read may still be answered, so the baseline is the panel's own
        // config: a read that times out is retried on the next ticks, and only after
        // CoolerMaxMisses of them is the fan driven without one.
        var sn = PanelSerial;
        if (string.IsNullOrEmpty(sn)) return;
        bool needBaseline;
        lock (_coolerLock) needBaseline = _coolerBaseline is null && !_coolerWritten;
        var holdWrites = false;
        if (needBaseline && _coolerConfigMisses < CoolerMaxMisses)
        {
            holdWrites = !ReadCoolerBaseline(sn) && _coolerConfigMisses < CoolerMaxMisses;
        }
        PollCoolerStatus(sn);
        if (!holdWrites) ApplyCoolerTarget();
    }

    private bool ReadCoolerBaseline(string sn)
    {
        var config = Request(TryxRkProtocol.BuildGetCoolerConfig(sn), TryxRkProtocol.CoolerConfigReplyField,
            r => TryxMediaList.ParseCoolerFanConfig(r), CoolerReplyTimeoutMs);
        if (config is not { } c)
        {
            if (++_coolerConfigMisses == CoolerMaxMisses)
            {
                ServiceLog.Warn($"[tryx] panel left {CoolerMaxMisses} fan config requests unanswered; a released fan keeps the last power Nexus set");
            }
            return false;
        }
        lock (_coolerLock) _coolerBaseline = c;
        State.CoolerFanPower ??= c.FixedPower;
        return true;
    }

    private void PollCoolerStatus(string sn)
    {
        var now = NowMs();
        if (_coolerMisses >= CoolerMaxMisses || now < _coolerPollDueMs) return;
        _coolerPollDueMs = now + (long)CoolerPollInterval.TotalMilliseconds;
        var status = Request(TryxRkProtocol.BuildGetCoolerStatus(sn), TryxRkProtocol.CoolerStatusReplyField,
            r => TryxMediaList.ParseCoolerStatus(r), CoolerReplyTimeoutMs);
        if (status is not { } s)
        {
            if (++_coolerMisses == CoolerMaxMisses)
            {
                ServiceLog.Warn($"[tryx] panel left {CoolerMaxMisses} cooler status requests unanswered; fan readings stop until it reconnects");
            }
            return;
        }
        _coolerMisses = 0;
        if (s.FanRpm <= TryxRkProtocol.CoolerFanRpmCeiling) State.CoolerFanRpm = s.FanRpm;
        State.CoolerPumpRpm = s.PumpRpm;
    }

    private void ApplyCoolerTarget()
    {
        int? target;
        TryxMediaList.CoolerFanConfig? baseline;
        lock (_coolerLock)
        {
            target = _coolerTarget;
            baseline = _coolerBaseline;
        }
        if (target is { } t)
        {
            if (_coolerSentPower == t || !SendOnly(TryxRkProtocol.BuildCoolerFixedPower(t))) return;
            _coolerSentPower = t;
            _coolerRestorePending = true;
            lock (_coolerLock) _coolerWritten = true;
            State.CoolerFanPower = t;
            return;
        }
        if (!_coolerRestorePending) return;
        if (baseline is { } b && !SendOnly(TryxRkProtocol.BuildCoolerConfig(b.Raw))) return;
        // Without a baseline there is nothing to hand back: the fan keeps the last power Nexus set.
        _coolerRestorePending = false;
        _coolerSentPower = null;
        if (baseline is { } restored) State.CoolerFanPower = restored.FixedPower;
    }

    private bool SendOnly(byte[] request)
    {
        // Every device write serializes on _txGate (reentrant), so a route-initiated control
        // frame (brightness/preset/overlay) cannot land between a transfer's BEGIN/DATA/COMMIT
        // frames - the transfer holds _txGate for its whole burst and this re-enters it.
        lock (_txGate)
        {
        if (!EnsureConnected()) return false;
        var transport = _transport!;
        try
        {
            transport.Write(request);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // The transport already retried a transient write on the held handle,
            // so reaching here is a persistent failure (e.g. the panel was
            // unplugged). Drop the transport so the next EnsureConnected rediscovers
            // and reopens - the retry-on-the-handle above is what prevents the old
            // reopen-on-every-transient-failure churn.
            ServiceLog.Error($"[tryx] write failed: {ex.GetType().Name}: {ex.Message}");
            Disconnect();
            return false;
        }
        }
    }

    // One-shot commands (preset / brightness / screen / overlay-set) must survive the
    // panel's ~60s USB self-re-enumeration: a write that lands during the drop fails
    // and releases the transport; once the device re-appears (~0.2-1s) a retry via
    // EnsureConnected reopens it and succeeds. Without this a single user action that
    // coincides with a re-enumeration silently no-ops (and can leave the panel mid-
    // load). The 1 Hz heartbeat / overlay-refresh path uses SendOnly directly - it
    // re-sends on the next tick, so it needs no retry here; the heartbeat's slideshow
    // advance does go through here (a missed select is not re-sent until the next hold).
    // After a re-enumeration drop the panel re-appears on the bus almost at once but
    // is not write-ready for another ~0.2-1s (observed: "write failed" -> "connected"
    // ~200ms later in the service log, and the reopen's config write can still fail
    // past that). Presence alone is a false ready-signal, so settle a fixed span
    // between resends rather than polling discovery. Six attempts span ~3s, longer
    // than any single recovery window seen.
    private const int SendMaxAttempts = 6;
    private const int SendRetrySettleMs = 500;

    private bool SendReliable(byte[] request)
    {
        for (var attempt = 0; attempt < SendMaxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                if (_disposed) return false;
                Thread.Sleep(SendRetrySettleMs);
            }
            if (SendOnly(request)) return true;
        }
        return false;
    }

    private static void RunAdb(string adbPath, string arguments, int timeoutMs, out string stdout, out string stderr)
    {
        stdout = string.Empty;
        stderr = string.Empty;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(adbPath) ?? string.Empty,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return;
            // Drain both pipes concurrently before waiting; a child that fills the
            // OS pipe buffer would otherwise deadlock against a read-after-wait.
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { /* best effort */ }
                stderr = "timed out";
                return;
            }
            stdout = outTask.GetAwaiter().GetResult();
            stderr = errTask.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            stderr = $"{ex.GetType().Name}: {ex.Message}";
        }
    }

}
