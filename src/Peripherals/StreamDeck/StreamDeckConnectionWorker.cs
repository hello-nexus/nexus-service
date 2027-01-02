using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Deck;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Fps;
using Nexus.Service.Lighting;
using Nexus.Service.Localization;
using Nexus.Service.Models.Peripherals.StreamDeck;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Models.Weather;
using Nexus.Service.Monitoring;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Weather;
using Nexus.Service.Rendering;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using SkiaSharp;

namespace Nexus.Service.Peripherals.StreamDeck;

/// <summary>
/// Discovers and owns every connected Stream Deck's <see cref="IStreamDeckSurface"/>,
/// keyed by HID path. Reconcile (hot-plug scan + image pushes) runs on a
/// 1-second tick; button input does not. Each real HID surface gets its own
/// <see cref="StreamDeckInputReader"/> - a dedicated thread keeping a blocking
/// interrupt-IN read continuously pending on its own HID handle, started when
/// the surface connects and stopped when it disconnects - so a press between
/// tick windows is never missed and the read never contends with this
/// worker's image/brightness writes. The dev-tools-gated shared simulated
/// deck has no HID handle to read; its synthetic presses are still polled on
/// the tick (see PumpSimulatedInput).
///
/// Also owns per-deck folder navigation and current page (both keyed by
/// serial, so they survive a replug on a different USB port) and dispatches
/// a resolved key's action to <see cref="IDeckActionExecutor"/> off the read
/// thread. A "page" slot is intercepted here rather than reaching the
/// executor: it changes the tracked page instead of dispatching. Implements
/// <see cref="IDeckSurfaceControl"/> so the executor can push a live
/// brightness change or a sleep blank to this deck's own surface.
///
/// Opens every model in <see cref="StreamDeckModels.All"/>, gen1 and gen2
/// alike; only the Mini is bench-verified (StreamDeckModel.Verified).
/// </summary>
public sealed partial class StreamDeckConnectionWorker : BackgroundService, IDeckSurfaceControl
{
    private const int TickMs = 1000;

    /// <summary>Elapsed hold on a blank key before the open-editor intent fires.</summary>
    private const int HoldToEditMs = 700;
    /// <summary>Fill-ring frame interval while a blank key is held.</summary>
    private const int HoldFrameMs = 50;
    /// <summary>Distinct fill-ring frames the hold animation quantizes to (0..HoldRingSteps), bounding the per-model render cache.</summary>
    private const int HoldRingSteps = 24;
    /// <summary>How long a fired hold-to-edit intent stays served by GET /streamdeck/pending-edit before it ages out (covers the app cold-launch window).</summary>
    private static readonly TimeSpan PendingEditTtl = TimeSpan.FromSeconds(20);

    internal const string SimulatedKey = "sim";

    /// <summary>Round-robin cap on rendered+pushed monitoring keys per tick; sampling (history append) is unbounded.</summary>
    private const int MonitoringPushCapPerTick = 4;
    private const int MonitoringHistoryLength = 40;

    /// <summary>Round-robin cap on rendered+pushed weather keys per tick, mirroring MonitoringPushCapPerTick.</summary>
    private const int WeatherPushCapPerTick = 4;
    /// <summary>
    /// Local re-fetch cadence, on top of OpenMeteoWeatherProvider's own cache -
    /// avoids an async round trip through the provider every tick for a value
    /// that changes on the order of minutes.
    /// </summary>
    private static readonly TimeSpan WeatherRefreshInterval = TimeSpan.FromMinutes(15);
    /// <summary>ISO 3166-1 alpha-2 codes for the small set of Fahrenheit-default countries/territories.</summary>
    private static readonly HashSet<string> FahrenheitCountryCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "US", "BS", "BZ", "KY", "LR", "PW", "FM", "MH",
    };

    private readonly IHidEnumerator _hid;
    private readonly HardwarePresence _presence;
    private readonly DeviceControlGate _gate;
    private readonly IConfigStore _store;
    private readonly IDeckActionExecutor _executor;
    private readonly Nexus.Service.Rendering.DeckKeyRenderer _keyRenderer;
    private readonly MultiplexHub _hub;
    private readonly ISensorProvider _sensors;
    private readonly IWeatherProvider? _weather;
    /// <summary>Null only in tests that construct the worker without one; the fps monitoring category then resolves to nothing, like a machine with no capture available.</summary>
    private readonly IFpsProvider? _fps;
    // Only read to carry cooling-page fan-header renames onto motherboard keys; null in tests that don't need them.
    private readonly Nexus.Service.Cooling.IFanControlProvider? _fans;

    /// <summary>This worker's IFpsProvider.SetDemand source id - see that method's multi-source contract.</summary>
    private const string FpsDemandSource = "streamdeck";

    /// <summary>
    /// Set by any GatherMonitoringSources pass in the current Tick() that saw
    /// an fps key, and applied once at the end of that tick. Accumulated
    /// rather than written per pass because the two passes see disjoint key
    /// sets - RefreshMonitoringKeys skips whatever PushCurrentView already
    /// painted (_monitoringPaintedThisTick), so neither alone knows whether
    /// the deck has an fps key. A PushCurrentView between ticks (nav, SetNav,
    /// RefreshView) also writes it and that write is simply discarded by the
    /// next Tick's reset, which recomputes from the full visible set anyway.
    /// </summary>
    private bool _monitoringFpsDemandThisTick;

    /// <summary>
    /// The dev-tools bench simulated deck, if any. Mutable (not just
    /// ctor-assigned): SetSimulatedModel/ClearSimulatedModel swap it at
    /// runtime, guarded by _lock like every other surface mutation.
    /// </summary>
    private SimulatedStreamDeckSurface? _simulated;

    /// <summary>
    /// Guards _surfaces/_lastKeyStates/_folderPathsBySerial/_lastInputAt/_asleep
    /// against the tick thread, an HTTP route (GET /streamdeck/decks,
    /// FindBySerial, RefreshView, IsAsleep), and each connected surface's own
    /// StreamDeckInputReader background thread (via OnInputReport) all reading
    /// or writing the same dictionaries. Reentrant per thread (a plain object
    /// lock), so Tick's internals can call PushCurrentView while already
    /// holding it without deadlocking.
    /// </summary>
    private readonly object _lock = new();

    private readonly Dictionary<string, IStreamDeckSurface> _surfaces = new();
    private readonly Dictionary<string, bool[]> _lastKeyStates = new();
    private readonly Dictionary<string, List<int>> _folderPathsBySerial = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-deck (keyed by serial) current page index, 0-based; default 0 when absent.</summary>
    private readonly Dictionary<string, int> _currentPageBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-deck (keyed by serial) timestamp of the last key input, real or simulated. Seeded on connect; drives ApplySleepAfterIdle.</summary>
    private readonly Dictionary<string, DateTimeOffset> _lastInputAt = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-deck (keyed by serial) sleep-after state: true once blanked by ApplySleepAfterIdle or the session lock, cleared by the next key down.</summary>
    private readonly Dictionary<string, bool> _asleep = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Serials this worker blanked for the session lock. Unlock restores exactly these, whatever SleepWhenLocked reads by then.</summary>
    private readonly HashSet<string> _sleptForLock = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>True between a lock and its unlock. Nothing re-derives lock state at startup; see SessionLockListener.</summary>
    private bool _lockHold;
    /// <summary>End of the window input at the lock screen bought; null when no window is open. Refreshed by every further input, checked by Tick.</summary>
    private DateTimeOffset? _lockWakeDeadline;
    /// <summary>In-progress brightness ramps keyed by serial, stepped by the animation loop. Guarded by _lock.</summary>
    private readonly Dictionary<string, BrightnessRamp> _brightnessRamps = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Lock-free hint so the animation loop skips taking _lock every frame while no ramp is running; the authoritative check is _brightnessRamps under _lock.</summary>
    private volatile bool _anyRampActive;

    /// <summary>Arms and disarms the lock-screen input poll (see SleepBlackoutCoordinator.LockInputWatch): the Windows helper's via TrayBootstrap, MacLockInputWatch via MacAppBootstrap; null on Linux, which means no wake-on-input.</summary>
    public Action<bool>? LockInputWatch { get; set; }

    private sealed class BrightnessRamp
    {
        public int From;
        public int To;
        public DateTimeOffset StartedAt;
        public TimeSpan Duration;
        /// <summary>Last level pushed, so a frame that rounds to the same percent sends nothing.</summary>
        public int LastSent;
    }

    /// <summary>One dedicated input reader per connected real HID surface, keyed the same as _surfaces. Never holds an entry for SimulatedKey.</summary>
    private readonly Dictionary<string, StreamDeckInputReader> _inputReaders = new();

    /// <summary>Per-deck (keyed by serial) physical key indices HandlePressVisual marked held (key-down seen, matching key-up not yet seen). Gates HandleKeyUp's restore/refresh and RefreshMonitoringKeys' per-key push skip.</summary>
    private readonly Dictionary<string, HashSet<int>> _heldKeysBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// In-progress blank-key holds, per deck (serial) then per physical key, so
    /// several blank keys held at once each animate and clear independently.
    /// Written on the input thread (StartHoldEdit / key-up) and on the animation
    /// loop (AnimateHolds fill + fire), all under _lock. An empty inner map is
    /// never left behind - its serial entry is removed with it.
    /// </summary>
    private readonly Dictionary<string, Dictionary<int, HoldEditState>> _activeHolds = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Lock-free hint so the animation loop skips taking _lock every frame when no hold is in progress; the authoritative check is _activeHolds under _lock.</summary>
    private volatile bool _anyHoldActive;
    /// <summary>Rendered fill-ring wire bytes keyed by "{productId}:{orientation}:{frameIndex}"; a given model/orientation renders each frame at most once.</summary>
    private readonly Dictionary<string, byte[]> _holdFrameCache = new(StringComparer.Ordinal);
    /// <summary>The most recent fired hold-to-edit intent, or null; served (within PendingEditTtl) by GET /streamdeck/pending-edit. Guarded by _lock.</summary>
    private DeckPendingEdit? _pendingEdit;

    private sealed class HoldEditState
    {
        public int Page;
        public List<int> FolderPath = new();
        public int SlotIndex;
        public DateTimeOffset StartedAt;
        public int LastFrameIndex = -1;
        /// <summary>A held stacked dial on a deck without a touch strip: completing the hold shows the next stack entry, and nothing is drawn while it fills.</summary>
        public bool StackCycle;
    }

    /// <summary>A fired blank-key hold-to-edit intent. Token is the creation epoch ms; the web dedupes the live frame against the boot GET on it.</summary>
    internal readonly record struct DeckPendingEdit(string Serial, int Page, IReadOnlyList<int> FolderPath, int SlotIndex, long Token, DateTimeOffset CreatedAt, int? DialIndex = null);

    /// <summary>Per "{serial}:{page}:{slotPath}" monitoring key sample history, oldest first, capped at MonitoringHistoryLength. Page-qualified because BuildSlotPath is not itself unique across a deck's pages.</summary>
    private readonly Dictionary<string, List<float>> _monitoringHistory = new(StringComparer.Ordinal);
    /// <summary>Per "{serial}:{page}:{slotPath}" last-pushed render hash, so an unchanged-looking tile is not re-pushed over HID every tick.</summary>
    private readonly Dictionary<string, uint> _monitoringLastHash = new(StringComparer.Ordinal);
    /// <summary>
    /// Per "{serial}:{page}:{slotPath}" last-pushed wire bytes, alongside
    /// _monitoringLastHash. HandlePressVisual renders a pressed inset from
    /// this on key-down; HandleKeyUp restores it verbatim on release rather
    /// than waiting for the next tick. Cleared everywhere _monitoringLastHash
    /// entries are removed, except ForceMonitoringKeyRefresh: that drops only
    /// the hash (to force a repaint even on an unchanged reading) and keeps
    /// the bytes, so a pressed inset stays renderable for a key pressed again
    /// before the next tick's repaint lands.
    /// </summary>
    private readonly Dictionary<string, byte[]> _monitoringLastPushedBytes = new(StringComparer.Ordinal);
    /// <summary>Cursor into the current tick's visible-monitoring-key list, so a push-capped tick advances fairly across ticks instead of starving keys past the cap.</summary>
    private int _monitoringRoundRobinCursor;

    /// <summary>
    /// Monitoring keys (by historyKey) already sampled and pushed inline by a
    /// PushCurrentView call within the current Tick(), so RefreshMonitoringKeys
    /// later in the same Tick() does not sample them a second time - a second
    /// sample changes a history-length-sensitive style's rendered pixels even
    /// though the reading did not change, forcing a redundant re-push. Cleared
    /// at the start of every Tick(); a PushCurrentView call between ticks (nav,
    /// SetNav, RefreshView) leaves an entry that the next Tick() clears before
    /// RefreshMonitoringKeys runs, so it never suppresses a real periodic sample.
    /// </summary>
    private readonly HashSet<string> _monitoringPaintedThisTick = new(StringComparer.Ordinal);

    /// <summary>Last-fetched snapshot per weather cache key ("auto" or "{lat},{lon}"), refreshed off the tick thread by PushWeatherKey.</summary>
    private readonly ConcurrentDictionary<string, WeatherSnapshot> _weatherCache = new(StringComparer.Ordinal);
    /// <summary>Fetch timestamp per weather cache key, gating WeatherRefreshInterval.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _weatherFetchedAt = new(StringComparer.Ordinal);
    /// <summary>Weather cache keys with a background fetch already in flight, so a slow tick or provider round trip never stacks duplicate fetches for the same location. Guarded by _lock.</summary>
    private readonly HashSet<string> _weatherFetchInFlight = new(StringComparer.Ordinal);
    /// <summary>Cursor into the current tick's visible-weather-key list, mirroring _monitoringRoundRobinCursor.</summary>
    private int _weatherRoundRobinCursor;

    /// <summary>
    /// Per "{serial}:{page}:{slotPath}" last-broadcast wire hash, shared by
    /// monitoring and weather tiles, gating the streamdeckTiles preview
    /// independently of each tile type's own HID push. Monitoring's physical
    /// push has its own separate gate (_monitoringLastHash); weather's
    /// physical push has no hash gate at all and repaints unconditionally
    /// every round-robin turn.
    /// </summary>
    private readonly Dictionary<string, uint> _tileBroadcastHash = new(StringComparer.Ordinal);

    /// <summary>Per "{serial}:{keyIndex}" last-pushed Recent Apps key hash (0 reserved for a blank/cleared key), gating both the HID write and the tile broadcast - unlike monitoring, a Recent Apps key's content only changes when the ring does, so one hash serves both.</summary>
    private readonly Dictionary<string, uint> _recentAppsLastHash = new(StringComparer.Ordinal);
    /// <summary>Each deck's Recent Apps display order (process keys) and the focus it was laid out for, so a change only reorders when RecentAppsTracker.StableOrder says so. Guarded by _lock.</summary>
    private readonly Dictionary<string, (List<string> Order, string? Focused)> _recentAppsOrderBySerial = new(StringComparer.Ordinal);

    private readonly TimeProvider _clock;
    private readonly SessionLockListener? _sessionLock;
    private readonly Nexus.Service.Deck.RecentAppsState? _recentAppsState;
    private readonly Nexus.Service.Deck.RecentAppsActivator? _recentAppsActivator;

    public StreamDeckConnectionWorker(
        IHidEnumerator hid,
        HardwarePresence presence,
        DeviceControlGate gate,
        IConfigStore store,
        IDeckActionExecutor executor,
        Nexus.Service.Rendering.DeckKeyRenderer keyRenderer,
        MultiplexHub hub,
        ISensorProvider sensors,
        SimulatedStreamDeckSurface? simulated = null,
        TimeProvider? clock = null,
        IWeatherProvider? weather = null,
        IFpsProvider? fps = null,
        Nexus.Service.Cooling.IFanControlProvider? fans = null,
        SessionLockListener? sessionLock = null,
        Nexus.Service.Deck.RecentAppsState? recentAppsState = null,
        Nexus.Service.Deck.RecentAppsActivator? recentAppsActivator = null,
        IDeckDialValues? dialValues = null,
        DeckNowPlaying? nowPlaying = null,
        Nexus.Service.Peripherals.Corsair.Galleon.GalleonRingLighting? galleonRing = null)
    {
        _hid = hid;
        _presence = presence;
        _gate = gate;
        _store = store;
        _executor = executor;
        _keyRenderer = keyRenderer;
        _hub = hub;
        _sensors = sensors;
        _simulated = simulated;
        _clock = clock ?? TimeProvider.System;
        _weather = weather;
        _fps = fps;
        _fans = fans;
        _sessionLock = sessionLock;
        _recentAppsState = recentAppsState;
        _recentAppsActivator = recentAppsActivator;
        _dialValues = dialValues;
        _nowPlaying = nowPlaying;
        _galleonRing = galleonRing;
        _strip = new DeckStripRenderer(keyRenderer);
        _hub.OnTopicFirstSubscriber += OnStreamDeckTilesFirstSubscriber;
        _sessionLock?.LockChanged += OnSessionLockChanged;
        _keyRenderer.PosterReady += OnPosterReady;
        _keyRenderer.NumLock?.Changed += OnNumLockChanged;
        _uiLanguage = ServiceText.Resolve(_store.Load().Theme.Language);
        _store.OnChanged += OnSettingsChanged;
    }

    /// <summary>
    /// A video icon's poster frame landed after its key was painted with the
    /// fallback face. The pressed-variant cache was derived from that face, so
    /// drop it, then repaint every deck (cached faces make that cheap).
    /// </summary>
    internal void OnPosterReady(string imageId) => RepaintEveryDeck();

    private string? _uiLanguage;

    /// <summary>Hotkey keys on the default icon draw their key names in the UI language, so a language change repaints every deck.</summary>
    internal void OnSettingsChanged()
    {
        var language = ServiceText.Resolve(_store.Load().Theme.Language);
        if (string.Equals(Interlocked.Exchange(ref _uiLanguage, language), language, StringComparison.Ordinal))
        {
            return;
        }
        RepaintEveryDeck();
    }

    private void RepaintEveryDeck()
    {
        lock (_lock)
        {
            _pressedImageCache.Clear();
            _pressedImageLru.Clear();
            foreach (var surface in _surfaces.Values.ToList())
            {
                PushCurrentView(surface, viewChanged: false);
            }
        }
    }

    /// <summary>
    /// The LocalSystem service connects a deck and paints its keys at boot,
    /// before the user-session helper that serves app icons exists; those
    /// keys went out with the generic fallback (uncached, see
    /// DeckKeyRenderer), so repaint every deck now that icons resolve. Wired
    /// to the helper registry's Connected event by the Windows DI registration.
    /// </summary>
    public void OnHelperConnected()
    {
        lock (_lock)
        {
            foreach (var surface in _surfaces.Values.ToList())
            {
                PushCurrentView(surface, viewChanged: false);
            }
        }
    }

    /// <summary>
    /// The streamdeckTiles topic carries no snapshot provider, so a fresh
    /// subscriber (e.g. the Customize tab opening) would otherwise see
    /// nothing until some tile's pixels next change. Dropping every
    /// last-broadcast hash on the 0-&gt;1 transition makes RefreshMonitoringKeys/
    /// RefreshWeatherKeys treat every visible tile as changed for the
    /// broadcast, while leaving each tile's own HID hash untouched - so a
    /// subscriber joining never causes a redundant physical re-push, only a
    /// re-encode and re-send of pixels the key already shows. Each tile type
    /// still pushes only up to MonitoringPushCapPerTick/WeatherPushCapPerTick
    /// per tick round-robin, so a deck with more visible tiles than the cap
    /// takes several ticks to fully repaint the editor.
    /// </summary>
    private void OnStreamDeckTilesFirstSubscriber(string topic)
    {
        if (!string.Equals(topic, PanelTopics.StreamDeckTiles, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        lock (_lock)
        {
            _tileBroadcastHash.Clear();
            // Static keys and dial segments only broadcast from a view push, so
            // the editor that just opened needs one; monitoring/weather catch up on their tick.
            foreach (var surface in _surfaces.Values.ToList())
            {
                try
                {
                    PushCurrentView(surface, viewChanged: false);
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[streamdeck] tile replay failed serial={surface.Serial}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>A snapshot of every currently tracked surface, keyed by HID path (or "sim" for the simulated deck).</summary>
    public IReadOnlyDictionary<string, IStreamDeckSurface> Surfaces
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, IStreamDeckSurface>(_surfaces);
            }
        }
    }

    public IStreamDeckSurface? FindBySerial(string serial)
    {
        lock (_lock)
        {
            return FindBySerialLocked(serial);
        }
    }

    private IStreamDeckSurface? FindBySerialLocked(string serial) =>
        _surfaces.Values.FirstOrDefault(s => string.Equals(s.Serial, serial, StringComparison.OrdinalIgnoreCase));

    /// <summary>True if ApplySleepAfterIdle or the session lock has blanked this deck and nothing has restored it yet.</summary>
    public bool IsAsleep(string serial)
    {
        lock (_lock)
        {
            return _asleep.TryGetValue(serial, out var asleep) && asleep;
        }
    }

    /// <summary>Current folder path for a deck (empty at root). Test/diagnostic accessor.</summary>
    public IReadOnlyList<int> GetFolderPath(string serial)
    {
        lock (_lock)
        {
            return _folderPathsBySerial.TryGetValue(serial, out var path) ? path.ToList() : Array.Empty<int>();
        }
    }

    /// <summary>Current page index for a deck (0-based, default 0). Test/diagnostic accessor.</summary>
    public int GetCurrentPage(string serial)
    {
        lock (_lock)
        {
            return GetCurrentPageLocked(serial);
        }
    }

    private int GetCurrentPageLocked(string serial) =>
        _currentPageBySerial.TryGetValue(serial, out var page) ? page : 0;

    /// <summary>
    /// Applies a desktop-editor navigation (page + folder path) to the deck's
    /// tracked state and re-renders the physical surface, so navigating in the
    /// editor mirrors onto the hardware. Does NOT broadcast a nav frame - only a
    /// real key press does (physical -> desktop), so the desktop's own POST
    /// never echoes back to loop the two directions.
    /// </summary>
    public bool SetNav(string serial, int page, IReadOnlyList<int> folderPath)
    {
        lock (_lock)
        {
            if (!_store.Load().StreamDeck.Decks.ContainsKey(serial))
            {
                return false;
            }
            var pageCount = IsRecentAppsMode(serial) ? RecentAppsPageCountLocked(serial) : Math.Max(LoadConfig(serial).Pages.Count, 1);
            _currentPageBySerial[serial] = Math.Clamp(page, 0, pageCount - 1);
            _folderPathsBySerial[serial] = new List<int>(folderPath);
            var surface = FindBySerialLocked(serial);
            if (surface is not null)
            {
                WakeIfAsleep(surface);
                PushCurrentView(surface, viewChanged: true);
            }
            return true;
        }
    }

    /// <inheritdoc />
    public void SetBrightness(string serial, int percent)
    {
        lock (_lock)
        {
            CancelBrightnessRampLocked(serial);
            FindBySerialLocked(serial)?.SetBrightness(percent);
        }
    }

    /// <summary>Live push unless the deck is asleep (the persisted value applies on wake). One acquisition, so a lock transition cannot land between the check and the write.</summary>
    public void SetBrightnessIfAwake(string serial, int percent)
    {
        lock (_lock)
        {
            if (_asleep.TryGetValue(serial, out var asleep) && asleep)
            {
                return;
            }
            CancelBrightnessRampLocked(serial);
            FindBySerialLocked(serial)?.SetBrightness(percent);
        }
    }

    /// <inheritdoc />
    public void PutAsleep(string serial)
    {
        lock (_lock)
        {
            var surface = FindBySerialLocked(serial);
            if (surface is null)
            {
                return;
            }
            CancelBrightnessRampLocked(surface.Serial);
            surface.SetBrightness(0);
            _asleep[surface.Serial] = true;
            SyncAuxLightsLocked(surface);
        }
    }

    /// <summary>
    /// The most recently fire-and-forget dispatched key action, if any. Test
    /// seam only: HandleKeyDown intentionally does not await this (a slow or
    /// throwing action must never stall the input read loop for other decks).
    /// </summary>
    internal Task? LastDispatchTask { get; private set; }

    /// <summary>
    /// Re-pushes cached key images for a deck's current folder view. Call
    /// after a config or image-ref mutation. A same-view refresh, not a
    /// navigation - see PushCurrentView's viewChanged parameter: a live
    /// monitoring or weather tile's current pixels are left alone instead of
    /// being blanked and repainted.
    /// </summary>
    public void RefreshView(string serial)
    {
        lock (_lock)
        {
            var surface = FindBySerialLocked(serial);
            if (surface is not null)
            {
                PushCurrentView(surface, viewChanged: false);
            }
        }
    }

    /// <summary>
    /// True if (page, folderPath) is the deck's currently displayed view.
    /// The image upload route uses this to skip a repaint for a page/folder
    /// the deck is not showing right now - image-refs v2 has the web upload
    /// every page and folder on each edit, not just the one on screen.
    /// </summary>
    public bool IsCurrentView(string serial, int page, IReadOnlyList<int> folderPath)
    {
        lock (_lock)
        {
            if (FindBySerialLocked(serial) is null)
            {
                return false;
            }
            if (GetCurrentPageLocked(serial) != page)
            {
                return false;
            }
            var tracked = _folderPathsBySerial.TryGetValue(serial, out var fp) ? fp : new List<int>();
            return tracked.SequenceEqual(folderPath);
        }
    }

    /// <summary>
    /// True if the deck has a live surface and is currently inside any
    /// folder. The reserved "back" ImageRefs key is page-independent, so the
    /// image upload route uses this instead of IsCurrentView to decide
    /// whether an uploaded back-key image is visible right now.
    /// </summary>
    public bool IsShowingAFolder(string serial)
    {
        lock (_lock)
        {
            if (FindBySerialLocked(serial) is null)
            {
                return false;
            }
            return _folderPathsBySerial.TryGetValue(serial, out var fp) && fp.Count > 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var animation = AnimateLoopAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[streamdeck-conn] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await animation.ConfigureAwait(false);
        DisconnectAll();
        _fps?.SetDemand(FpsDemandSource, false);
    }

    /// <summary>
    /// Fast frame clock for in-progress blank-key holds and brightness ramps,
    /// separate from the 1-second reconcile Tick so the fill ring and the
    /// lock fade animate smoothly. Skips taking _lock while neither is active
    /// (the _anyHoldActive / _anyRampActive hints).
    /// </summary>
    private async Task AnimateLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(HoldFrameMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (_anyHoldActive) { AnimateHolds(); } }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[streamdeck-conn] hold animation exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (_anyDialFeedback) { AnimateDialFeedback(); } }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[streamdeck-conn] dial feedback exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (_anyGalleonRingMeter) { AnimateGalleonRings(); } }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[streamdeck-conn] galleon ring exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { if (_anyRampActive) { AnimateBrightnessRamps(); } }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[streamdeck-conn] brightness ramp exception: {ex.GetType().Name}: {ex.Message}");
            }
            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// One reconcile cycle: hot-plug scan, image pushes, and (simulated
    /// surface only) an input poll. Public so tests can step it
    /// deterministically. Real HID input arrives via each surface's dedicated
    /// StreamDeckInputReader, not this tick.
    /// </summary>
    public void Tick()
    {
        bool wantFps;
        lock (_lock)
        {
            var enabled = _gate.IsEnabled(Nexus.Service.Devices.Handlers.StreamDeckHandler.HandlerId);
            if (!enabled)
            {
                DisconnectAll(keepSimulated: true);
            }
            _monitoringPaintedThisTick.Clear();
            _monitoringFpsDemandThisTick = false;
            RegisterSimulatedIfNeeded();
            // With the gate off only the simulated deck remains, so the scan that opens real HID devices stays skipped.
            if (enabled)
            {
                ReconcileHidSurfaces();
            }
            PumpSimulatedInput();
            ApplyLockWakeExpiry();
            ApplySleepAfterIdle();
            RefreshMonitoringKeys();
            RefreshWeatherKeys();
            RefreshNumLockKeys();
            RefreshDialSegments();
            PublishGalleonRingModeLocked();
            wantFps = _monitoringFpsDemandThisTick;
        }

        // Outside the lock, like TryxPanoramaHub.Disconnect: releasing the last
        // demand tears an ETW session down synchronously, and HID input plus
        // every deck route contend on _lock. Re-asserted every tick, so
        // removing or navigating away from the last fps key releases capture
        // on the next one.
        _fps?.SetDemand(FpsDemandSource, wantFps);
    }

    private void RegisterSimulatedIfNeeded()
    {
        if (_simulated is null || _surfaces.ContainsKey(SimulatedKey))
        {
            return;
        }
        _surfaces[SimulatedKey] = _simulated;
        _lastKeyStates[SimulatedKey] = new bool[_simulated.Model.KeyCount];
        ServiceLog.Info($"[streamdeck] simulated deck available ({_simulated.Model.Name}, serial={_simulated.Serial})");
        OnSurfaceConnected(_simulated);
    }

    /// <summary>
    /// Dev-tools bench hook: swaps the simulated deck to the given model,
    /// tearing down any previous simulated surface first (same cleanup path
    /// as a real unplug). Returns false without side effects for an
    /// unrecognized product id. Callable from an HTTP route thread
    /// concurrently with the tick thread; takes _lock itself. Registers the
    /// new surface immediately, so it appears in Surfaces/GET
    /// /streamdeck/decks without waiting for the next tick. In production the
    /// only caller is the localhost-only /streamdeck/dev/simulate route (a
    /// release web bundle exposes no UI to reach it); unit tests call it
    /// directly.
    /// </summary>
    public bool SetSimulatedModel(int productId)
    {
        var model = StreamDeckModels.ByProductId(productId);
        if (model is null)
        {
            return false;
        }
        lock (_lock)
        {
            RemoveSimulatedLocked();
            _simulated = new SimulatedStreamDeckSurface(model, $"sim-{model.ProductId:x4}");
            RegisterSimulatedIfNeeded();
        }
        return true;
    }

    /// <summary>Dev-tools bench hook: removes the simulated deck, if any. Same cleanup path as a real unplug.</summary>
    public void ClearSimulatedModel()
    {
        lock (_lock)
        {
            RemoveSimulatedLocked();
            _simulated = null;
        }
    }

    /// <summary>Drops all per-serial state a route can reach: nav, sleep/idle, held keys, and the monitoring and tile dedup caches. Test seam for suites that share one host across test methods.</summary>
    internal void ResetPerDeckStateForTests()
    {
        lock (_lock)
        {
            _folderPathsBySerial.Clear();
            _currentPageBySerial.Clear();
            _lastInputAt.Clear();
            _asleep.Clear();
            _sleptForLock.Clear();
            _brightnessRamps.Clear();
            _anyRampActive = false;
            _heldKeysBySerial.Clear();
            ClearDialStatesLocked();
            _activeHolds.Clear();
            _monitoringHistory.Clear();
            _monitoringLastHash.Clear();
            _monitoringLastPushedBytes.Clear();
            _tileBroadcastHash.Clear();
        }
    }

    /// <summary>
    /// Tears down the currently tracked simulated surface, if any: removes it
    /// from _surfaces and clears its serial-keyed nav/idle state, mirroring
    /// ReconcileHidSurfaces' disconnect path. Caller must hold _lock.
    /// </summary>
    private void RemoveSimulatedLocked()
    {
        if (!_surfaces.TryGetValue(SimulatedKey, out var existing))
        {
            return;
        }
        existing.Dispose();
        _surfaces.Remove(SimulatedKey);
        _lastKeyStates.Remove(SimulatedKey);
        _folderPathsBySerial.Remove(existing.Serial);
        _lastInputAt.Remove(existing.Serial);
        _asleep.Remove(existing.Serial);
        _sleptForLock.Remove(existing.Serial);
        CancelBrightnessRampLocked(existing.Serial);
        _currentPageBySerial.Remove(existing.Serial);
        _heldKeysBySerial.Remove(existing.Serial);
        RemoveDialStateForSerial(existing.Serial);
        RemoveAllHoldsForSerial(existing.Serial);
        RemoveMonitoringStateForSerial(existing.Serial);
        BroadcastDecksChanged(existing.Serial);
    }

    /// <summary>Test seam: true if folder-nav/last-input/sleep/page state is still tracked for this serial. Asserts SetSimulatedModel/ClearSimulatedModel do not leak entries across a swap.</summary>
    internal bool HasSerialState(string serial)
    {
        lock (_lock)
        {
            return _folderPathsBySerial.ContainsKey(serial) || _lastInputAt.ContainsKey(serial) || _asleep.ContainsKey(serial) || _currentPageBySerial.ContainsKey(serial)
                || _sleptForLock.Contains(serial) || _brightnessRamps.ContainsKey(serial);
        }
    }

    /// <summary>Test seam: snapshot of a monitoring key's history ring buffer, or null if no entry exists.</summary>
    internal IReadOnlyList<float>? MonitoringHistoryForTests(string serial, int page, string slotPath)
    {
        lock (_lock)
        {
            return _monitoringHistory.TryGetValue(BuildMonitoringKey(serial, page, slotPath), out var history) ? history.ToList() : null;
        }
    }

    /// <summary>Test seam: true if a last-pushed-hash entry exists for this monitoring key.</summary>
    internal bool HasMonitoringHashForTests(string serial, int page, string slotPath)
    {
        lock (_lock)
        {
            return _monitoringLastHash.ContainsKey(BuildMonitoringKey(serial, page, slotPath));
        }
    }

    /// <summary>Collection paths already reported as duplicates of a connected surface, so the warning is not repeated every tick.</summary>
    private readonly HashSet<string> _duplicateCollectionsLogged = new(StringComparer.Ordinal);

    private void ReconcileHidSurfaces()
    {
        var seenPaths = new HashSet<string>();
        var collectionPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var model in StreamDeckModels.All)
        {
            if (!_presence.UsbPresent(model.VendorId))
            {
                continue;
            }
            foreach (var info in _hid.Find(model.VendorId, model.ProductId))
            {
                if (!model.AcceptsCollection(info))
                {
                    continue;
                }
                seenPaths.Add(info.Path);
                collectionPaths.Add(info.Path);
                if (_surfaces.TryGetValue(info.Path, out var existing) && existing.IsConnected)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(info.Serial)
                    && _surfaces.Values.Any(s => s.IsConnected && s.Model == model && string.Equals(s.Serial, info.Serial, StringComparison.Ordinal)))
                {
                    if (_duplicateCollectionsLogged.Add(info.Path))
                    {
                        ServiceLog.Warn($"[streamdeck] ignoring a second {model.Name} collection with serial {info.Serial} ({info.Path})");
                    }
                    seenPaths.Remove(info.Path);
                    continue;
                }

                var surface = new HidStreamDeckSurface(_hid, model);
                if (model.OpenSettleMs > 0)
                {
                    surface.Ready += () => OnSurfaceReady(surface);
                }
                if (!surface.Connect(info))
                {
                    continue;
                }
                _surfaces[info.Path] = surface;
                _lastKeyStates[info.Path] = new bool[model.KeyCount];
                ServiceLog.Info($"[streamdeck] connected {model.Name} (serial={surface.Serial})");
                OnSurfaceConnected(surface);
                StartInputReader(info.Path, surface);
            }
        }

        _duplicateCollectionsLogged.RemoveWhere(path => !collectionPaths.Contains(path));

        foreach (var key in _surfaces.Keys.ToList())
        {
            if (key == SimulatedKey)
            {
                continue;
            }
            if (seenPaths.Contains(key) && _surfaces[key].IsConnected)
            {
                continue;
            }
            var serial = _surfaces[key].Serial;
            ServiceLog.Info($"[streamdeck] disconnected (serial={serial})");
            StopInputReader(key);
            _surfaces[key].Dispose();
            _surfaces.Remove(key);
            _lastKeyStates.Remove(key);
            _folderPathsBySerial.Remove(serial);
            _lastInputAt.Remove(serial);
            _asleep.Remove(serial);
            _sleptForLock.Remove(serial);
            CancelBrightnessRampLocked(serial);
            _currentPageBySerial.Remove(serial);
            _heldKeysBySerial.Remove(serial);
            RemoveDialStateForSerial(serial);
            RemoveAllHoldsForSerial(serial);
            RemoveMonitoringStateForSerial(serial);
            BroadcastDecksChanged(serial);
        }
    }

    /// <summary>A surface that waits out an open settle delay accepts commands now: apply brightness and repaint everything the earlier push could not write.</summary>
    private void OnSurfaceReady(HidStreamDeckSurface surface)
    {
        lock (_lock)
        {
            if (!_surfaces.ContainsValue(surface) || !surface.IsConnected)
            {
                return;
            }
            try
            {
                if (_asleep.TryGetValue(surface.Serial, out var asleep) && asleep)
                {
                    surface.SetBrightness(0);
                }
                else
                {
                    ApplyPersistedBrightness(surface);
                }
                PushCurrentView(surface, viewChanged: true);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[streamdeck] ready repaint failed serial={surface.Serial}: {ex.Message}");
            }
        }
    }

    /// <summary>Starts the dedicated blocking-read thread for a newly connected real HID surface. No-op if one is already running for this key.</summary>
    private void StartInputReader(string key, IStreamDeckSurface surface)
    {
        if (_inputReaders.ContainsKey(key))
        {
            return;
        }
        _inputReaders[key] = new StreamDeckInputReader(_hid, key, surface.Model, input => OnInputReport(key, input));
    }

    /// <summary>Signals a surface's dedicated reader thread to stop. Non-blocking; see StreamDeckInputReader.Dispose.</summary>
    private void StopInputReader(string key)
    {
        if (_inputReaders.Remove(key, out var reader))
        {
            reader.Dispose();
        }
    }

    /// <summary>Applies persisted brightness (or black, mid-lock), resets folder nav to root, and pushes the root view's cached images.</summary>
    private void OnSurfaceConnected(IStreamDeckSurface surface)
    {
        // Plugged in (or re-enumerated) mid-lock: join the lock as a deck
        // present at the transition did, unless input at the lock screen
        // currently has the others up.
        var joinsLock = _lockHold && SleepsWhenLocked(surface.Serial);
        var blankNow = joinsLock && _lockWakeDeadline is null;
        if (blankNow)
        {
            surface.SetBrightness(0);
        }
        else
        {
            ApplyPersistedBrightness(surface);
        }

        _store.Update(s =>
        {
            if (!s.StreamDeck.Decks.TryGetValue(surface.Serial, out var persisted))
            {
                persisted = new PhysicalDeckSettings();
                s.StreamDeck.Decks[surface.Serial] = persisted;
            }
            persisted.ProductId = surface.Model.ProductId;

            // A deck seen for the first time since schema v18 has no
            // instance row yet (the migration only hoists pre-v18 decks);
            // join the first host-wide preset, or seed a fresh one at this
            // deck's own grid when none exist.
            var instanceId = DeckInstanceResolver.PhysicalInstanceId(surface.Serial);
            if (!s.StreamDeck.Instances.ContainsKey(instanceId))
            {
                var presetId = s.StreamDeck.Presets.Count > 0 ? s.StreamDeck.Presets[0].Id : null;
                if (presetId is null)
                {
                    var preset = new DeckPreset
                    {
                        Id = DeckModesMigration.NewPresetId(),
                        Name = DeckModesMigration.UniqueName(s.StreamDeck.Presets, "Deck", surface.Model.Name),
                        Cols = surface.Model.Columns,
                        Rows = surface.Model.Rows,
                        Deck = DeckConfigNavigation.EmptyConfig(),
                    };
                    s.StreamDeck.Presets.Add(preset);
                    presetId = preset.Id;
                }
                s.StreamDeck.Instances[instanceId] = new DeckInstance { Mode = "custom", ActivePresetId = presetId };
            }
        });

        _lastInputAt[surface.Serial] = _clock.GetUtcNow();
        _asleep[surface.Serial] = blankNow;
        if (joinsLock)
        {
            _sleptForLock.Add(surface.Serial);
            SetLockInputWatch(true);
        }
        _folderPathsBySerial[surface.Serial] = new List<int>();
        _currentPageBySerial[surface.Serial] = 0;
        RemoveDialStateForSerial(surface.Serial);
        PushCurrentView(surface, viewChanged: true);
        BroadcastDecksChanged(surface.Serial);
    }

    /// <summary>Pushes the persisted (or default) brightness to a surface. Shared by connect and sleep-after wake.</summary>
    private void ApplyPersistedBrightness(IStreamDeckSurface surface)
    {
        var settings = _store.Load().StreamDeck;
        var brightness = settings.Decks.TryGetValue(surface.Serial, out var deck)
            ? deck.Brightness
            : PhysicalDeckSettings.DefaultBrightness;
        surface.SetBrightness(brightness);
    }

    /// <summary>
    /// Drains every queued synthetic press transition for the shared
    /// simulated deck. Only SimulatedStreamDeckSurface goes through the
    /// tick: it has no HID handle for a dedicated reader, and its
    /// ReadInput never blocks. Draining the whole queue (not one poll)
    /// ensures a press and release within one tick both dispatch, instead
    /// of the tick sampling only the latest state and dropping a
    /// sub-tick transition.
    /// </summary>
    private void PumpSimulatedInput()
    {
        if (!_surfaces.TryGetValue(SimulatedKey, out var surface) || !surface.IsConnected)
        {
            return;
        }
        StreamDeckInput? input;
        while ((input = surface.ReadInput(0)) is not null)
        {
            DispatchInput(SimulatedKey, surface, input);
        }
    }

    /// <summary>
    /// Blanks the display of any connected deck whose SleepAfterSeconds has
    /// elapsed with no key input since _lastInputAt. Runs once per tick, so
    /// idle detection resolves within one TickMs of the configured threshold;
    /// a deck already marked asleep is skipped so it is blanked only once per
    /// idle period. HandleKeyDown clears the flag and restores brightness on
    /// the next key press.
    /// </summary>
    private void ApplySleepAfterIdle()
    {
        var settings = _store.Load().StreamDeck;
        var now = _clock.GetUtcNow();
        foreach (var surface in _surfaces.Values)
        {
            if (!surface.IsConnected)
            {
                continue;
            }
            if (!settings.Decks.TryGetValue(surface.Serial, out var deck) || deck.SleepAfterSeconds <= 0)
            {
                continue;
            }
            if (_asleep.TryGetValue(surface.Serial, out var alreadyAsleep) && alreadyAsleep)
            {
                continue;
            }
            if (!_lastInputAt.TryGetValue(surface.Serial, out var lastInput) ||
                now - lastInput < TimeSpan.FromSeconds(deck.SleepAfterSeconds))
            {
                continue;
            }
            CancelBrightnessRampLocked(surface.Serial);
            surface.SetBrightness(0);
            _asleep[surface.Serial] = true;
            SyncAuxLightsLocked(surface);
            ServiceLog.Info($"[streamdeck] deck asleep after {deck.SleepAfterSeconds}s idle (serial={surface.Serial})");
        }
    }

    /// <summary>Restores persisted brightness and clears the sleep-after flag if this deck was blanked. No-op otherwise. A deck blanked for the session lock takes the lock-screen input path instead (fade-in plus the idle window).</summary>
    private void WakeIfAsleep(IStreamDeckSurface surface)
    {
        if (_lockHold && _sleptForLock.Contains(surface.Serial))
        {
            OnLockScreenInputLocked();
            return;
        }
        if (!_asleep.TryGetValue(surface.Serial, out var asleep) || !asleep)
        {
            return;
        }
        _asleep[surface.Serial] = false;
        ApplyPersistedBrightness(surface);
        SyncAuxLightsLocked(surface);
        ServiceLog.Info($"[streamdeck] deck woken by key input (serial={surface.Serial})");
    }

    /// <summary>
    /// Session lock transition from SessionLockListener (already off the OS
    /// callback thread). Lock fades every connected deck with SleepWhenLocked
    /// to black on the lighting's own lock ramp; unlock fades back whatever
    /// this blanked. Public so tests drive it without a listener.
    /// </summary>
    public void OnSessionLockChanged(bool locked)
    {
        bool? arm = null;
        lock (_lock)
        {
            _lockWakeDeadline = null;
            if (locked)
            {
                _lockHold = true;
                foreach (var surface in _surfaces.Values)
                {
                    if (!surface.IsConnected || !SleepsWhenLocked(surface.Serial))
                    {
                        continue;
                    }
                    _sleptForLock.Add(surface.Serial);
                    // Already dark from sleep-after: nothing to fade, but it is
                    // still ours to restore on unlock.
                    if (_asleep.TryGetValue(surface.Serial, out var asleep) && asleep)
                    {
                        continue;
                    }
                    _asleep[surface.Serial] = true;
                    BeginBrightnessRampLocked(surface, 0, SleepBlackoutCoordinator.LockFadeDuration);
                }
                if (_sleptForLock.Count > 0)
                {
                    arm = true;
                    ServiceLog.Info($"[streamdeck] session locked; fading {_sleptForLock.Count} deck(s) out over {(int)SleepBlackoutCoordinator.LockFadeDuration.TotalMilliseconds}ms");
                }
            }
            else
            {
                _lockHold = false;
                // Unconditional: the deck that armed the poll may have
                // unplugged mid-lock, emptying the set.
                arm = false;
                var restored = RestoreLockSleptDecksLocked();
                if (restored > 0)
                {
                    ServiceLog.Info($"[streamdeck] session unlocked; {restored} deck(s) fading back in");
                }
                _sleptForLock.Clear();
            }
        }
        if (arm is bool enabled)
        {
            SetLockInputWatch(enabled);
        }
    }

    /// <summary>
    /// Input at the lock screen (the helper's poll, forwarded by the Windows
    /// tray wiring). Fades lock-slept decks back in and opens the idle window
    /// after which they go dark again; every further input refreshes it.
    /// </summary>
    public void OnLockScreenInput()
    {
        lock (_lock)
        {
            OnLockScreenInputLocked();
        }
    }

    /// <summary>Caller must hold _lock. Shared by the helper's input report and a press on the deck itself.</summary>
    private void OnLockScreenInputLocked()
    {
        if (!_lockHold || _sleptForLock.Count == 0)
        {
            return;
        }
        var now = _clock.GetUtcNow();
        _lockWakeDeadline = now + SleepBlackoutCoordinator.DefaultLockWakeTimeout;
        var woke = 0;
        foreach (var serial in _sleptForLock)
        {
            var surface = FindBySerialLocked(serial);
            if (surface is null || !surface.IsConnected)
            {
                continue;
            }
            // Someone is at the machine: the sleep-after idle clock restarts
            // too, or its next tick cuts the deck the fade-in is lighting.
            _lastInputAt[serial] = now;
            if (!_asleep.TryGetValue(serial, out var asleep) || !asleep)
            {
                continue;
            }
            _asleep[serial] = false;
            BeginBrightnessRampLocked(surface, PersistedBrightness(serial), SleepBlackoutCoordinator.UnlockFadeDuration);
            woke++;
        }
        if (woke > 0)
        {
            ServiceLog.Info($"[streamdeck] input at the lock screen; {woke} deck(s) fading in over {(int)SleepBlackoutCoordinator.UnlockFadeDuration.TotalMilliseconds}ms");
        }
    }

    /// <summary>
    /// Once per tick: the lock-screen idle window elapsed with no further
    /// input, so lock-slept decks that input brought up go dark again. Only
    /// while the session is still locked; unlock clears the deadline.
    /// </summary>
    private void ApplyLockWakeExpiry()
    {
        if (!_lockHold || _lockWakeDeadline is not DateTimeOffset deadline || _clock.GetUtcNow() < deadline)
        {
            return;
        }
        _lockWakeDeadline = null;
        var darkened = 0;
        foreach (var serial in _sleptForLock)
        {
            var surface = FindBySerialLocked(serial);
            if (surface is null || !surface.IsConnected)
            {
                continue;
            }
            if (_asleep.TryGetValue(serial, out var asleep) && asleep)
            {
                continue;
            }
            _asleep[serial] = true;
            BeginBrightnessRampLocked(surface, 0, SleepBlackoutCoordinator.LockFadeDuration);
            darkened++;
        }
        if (darkened > 0)
        {
            ServiceLog.Info($"[streamdeck] lock-screen idle window elapsed; {darkened} deck(s) fading out");
        }
    }

    /// <summary>Caller must hold _lock. Fades lock-slept decks still dark back to persisted and returns how many; one input already lit is skipped, since a fresh ramp starts from black.</summary>
    private int RestoreLockSleptDecksLocked()
    {
        var now = _clock.GetUtcNow();
        var restored = 0;
        foreach (var serial in _sleptForLock)
        {
            var surface = FindBySerialLocked(serial);
            if (surface is null || !surface.IsConnected)
            {
                continue;
            }
            _lastInputAt[serial] = now;
            if (!_asleep.TryGetValue(serial, out var asleep) || !asleep)
            {
                continue;
            }
            _asleep[serial] = false;
            BeginBrightnessRampLocked(surface, PersistedBrightness(serial), SleepBlackoutCoordinator.UnlockFadeDuration);
            restored++;
        }
        return restored;
    }

    private bool SleepsWhenLocked(string serial) =>
        !_store.Load().StreamDeck.Decks.TryGetValue(serial, out var deck) || deck.SleepWhenLocked;

    private int PersistedBrightness(string serial) =>
        _store.Load().StreamDeck.Decks.TryGetValue(serial, out var deck) ? deck.Brightness : PhysicalDeckSettings.DefaultBrightness;

    /// <summary>Starts (or retargets) a brightness ramp, picking up from the level an in-flight ramp last sent. Callers only ramp a lit deck to black or a dark deck up, so with no ramp running the start level is the other endpoint. Caller must hold _lock; the animation loop steps it.</summary>
    private void BeginBrightnessRampLocked(IStreamDeckSurface surface, int to, TimeSpan duration)
    {
        var serial = surface.Serial;
        var from = _brightnessRamps.TryGetValue(serial, out var running)
            ? running.LastSent
            : to == 0 ? PersistedBrightness(serial) : 0;
        SyncAuxLightsLocked(surface);
        if (from == to)
        {
            _brightnessRamps.Remove(serial);
            surface.SetBrightness(to);
            _anyRampActive = _brightnessRamps.Count > 0;
            return;
        }
        _brightnessRamps[serial] = new BrightnessRamp
        {
            From = from,
            To = to,
            StartedAt = _clock.GetUtcNow(),
            Duration = duration,
            LastSent = from,
        };
        _anyRampActive = true;
    }

    /// <summary>
    /// One frame of every in-flight brightness ramp: pushes the level the
    /// clock says the ramp is at whenever that rounds to a new percent, and
    /// drops the ramp once it lands. Public so tests step it with a manual
    /// clock, like AnimateHolds. A ramp whose surface has vanished is dropped.
    /// </summary>
    public void AnimateBrightnessRamps()
    {
        lock (_lock)
        {
            if (_brightnessRamps.Count == 0)
            {
                _anyRampActive = false;
                return;
            }
            var now = _clock.GetUtcNow();
            foreach (var serial in _brightnessRamps.Keys.ToList())
            {
                var ramp = _brightnessRamps[serial];
                var surface = FindBySerialLocked(serial);
                if (surface is null || !surface.IsConnected)
                {
                    _brightnessRamps.Remove(serial);
                    continue;
                }
                var fraction = Math.Clamp((now - ramp.StartedAt).TotalMilliseconds / ramp.Duration.TotalMilliseconds, 0.0, 1.0);
                var level = (int)Math.Round(ramp.From + (ramp.To - ramp.From) * fraction);
                if (level != ramp.LastSent)
                {
                    surface.SetBrightness(level);
                    ramp.LastSent = level;
                }
                if (fraction >= 1.0)
                {
                    _brightnessRamps.Remove(serial);
                }
            }
            _anyRampActive = _brightnessRamps.Count > 0;
        }
    }

    /// <summary>Caller must hold _lock. Drops any ramp in flight for a serial so a direct brightness write is not overwritten on the next frame.</summary>
    private void CancelBrightnessRampLocked(string serial)
    {
        if (_brightnessRamps.Remove(serial))
        {
            _anyRampActive = _brightnessRamps.Count > 0;
        }
    }

    private void SetLockInputWatch(bool enabled)
    {
        try { LockInputWatch?.Invoke(enabled); }
        catch (Exception ex)
        {
            ServiceLog.Info($"[streamdeck] lock input watch {(enabled ? "arm" : "disarm")} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Diffs a decoded key-state snapshot against the last known state for
    /// this surface and dispatches any newly-pressed key. Caller must hold
    /// _lock.
    /// </summary>
    private void ProcessKeyStates(string key, IStreamDeckSurface surface, bool[] states)
    {
        _lastInputAt[surface.Serial] = _clock.GetUtcNow();
        if (!_lastKeyStates.TryGetValue(key, out var last) || last.Length != states.Length)
        {
            last = new bool[states.Length];
            _lastKeyStates[key] = last;
        }
        for (var i = 0; i < states.Length; i++)
        {
            if (states[i] == last[i])
            {
                continue;
            }
            ServiceLog.Info($"[streamdeck] key {(states[i] ? "down" : "up")} serial={surface.Serial} index={i}");
            if (states[i])
            {
                HandleKeyDown(surface, i);
            }
            else
            {
                HandleKeyUp(surface, i);
            }
        }
        states.CopyTo(last, 0);
    }

    /// <summary>
    /// Callback for a real HID surface's dedicated StreamDeckInputReader,
    /// invoked from that surface's own read thread. Acquires _lock itself
    /// (unlike the tick-driven helpers, which assume it is already held) and
    /// never runs while a blocking wire read is pending.
    /// </summary>
    private void OnInputReport(string key, StreamDeckInput input)
    {
        lock (_lock)
        {
            if (!_surfaces.TryGetValue(key, out var surface))
            {
                return;
            }
            DispatchInput(key, surface, input);
        }
    }

    private void HandleKeyDown(IStreamDeckSurface surface, int physicalIndex)
    {
        WakeIfAsleep(surface);

        if (IsRecentAppsMode(surface.Serial))
        {
            HandleRecentAppsKeyDown(surface, physicalIndex);
            return;
        }

        var serial = surface.Serial;
        var page = GetCurrentPageLocked(serial);
        if (!_folderPathsBySerial.TryGetValue(serial, out var folderPath))
        {
            folderPath = new List<int>();
            _folderPathsBySerial[serial] = folderPath;
        }
        var inFolder = folderPath.Count > 0;

        if (inFolder && physicalIndex == 0)
        {
            var popped = new List<int>(folderPath);
            popped.RemoveAt(popped.Count - 1);
            _folderPathsBySerial[serial] = popped;
            PushCurrentView(surface, viewChanged: true);
            BroadcastNav(serial, page, popped);
            return;
        }

        var slotIndex = inFolder ? physicalIndex - 1 : physicalIndex;
        var config = LoadConfig(serial);
        var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
        if (view is null || slotIndex < 0)
        {
            return;
        }

        // A blank (off) key - a key past the configured slots, or an empty slot
        // with no action, folder, or color (IsBlankOffSlot, the same keys that
        // render off) - starts a hold-to-edit instead of the no-op a press on
        // nothing used to be. A key with an action, folder, or decorative color
        // keeps its existing press behavior (so a colored key restores its fill
        // on release rather than being stranded on the ring frame).
        var slot = slotIndex < view.Count ? view[slotIndex] : null;
        if (slot is null || IsBlankOffSlot(slot))
        {
            StartHoldEdit(surface, physicalIndex, page, folderPath, slotIndex);
            return;
        }

        HandleSlotAction(serial, config, page, folderPath, slotIndex, slot);
        HandlePressVisual(surface, physicalIndex, page, folderPath, slotIndex, slot);
    }

    /// <summary>
    /// Recent Apps mode key press: nav keys page the tracked view (no folder
    /// concept in this mode), a press on the focused app is a no-op, and any
    /// other app key dispatches through RecentAppsActivator off this thread -
    /// never through HandleSlotAction/_executor, since this mode's DeckSlot
    /// shape is render-only. No hold-to-edit: a blank filler key is simply
    /// inert.
    /// </summary>
    private void HandleRecentAppsKeyDown(IStreamDeckSurface surface, int physicalIndex)
    {
        var serial = surface.Serial;
        var pages = RecentAppsPagesLocked(serial, surface.Model.Columns, surface.Model.Rows);
        var pageCount = Math.Max(pages.Count, 1);
        var page = Math.Clamp(GetCurrentPageLocked(serial), 0, pageCount - 1);
        var keys = page < pages.Count ? pages[page] : new List<Nexus.Service.Deck.RecentKey>();
        if (physicalIndex < 0 || physicalIndex >= keys.Count)
        {
            return;
        }
        var key = keys[physicalIndex];

        if (key.Kind is "navNext" or "navPrev")
        {
            _currentPageBySerial[serial] = Math.Clamp(page + (key.Kind == "navNext" ? 1 : -1), 0, pageCount - 1);
            PushRecentAppsView(surface, viewChanged: true);
            BroadcastNav(serial, _currentPageBySerial[serial], new List<int>());
            return;
        }
        if (key.Kind != "app" || key.ProcessKey is null)
        {
            return;
        }

        MarkKeyHeld(serial, physicalIndex);
        PushRecentAppKeyPressedVariant(surface, physicalIndex, key);

        if (key.Focused || _recentAppsActivator is null)
        {
            return;
        }

        var ring = _recentAppsState?.RingSnapshot() ?? new List<RecentApp>();
        var entry = ring.Find(a => a.ProcessKey == key.ProcessKey) ?? new RecentApp
        {
            ProcessKey = key.ProcessKey,
            Name = key.Name ?? key.ProcessKey,
            ShortcutId = key.ShortcutId,
            ExePath = key.ExePath,
        };
        var activator = _recentAppsActivator;
        LastDispatchTask = Task.Run(async () =>
        {
            try
            {
                await activator.ActivateAsync(entry).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[streamdeck] recent-apps activation crashed serial={serial} key={physicalIndex}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Pressed-inset feedback for a Recent Apps key (parity with
    /// HandlePressVisual's static-key path, missing since this mode's launch).
    /// Re-renders from the key's own view state rather than a bytes cache -
    /// this mode has no per-key wire-bytes cache like monitoring's
    /// _monitoringLastPushedBytes - and folds Focused into the pressed-cache
    /// key since ComputeContentHash does not, so a focused/unfocused render of
    /// the same app never collide.
    /// </summary>
    private void PushRecentAppKeyPressedVariant(IStreamDeckSurface surface, int physicalIndex, Nexus.Service.Deck.RecentKey key)
    {
        var deck = _store.Load().StreamDeck.Decks.TryGetValue(surface.Serial, out var d) ? d : null;
        var slot = RecentKeyToSlot(key);
        var bytes = _keyRenderer.Render(slot, isToggleOn: false, surface.Model, deck?.Orientation ?? 0, selected: key.Focused);
        if (bytes is null)
        {
            return;
        }
        var hash = Nexus.Service.Rendering.DeckKeyRenderer.ComputeContentHash(slot, isToggleOn: false);
        var pressed = GetOrRenderPressedVariant($"{hash}|recent|{key.Focused}", bytes, surface.Model);
        if (pressed is not null)
        {
            surface.SetKeyImage(physicalIndex, pressed);
        }
    }

    /// <summary>
    /// Restores a physical key's un-pressed image on release, mirroring
    /// HandleKeyDown's resolution. Skipped for a key HandlePressVisual never
    /// marked held: the back key and a folder/page-nav key (their PushCurrentView
    /// call already gave instant visual feedback on the down edge, so there is
    /// nothing pressed to undo), and any key released without a prior down this
    /// worker saw (e.g. across a reconnect mid-hold).
    /// </summary>
    private void HandleKeyUp(IStreamDeckSurface surface, int physicalIndex)
    {
        var serial = surface.Serial;
        // Recent Apps mode has no config/folder view to resolve a slot from
        // (ResolveView below is the custom/appAware config tree), so a held key
        // there is restored by re-rendering the tracked view instead. Dropping
        // only this key's hash and pushing unforced repaints just the
        // released key, not every key on the page.
        if (IsRecentAppsMode(serial))
        {
            if (UnmarkKeyHeld(serial, physicalIndex))
            {
                _recentAppsLastHash.Remove($"{serial}:{physicalIndex}");
                PushRecentAppsView(surface, viewChanged: false);
            }
            return;
        }
        // Released before the hold-to-edit fired: drop the fill ring and go
        // back to blank. A hold that already fired is no longer tracked here
        // (AnimateHolds cleared it and blanked the key), so it falls through.
        if (TryEndHoldEdit(serial, physicalIndex))
        {
            surface.ClearKey(physicalIndex);
            return;
        }
        if (!UnmarkKeyHeld(serial, physicalIndex))
        {
            return;
        }

        var page = GetCurrentPageLocked(serial);
        var folderPath = _folderPathsBySerial.TryGetValue(serial, out var fp) ? fp : new List<int>();
        var inFolder = folderPath.Count > 0;
        if (inFolder && physicalIndex == 0)
        {
            return;
        }

        var slotIndex = inFolder ? physicalIndex - 1 : physicalIndex;
        var config = LoadConfig(serial);
        var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
        if (view is null || slotIndex < 0 || slotIndex >= view.Count)
        {
            return;
        }
        var slot = view[slotIndex];

        if (slot.Action?.Type == "monitoring")
        {
            var monitoringKey = BuildMonitoringKey(serial, page, DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex));
            if (_monitoringLastPushedBytes.TryGetValue(monitoringKey, out var originalBytes))
            {
                surface.SetKeyImage(physicalIndex, originalBytes);
            }
            ForceMonitoringKeyRefresh(serial, page, folderPath, slotIndex);
            return;
        }

        var deck = _store.Load().StreamDeck.Decks.TryGetValue(serial, out var d) ? d : null;
        var latchKey = BuildLatchKey(serial, folderPath, slotIndex);
        var isToggleOn = slot.Action?.Type == "toggle" && _executor.IsToggleOn(slot.Action.State, latchKey);
        var bytes = _keyRenderer.Render(slot, isToggleOn, surface.Model, deck?.Orientation ?? 0);
        if (bytes is not null)
        {
            surface.SetKeyImage(physicalIndex, bytes);
        }
        else
        {
            surface.ClearKey(physicalIndex);
        }
    }

    /// <summary>
    /// Physical push-in feedback (Elgato-software parity; the hardware has no
    /// built-in animation). Runs after HandleSlotAction so the fire-and-forget
    /// action dispatch (or a folder/page nav's own PushCurrentView) is never
    /// delayed by this method's image work. Skipped entirely for a
    /// folder/page-nav key, since PushCurrentView already repainted it with
    /// the new view - there is nothing on that key left to show pressed. A
    /// monitoring key is marked held (so RefreshMonitoringKeys skips it for
    /// the tick's duration) and gets a pressed inset rendered from
    /// _monitoringLastPushedBytes, its own last-rendered tile - silently
    /// skipped if the tile has never been rendered yet.
    /// </summary>
    private void HandlePressVisual(IStreamDeckSurface surface, int physicalIndex, int page, List<int> folderPath, int slotIndex, DeckSlot slot)
    {
        // Weather is display-only and its live tile is server-rendered straight
        // to the HID (no stored slot image), so the pressed-inset-from-slot-image
        // path below would push a blank inset and flash the key. Skip it, like
        // folder/page keys whose down edge already gave their own feedback.
        if (slot.Folder is not null || slot.Action?.Type is "page" or "weather")
        {
            return;
        }

        var serial = surface.Serial;
        MarkKeyHeld(serial, physicalIndex);
        if (slot.Action?.Type == "monitoring")
        {
            PushMonitoringPressedVariant(surface, physicalIndex, page, folderPath, slotIndex, slot);
            return;
        }

        var deck = _store.Load().StreamDeck.Decks.TryGetValue(serial, out var d) ? d : null;
        var latchKey = BuildLatchKey(serial, folderPath, slotIndex);
        var isToggleOn = slot.Action?.Type == "toggle" && _executor.IsToggleOn(slot.Action.State, latchKey);
        var numLock = _keyRenderer.NumLockFor(slot);
        var bytes = _keyRenderer.Render(slot, isToggleOn, surface.Model, deck?.Orientation ?? 0, selected: false, numLock);
        if (bytes is null)
        {
            return;
        }
        var hash = $"{Nexus.Service.Rendering.DeckKeyRenderer.ComputeContentHash(slot, isToggleOn)}|{numLock}";

        var pressed = GetOrRenderPressedVariant(hash, bytes, surface.Model);
        if (pressed is not null)
        {
            surface.SetKeyImage(physicalIndex, pressed);
        }
    }

    /// <summary>
    /// Renders and pushes a monitoring key's pressed inset from its own
    /// last-rendered tile. The pressed-cache key folds in a content hash
    /// (not just the monitoring key) since, unlike an uploaded image, a
    /// monitoring tile's bytes change every tick; falls back to hashing
    /// bytes on the spot when ForceMonitoringKeyRefresh has dropped the
    /// tracked hash (see _monitoringLastPushedBytes) rather than requiring
    /// both to be present.
    /// </summary>
    private void PushMonitoringPressedVariant(IStreamDeckSurface surface, int physicalIndex, int page, List<int> folderPath, int slotIndex, DeckSlot slot)
    {
        var monitoringKey = BuildMonitoringKey(surface.Serial, page, DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex));
        if (!_monitoringLastPushedBytes.TryGetValue(monitoringKey, out var bytes))
        {
            return;
        }
        var hash = _monitoringLastHash.TryGetValue(monitoringKey, out var trackedHash)
            ? trackedHash
            : ComputeFnv1aHash(bytes);

        var pressed = GetOrRenderPressedVariant($"{monitoringKey}:{hash:x8}", bytes, surface.Model);
        if (pressed is not null)
        {
            surface.SetKeyImage(physicalIndex, pressed);
        }
    }

    private void MarkKeyHeld(string serial, int physicalIndex)
    {
        if (!_heldKeysBySerial.TryGetValue(serial, out var held))
        {
            held = new HashSet<int>();
            _heldKeysBySerial[serial] = held;
        }
        held.Add(physicalIndex);
    }

    /// <summary>True (and clears the mark) only if this physical key was actually marked held by HandlePressVisual.</summary>
    private bool UnmarkKeyHeld(string serial, int physicalIndex) =>
        _heldKeysBySerial.TryGetValue(serial, out var held) && held.Remove(physicalIndex);

    private bool IsKeyHeld(string serial, int physicalIndex) =>
        _heldKeysBySerial.TryGetValue(serial, out var held) && held.Contains(physicalIndex);

    /// <summary>Drops the last-pushed hash for one monitoring key so the next RefreshMonitoringKeys tick repaints it even if the quantized reading is unchanged from before the hold suppressed it.</summary>
    private void ForceMonitoringKeyRefresh(string serial, int page, List<int> folderPath, int slotIndex)
    {
        var slotPath = DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex);
        _monitoringLastHash.Remove(BuildMonitoringKey(serial, page, slotPath));
    }

    /// <summary>An unassigned key: no action, no folder, and no explicit background color, so it renders off (blank black) rather than an uploaded fill. A color-only slot stays a decorative colored key.</summary>
    private static bool IsBlankOffSlot(DeckSlot slot) =>
        slot.Action is null && slot.Folder is null && string.IsNullOrEmpty(slot.Color);

    /// <summary>Covers a handful of distinct source images held in memory at once without unbounded growth; a cache miss just re-renders.</summary>
    private const int PressedImageCacheCapacity = 64;

    private readonly Dictionary<string, byte[]> _pressedImageCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _pressedImageLru = new();

    /// <summary>Renders (or returns the cached) pushed-in variant of a source key image, keyed by the source's content hash so a given upload is scaled/re-encoded at most once.</summary>
    private byte[]? GetOrRenderPressedVariant(string hash, byte[] sourceWireBytes, StreamDeckModel model)
    {
        if (_pressedImageCache.TryGetValue(hash, out var cached))
        {
            _pressedImageLru.Remove(hash);
            _pressedImageLru.AddLast(hash);
            return cached;
        }

        var rendered = RenderPressedVariant(sourceWireBytes, model);
        if (rendered is null)
        {
            return null;
        }

        _pressedImageCache[hash] = rendered;
        _pressedImageLru.AddLast(hash);
        if (_pressedImageCache.Count > PressedImageCacheCapacity)
        {
            var oldest = _pressedImageLru.First!.Value;
            _pressedImageLru.RemoveFirst();
            _pressedImageCache.Remove(oldest);
        }
        return rendered;
    }

    private static byte[]? RenderPressedVariant(byte[] wireBytes, StreamDeckModel model)
    {
        if (model.ImageFormat == StreamDeckImageFormat.None)
        {
            return null;
        }
        try
        {
            using var decoded = RenderKit.Decode(wireBytes);
            if (decoded is null)
            {
                return null;
            }
            using var pressed = PressedKeyRenderer.Render(decoded);
            return model.ImageFormat switch
            {
                StreamDeckImageFormat.Bmp => BmpEncoder.Encode(RenderKit.ToRgb24(pressed), pressed.Width, pressed.Height),
                StreamDeckImageFormat.Jpeg => RenderKit.EncodeJpeg(pressed),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[streamdeck] pressed-variant render failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resolves and simulates a press at a config slot path (test-press):
    /// same nav-or-dispatch decision as a real key press (HandleSlotAction),
    /// so a "page" action changes GetCurrentPage and a folder slot pushes
    /// folder nav exactly as pressing the physical key would. Uses the
    /// deck's current tracked page but the slot path's own folder indices,
    /// not the deck's live tracked folder - a test-press can target any
    /// configured slot regardless of what the physical keys currently show.
    /// Works even when the deck has no live surface (image push and the
    /// sleep wake are skipped then; nav/dispatch state still updates).
    /// Returns false when the path does not resolve to an action or folder
    /// slot.
    /// </summary>
    public bool SimulatePress(string serial, IReadOnlyList<int> indices, DeckConfig config)
    {
        lock (_lock)
        {
            if (indices.Count == 0)
            {
                return false;
            }
            var page = GetCurrentPageLocked(serial);
            var slot = DeckConfigNavigation.ResolveSlot(config, page, indices);
            if (slot is null || (slot.Action is null && slot.Folder is null))
            {
                return false;
            }
            var liveSurface = FindBySerialLocked(serial);
            if (liveSurface is not null)
            {
                WakeIfAsleep(liveSurface);
            }
            var folderPath = new List<int>(indices);
            var slotIndex = folderPath[^1];
            folderPath.RemoveAt(folderPath.Count - 1);
            HandleSlotAction(serial, config, page, folderPath, slotIndex, slot);
            return true;
        }
    }

    /// <summary>
    /// Given a slot already resolved at (page, folderPath, slotIndex),
    /// applies the same nav-or-dispatch decision a real key press makes: a
    /// folder slot pushes folder nav, a "page" action changes the tracked
    /// page, "pageIndicator" is display-only, and any other action
    /// dispatches to the executor off this thread (fire-and-forget, see
    /// LastDispatchTask). The live view is only re-pushed to hardware when a
    /// surface is actually connected for this serial. Caller must hold
    /// _lock. Shared by HandleKeyDown and SimulatePress.
    /// </summary>
    private void HandleSlotAction(string serial, DeckConfig config, int page, List<int> folderPath, int slotIndex, DeckSlot slot)
    {
        if (slot.Folder is not null)
        {
            var pushed = new List<int>(folderPath) { slotIndex };
            _folderPathsBySerial[serial] = pushed;
            var pushSurface = FindBySerialLocked(serial);
            if (pushSurface is not null)
            {
                PushCurrentView(pushSurface, viewChanged: true);
            }
            BroadcastNav(serial, page, pushed);
            return;
        }
        if (slot.Action is null)
        {
            return;
        }
        if (slot.Action.Type == "page")
        {
            HandlePageAction(serial, config, slot.Action);
            return;
        }
        if (slot.Action.Type == "pageIndicator")
        {
            return;
        }

        var action = slot.Action;
        var latchKey = BuildLatchKey(serial, folderPath, slotIndex);
        var folderPathSnapshot = new List<int>(folderPath);
        LastDispatchTask = Task.Run(async () =>
        {
            try
            {
                await _executor.ExecuteAsync(action, serial, slotIndex, latchKey, CancellationToken.None, keypadFollowsNumLock: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[streamdeck] key dispatch crashed serial={serial} key={slotIndex}: {ex.Message}");
            }
        });
        BroadcastPress(serial, folderPathSnapshot, slotIndex);
    }

    /// <summary>
    /// Applies a "page" slot's next/prev/goto op, clamped to the config's
    /// page range. Always resets folder nav to root and re-pushes the view -
    /// a page-nav press is always meant to land on that page's root, even
    /// when clamping leaves the page index unchanged (e.g. "prev" at page 0).
    /// </summary>
    private void HandlePageAction(string serial, DeckConfig config, DeckAction action)
    {
        var pageCount = Math.Max(config.Pages.Count, 1);
        var current = GetCurrentPageLocked(serial);
        var next = action.Op switch
        {
            "next" => current + 1,
            "prev" => current - 1,
            "goto" => action.Target ?? current,
            _ => current,
        };
        next = Math.Clamp(next, 0, pageCount - 1);
        _currentPageBySerial[serial] = next;
        _folderPathsBySerial[serial] = new List<int>();
        var surface = FindBySerialLocked(serial);
        if (surface is not null)
        {
            PushCurrentView(surface, viewChanged: true);
        }
        BroadcastNav(serial, next, new List<int>());
    }

    /// <summary>A weather slot visible on a connected, awake deck this tick.</summary>
    private readonly struct WeatherKeyRef
    {
        public readonly IStreamDeckSurface Surface;
        public readonly int KeyIndex;
        public readonly DeckSlot Slot;
        public readonly int Orientation;
        public readonly int Page;
        /// <summary>Page-relative slotPath (DeckConfigNavigation.BuildSlotPath), for the streamdeckTiles broadcast.</summary>
        public readonly string SlotPath;
        /// <summary>"{serial}:{page}:{slotPath}", the shared _tileBroadcastHash key - same format as MonitoringKeyRef.HistoryKey.</summary>
        public readonly string TileKey;

        public WeatherKeyRef(IStreamDeckSurface surface, int keyIndex, DeckSlot slot, int orientation, int page, string slotPath, string tileKey)
        {
            Surface = surface;
            KeyIndex = keyIndex;
            Slot = slot;
            Orientation = orientation;
            Page = page;
            SlotPath = slotPath;
            TileKey = tileKey;
        }
    }

    /// <summary>The Num Lock state the shown Num Lock-following keys were last repainted for. Guarded by _lock.</summary>
    private bool? _numLockPainted;

    private void OnNumLockChanged()
    {
        lock (_lock)
        {
            RefreshNumLockKeys();
        }
    }

    /// <summary>Reads Num Lock only while a key whose face follows it (Num Lock, a keypad digit or Decimal) is shown on an awake deck, and repaints those keys when the reading moves.</summary>
    private void RefreshNumLockKeys()
    {
        var numLock = _keyRenderer.NumLock;
        if (numLock is null)
        {
            return;
        }
        var settings = _store.Load().StreamDeck;
        var shown = new List<(IStreamDeckSurface Surface, int Key, DeckSlot Slot, int Orientation, int Page, string SlotPath)>();
        foreach (var surface in _surfaces.Values)
        {
            if (!surface.IsConnected || !surface.Model.HasKeyDisplays || (_asleep.TryGetValue(surface.Serial, out var asleep) && asleep) || IsRecentAppsMode(surface.Serial))
            {
                continue;
            }
            settings.Decks.TryGetValue(surface.Serial, out var deck);
            var config = DeckInstanceResolver.ResolveFittedConfig(
                settings, DeckInstanceResolver.PhysicalInstanceId(surface.Serial), surface.Model.Columns, surface.Model.Rows, DeckTargetKind.Physical, surface.Model.HasKeyDisplays, PageKeysOffFor(settings, surface.Serial, surface.Model));
            var page = ClampCurrentPageLocked(surface.Serial, config);
            var folderPath = _folderPathsBySerial.TryGetValue(surface.Serial, out var fp) ? fp : new List<int>();
            var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
            if (view is null)
            {
                continue;
            }
            var inFolder = folderPath.Count > 0;
            for (var key = inFolder ? 1 : 0; key < surface.Model.KeyCount; key++)
            {
                var slotIndex = inFolder ? key - 1 : key;
                if (slotIndex < view.Count && Nexus.Service.Rendering.DeckKeyRenderer.ShowsNumLock(view[slotIndex]))
                {
                    shown.Add((surface, key, view[slotIndex], deck?.Orientation ?? 0, page, DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex)));
                }
            }
        }

        numLock.SetDemand(shown.Count > 0);
        var current = numLock.Current;
        if (shown.Count == 0 || current == _numLockPainted)
        {
            return;
        }
        _numLockPainted = current;
        foreach (var (surface, key, slot, orientation, page, slotPath) in shown)
        {
            if (IsKeyHeld(surface.Serial, key))
            {
                continue;
            }
            var render = _keyRenderer.RenderWithPreview(slot, isToggleOn: false, surface.Model, orientation, selected: false, current);
            if (render.Wire is not null)
            {
                surface.SetKeyImage(key, render.Wire);
                BroadcastPreviewTile(surface.Serial, page, slotPath, render.PreviewJpeg);
            }
        }
    }

    /// <summary>
    /// Collects every visible weather key and renders a capped, round-robin
    /// subset over HID from the local weather cache. Tick() runs under
    /// _lock, so a live HTTP round trip is never awaited here - a stale or
    /// missing cache entry instead kicks off a detached background fetch and
    /// this tick renders nothing for that key until a snapshot lands. No-op
    /// when no weather provider is wired (e.g. a unit test fixture that never
    /// passes one).
    /// </summary>
    private void RefreshWeatherKeys()
    {
        if (_weather is null)
        {
            return;
        }

        var settings = _store.Load().StreamDeck;
        var visible = new List<WeatherKeyRef>();

        foreach (var surface in _surfaces.Values)
        {
            if (!surface.IsConnected)
            {
                continue;
            }
            if (_asleep.TryGetValue(surface.Serial, out var asleep) && asleep)
            {
                continue;
            }
            if (!settings.Decks.TryGetValue(surface.Serial, out var deck))
            {
                continue;
            }
            // Recent Apps has no preset/config axis of its own - the custom-mode
            // resolution below would clamp _currentPageBySerial to whatever
            // (usually empty) custom config this instance happens to carry,
            // stomping the page a recentApps press just set.
            if (IsRecentAppsMode(surface.Serial))
            {
                continue;
            }
            var config = DeckInstanceResolver.ResolveFittedConfig(
                settings, DeckInstanceResolver.PhysicalInstanceId(surface.Serial), surface.Model.Columns, surface.Model.Rows, DeckTargetKind.Physical, surface.Model.HasKeyDisplays, PageKeysOffFor(settings, surface.Serial, surface.Model));
            var page = ClampCurrentPageLocked(surface.Serial, config);
            var folderPath = _folderPathsBySerial.TryGetValue(surface.Serial, out var fp) ? fp : new List<int>();
            var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
            if (view is null)
            {
                continue;
            }

            var inFolder = folderPath.Count > 0;
            for (var key = 0; key < surface.Model.KeyCount; key++)
            {
                if (inFolder && key == 0)
                {
                    continue;
                }
                var slotIndex = inFolder ? key - 1 : key;
                if (slotIndex < 0 || slotIndex >= view.Count)
                {
                    continue;
                }
                var slot = view[slotIndex];
                if (slot.Action?.Type != "weather")
                {
                    continue;
                }
                var slotPath = DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex);
                visible.Add(new WeatherKeyRef(surface, key, slot, deck.Orientation, page, slotPath, $"{surface.Serial}:{page}:{slotPath}"));
            }
        }

        if (visible.Count == 0)
        {
            return;
        }

        var pushCount = Math.Min(WeatherPushCapPerTick, visible.Count);
        for (var i = 0; i < pushCount; i++)
        {
            var idx = (_weatherRoundRobinCursor + i) % visible.Count;
            PushWeatherKey(visible[idx]);
        }
        _weatherRoundRobinCursor = (_weatherRoundRobinCursor + pushCount) % visible.Count;
    }

    /// <summary>Matches OpenMeteoWeatherProvider's own cache-key convention: "auto" for the IP-geolocated path, "{lat},{lon}" for a manual location.</summary>
    private static string WeatherCacheKey(DeckAction action) =>
        action.Lat is not null && action.Lon is not null ? $"{action.Lat},{action.Lon}" : "auto";

    /// <summary>
    /// Renders and pushes one weather key from the local cache, kicking off
    /// a background refetch when the cached snapshot is stale or missing.
    /// Caller must hold _lock; the spawned fetch runs detached and only
    /// re-takes _lock afterward to clear its in-flight marker.
    /// </summary>
    private void PushWeatherKey(WeatherKeyRef key)
    {
        var action = key.Slot.Action!;
        var cacheKey = WeatherCacheKey(action);
        var stale = !_weatherFetchedAt.TryGetValue(cacheKey, out var fetchedAt) ||
            (_clock.GetUtcNow() - fetchedAt) >= WeatherRefreshInterval;

        if (stale && _weatherFetchInFlight.Add(cacheKey))
        {
            var lat = action.Lat;
            var lon = action.Lon;
            var city = action.City;
            var cc = action.Cc;
            _ = Task.Run(async () =>
            {
                try
                {
                    var fetched = await _weather!.GetCurrentAsync(lat, lon, city, cc).ConfigureAwait(false);
                    _weatherCache[cacheKey] = fetched;
                    _weatherFetchedAt[cacheKey] = _clock.GetUtcNow();
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[streamdeck] weather fetch failed: {ex.Message}");
                }
                finally
                {
                    lock (_lock)
                    {
                        _weatherFetchInFlight.Remove(cacheKey);
                    }
                }
            });
        }

        if (!_weatherCache.TryGetValue(cacheKey, out var snapshot))
        {
            return;
        }

        var input = BuildWeatherTileInput(snapshot, action, key.Slot);
        var (rendered, wireBytes) = RenderWeatherTile(input, key.Surface.Model, key.Orientation);
        using (rendered)
        {
            if (wireBytes is null)
            {
                return;
            }
            key.Surface.SetKeyImage(key.KeyIndex, wireBytes);

            if (!_hub.TopicHasSubscribers(PanelTopics.StreamDeckTiles))
            {
                return;
            }
            var hash = ComputeFnv1aHash(wireBytes);
            if (_tileBroadcastHash.TryGetValue(key.TileKey, out var lastHash) && lastHash == hash)
            {
                return;
            }
            _tileBroadcastHash[key.TileKey] = hash;
            BroadcastTile(key.Surface.Serial, key.Page, key.SlotPath, RenderKit.EncodeJpeg(rendered));
        }
    }

    private static WeatherTileInput BuildWeatherTileInput(WeatherSnapshot snapshot, DeckAction action, DeckSlot slot)
    {
        var unit = ResolveWeatherUnit(action.Units, snapshot.CountryCode);
        var temperature = unit == "F" ? snapshot.TemperatureF : snapshot.TemperatureC;
        // Degree only, no unit letter - matches nexus-web formatTemp so the key
        // reads the same as DeckWeatherCell (the C/F choice already selected the value).
        var temperatureText = temperature is null
            ? ""
            : $"{Math.Round(temperature.Value).ToString(CultureInfo.InvariantCulture)}°";
        return new WeatherTileInput
        {
            TemperatureText = temperatureText,
            LocationLabel = string.IsNullOrEmpty(action.City) ? snapshot.LocationLabel : action.City,
            WeatherCode = snapshot.WeatherCode,
            BackgroundColorHex = slot.Color,
        };
    }

    /// <summary>"auto" (or unset) picks Fahrenheit for the small set of Fahrenheit-default countries (FahrenheitCountryCodes), Celsius otherwise; "F"/"C" are explicit.</summary>
    private static string ResolveWeatherUnit(string? units, string countryCode) => units switch
    {
        "F" => "F",
        "C" => "C",
        _ => FahrenheitCountryCodes.Contains(countryCode) ? "F" : "C",
    };

    /// <summary>Renders a weather tile input once, mirroring RenderMonitoringTile: returns the rendered upright image (caller must dispose) plus this surface's wire bytes derived from it.</summary>
    private static (SKBitmap Rendered, byte[]? WireBytes) RenderWeatherTile(WeatherTileInput input, StreamDeckModel model, int orientation)
    {
        var rendered = WeatherTileRenderer.Render(input, model.KeyPixelSize);
        try
        {
            return (rendered, DeckWireImageEncoder.Encode(rendered, model, orientation));
        }
        catch
        {
            rendered.Dispose();
            throw;
        }
    }

    /// <summary>A monitoring slot visible on a connected, awake deck this tick.</summary>
    private readonly struct MonitoringKeyRef
    {
        public readonly IStreamDeckSurface Surface;
        public readonly int KeyIndex;
        public readonly string HistoryKey;
        public readonly DeckSlot Slot;
        public readonly int Orientation;
        public readonly int Page;
        /// <summary>Page-relative slotPath (DeckConfigNavigation.BuildSlotPath), for the streamdeckTiles broadcast.</summary>
        public readonly string SlotPath;

        public MonitoringKeyRef(IStreamDeckSurface surface, int keyIndex, string historyKey, DeckSlot slot, int orientation, int page, string slotPath)
        {
            Surface = surface;
            KeyIndex = keyIndex;
            HistoryKey = historyKey;
            Slot = slot;
            Orientation = orientation;
            Page = page;
            SlotPath = slotPath;
        }
    }

    /// <summary>
    /// Samples every visible monitoring key's sensor into its history buffer
    /// (cheap - a cached-snapshot read), then renders and pushes a capped,
    /// round-robin subset over HID (the expensive, rate-limited part).
    /// Skips a deck entirely while it is asleep/blanked - nothing is visible,
    /// so there is nothing to sample or push until the next wake.
    /// </summary>
    private void RefreshMonitoringKeys()
    {
        var snapshot = _store.Load();
        var settings = snapshot.StreamDeck;
        var tempUnit = snapshot.Units.MonitoringTempUnit;
        var numberFormat = snapshot.Units.NumberFormat;
        var wholeNumbers = snapshot.Units.MonitoringWholeNumbers == true;
        var visible = new List<MonitoringKeyRef>();

        foreach (var surface in _surfaces.Values)
        {
            if (!surface.IsConnected)
            {
                continue;
            }
            if (_asleep.TryGetValue(surface.Serial, out var asleep) && asleep)
            {
                continue;
            }
            if (!settings.Decks.TryGetValue(surface.Serial, out var deck))
            {
                continue;
            }
            // See the matching guard in RefreshWeatherKeys: Recent Apps has no
            // custom-mode page axis, so resolving one here would stomp the
            // page a recentApps nav press just set.
            if (IsRecentAppsMode(surface.Serial))
            {
                continue;
            }
            var config = DeckInstanceResolver.ResolveFittedConfig(
                settings, DeckInstanceResolver.PhysicalInstanceId(surface.Serial), surface.Model.Columns, surface.Model.Rows, DeckTargetKind.Physical, surface.Model.HasKeyDisplays, PageKeysOffFor(settings, surface.Serial, surface.Model));
            var page = ClampCurrentPageLocked(surface.Serial, config);
            var folderPath = _folderPathsBySerial.TryGetValue(surface.Serial, out var fp) ? fp : new List<int>();
            var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
            if (view is null)
            {
                continue;
            }

            var inFolder = folderPath.Count > 0;
            for (var key = 0; key < surface.Model.KeyCount; key++)
            {
                if (inFolder && key == 0)
                {
                    continue;
                }
                var slotIndex = inFolder ? key - 1 : key;
                if (slotIndex < 0 || slotIndex >= view.Count)
                {
                    continue;
                }
                var slot = view[slotIndex];
                if (slot.Action?.Type != "monitoring")
                {
                    continue;
                }
                var slotPath = DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex);
                var historyKey = BuildMonitoringKey(surface.Serial, page, slotPath);
                if (_monitoringPaintedThisTick.Contains(historyKey))
                {
                    // A PushCurrentView call earlier in this same Tick()
                    // already sampled and pushed this key (a connect or a
                    // simulated-deck nav both run inside Tick()); sampling it
                    // again here would add a second sample within the same
                    // instant, which changes a history-length-sensitive
                    // style's rendered pixels even though the reading has
                    // not changed and forces a redundant re-push.
                    continue;
                }
                visible.Add(new MonitoringKeyRef(surface, key, historyKey, slot, deck.Orientation, page, slotPath));
            }
        }

        var sources = GatherMonitoringSources(visible);

        var sampled = new HardwareSensor?[visible.Count];
        for (var i = 0; i < visible.Count; i++)
        {
            sampled[i] = SampleMonitoringHistory(visible[i], sources);
        }

        if (visible.Count == 0)
        {
            return;
        }

        var pushCount = Math.Min(MonitoringPushCapPerTick, visible.Count);
        for (var i = 0; i < pushCount; i++)
        {
            var idx = (_monitoringRoundRobinCursor + i) % visible.Count;
            PushMonitoringKey(visible[idx], sampled[idx], tempUnit, numberFormat, wholeNumbers);
        }
        _monitoringRoundRobinCursor = (_monitoringRoundRobinCursor + pushCount) % visible.Count;
    }

    /// <summary>
    /// Gathers the sensor sources one batch of monitoring keys needs beyond
    /// ISensorProvider's cheap path. GetSensorExtras rebuilds every
    /// battery/NIC/DIMM/PSU component on each call, so it runs at most once
    /// per batch and only when a key actually asks for an extras-backed
    /// category. FPS is gated harder still - its sensors only exist while
    /// capture runs - so a pass that sees one records this worker's demand
    /// for Tick() to apply. A network key always gets the NIC-summed
    /// aggregate, empty included: nexus-web's tile resolves that same
    /// aggregate, so falling back to a per-adapter reading here would paint a
    /// number the touch tile shows as "--".
    /// </summary>
    private SensorSnapshotSources GatherMonitoringSources(List<MonitoringKeyRef> keys) =>
        GatherMonitoringSources(keys.Select(k => k.Slot.Action?.Category ?? ""));

    private SensorSnapshotSources GatherMonitoringSources(IEnumerable<string> categories)
    {
        var needExtras = false;
        var needFps = false;
        var needNetwork = false;
        // The only two categories that can hold a fan tach sensor.
        var needFanNames = false;
        var needHub = false;
        foreach (var category in categories)
        {
            needFanNames |= category is "motherboard" or "gpu";
            needHub |= Nexus.Service.Monitoring.HubCoolerSensors.UsesHubSensors(category);
            if (SensorSnapshotResolver.CategoryUsesExtras(category))
            {
                needExtras = true;
                needNetwork |= category == "network";
            }
            if (SensorSnapshotResolver.CategoryUsesFps(category))
            {
                needFps = true;
            }
        }

        if (needFps)
        {
            _monitoringFpsDemandThisTick = true;
        }

        var extras = needExtras ? _sensors.GetSensorExtras() : null;
        if (extras is not null && needHub) Nexus.Service.Monitoring.HubCoolerSensors.Merge(extras, _fans);
        return new SensorSnapshotSources(
            extras,
            needFps ? _fps?.GetComponent().Sensors : null,
            needNetwork && extras is not null ? SensorSnapshotResolver.BuildNicNetworkSensors(extras.Nics) : null,
            needFanNames ? FanHeaderNames() : null);
    }

    /// <summary>Fan provider injected; an optional ctor arg fails silently otherwise.</summary>
    internal bool FanHeaderRenamesWired => _fans is not null;

    /// <summary>
    /// The cooling page's fan-header renames, so a key shows the same name the deck editor
    /// picked it by. Null unless a key reads a category that can hold a fan, and the settings
    /// check short-circuits before any hardware read when nothing is renamed.
    /// </summary>
    private IReadOnlyDictionary<string, string>? FanHeaderNames()
    {
        if (_fans is null) return null;
        var fanNames = _store.Load().Cooling.FanNames;
        if (fanNames.Count == 0) return null;
        try { return FanSensorNames.BuildMap(_fans.GetFanChannels(), fanNames); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[streamdeck] fan header names skipped: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Does not append while the sensor is unresolved, so a sensor that
    /// disappears and later returns resumes its graph from the last real
    /// shape instead of dragging in a zero-trough; an empty buffer stays
    /// empty until the sensor first resolves.
    /// </summary>
    private HardwareSensor? SampleMonitoringHistory(MonitoringKeyRef key, SensorSnapshotSources sources)
    {
        var action = key.Slot.Action!;
        var sensor = SensorSnapshotResolver.ResolveOrDefault(
            _sensors, action.Category ?? "", action.Sensor ?? "", sources);
        if (sensor is null)
        {
            return null;
        }
        if (!_monitoringHistory.TryGetValue(key.HistoryKey, out var history))
        {
            history = new List<float>(MonitoringHistoryLength);
            _monitoringHistory[key.HistoryKey] = history;
        }
        history.Add(sensor.Value);
        if (history.Count > MonitoringHistoryLength)
        {
            history.RemoveAt(0);
        }
        return sensor;
    }

    /// <summary>Value text shown when the configured sensor id no longer resolves.</summary>
    private const string UnresolvedSensorValueText = "--";

    /// <summary>
    /// Builds the tile content for a monitoring key: name/value/history text
    /// resolved for the given sensor reading (or the unresolved placeholder
    /// shape when sensor is null), plus the slot's style/domain/title
    /// overrides. Name and ValueText mirror nexus-web's DeckMonitoringCell
    /// (DeckMonitoringFormat.ResolveLabel/ResolveValueText) so the physical
    /// key and the touch-panel tile read the same for the same sensor;
    /// tempUnit/numberFormat are the caller's single-snapshot read of
    /// Units.MonitoringTempUnit/NumberFormat, matching useUnitPrefs() on the
    /// web side. Shared by the pass-1 placeholder (sensor null) and the real
    /// render.
    /// </summary>
    private MonitoringTileInput BuildMonitoringTileInput(MonitoringKeyRef key, HardwareSensor? sensor, string tempUnit, string numberFormat, bool wholeNumbers)
    {
        var action = key.Slot.Action!;
        string name;
        string valueText;
        string sensorType;
        List<float> historyForRender;

        if (sensor is null)
        {
            name = "";
            valueText = UnresolvedSensorValueText;
            sensorType = "";
            historyForRender = new List<float>();
        }
        else
        {
            var history = _monitoringHistory.TryGetValue(key.HistoryKey, out var h) ? h : new List<float>();
            // Rounded coarser than raw sensor jitter, so a visually-unchanged
            // tile hashes the same and is not re-pushed over HID every tick.
            historyForRender = new List<float>(history.Count);
            foreach (var sample in history)
            {
                historyForRender.Add(MathF.Round(sample, 1));
            }
            name = DeckMonitoringFormat.ResolveLabel(action.Category, sensor.Name);
            valueText = DeckMonitoringFormat.ResolveValueText(sensor, tempUnit, numberFormat, wholeNumbers);
            sensorType = sensor.Type;
        }

        var title = key.Slot.Title;
        return new MonitoringTileInput
        {
            Name = name,
            LabelText = action.LabelText,
            ShowName = action.ShowName ?? true,
            ValueText = valueText,
            SensorType = sensorType,
            History = historyForRender,
            Style = MonitoringTileRenderer.ParseStyle(action.Style),
            Scale = action.Scale,
            Min = (float?)action.Min,
            Max = (float?)action.Max,
            AccentColorHex = action.Color,
            BackgroundColorHex = key.Slot.Color,
            TitleFont = title?.Font,
            TitleSize = title?.Size,
            TitleBold = title?.Bold ?? false,
            TitleItalic = title?.Italic ?? false,
            TitleColorHex = title?.Color,
        };
    }

    /// <summary>
    /// Renders a tile input once and returns both the rendered upright image
    /// (caller must dispose) and this surface's wire bytes (oriented,
    /// transformed, encoded) derived from it, or a null WireBytes when the
    /// encode fails or does not fit the model's wire length. The caller
    /// encodes the returned image directly for the streamdeckTiles broadcast
    /// so a tile is never rendered twice per key per tick.
    /// </summary>
    private static (SKBitmap Rendered, byte[]? WireBytes) RenderMonitoringTile(MonitoringTileInput input, StreamDeckModel model, int orientation)
    {
        var rendered = MonitoringTileRenderer.Render(input, model.KeyPixelSize);
        try
        {
            return (rendered, DeckWireImageEncoder.Encode(rendered, model, orientation));
        }
        catch
        {
            rendered.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Pushes the same unresolved-sensor placeholder BuildMonitoringTileInput
    /// renders for a null sensor - a background-filled tile honoring
    /// slot.Color, no name/value/history - as an immediate first-pass repaint
    /// on navigation, so a monitoring key never shows the previous view's
    /// pixels while the real tile's sensor sample + render (pass 2) is still
    /// pending. Called only for a real view change (PushCurrentView's
    /// viewChanged); a same-view config refresh skips it, since the key
    /// already shows correct pixels and blanking it would be the flash this
    /// method exists to avoid. Unconditional: no hash check, no
    /// _monitoringLastHash/_monitoringLastPushedBytes update - the very next
    /// PushMonitoringKey call for this same key overwrites both. Broadcasts
    /// the same placeholder frame on streamdeckTiles when subscribed, since
    /// it is what the hardware shows during pass 1 of a navigation.
    /// </summary>
    private void PushMonitoringPlaceholder(MonitoringKeyRef key, string tempUnit, string numberFormat, bool wholeNumbers)
    {
        if (IsKeyHeld(key.Surface.Serial, key.KeyIndex))
        {
            return;
        }
        var input = BuildMonitoringTileInput(key, sensor: null, tempUnit, numberFormat, wholeNumbers);
        var (rendered, wireBytes) = RenderMonitoringTile(input, key.Surface.Model, key.Orientation);
        using (rendered)
        {
            if (wireBytes is null)
            {
                return;
            }
            key.Surface.SetKeyImage(key.KeyIndex, wireBytes);
            if (_hub.TopicHasSubscribers(PanelTopics.StreamDeckTiles))
            {
                BroadcastTile(key.Surface.Serial, key.Page, key.SlotPath, RenderKit.EncodeJpeg(rendered));
            }
        }
    }

    /// <summary>
    /// Renders one monitoring key and pushes it to HID and/or streamdeckTiles
    /// independently, each gated by its own hash. The physical write is
    /// skipped when the encoded wire bytes hash the same as the last HID
    /// push (_monitoringLastHash) - quantizing the history before render is
    /// what makes that hash stable tick over tick for an unchanged reading.
    /// The broadcast is skipped when the wire bytes hash the same as the
    /// last broadcast (_tileBroadcastHash); PushCurrentView clears only that
    /// hash on a same-view refresh and OnStreamDeckTilesFirstSubscriber
    /// clears only that hash on a new subscriber, so either can force a
    /// re-broadcast without a redundant HID write, and neither hash forces
    /// the other's push. A sensor that no longer resolves renders a
    /// placeholder tile rather than being skipped, so a stale image from a
    /// previous view is not left on the key forever. Never touches
    /// ImageRefs/StreamDeckImageCache - monitoring frames change every tick
    /// and are pushed as in-memory bytes. Skips entirely (sampling already
    /// happened in SampleMonitoringHistory) while the key is physically
    /// held, so the tick never races HandlePressVisual/HandleKeyUp for the
    /// same pixels; ForceMonitoringKeyRefresh drops the last-pushed HID hash
    /// on release so the next tick repaints it regardless.
    /// </summary>
    private void PushMonitoringKey(MonitoringKeyRef key, HardwareSensor? sensor, string tempUnit, string numberFormat, bool wholeNumbers)
    {
        if (IsKeyHeld(key.Surface.Serial, key.KeyIndex))
        {
            return;
        }

        var input = BuildMonitoringTileInput(key, sensor, tempUnit, numberFormat, wholeNumbers);
        var (rendered, wireBytes) = RenderMonitoringTile(input, key.Surface.Model, key.Orientation);
        using (rendered)
        {
            if (wireBytes is null)
            {
                return;
            }

            var hash = ComputeFnv1aHash(wireBytes);
            var hidUnchanged = _monitoringLastHash.TryGetValue(key.HistoryKey, out var lastHidHash) && lastHidHash == hash;
            if (!hidUnchanged)
            {
                if (!key.Surface.SetKeyImage(key.KeyIndex, wireBytes))
                {
                    return;
                }
                _monitoringLastHash[key.HistoryKey] = hash;
                _monitoringLastPushedBytes[key.HistoryKey] = wireBytes;
            }

            if (!_hub.TopicHasSubscribers(PanelTopics.StreamDeckTiles))
            {
                return;
            }
            if (_tileBroadcastHash.TryGetValue(key.HistoryKey, out var lastBroadcastHash) && lastBroadcastHash == hash)
            {
                return;
            }
            _tileBroadcastHash[key.HistoryKey] = hash;
            BroadcastTile(key.Surface.Serial, key.Page, key.SlotPath, RenderKit.EncodeJpeg(rendered));
        }
    }

    /// <summary>32-bit FNV-1a, same algorithm HidStreamDeckSurface.StableIdFromPath uses - not cryptographic, only used for tick-to-tick change detection.</summary>
    private static uint ComputeFnv1aHash(byte[] bytes)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var b in bytes)
            {
                h ^= b;
                h *= 16777619;
            }
            return h;
        }
    }

    /// <summary>Page-qualified: BuildSlotPath alone is not unique across a deck's pages.</summary>
    private static string BuildMonitoringKey(string serial, int page, string slotPath) => $"{serial}:{page}:{slotPath}";

    private void RemoveMonitoringStateForSerial(string serial)
    {
        var prefix = serial + ":";
        foreach (var k in _monitoringHistory.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _monitoringHistory.Remove(k);
        }
        InvalidateMonitoringHashesForSerial(serial);
        InvalidateTileBroadcastHashesForSerial(serial);
        InvalidateRecentAppsHashesForSerial(serial);
        _recentAppsOrderBySerial.Remove(serial);
    }

    /// <summary>Drops last-pushed Recent Apps key hashes for this serial, so a disconnect/mode re-entry (or a real view change) never skips a repaint on a coincidental hash match left over from a previous session.</summary>
    private void InvalidateRecentAppsHashesForSerial(string serial)
    {
        var prefix = serial + ":";
        foreach (var k in _recentAppsLastHash.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _recentAppsLastHash.Remove(k);
        }
    }

    /// <summary>
    /// Drops last-pushed HID hashes for this serial so the next
    /// RefreshMonitoringKeys tick repaints every visible monitoring key even
    /// if its quantized reading is unchanged from before the view changed.
    /// Without this, a key that goes monitoring -&gt; non-monitoring -&gt;
    /// monitoring again across a nav change keeps whatever foreign image
    /// PushCurrentView (or the other page's monitoring render) last put on
    /// it, because the hash still matches. Called only for a real view
    /// change (PushCurrentView's viewChanged) - a same-view refresh leaves
    /// these intact so an unchanged tile is not re-pushed over HID.
    /// </summary>
    private void InvalidateMonitoringHashesForSerial(string serial)
    {
        var prefix = serial + ":";
        foreach (var k in _monitoringLastHash.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _monitoringLastHash.Remove(k);
            _monitoringLastPushedBytes.Remove(k);
        }
    }

    /// <summary>
    /// Drops last-broadcast tile hashes (monitoring and weather share
    /// _tileBroadcastHash) for this serial, so the next push re-broadcasts
    /// every visible tile on streamdeckTiles even when its own HID hash is
    /// unchanged. PushCurrentView calls this on every nav and every
    /// same-view refresh, since either can leave the editor's client-side
    /// frame cache needing a re-send (see RefreshView's callers). Weather's
    /// physical HID push has no hash gate to invalidate in the first place.
    /// </summary>
    private void InvalidateTileBroadcastHashesForSerial(string serial)
    {
        var prefix = serial + ":";
        foreach (var k in _tileBroadcastHash.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _tileBroadcastHash.Remove(k);
        }
    }

    /// <summary>
    /// Drops history/last-pushed-hash entries for this serial whose (page,
    /// slotPath) no longer resolves to a monitoring-typed slot in the given
    /// config, so a config edit that deletes or retypes a monitoring slot
    /// (or deletes a page) does not orphan its ring buffer while the deck
    /// stays connected. Caller must hold _lock.
    /// </summary>
    private void EvictOrphanedMonitoringEntriesForSerial(string serial, DeckConfig config)
    {
        var prefix = serial + ":";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in _monitoringHistory.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
            {
                keys.Add(k);
            }
        }
        foreach (var k in _monitoringLastHash.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
            {
                keys.Add(k);
            }
        }
        foreach (var key in keys)
        {
            if (MonitoringKeyStillResolves(config, key, prefix))
            {
                continue;
            }
            _monitoringHistory.Remove(key);
            _monitoringLastHash.Remove(key);
            _monitoringLastPushedBytes.Remove(key);
        }
    }

    /// <summary>Parses a "{serial}:{page}:{slotPath}" monitoring key (see BuildMonitoringKey) and resolves it against config.</summary>
    private static bool MonitoringKeyStillResolves(DeckConfig config, string historyKey, string serialPrefix)
    {
        var remainder = historyKey.AsSpan(serialPrefix.Length);
        var separator = remainder.IndexOf(':');
        if (separator < 0 || !int.TryParse(remainder[..separator], out var page))
        {
            return false;
        }
        var indices = DeckConfigNavigation.ParseSlotPath(remainder[(separator + 1)..].ToString());
        if (indices is null)
        {
            return false;
        }
        var slot = DeckConfigNavigation.ResolveSlot(config, page, indices);
        return slot?.Action?.Type == "monitoring";
    }

    /// <summary>True when the physical instance for serial is in Recent Apps mode - the only place this worker checks instance mode, since every other mode (custom, appAware) renders through the normal preset/FitToGrid path.</summary>
    private bool IsRecentAppsMode(string serial) =>
        Nexus.Service.Deck.DeckInstanceResolver.ResolveMode(_store.Load().StreamDeck, Nexus.Service.Deck.DeckInstanceResolver.PhysicalInstanceId(serial)) == "recentApps";

    /// <summary>
    /// Repaints every key of a deck's current view. viewChanged is true for
    /// a real navigation (SetNav, folder/page nav, connect) and false for a
    /// same-view config refresh (RefreshView). A real change invalidates
    /// every monitoring key's HID hash and lets pass 1 blank a monitoring
    /// slot's placeholder / a weather slot's key, so no key sits on a stale
    /// previous view's pixels. A refresh leaves monitoring/weather HID
    /// hashes and pixels untouched - each tile's own per-tick hash compare
    /// still catches a content change - while every leaf/toggle/folder/
    /// blank slot still repaints from its current config, since an edit to
    /// exactly that key is the common reason RefreshView was called. A
    /// same-view refresh can still land on a different view than the caller
    /// thought - a config edit deleting the currently tracked page or the
    /// folder being shown - and escalates to viewChanged=true below once
    /// that is detected, so the landing view gets the same treatment a real
    /// navigation would (deleting a middle page, which shifts other slots'
    /// indices without moving the tracked page number itself, is not
    /// detected here and is left to each tile's own per-tick hash compare).
    /// Either case clears the broadcast-only hash (_tileBroadcastHash) so
    /// the editor gets a fresh frame even when the physical pixels never
    /// changed - its own frame cache can be cleared client-side by undo/
    /// redo/reset/preset-delete.
    /// </summary>
    private void PushCurrentView(IStreamDeckSurface surface, bool viewChanged)
    {
        if (IsRecentAppsMode(surface.Serial))
        {
            PushRecentAppsView(surface, viewChanged);
            return;
        }

        var entryPage = GetCurrentPageLocked(surface.Serial);
        if (!_folderPathsBySerial.TryGetValue(surface.Serial, out var folderPath))
        {
            folderPath = new List<int>();
        }
        var snapshot = _store.Load();
        var settings = snapshot.StreamDeck;
        var tempUnit = snapshot.Units.MonitoringTempUnit;
        var numberFormat = snapshot.Units.NumberFormat;
        var wholeNumbers = snapshot.Units.MonitoringWholeNumbers == true;
        settings.Decks.TryGetValue(surface.Serial, out var deck);
        var config = DeckInstanceResolver.ResolveFittedConfig(
            settings, DeckInstanceResolver.PhysicalInstanceId(surface.Serial), surface.Model.Columns, surface.Model.Rows, DeckTargetKind.Physical, surface.Model.HasKeyDisplays, PageKeysOffFor(settings, surface.Serial, surface.Model));
        EvictOrphanedMonitoringEntriesForSerial(surface.Serial, config);
        var page = ClampCurrentPageLocked(surface.Serial, config);

        var view = DeckConfigNavigation.ResolveView(config, page, folderPath);
        var folderPathReset = false;
        if (view is null)
        {
            folderPath = new List<int>();
            _folderPathsBySerial[surface.Serial] = folderPath;
            view = DeckConfigNavigation.ResolveView(config, page, folderPath) ?? new List<DeckSlot>();
            folderPathReset = true;
        }

        var effectiveViewChanged = viewChanged || page != entryPage || folderPathReset;
        if (effectiveViewChanged)
        {
            InvalidateMonitoringHashesForSerial(surface.Serial);
        }
        InvalidateTileBroadcastHashesForSerial(surface.Serial);

        var inFolder = folderPath.Count > 0;
        var monitoringKeys = new List<MonitoringKeyRef>();

        // Pass 1: every key goes out immediately in key order. Static images
        // (or ClearKey) for leaf/toggle/folder slots always repaint, since a
        // same-view refresh is commonly an edit to exactly one of them. A
        // monitoring slot's empty placeholder and a weather slot's ClearKey
        // fire only on effectiveViewChanged - so the whole view goes clean
        // the instant a nav (or an escalated refresh) lands instead of
        // sitting on the previous view's pixels while pass 2 (below) samples
        // and renders. On a plain same-view refresh both are left untouched:
        // their current pixels are already correct, and weather has no
        // pass-2 repaint here to immediately replace a blank with - its
        // round-robin runs on the normal tick cadence.
        for (var key = 0; key < surface.Model.KeyCount; key++)
        {
            if (inFolder && key == 0)
            {
                PushBackKey(surface, deck);
                continue;
            }
            var slotIndex = inFolder ? key - 1 : key;
            var slot = slotIndex >= 0 && slotIndex < view.Count ? view[slotIndex] : null;
            if (slot is null)
            {
                surface.ClearKey(key);
                continue;
            }
            if (slot.Action?.Type == "monitoring")
            {
                var slotPath = DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex);
                var keyRef = new MonitoringKeyRef(surface, key, BuildMonitoringKey(surface.Serial, page, slotPath), slot, deck?.Orientation ?? 0, page, slotPath);
                if (effectiveViewChanged)
                {
                    PushMonitoringPlaceholder(keyRef, tempUnit, numberFormat, wholeNumbers);
                }
                monitoringKeys.Add(keyRef);
                continue;
            }
            if (slot.Action?.Type == "weather")
            {
                if (effectiveViewChanged)
                {
                    surface.ClearKey(key);
                }
                continue;
            }
            // An unassigned key renders off (black), matching the deck's own
            // firmware, instead of the category-default fill the editor uploads
            // for an empty slot.
            if (IsBlankOffSlot(slot))
            {
                surface.ClearKey(key);
                continue;
            }

            var latchKey = BuildLatchKey(surface.Serial, folderPath, slotIndex);
            var isToggleOn = slot.Action?.Type == "toggle" && _executor.IsToggleOn(slot.Action.State, latchKey);
            var render = _keyRenderer.RenderWithPreview(slot, isToggleOn, surface.Model, deck?.Orientation ?? 0);
            if (render.Wire is not null)
            {
                surface.SetKeyImage(key, render.Wire);
                BroadcastPreviewTile(surface.Serial, page, DeckConfigNavigation.BuildSlotPath(folderPath, slotIndex), render.PreviewJpeg);
            }
            else
            {
                surface.ClearKey(key);
            }
        }

        // Pass 2: sample and render the real monitoring content for every
        // still-visible monitoring key, regardless of effectiveViewChanged.
        // When true, pass 1 above already blanked every key here with its
        // placeholder and invalidated its HID hash, so PushMonitoringKey
        // always repaints. When false, the key's pixels are already correct,
        // so PushMonitoringKey's own hash compare decides whether a physical
        // write is needed - the sample still always happens so history stays
        // continuous.
        var sources = GatherMonitoringSources(monitoringKeys);
        foreach (var keyRef in monitoringKeys)
        {
            var sensor = SampleMonitoringHistory(keyRef, sources);
            PushMonitoringKey(keyRef, sensor, tempUnit, numberFormat, wholeNumbers);
            _monitoringPaintedThisTick.Add(keyRef.HistoryKey);
        }

        PushScreens(surface, effectiveViewChanged);
    }

    private void PushBackKey(IStreamDeckSurface surface, PhysicalDeckSettings? deck)
    {
        var bytes = _keyRenderer.RenderBackKey(surface.Model, deck?.Orientation ?? 0);
        if (bytes is not null)
        {
            surface.SetKeyImage(0, bytes);
        }
        else
        {
            surface.ClearKey(0);
        }
    }

    /// <summary>
    /// Renders and pushes the current Recent Apps page for a physical deck in
    /// recentApps mode: the ring (persisted) plus the in-memory focused
    /// process key laid out via RecentAppsPagesLocked, one key per
    /// physical index, no folder concept. The tracked page (_currentPageBySerial,
    /// shared with custom mode - a mode switch always resets nav to 0 first)
    /// clamps to the view's own page count. Each key's own last-pushed-hash
    /// gate means an ordinary focus-change refresh (viewChanged false) only
    /// writes the keys that actually changed; a real view change (connect,
    /// page nav, mode switch) forces every key to repaint since a stale hash
    /// from a previous session could otherwise coincide. Every key broadcasts
    /// a streamdeckTiles preview like a monitoring tile, since Recent Apps
    /// content changes on focus rather than on a preset edit.
    /// </summary>
    private void PushRecentAppsView(IStreamDeckSurface surface, bool viewChanged = false)
    {
        var serial = surface.Serial;
        if (viewChanged)
        {
            InvalidateRecentAppsHashesForSerial(serial);
        }
        _store.Load().StreamDeck.Decks.TryGetValue(serial, out var deck);
        var pages = RecentAppsPagesLocked(serial, surface.Model.Columns, surface.Model.Rows);

        var pageCount = Math.Max(pages.Count, 1);
        var page = Math.Clamp(GetCurrentPageLocked(serial), 0, pageCount - 1);
        _currentPageBySerial[serial] = page;
        var keys = page < pages.Count ? pages[page] : new List<Nexus.Service.Deck.RecentKey>();

        for (var i = 0; i < surface.Model.KeyCount; i++)
        {
            var hashKey = $"{serial}:{i}";
            var key = i < keys.Count ? keys[i] : new Nexus.Service.Deck.RecentKey { Kind = "blank" };
            if (key.Kind == "blank")
            {
                if (_recentAppsLastHash.TryGetValue(hashKey, out var lastBlank) && lastBlank == 0)
                {
                    continue;
                }
                _recentAppsLastHash[hashKey] = 0;
                surface.ClearKey(i);
                continue;
            }
            var slot = RecentKeyToSlot(key);
            var render = _keyRenderer.RenderWithPreview(slot, isToggleOn: false, surface.Model, deck?.Orientation ?? 0, selected: key.Focused);
            var bytes = render.Wire;
            if (bytes is null)
            {
                _recentAppsLastHash[hashKey] = 0;
                surface.ClearKey(i);
                continue;
            }
            // The editor preview has its own hash (cleared on first
            // subscribe), so a key the panel already shows still reaches a
            // freshly opened editor.
            BroadcastPreviewTile(serial, page, i.ToString(System.Globalization.CultureInfo.InvariantCulture), render.PreviewJpeg);
            // 0 is reserved for "blank"; an all-zero content hash is
            // astronomically unlikely for a real rendered key and would only
            // cost one redundant repaint if it ever happened.
            var hash = ComputeFnv1aHash(bytes);
            if (_recentAppsLastHash.TryGetValue(hashKey, out var lastHash) && lastHash == hash)
            {
                continue;
            }
            _recentAppsLastHash[hashKey] = hash;
            surface.SetKeyImage(i, bytes);
        }

        PushScreens(surface, viewChanged);
    }

    /// <summary>
    /// Pushes a key's upright JPEG preview on streamdeckTiles when the editor
    /// is listening and the face changed since the last broadcast
    /// (_tileBroadcastHash, cleared on first subscribe and per push of the
    /// same view). slotPath follows the monitoring/weather convention:
    /// page-relative dot chain, or the plain key index in Recent Apps mode.
    /// </summary>
    private void BroadcastPreviewTile(string serial, int page, string slotPath, byte[]? previewJpeg)
    {
        if (previewJpeg is null || !_hub.TopicHasSubscribers(PanelTopics.StreamDeckTiles))
        {
            return;
        }
        var tileKey = $"{serial}:{page}:{slotPath}";
        var hash = ComputeFnv1aHash(previewJpeg);
        if (_tileBroadcastHash.TryGetValue(tileKey, out var last) && last == hash)
        {
            return;
        }
        _tileBroadcastHash[tileKey] = hash;
        BroadcastTile(serial, page, slotPath, previewJpeg);
    }

    /// <summary>
    /// Converts a Recent Apps view key into the DeckSlot shape DeckKeyRenderer
    /// already knows how to paint. App keys carry an "openFile" action so the
    /// renderer's existing icon fallback chain (shortcut icon, else process
    /// icon by exe path) applies unchanged - this action is never dispatched,
    /// since recentApps-mode presses are intercepted before HandleSlotAction
    /// and routed through RecentAppsActivator instead.
    /// </summary>
    private static DeckSlot RecentKeyToSlot(Nexus.Service.Deck.RecentKey key) => key.Kind switch
    {
        "navNext" => new DeckSlot { Action = new DeckAction { Type = "page", Op = "next" }, Auto = true },
        "navPrev" => new DeckSlot { Action = new DeckAction { Type = "page", Op = "prev" }, Auto = true },
        "app" => new DeckSlot
        {
            Label = key.Name,
            Icon = key.ShortcutId is not null ? new DeckIcon { Kind = "app", Value = key.ShortcutId } : null,
            Action = new DeckAction { Type = "openFile", Path = key.ExePath },
        },
        _ => new DeckSlot(),
    };

    /// <summary>The fitted config for a serial's live grid (live surface's model, else the persisted ProductId's, else the resolver's default grid). Caller must hold _lock.</summary>
    private DeckConfig LoadConfig(string serial)
    {
        var settings = _store.Load().StreamDeck;
        var model = ResolveModelLocked(serial);
        var (cols, rows) = model is null ? (5, 3) : (model.Columns, model.Rows);
        return DeckInstanceResolver.ResolveFittedConfig(settings, DeckInstanceResolver.PhysicalInstanceId(serial), cols, rows, DeckTargetKind.Physical, model?.HasKeyDisplays ?? true, model is null ? null : PageKeysOffFor(settings, serial, model));
    }

    /// <summary>The deck's persisted "Page keys" as the fit applies it on this model.</summary>
    internal static PageKeysOff? PageKeysOffFor(StreamDeckSettings settings, string serial, StreamDeckModel model) =>
        model.PageKeysOffFor(settings.Decks.TryGetValue(serial, out var deck) ? deck.PageKeys : null);

    /// <summary>Caller must hold _lock.</summary>
    private (int Cols, int Rows) ResolveGridLocked(string serial)
    {
        var model = ResolveModelLocked(serial);
        return model is null ? (5, 3) : (model.Columns, model.Rows);
    }

    /// <summary>The live surface's model, else the persisted ProductId's. Caller must hold _lock.</summary>
    private StreamDeckModel? ResolveModelLocked(string serial)
    {
        var model = FindBySerialLocked(serial)?.Model;
        if (model is null && _store.Load().StreamDeck.Decks.TryGetValue(serial, out var deck))
        {
            model = StreamDeckModels.ByProductId(deck.ProductId);
        }
        return model;
    }

    /// <summary>The page count of the current Recent Apps view (RecentAppsPagesLocked), matching PushRecentAppsView's own layout so SetNav clamps against pages that actually exist instead of the custom preset's. Caller must hold _lock.</summary>
    private int RecentAppsPageCountLocked(string serial)
    {
        var (cols, rows) = ResolveGridLocked(serial);
        return Math.Max(RecentAppsPagesLocked(serial, cols, rows).Count, 1);
    }

    /// <summary>
    /// The deck's Recent Apps pages from the live ring and focus, through its
    /// own kept display order (RecentAppsTracker.StableOrder against the
    /// tracked page), which this call advances. Caller must hold _lock.
    /// </summary>
    private List<List<Nexus.Service.Deck.RecentKey>> RecentAppsPagesLocked(string serial, int cols, int rows)
    {
        var ring = _recentAppsState?.RingSnapshot() ?? new List<RecentApp>();
        var focused = _recentAppsState?.FocusedProcessKey;
        var hasPrevious = _recentAppsOrderBySerial.TryGetValue(serial, out var previous);
        var ordered = Nexus.Service.Deck.RecentAppsTracker.StableOrder(
            ring, hasPrevious ? previous.Order : null, previous.Focused, focused, cols, rows, GetCurrentPageLocked(serial));
        _recentAppsOrderBySerial[serial] = (ordered.ConvertAll(a => a.ProcessKey), focused);
        return Nexus.Service.Deck.RecentAppsTracker.Paginate(ordered, focused, cols, rows);
    }

    /// <summary>
    /// Clamps a deck's tracked current page to the config's actual page
    /// range, updating the tracked value when a config edit (or a config
    /// with no persisted deck yet) has shrunk it out of range. Caller must
    /// hold _lock.
    /// </summary>
    private int ClampCurrentPageLocked(string serial, DeckConfig config)
    {
        var pageCount = Math.Max(config.Pages.Count, 1);
        var current = GetCurrentPageLocked(serial);
        var clamped = Math.Clamp(current, 0, pageCount - 1);
        if (clamped != current)
        {
            _currentPageBySerial[serial] = clamped;
        }
        return clamped;
    }

    private static string BuildLatchKey(string serial, IReadOnlyList<int> folderPath, int slotIndex) =>
        $"{serial}:{string.Join('.', folderPath)}:{slotIndex}";

    /// <summary>
    /// Advances every in-progress blank-key hold by one animation frame:
    /// fills the ring toward HoldToEditMs, and once elapsed reaches it, fires
    /// the open-editor intent and blanks the key. Public so tests step it
    /// deterministically with a manual clock, like Tick(). A hold whose
    /// surface has vanished is dropped.
    /// </summary>
    public void AnimateHolds()
    {
        lock (_lock)
        {
            if (_activeHolds.Count == 0)
            {
                _anyHoldActive = false;
                return;
            }
            var now = _clock.GetUtcNow();
            foreach (var serial in _activeHolds.Keys.ToList())
            {
                var holds = _activeHolds[serial];
                var surface = FindBySerialLocked(serial);
                if (surface is null || !surface.IsConnected)
                {
                    _activeHolds.Remove(serial);
                    continue;
                }
                foreach (var physicalIndex in holds.Keys.ToList())
                {
                    var hold = holds[physicalIndex];
                    var fraction = (float)Math.Clamp((now - hold.StartedAt).TotalMilliseconds / HoldToEditMs, 0.0, 1.0);
                    if (physicalIndex < 0)
                    {
                        if (AdvanceDialHold(surface, DialIndexOfHoldKey(physicalIndex), hold, fraction))
                        {
                            holds.Remove(physicalIndex);
                        }
                        continue;
                    }
                    if (fraction >= 1f)
                    {
                        FireHoldEdit(surface, hold);
                        surface.ClearKey(physicalIndex);
                        holds.Remove(physicalIndex);
                        continue;
                    }
                    var frameIndex = (int)(fraction * HoldRingSteps);
                    if (frameIndex != hold.LastFrameIndex)
                    {
                        PushHoldFrame(surface, physicalIndex, frameIndex);
                        hold.LastFrameIndex = frameIndex;
                    }
                }
                if (holds.Count == 0)
                {
                    _activeHolds.Remove(serial);
                }
            }
            _anyHoldActive = _activeHolds.Count > 0;
        }
    }

    /// <summary>Begins a blank-key hold: shows the fill ring's first frame and starts the animation clock. Caller holds _lock (input path).</summary>
    private void StartHoldEdit(IStreamDeckSurface surface, int physicalIndex, int page, List<int> folderPath, int slotIndex)
    {
        var serial = surface.Serial;
        if (!_activeHolds.TryGetValue(serial, out var holds))
        {
            holds = new Dictionary<int, HoldEditState>();
            _activeHolds[serial] = holds;
        }
        holds[physicalIndex] = new HoldEditState
        {
            Page = page,
            FolderPath = new List<int>(folderPath),
            SlotIndex = slotIndex,
            StartedAt = _clock.GetUtcNow(),
            LastFrameIndex = 0,
        };
        _anyHoldActive = true;
        PushHoldFrame(surface, physicalIndex, 0);
    }

    /// <summary>Drops an in-progress (not-yet-fired) hold for this exact key, returning true if one was tracked. Caller holds _lock.</summary>
    private bool TryEndHoldEdit(string serial, int physicalIndex)
    {
        if (!_activeHolds.TryGetValue(serial, out var holds) || !holds.Remove(physicalIndex))
        {
            return false;
        }
        if (holds.Count == 0)
        {
            _activeHolds.Remove(serial);
        }
        _anyHoldActive = _activeHolds.Count > 0;
        return true;
    }

    private void RemoveAllHoldsForSerial(string serial)
    {
        if (_activeHolds.Remove(serial))
        {
            _anyHoldActive = _activeHolds.Count > 0;
        }
    }

    /// <summary>Test seam: true if a blank-key hold is currently animating on this exact key.</summary>
    internal bool HasActiveHold(string serial, int physicalIndex)
    {
        lock (_lock)
        {
            return _activeHolds.TryGetValue(serial, out var holds) && holds.ContainsKey(physicalIndex);
        }
    }

    /// <summary>
    /// Records the pending-edit intent, broadcasts the live "editRequest"
    /// frame, and opens/focuses the app off this thread (OpenApp may block on
    /// an interactive-session launch). Caller holds _lock.
    /// </summary>
    private void FireHoldEdit(IStreamDeckSurface surface, HoldEditState hold)
    {
        var serial = surface.Serial;
        var token = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        _pendingEdit = new DeckPendingEdit(serial, hold.Page, new List<int>(hold.FolderPath), hold.SlotIndex, token, _clock.GetUtcNow());
        BroadcastEditRequest(serial, hold.Page, hold.FolderPath, hold.SlotIndex, token);
        ServiceLog.Info($"[streamdeck] hold-to-edit fired serial={serial} page={hold.Page} slot={hold.SlotIndex}");
        LastHoldFireTask = Task.Run(() =>
        {
            try { _executor.OpenApp(); }
            catch (Exception ex) { ServiceLog.Warn($"[streamdeck] hold-to-edit open-app failed serial={serial}: {ex.Message}"); }
        });
    }

    /// <summary>Test seam: the most recent fire-and-forget OpenApp dispatch, so a test can await the app-open side effect.</summary>
    internal Task? LastHoldFireTask { get; private set; }

    private void PushHoldFrame(IStreamDeckSurface surface, int physicalIndex, int frameIndex)
    {
        var orientation = _store.Load().StreamDeck.Decks.TryGetValue(surface.Serial, out var deck) ? deck.Orientation : 0;
        var bytes = GetOrRenderHoldFrame(surface.Model, orientation, frameIndex);
        if (bytes is not null)
        {
            surface.SetKeyImage(physicalIndex, bytes);
        }
    }

    private byte[]? GetOrRenderHoldFrame(StreamDeckModel model, int orientation, int frameIndex)
    {
        if (model.ImageFormat == StreamDeckImageFormat.None)
        {
            return null;
        }
        var cacheKey = $"{model.ProductId}:{orientation}:{frameIndex}";
        if (_holdFrameCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }
        var fraction = (float)frameIndex / HoldRingSteps;
        try
        {
            using var rendered = DeckHoldPromptRenderer.Render(fraction, model.KeyPixelSize);
            var bytes = DeckWireImageEncoder.Encode(rendered, model, orientation);
            if (bytes is not null)
            {
                _holdFrameCache[cacheKey] = bytes;
            }
            return bytes;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[streamdeck] hold-frame render failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Reads the current pending blank-key hold-to-edit intent, or false when none is pending or the last one has aged past PendingEditTtl.</summary>
    internal bool TryGetPendingEdit(out DeckPendingEdit edit)
    {
        lock (_lock)
        {
            if (_pendingEdit is { } pending && _clock.GetUtcNow() - pending.CreatedAt < PendingEditTtl)
            {
                edit = pending;
                return true;
            }
            edit = default;
            return false;
        }
    }

    private void BroadcastEditRequest(string serial, int page, List<int> folderPath, int keyIndex, long token, int? dialIndex = null) =>
        PanelTopics.BroadcastStreamDeck(_hub, new StreamDeckChangedFrame
        {
            Kind = "editRequest",
            Serial = serial,
            Page = page,
            FolderPath = new List<int>(folderPath),
            KeyIndex = keyIndex,
            Token = token,
            DialIndex = dialIndex,
        });

    private void BroadcastDecksChanged(string? serial) =>
        PanelTopics.BroadcastStreamDeck(_hub, new StreamDeckChangedFrame { Kind = "decks", Serial = serial });

    private void BroadcastNav(string serial, int page, List<int> folderPath) =>
        PanelTopics.BroadcastStreamDeck(_hub, new StreamDeckChangedFrame { Kind = "nav", Serial = serial, Page = page, FolderPath = folderPath });

    private void BroadcastPress(string serial, List<int> folderPath, int keyIndex) =>
        PanelTopics.BroadcastStreamDeck(_hub, new StreamDeckChangedFrame { Kind = "press", Serial = serial, FolderPath = folderPath, KeyIndex = keyIndex });

    private void BroadcastTile(string serial, int page, string slotPath, byte[] jpeg) =>
        PanelTopics.BroadcastStreamDeckTile(_hub, new StreamDeckTileFrame
        {
            Serial = serial,
            Page = page,
            SlotPath = slotPath,
            Data = Convert.ToBase64String(jpeg),
        });

    private void DisconnectAll(bool keepSimulated = false)
    {
        lock (_lock)
        {
            var realSerials = new List<string>();
            foreach (var (key, surface) in _surfaces)
            {
                if (key == SimulatedKey)
                {
                    continue;
                }
                realSerials.Add(surface.Serial);
                RestoreBrightnessAndResetBeforeDisconnect(surface);
                StopInputReader(key);
                surface.Dispose();
            }
            var hadSurfaces = keepSimulated ? realSerials.Count > 0 : _surfaces.Count > 0;
            if (keepSimulated)
            {
                // A kept simulated deck keeps its surface and serial-keyed state; only real decks leave.
                foreach (var key in _surfaces.Keys.Where(k => k != SimulatedKey).ToList())
                {
                    _surfaces.Remove(key);
                    _lastKeyStates.Remove(key);
                }
                foreach (var serial in realSerials)
                {
                    ForgetSerialLocked(serial);
                }
            }
            else
            {
                _surfaces.Clear();
                _lastKeyStates.Clear();
                _folderPathsBySerial.Clear();
                _lastInputAt.Clear();
                _asleep.Clear();
                _sleptForLock.Clear();
                _brightnessRamps.Clear();
                _anyRampActive = false;
                _currentPageBySerial.Clear();
                _heldKeysBySerial.Clear();
                ClearDialStatesLocked();
                _activeHolds.Clear();
                _anyHoldActive = false;
                _monitoringHistory.Clear();
                _monitoringLastHash.Clear();
                _monitoringLastPushedBytes.Clear();
                _tileBroadcastHash.Clear();
            }
            if (hadSurfaces)
            {
                BroadcastDecksChanged(null);
            }
        }
    }

    /// <summary>Drops one deck's serial-keyed state with the same helpers as the unplug path in ReconcileHidSurfaces. Caller holds _lock.</summary>
    private void ForgetSerialLocked(string serial)
    {
        _folderPathsBySerial.Remove(serial);
        _lastInputAt.Remove(serial);
        _asleep.Remove(serial);
        _sleptForLock.Remove(serial);
        CancelBrightnessRampLocked(serial);
        _currentPageBySerial.Remove(serial);
        _heldKeysBySerial.Remove(serial);
        RemoveDialStateForSerial(serial);
        RemoveAllHoldsForSerial(serial);
        RemoveMonitoringStateForSerial(serial);
    }

    /// <summary>Never a literal 0% - the deck may be blanked at runtime brightness 0 by ApplySleepAfterIdle even though its persisted setting is not.</summary>
    private const int MinDisconnectBrightness = 1;

    /// <summary>
    /// Restores persisted brightness and fires a firmware Reset() (the
    /// built-in Elgato boot logo), so a deck shows something static instead
    /// of freezing on its last live frame. Caller must hold _lock; shared by
    /// DisconnectAll (deck torn down after) and ResetConnectedSurfacesForShutdown
    /// (deck left tracked, for a fast process exit); both run during host
    /// shutdown, so it must stay fast.
    /// </summary>
    private void RestoreBrightnessAndResetBeforeDisconnect(IStreamDeckSurface surface)
    {
        var settings = _store.Load().StreamDeck;
        settings.Decks.TryGetValue(surface.Serial, out var deck);
        var brightness = Math.Clamp(deck?.Brightness ?? PhysicalDeckSettings.DefaultBrightness, MinDisconnectBrightness, 100);
        surface.SetBrightness(brightness);
        BlankAuxLights(surface);
        surface.Reset();
        ServiceLog.Info($"[streamdeck] reset before disconnect (serial={surface.Serial})");
    }

    /// <summary>
    /// Restores brightness and fires a firmware Reset() on every connected
    /// real surface without tearing down tracked state. FastServiceShutdown
    /// calls this on a real Windows quit (SCM stop, /service/stop, tray shut
    /// down, factory reset, GPU-change restart): that path exits via
    /// Environment.Exit after a bounded concurrent teardown and never runs
    /// ExecuteAsync's post-loop DisconnectAll, so without this the deck would
    /// otherwise freeze on its last live frame instead of showing the boot
    /// logo. Exception-safe per deck so one wedged surface does not block the
    /// others under the shutdown's hard timeout.
    /// </summary>
    public void ResetConnectedSurfacesForShutdown()
    {
        lock (_lock)
        {
            foreach (var (key, surface) in _surfaces)
            {
                if (key == SimulatedKey)
                {
                    continue;
                }
                try
                {
                    RestoreBrightnessAndResetBeforeDisconnect(surface);
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[streamdeck] shutdown reset failed serial={surface.Serial}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Stops every input reader thread and disposes tracked surfaces, so neither a container disposal nor a test-scoped worker leaks a background thread.</summary>
    public override void Dispose()
    {
        _hub.OnTopicFirstSubscriber -= OnStreamDeckTilesFirstSubscriber;
        _sessionLock?.LockChanged -= OnSessionLockChanged;
        _keyRenderer.PosterReady -= OnPosterReady;
        _keyRenderer.NumLock?.Changed -= OnNumLockChanged;
        _keyRenderer.NumLock?.SetDemand(false);
        _store.OnChanged -= OnSettingsChanged;
        DisconnectAll();
        // A host stop that is not a process exit leaves IFpsProvider holding
        // this source otherwise, so ETW capture would keep running with no
        // key to feed.
        _fps?.SetDemand(FpsDemandSource, false);
        base.Dispose();
    }
}
