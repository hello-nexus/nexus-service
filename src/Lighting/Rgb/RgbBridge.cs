using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Orchestrates the OpenRGB headless subprocess and the TCP controller, and
/// fans out frames from the <see cref="LightingEngine"/> to every detected
/// device.
///
/// Lifecycle:
/// <list type="number">
///   <item><see cref="Activate"/> is called by <see cref="Lighting.LightingProvider"/>
///         when the first effect starts. We launch the subprocess (if not already
///         running), connect via TCP, fetch the device list, switch each device
///         to direct-control mode, then subscribe to <see cref="LightingEngine.OnFrame"/>.</item>
///   <item><see cref="Deactivate"/> is called when <c>StopAll</c> hits and there's no
///         active effect. We unsubscribe and stop the subprocess; blacking the
///         hardware out first is the caller's job, via
///         <see cref="BlackoutAsync"/>.</item>
/// </list>
///
/// While active, a background loop re-fetches the device list every
/// <see cref="DeviceRefreshInterval"/> so that devices OpenRGB detects after our
/// initial connect (Corsair, Gigabyte mobo, NVIDIA GPU all take a few seconds
/// after the fast Razer HID detect) become visible without the user having to
/// restart the effect.
///
/// On Windows the system power events trigger a subprocess restart so devices
/// re-init after sleep. The bridge transparently reconnects when the TCP socket
/// drops by trying TryConnectAsync on the next frame tick.
/// </summary>
public sealed class RgbBridge : IDisposable
{
    private static readonly TimeSpan ReconnectCooldown = TimeSpan.FromSeconds(5);
    /// <summary>Connect retry period while a daemon inside <see cref="DaemonWarmup"/> is not accepting yet.</summary>
    private static readonly TimeSpan ListenRetry = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// Poll cadence. OpenRGB pushes DEVICE_LIST_UPDATED on hardware change, but
    /// our writer-only PushFrameAsync path never drains unsolicited packets from
    /// the socket, so events are only dispatched during an actual request/reply
    /// (e.g. GetDevicesAsync). The periodic GetDevices doubles as a drain: any
    /// queued DEVICE_LIST_UPDATED packets are processed inside ReadExpectedLocked
    /// and trigger <see cref="OnDeviceListChanged"/>. Diff-based refresh leaves
    /// stable devices unchanged, so this poll is low-cost.
    /// </summary>
    private static readonly TimeSpan DeviceRefreshInterval = TimeSpan.FromSeconds(3);
    /// <summary>Debounce bursts of DeviceListChanged events into a single refresh.</summary>
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// OpenRGB's headless daemon does not re-run its detection plugins on USB
    /// hot-plug (no message pump). We watch the OS USB enumeration ourselves and
    /// bounce the subprocess when topology changes so new devices are picked up.
    /// Every-other refresh tick keeps pnputil spawning to ~once per 6s.
    /// </summary>
    private const int UsbCheckEveryNTicks = 2;
    /// <summary>Minimum gap between subprocess bounces so a plug burst collapses into one restart.</summary>
    private static readonly TimeSpan BounceCooldown = TimeSpan.FromSeconds(10);
    /// <summary>
    /// The visible list holds still while the daemon detects (a rescan empties its
    /// list and refills it). Without a STARTED seen on this session, detection counts as
    /// running only while progress arrives within this window; with one seen, it runs until
    /// COMPLETE or <see cref="DetectionStallLimit"/> of silence.
    /// </summary>
    private static readonly TimeSpan DetectionQuietWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan BlackoutSettlePoll = TimeSpan.FromMilliseconds(25);
    /// <summary>A requested in-place rescan with no COMPLETE by now is a wedged detection pass: the next re-detect restarts the daemon instead.</summary>
    private static readonly TimeSpan DetectionStallLimit = TimeSpan.FromSeconds(60);
    /// <summary>A known RGB device that arrived over USB gets this long for the daemon's own hotplug to register it before a rescan is spent on it.</summary>
    private static readonly TimeSpan HotplugGrace = TimeSpan.FromSeconds(4);
    /// <summary>Consecutive connect/refresh failures (each one bounded socket timeout) against a warmed-up daemon before the watchdog restarts it.</summary>
    private const int WatchdogFailureThreshold = 2;
    /// <summary>A daemon younger than this is still binding its port; a refused connect is not a wedge.</summary>
    private static readonly TimeSpan DaemonWarmup = TimeSpan.FromSeconds(20);
    /// <summary>Minimum gap between watchdog bounces, so a daemon that re-wedges on every re-detect cannot flap lighting.</summary>
    private static readonly TimeSpan WatchdogFloor = TimeSpan.FromSeconds(60);
    /// <summary>Watchdog bounces per <see cref="WatchdogWindow"/> before it gives up until the next user rescan.</summary>
    private const int WatchdogMaxBounces = 3;
    private static readonly TimeSpan WatchdogWindow = TimeSpan.FromMinutes(10);
    /// <summary>A restarted daemon that still lists no controller this long after spawn, with no detection activity for the quiet window, never finished: devices were present before the restart.</summary>
    private static readonly TimeSpan SettleStallTimeout = TimeSpan.FromSeconds(30);
    /// <summary>A resume older than this no longer justifies restarting the whole service.</summary>
    private static readonly TimeSpan SelfRestartWindow = TimeSpan.FromMinutes(15);

    // Covers the PawnIO install gate LhmComputer waits on plus the open itself.
    private static readonly TimeSpan LhmEnumerationWait = TimeSpan.FromSeconds(30);
    /// <summary>Distinct settled lists remembered for log de-duplication before the set is dropped.</summary>
    private const int MaxLoggedDeviceSignatures = 16;
    // TryMarkLogged forgets its whole set past the cap, so this must hold every
    // zone of every board at once or an unconverged zone re-logs each tick.
    private const int MaxLoggedResizeOutcomes = 64;

    private readonly OpenRgbProcessManager _proc;
    private readonly RamBusState _ramBus;
    private readonly object _ramRescanLock = new();
    private readonly IRgbController _controller;
    private readonly LightingEngine _engine;
    private readonly IConfigStore _store;
    private readonly IUsbEnumerator _usb;

    private readonly object _lock = new();
    private bool _active;
    private bool _disposed;
    private Action<ReadOnlyMemory<byte>>? _frameHandler;
    private Action? _deviceListHandler;
    private IReadOnlyList<RgbDevice> _devices = Array.Empty<RgbDevice>();
    private HashSet<int> _directModeApplied = new();
    private CancellationTokenSource? _refreshCts;
    private Task? _shutdownTask;

    // Deferred spawn from the last Activate. Deactivate's shutdown task awaits
    // it before stopping, so a start that already passed its guard is always
    // stopped rather than left running unowned.
    private Task? _pendingStart;
    private long _lastConnectAttemptTicks; // DateTime.UtcNow.Ticks; updated via Interlocked
    // Watchdog state: counted where failures happen, decided inline, no timer.
    private int _daemonFailures;            // consecutive; Interlocked
    private bool _connectFailureLogged;     // one log line per disconnected episode
    private long _lastWatchdogBounceTicks;
    private long _watchdogWindowStartTicks;
    private int _watchdogBouncesInWindow;
    private bool _watchdogGaveUp;
    // Devices listed before the last daemon restart that no settled list has replaced yet; Interlocked.
    private int _expectedDevices;
    // Settle-stall restarts spent under the current arming of _expectedDevices; Interlocked.
    private int _settleStallBounces;
    // Resume bookkeeping for the service self-restart; Interlocked.
    private long _resumeTicks;
    private int _devicesAtResume;
    private long _selfRestartResumeTicks;
    private long _selfRestartRefusedResume;
    private long _heldDiagResume;
    private long _quiesceProbeResume;
    private int _selfRestartDeciding;
    private int _bounceCount;

    /// <summary>Daemon restarts decided so far; tests read it to prove a refusal without waiting.</summary>
    internal int BounceCount => Volatile.Read(ref _bounceCount);

    /// <summary>The settle-stall recovery needs the SMBus mutex, which exists only on Windows; elsewhere restarts behave as before it.</summary>
    internal bool SettleStallEnabled { get; set; } = OperatingSystem.IsWindows();
    internal bool SelfRestartDeciding => Volatile.Read(ref _selfRestartDeciding) != 0;
    /// <summary>Restarts the service; the argument names what triggered it. Null where self-restart is not wired.</summary>
    internal Func<string, bool>? SelfRestart { get; set; }
    /// <summary>Clock for the detection-activity and settle-stall gates, replaceable so tests need no wall-clock waits.</summary>
    internal Func<long> NowTicks { get; set; } = () => DateTime.UtcNow.Ticks;
    /// <summary>Test stand-in for both the watchdog's uptime and the reconnect's time since spawn (the process manager is sealed).</summary>
    internal Func<TimeSpan>? DaemonUptimeProbe { get; set; }
    private long _lastBounceTicks;         // DateTime.UtcNow.Ticks; updated via Interlocked
    // Last detection activity (our re-detect request, DETECTION_STARTED/PROGRESS); 0 once COMPLETE arrives. UtcNow ticks, Interlocked.
    private long _detectionActivityTicks;
    // 1 between a STARTED seen on this session and its COMPLETE.
    private int _detectionStartedSeen;
    // 1 from a daemon spawn until a detection pass finishes, or the first pass goes silent past the stall limit.
    private int _initialDetectionPending;
    // Spawn or last PROGRESS of that first pass; UtcNow ticks, Interlocked.
    private long _initialActivityTicks;
    private int _initialProgressSeen;
    // When the outstanding re-detect was requested; 0 when none or once COMPLETE arrives. UtcNow ticks, Interlocked.
    private long _redetectRequestedTicks;
    // Addresses of the committed list, compared against the cheap poll. Guarded by _lock.
    private int[] _committedAddresses = Array.Empty<int>();
    private long _lastRejectLogTicks;
    private long _lastRejectRefreshTicks;
    // A re-detect asked for while a pass was running, which a rescan would skip; replayed on COMPLETE. Guarded by _lock.
    private string? _deferredRedetectReason;
    private bool _deferredDetectorsChanged;
    // A release asked for by a device leaving Nexus control. Sticky: it survives a re-detect that is skipped or
    // deferred and a bounce that lands first, and clears only when a stop that carried it was sent or a rescan took it.
    private int _pendingRelease;
    // Completed and replaced on every committed list, so a USB arrival can wait for the device to show up.
    private TaskCompletionSource _listCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _refreshPending;           // 0 = idle, 1 = refresh scheduled/running
    private readonly SemaphoreSlim _refreshSemaphore = new(1, 1);
    private Dictionary<string, int>? _lastUsbKeys; // key -> unit count; null = not yet observed, no bounce on first read
    // Settled-list contents already written to the log, so the refresh poll re-logs
    // only shapes not seen yet. A set rather than the last value: a device that
    // flaps between two shapes would otherwise re-log on every poll for the life of
    // the run, and the service log has no size cap. Guarded by _lock.
    private readonly HashSet<string> _loggedDeviceSignatures = new(StringComparer.Ordinal);
    // Resize outcomes already logged; the resize pass reruns every refresh tick.
    // Guarded by _lock.
    private readonly HashSet<string> _loggedResizeOutcomes = new(StringComparer.Ordinal);
    // StableIds already warned about an exclusion the daemon did not honor.
    private readonly HashSet<string> _warnedIneffectiveExclusions = new(StringComparer.Ordinal);

    // Identify: split id -> start + expiration. OnFrame consults this so the
    // active effect keeps running but the user's chosen zone flashes white on
    // and off so they know which physical strip it is. The flash period is
    // fixed (see IdentifyFlashPeriodMs) and applied uniformly to all queued
    // identifies so adjacent zones blink in phase if both are running.
    private readonly ConcurrentDictionary<string, (long startTicks, long expirationTicks)> _identifyOverrides = new();
    private const int IdentifyFlashPeriodMs = 500;
    // Zone resize requests enqueued from SetZoneLedCount. Drained and applied
    // via OpenRGB's RESIZEZONE opcode inside RefreshDevicesAsync under the
    // refresh semaphore so it never races with the frame push path.
    private readonly ConcurrentQueue<(int physIdx, int zoneIdx, int newSize)> _pendingZoneResizes = new();
    // Resolved to a controller address only at drain, so a daemon restart between request and drain cannot aim it at another unit.
    private readonly ConcurrentQueue<PendingIdResize> _pendingIdZoneResizes = new();

    /// <summary>How long a resize waits for its device to be in the list before it is discarded.</summary>
    internal static readonly TimeSpan PendingResizeLifetime = TimeSpan.FromSeconds(60);

    internal readonly record struct PendingIdResize(string DeviceId, int ZoneIdx, int NewSize, long EnqueuedTicks);

    /// <summary>Splits queued resizes into those whose device is listed, those still waiting for it, and those past their lifetime.</summary>
    internal static void PartitionPendingResizes(IReadOnlyList<RgbDevice> devices, IEnumerable<PendingIdResize> pending, long nowTicks,
        List<(int physIdx, int zoneIdx, int newSize)> resolved, List<PendingIdResize> waiting, List<PendingIdResize> expired)
    {
        // Newest request per zone wins; an older one for the same zone would only resize it twice.
        var newest = new Dictionary<(string, int), PendingIdResize>();
        foreach (var p in pending)
        {
            if (!newest.TryGetValue((p.DeviceId, p.ZoneIdx), out var seen) || p.EnqueuedTicks >= seen.EnqueuedTicks)
            {
                newest[(p.DeviceId, p.ZoneIdx)] = p;
            }
        }
        foreach (var p in newest.Values)
        {
            var address = AddressOfDevice(devices, p.DeviceId);
            if (address >= 0)
            {
                resolved.Add((address, p.ZoneIdx, p.NewSize));
            }
            else if (nowTicks - p.EnqueuedTicks > PendingResizeLifetime.Ticks)
            {
                expired.Add(p);
            }
            else
            {
                waiting.Add(p);
            }
        }
    }
    // Per-physical-device colour buffers. When a motherboard is split into zones
    // in the engine, each zone's DeviceFrame writes its slice into this buffer
    // at the zone's LED offset; the whole physical device is then pushed once.
    // One snapshot, never mutated after construction except for the colours inside the buffer arrays: the
    // buffers and everything derived from the list they were sized from travel together, so a reader that
    // takes it once sees skip set, caps and buffers from the same device list.
    private sealed class PhysicalState
    {
        public static readonly PhysicalState Empty = new(
            Array.Empty<RgbDevice>(),
            System.Collections.Frozen.FrozenDictionary<int, RgbColor[]>.Empty,
            new HashSet<int>(),
            new Dictionary<string, int>(),
            new Dictionary<string, int>(),
            new Dictionary<int, string>());

        public PhysicalState(
            IReadOnlyList<RgbDevice> devices,
            IReadOnlyDictionary<int, RgbColor[]> buffers,
            IReadOnlySet<int> saveOnly,
            IReadOnlyDictionary<string, int> defaultRatesHz,
            IReadOnlyDictionary<string, int> rateCeilingsHz,
            IReadOnlyDictionary<int, string> stableIds)
        {
            Devices = devices;
            Buffers = buffers;
            SaveOnly = saveOnly;
            DefaultRatesHz = defaultRatesHz;
            RateCeilingsHz = rateCeilingsHz;
            StableIds = stableIds;
        }

        public IReadOnlyList<RgbDevice> Devices { get; }
        public IReadOnlyDictionary<int, RgbColor[]> Buffers { get; }
        public IReadOnlySet<int> SaveOnly { get; }
        public IReadOnlyDictionary<string, int> DefaultRatesHz { get; }
        public IReadOnlyDictionary<string, int> RateCeilingsHz { get; }
        public IReadOnlyDictionary<int, string> StableIds { get; }
    }

    // Bumped when a reconnect resets the snapshot; a refresh that fetched under an older value installs nothing.
    private int _connectionGen;
    // The newest list a refresh fetched, installed or not, so the shutdown skip covers it before it is published.
    private volatile IReadOnlyList<RgbDevice> _fetchedList = Array.Empty<RgbDevice>();

    // A frame set a refresh published but whose list it could not commit (a reconnect landed in
    // between). Announced with the next committed list, even if that one's frames are identical.
    // Only touched inside the refresh semaphore.
    private bool _deviceSetAnnouncePending;

    private volatile PhysicalState _phys = PhysicalState.Empty;

    // Dedup + heartbeat, mirroring Slv3LightingFrameWriter's _lastSent /
    // _lastPushTicks. A frame identical to the last one pushed is skipped, but
    // every device except a save-only one (see PhysicalState.SaveOnly) is re-pushed at
    // least every HeartbeatMs regardless, so a
    // device that silently lost state - direct-mode timeout, USB
    // re-enumeration, another OpenRGB client writing over us - still self-heals
    // the way the unconditional 30fps push did, just a second later instead of
    // 33ms. Cleared wholesale in SyncPhysicalBuffers (device list changed) and
    // after BlackoutAsync, so a stale entry can never suppress a real write.
    private readonly ConcurrentDictionary<int, RgbColor[]> _lastPushed = new();
    private readonly ConcurrentDictionary<int, long> _lastPushTicks = new();
    private const long HeartbeatMs = 1000;
    internal const int EVisionDefaultCapHz = RgbDevice.EVisionDefaultCapHz;
    internal const int DygmaDefaultCapHz = RgbDevice.DygmaDefaultCapHz;
    internal IReadOnlyDictionary<string, int> DefaultRatesHz => _phys.DefaultRatesHz;
    internal IReadOnlyDictionary<string, int> RateCeilingsHz => _phys.RateCeilingsHz;
    internal bool IsSaveOnlyPhysical(int physIdx) => _phys.SaveOnly.Contains(physIdx);
    // Physical index -> user cap in Hz for devices that have one, rebuilt every frame.
    private readonly Dictionary<int, int> _physCapsHz = new();
    private readonly PushRateLimiter<int> _pushLimiter = new();
    // Reused across frames - set of physical indices that had at least one zone
    // written in the current OnFrame. Cleared at the start of every frame.
    // Only touched inside OnFrame which the engine serialises, so a plain HashSet
    // is safe here.
    private readonly HashSet<int> _touchedPhysicals = new();
    // Reused across frames - physical index -> true when every zone frame
    // mapped to it is uncontrolled, so the whole physical device is skipped
    // rather than pushed. Only touched inside OnFrame.
    private readonly Dictionary<int, bool> _physFullyUncontrolled = new();
    // Ids of this bridge's own OpenRGB frames as of the last refresh, set
    // once per RefreshDevicesAsync before contributor frames are appended.
    // See ComputeFullyUncontrolledPhysicals for why this filter is needed.
    // Replaced wholesale (never mutated) so OnFrame reads it without
    // synchronization.
    private HashSet<string> _bridgeFrameIds = new(StringComparer.Ordinal);
    // Written by RefreshDevicesAsync (serialized by _refreshSemaphore); Deactivate resets it.
    private string _frameIdSignature = "";

    /// <summary>Raised when the engine's frame set changes (a device or zone appears, goes away, or gains its LEDs), under the refresh lock, and after a contributor change even when the frame set did not change, outside the lock; handlers must not block.</summary>
    public event Action? DeviceSetChanged;

    /// <summary>Raised when the daemon's controllers may have been recreated without the device set changing: a new daemon connection, or a finished detection pass. Handlers must not block.</summary>
    public event Action? DaemonStateReset;

    private void RaiseDaemonStateReset()
    {
        try
        {
            DaemonStateReset?.Invoke();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[rgb-bridge] daemon state reset handler failed: {ex.Message}");
        }
    }

    /// <summary>Raised once per refresh pass after a resize it sent shows its new count in the re-read, so views recount even though the device set did not change.</summary>
    public event Action? ZoneResizeApplied;

    private readonly IReadOnlyList<ILightingFrameContributor> _frameContributors;
    private readonly Nexus.Service.Lighting.Mappings.ContributorFrameLayouts _contributorLayouts;
    // Contributors that also implement IOpenRgbDeviceOwner. Cached at construction;
    // used in RefreshDevicesAsync to skip seeding engine frames for devices these
    // providers drive directly so OpenRGB never pushes conflicting colors to hardware.
    private readonly IReadOnlyList<Nexus.Service.Lighting.IOpenRgbDeviceOwner> _deviceOwners;

    private readonly FeatureGates _gates;
    private readonly Nexus.Service.Devices.DeviceControlGate? _controlGate;
    private readonly Nexus.Service.Peripherals.Hid.IHidEnumerator? _hid;
    private readonly Nexus.Service.Lighting.Scene.LightingSceneStore? _sceneStore;

    public RgbBridge(OpenRgbProcessManager proc, IRgbController controller, LightingEngine engine, IConfigStore store, IUsbEnumerator usb,
        IEnumerable<ILightingFrameContributor>? frameContributors = null,
        Nexus.Service.Lighting.Mappings.ContributorFrameLayouts? contributorLayouts = null,
        FeatureGates? gates = null,
        Nexus.Service.Devices.DeviceControlGate? controlGate = null,
        Nexus.Service.Peripherals.Hid.IHidEnumerator? hid = null,
        Nexus.Service.Lighting.Scene.LightingSceneStore? sceneStore = null,
        RamBusState? ramBus = null)
    {
        _proc = proc;
        _ramBus = ramBus ?? new RamBusState();
        _hid = hid;
        _sceneStore = sceneStore;
        _controller = controller;
        _engine = engine;
        _store = store;
        _usb = usb;
        _gates = gates ?? FeatureGates.AllEnabled;
        _controlGate = controlGate;
        _contributorLayouts = contributorLayouts ?? new Nexus.Service.Lighting.Mappings.ContributorFrameLayouts();
        _frameContributors = frameContributors is null
            ? Array.Empty<ILightingFrameContributor>()
            : new List<ILightingFrameContributor>(frameContributors);
        var owners = new List<Nexus.Service.Lighting.IOpenRgbDeviceOwner>();
        foreach (var c in _frameContributors)
        {
            if (c is Nexus.Service.Lighting.IOpenRgbDeviceOwner owner)
            {
                owners.Add(owner);
            }
        }
        _deviceOwners = owners;
        // Re-run the device refresh whenever a contributor's topology changes
        // (e.g. NP50 hot-plug or LS10 added/removed on a port) so its frames
        // appear/disappear from the engine without a polling step.
        foreach (var c in _frameContributors)
        {
            c.DevicesChanged += OnContributorDevicesChanged;
        }
        _controller.DetectionStateChanged += OnDetectionStateChanged;
        _controller.DetectionProgress += OnDetectionProgress;
        _proc.Spawning += ArmInitialDetection;
        _controller.WriteRejected += OnWriteRejected;
        LhmWalkWatch.Shared.Stalled += OnLhmWalkStalled;
        _ramBus.Recovered += RescanForRecoveredRamBus;
        _store.OnChanged += OnStoreChangedRestoreOff;
        // Last: the handler runs on the caller's thread and reads this instance.
        if (controlGate is { } gate)
        {
            gate.Changed += OnControlGateChanged;
        }
    }

    /// <summary>
    /// The SMBus toggle rewrites the daemon's DRAM-detector denylist, and a native driver's toggle
    /// moves its OpenRGB detector on or off; the next detection pass reads both. Every other
    /// handler's gate is honored by its own connection worker.
    /// </summary>
    private void OnControlGateChanged(string handlerId, bool enabled)
    {
        if (string.Equals(handlerId, Nexus.Service.Devices.Handlers.SmbusDramHandler.HandlerId, StringComparison.OrdinalIgnoreCase))
        {
            ServiceLog.Info($"[rgb-bridge] SMBus DRAM detectors {(enabled ? "re-enabled" : "disabled")}: Nexus Control for the memory device turned {(enabled ? "on" : "off")}");
            Redetect("smbus-dram-gate", detectorsChanged: true, release: !enabled);
            return;
        }
        if (NativeDetectorClaims.AffectsDetectors(handlerId) && _proc.NativeDetectorSetChanged())
        {
            ServiceLog.Info($"[rgb-bridge] native driver '{handlerId}' turned {(enabled ? "on" : "off")}: its OpenRGB detector follows");
            Redetect("native-driver-gate", detectorsChanged: true);
        }
    }

    /// <summary>
    /// Re-detects once after a stuck RAM bus recovered. Runs on the recovery and on every poll: one that arrives while
    /// the daemon is starting, disconnected or detecting stays owed until a poll finds it idle or a new launch covers it.
    /// </summary>
    private void RescanForRecoveredRamBus()
    {
        lock (_ramRescanLock)
        {
            if (!_proc.RamScanOwed || !IsActive || !_controller.IsConnected || DetectionInProgress())
            {
                return;
            }
            ServiceLog.Info("[rgb-bridge] RAM bus answers again: detecting RAM lighting");
            Redetect("smbus-recovered", detectorsChanged: true);
        }
    }

    /// <summary>The AMD graphics card lighting switch moved the force-disabled detector set; re-detect when it did.</summary>
    public void OnAmdGpuLightingChanged()
    {
        if (_proc.NativeDetectorSetChanged())
        {
            ServiceLog.Info("[rgb-bridge] AMD graphics card lighting setting changed: GPU detectors follow");
            Redetect("amd-gpu-lighting", detectorsChanged: true);
        }
    }

    // Fire-and-forget - RefreshDevicesAsync is the same path the periodic refresh loop
    // uses and is debounced by _refreshSemaphore.
    private void OnContributorDevicesChanged() => _ = RefreshAfterContributorChangeAsync();

    // A contributor change touching only cards with no engine frame (device page cards) leaves the frame set
    // as it was, so the lighting views are told here when the refresh did not already announce it.
    private async Task RefreshAfterContributorChangeAsync()
    {
        var before = _frameIdSignature;
        await RefreshDevicesAsync().ConfigureAwait(false);
        if (_frameIdSignature == before)
        {
            DeviceSetChanged?.Invoke();
        }
    }

    /// <summary>Latest device snapshot. Updated on connect, refresh tick, and DEVICE_LIST_UPDATED.</summary>
    public IReadOnlyList<RgbDevice> Devices
    {
        get
        {
            lock (_lock)
            {
                return _devices;
            }
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _active;
            }
        }
    }

    public bool IsConnected => _controller.IsConnected;

    /// <summary>Ids of this bridge's own OpenRGB frames as of the last refresh.</summary>
    internal IReadOnlySet<string> BridgeFrameIds => _bridgeFrameIds;

    /// <summary>
    /// Bring the bridge online. Idempotent. Non-blocking - the actual subprocess
    /// boot + handshake happens on a background task. The first lighting frame
    /// arrives ~1-3 seconds later (subject to OpenRGB device detection cost).
    /// </summary>
    public void Activate()
    {
        Action<ReadOnlyMemory<byte>>? newFrameHandler;
        Action? newDeviceListHandler;
        CancellationTokenSource? newCts;
        CancellationToken refreshToken;
        Task? prevShutdown;

        lock (_lock)
        {
            // Hard backstop: OpenRGB may never spawn while Lighting is off,
            // regardless of caller (routes, MCP, Deck, auto-restore, a power-
            // resume reconnect). Re-checked here, not before the lock, so a
            // caller that read the gate as true cannot win a race against a
            // Suspend() that flips it and deactivates under the same lock.
            if (!_gates.Lighting || _disposed || _active)
            {
                return;
            }

            prevShutdown = _shutdownTask;
            _shutdownTask = null;

            _active = true;
            ResetWatchdogLocked();

            newFrameHandler = OnFrame;
            _frameHandler = newFrameHandler;

            newDeviceListHandler = OnDeviceListChanged;
            _deviceListHandler = newDeviceListHandler;

            newCts = new CancellationTokenSource();
            _refreshCts = newCts;
            // Read under the lock: a Deactivate during the shutdown wait below
            // disposes the source, and .Token on a disposed source throws.
            refreshToken = newCts.Token;
        }

        // Wait for any in-flight shutdown to finish (port release, process exit)
        // before starting a new subprocess.
        if (prevShutdown is not null)
        {
            try
            { prevShutdown.GetAwaiter().GetResult(); }
            catch { }
        }

        _engine.OnFrame += newFrameHandler;
        _controller.DeviceListChanged += newDeviceListHandler;

        // First-party frames do not wait on the daemon, which may never come up. Detached from
        // pendingStart: shutdown awaits that task, and it must never queue behind the refresh semaphore.
        _ = Task.Run(async () =>
        {
            try
            { await RefreshDevicesAsync().ConfigureAwait(false); }
            catch (Exception ex) { ServiceLog.Warn($"[rgb-bridge] initial contributor publish failed: {ex.Message}"); }
        });

        var pendingStart = Task.Run(async () =>
        {
            await Nexus.Service.Lifecycle.StartupDelayGate.Default.WaitAsync().ConfigureAwait(false);

            // OpenRGB reaches DIMM RGB controllers over the SMBus through
            // PawnIO, and its detection runs exactly once - a bus probe that
            // returns nothing leaves that stick missing for the session. Two
            // startup hazards make that likely, and waiting for LHM's open
            // clears both: PawnIO may still be installing (OpenRGB then finds
            // zero busses and skips DIMMs entirely), and LHM's own SPD reads
            // drive the same controller; both sides take the
            // Global\Access_SMBUS.HTP.Method mutex per transaction, but a probe
            // that loses the race reads as an empty address for the whole
            // session. Completes immediately once startup is past.
            if (Nexus.Service.Lifecycle.PawnIoBootGate.IsArmed)
            {
                await Nexus.Service.Lifecycle.PawnIoBootGate
                    .WaitForLhmOpenAsync(LhmEnumerationWait + SmbusKillGate.Shared.StartupExtraWait).ConfigureAwait(false);
            }

            lock (_lock)
            {
                // A Deactivate() landing inside the wait must not leave an
                // orphaned daemon behind, and an Activate/Deactivate/Activate
                // burst must spawn one daemon, not one per deferred task -
                // only the task still owning the current cycle proceeds.
                if (!_active || _disposed || !ReferenceEquals(_refreshCts, newCts))
                {
                    return;
                }

            }
            // The list starts empty, so detection streams devices straight in;
            // this only drives the scanning spinner.
            Volatile.Write(ref _detectionStartedSeen, 0);
            MarkDetectionActivity();

            _proc.ResetLoaderFailures();
            StartDaemon();

            _ = Task.Run(EnsureConnectedAsync);
            _ = Task.Run(() => DeviceRefreshLoopAsync(refreshToken));
        });

        lock (_lock)
        {
            _pendingStart = pendingStart;
        }
    }

    /// <summary>
    /// Longest the daemon gets, from the start of a stop, to finish its pending device writes, hand its devices
    /// back to hardware mode and exit before it is killed. The daemon runs that controller cleanup inside the
    /// drain budget it is sent, and its own in-flight cap is longer, so this stays below that cap. A caller with a
    /// hard cap of its own gets less: <see cref="DaemonStopBudget"/> derives that from what a missed deadline still costs.
    /// </summary>
    internal static readonly TimeSpan DaemonExitDeadline = TimeSpan.FromMilliseconds(2000);
    // What the daemon leaves itself below the deadline, so its own exit lands before the kill.
    internal static readonly TimeSpan DaemonExitMargin = TimeSpan.FromMilliseconds(250);
    // Longest a stop spends restoring a dropped session before it gives up and kills the daemon.
    internal static readonly TimeSpan ExitReconnectBound = TimeSpan.FromMilliseconds(300);
    // The least budget worth sending; the daemon's own floor is the same.
    internal static readonly TimeSpan DaemonDrainFloor = TimeSpan.FromMilliseconds(50);
    // Covers the stop task's other steps: waiting for a deferred spawn, the process kill and the socket close.
    private static readonly TimeSpan StopTaskSlack = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Stops the daemon so the device writes it already holds still reach the hardware: freeze frame
    /// output and ask it to drain the frames it holds, finish its controller writes and exit; it is killed
    /// only if it has not exited by <see cref="DaemonExitDeadline"/>. <paramref name="release"/> also has it hand
    /// every device back to hardware mode, and is set only where devices leave Nexus control while the PC keeps running, and on uninstall. Waiting for the frames' ACKs first would
    /// spend the budget on a controller whose write blocks the daemon's packet handler. Never throws.
    /// </summary>
    internal Task<OpenRgbProcessManager.GracefulStopOutcome> StopDaemonAsync(bool graceful = true, TimeSpan? deadline = null, bool release = false)
    {
        // A caller with a hard cap of its own passes what is left of it, so the sequence fits whatever the daemon does.
        var limit = deadline is { } d && d < DaemonExitDeadline ? d : DaemonExitDeadline;
        var started = Stopwatch.StartNew();
        return _proc.StopGracefulAsync(!graceful ? null : async ct =>
        {
            // A dropped connection to a live daemon is not a reason to kill it: the request needs a session, and a
            // restart that follows a refused rescan or settings write often arrives after the session closed.
            // Bounded well under the deadline: a wedged daemon that also dropped the session must still be killed promptly.
            if (!_controller.IsConnected)
            {
                using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reconnect.CancelAfter(ExitReconnectBound);
                try
                { await _controller.ReconnectForExitAsync(reconnect.Token).ConfigureAwait(false); }
                catch { }
            }
            return await _controller.RequestGracefulExitAsync(() =>
            {
                // Evaluated right before the packet is written, so the send lock and a busy client thread
                // have already taken their share of the deadline.
                var budget = limit - started.Elapsed - DaemonExitMargin;
                return budget > DaemonDrainFloor ? budget : DaemonDrainFloor;
            }, ct, release).ConfigureAwait(false);
        }, limit, release);
    }

    /// <summary>
    /// Fast-teardown daemon stop for Windows service stop, tray quit in service mode, and OS shutdown.
    /// Uses what remains of the teardown cap; falls back to an immediate kill only when too little
    /// budget remains for a graceful exit plus its kill tail. Full release runs only when an uninstall
    /// marker is present; normal exits send a drain exit so the daemon hands back Corsair V2 mice
    /// and the K70 Core SE RGB without releasing other controllers.
    /// </summary>
    internal Task<OpenRgbProcessManager.GracefulStopOutcome> StopDaemonForShutdownAsync(
        bool osShutdown,
        TimeSpan elapsed,
        Func<bool>? consumeReleaseMarker = null,
        TimeSpan? reserve = null)
    {
        _proc.LatchShutdown();
        var cap = osShutdown
            ? Lifecycle.HostShutdown.OsShutdownTeardownBudget
            : Lifecycle.HostShutdown.FastTeardownBudget;
        var deadline = DaemonStopBudget.Deadline(cap, elapsed, DaemonExitDeadline, reserve);
        var release = deadline is not null && (consumeReleaseMarker ?? DaemonReleaseMarker.TryConsume)();
        return StopDaemonAsync(graceful: deadline is not null, deadline: deadline, release: release);
    }

    /// <summary>False while a daemon this service failed to kill may still be running.</summary>
    internal bool DaemonExitConfirmed => _proc.ExitConfirmed;

    /// <summary>
    /// Take the bridge offline: disconnect from the SDK server and stop the
    /// subprocess (<see cref="StopDaemonAsync"/>). Nothing new is written to hardware here - a caller
    /// that needs the devices dark awaits <see cref="BlackoutAsync"/> first.
    /// </summary>
    public void Deactivate(bool release = false)
    {
        Action<ReadOnlyMemory<byte>>? frameHandler;
        Action? deviceListHandler;
        CancellationTokenSource? cts;

        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            _active = false;
            frameHandler = _frameHandler;
            _frameHandler = null;
            deviceListHandler = _deviceListHandler;
            _deviceListHandler = null;
            cts = _refreshCts;
            _refreshCts = null;
            _devices = Array.Empty<RgbDevice>();
            // The next activation must not republish this session's OpenRGB frames before a daemon exists.
            _bridgeFrameIds = new HashSet<string>(StringComparer.Ordinal);
            DisarmSettleStall();
            // Views counted the emptied list on the restart broadcast; the first refresh after Activate must re-announce even an unchanged set.
            _frameIdSignature = "";
            _directModeApplied = new();
            _loggedDeviceSignatures.Clear();
            _loggedResizeOutcomes.Clear();
        }

        if (frameHandler is not null)
        {
            try
            { _engine.OnFrame -= frameHandler; }
            catch { }
        }
        if (deviceListHandler is not null)
        {
            try
            { _controller.DeviceListChanged -= deviceListHandler; }
            catch { }
        }
        try
        { cts?.Cancel(); }
        catch { }
        try
        { cts?.Dispose(); }
        catch { }

        Task? pendingStart;
        lock (_lock)
        { pendingStart = _pendingStart; }

        var task = Task.Run(async () =>
        {
            // A deferred spawn that already passed its guard still has to be
            // stopped, so let it finish starting before killing the process.
            if (pendingStart is not null)
            {
                try
                { await pendingStart.ConfigureAwait(false); }
                catch { }
            }
            // OpenRGB drives DIMM RGB over the SMBus shared with SPD hubs and PMICs; the last
            // queued frame must land before the daemon goes, or a kill can cut a transaction.
            // Stop before disconnect: the exit (or the kill behind its deadline) is what frees a request parked on a silent daemon.
            await StopDaemonAsync(release: release).ConfigureAwait(false);
            try
            { await _controller.DisconnectAsync().ConfigureAwait(false); }
            catch { }
        });

        lock (_lock)
        {
            _shutdownTask = task;
            _pendingStart = null;
        }
    }

    /// <summary>
    /// Block until the shutdown task from the last <see cref="Deactivate"/> has
    /// finished (socket closed, process killed). No-op if nothing is in flight.
    /// </summary>
    public void AwaitShutdown() => AwaitShutdown(Timeout.InfiniteTimeSpan);

    internal void AwaitShutdown(TimeSpan timeout)
    {
        Task? task;
        lock (_lock)
        { task = _shutdownTask; }
        if (task is not null)
        {
            try
            { task.Wait(timeout); }
            catch { }
        }
    }

    /// <summary>Physicals holding a frame buffer, which a blackout is limited to; populated before <see cref="Devices"/> is committed.</summary>
    internal int PhysicalBufferCount => _phys.Buffers.Count;

    internal IReadOnlyCollection<int> PhysicalBufferAddresses => _phys.Buffers.Keys.ToArray();

    /// <summary>
    /// Pushes an all-black frame to every device this bridge drives and AWAITS
    /// each write. The <see cref="OnFrame"/> path fires its pushes and forgets
    /// them, which is fine at 30 fps and useless on the suspend path, where the
    /// caller has to know the bytes reached the hardware before the machine
    /// stops. Devices the user marked not-controlled are skipped: Nexus does not
    /// drive them, so it has no business blanking them either.
    /// </summary>
    public async Task<int> BlackoutAsync(CancellationToken ct = default)
        => (await BlackoutCoreAsync(null, ct).ConfigureAwait(false)).Pushed;

    /// <summary>
    /// The same push as <see cref="BlackoutAsync"/>, but first waits until
    /// <paramref name="settleUntilUtc"/> for an in-progress detection or device
    /// refresh to commit, so the black frame reaches the full device list instead
    /// of the partial one a rescan leaves, and reports what it wrote. A wait that
    /// runs out, or a null deadline, still pushes to the devices known by then.
    /// </summary>
    internal Task<BlackoutReport> BlackoutSettledAsync(DateTime? settleUntilUtc, CancellationToken ct = default, bool persistOff = false)
        => BlackoutCoreAsync(settleUntilUtc, ct, persistOff);

    private volatile bool _shutdownBlankStarted;
    private readonly HashSet<string> _shutdownSkipLogged = new();
    private (IReadOnlyList<RgbDevice> Sized, IReadOnlyList<RgbDevice> Published, IReadOnlyList<RgbDevice> Fetched, IReadOnlySet<int> Addresses) _shutdownSkipCache =
        (Array.Empty<RgbDevice>(), Array.Empty<RgbDevice>(), Array.Empty<RgbDevice>(), new HashSet<int>());

    /// <summary>
    /// Called when the OS-shutdown blank begins. From here to process exit no push, mode set or
    /// resize reaches the controllers <see cref="SkipsBlackoutOnOsShutdown"/> matches: a write
    /// racing the power-off leaves some boards failing POST. Matching is by device identity and
    /// re-evaluated against the current list, so a re-detect that reorders addresses is followed.
    /// </summary>
    internal void BeginShutdownBlank()
    {
        _shutdownBlankStarted = true;
        _ = ShutdownSkipAddresses(_phys);
    }

    /// <summary>Lifts <see cref="BeginShutdownBlank"/> when a Linux shutdown is cancelled after it began.</summary>
    internal void EndShutdownBlank() => _shutdownBlankStarted = false;

    /// <summary>
    /// Addresses any of three lists marks as skipped: the one <paramref name="phys"/> was sized from, the published
    /// one, and the newest one a refresh fetched. A push is judged by all of them, so a refresh or a reconnect in
    /// flight can never leave an address unprotected that either list names.
    /// </summary>
    private IReadOnlySet<int> ShutdownSkipAddresses(PhysicalState phys)
    {
        if (!_shutdownBlankStarted)
        {
            return EmptyAddresses;
        }
        var sized = phys.Devices;
        var published = Devices;
        var fetched = _fetchedList;
        lock (_shutdownSkipLogged)
        {
            var cache = _shutdownSkipCache;
            if (ReferenceEquals(cache.Sized, sized) && ReferenceEquals(cache.Published, published) && ReferenceEquals(cache.Fetched, fetched))
            {
                return cache.Addresses;
            }
            var next = new HashSet<int>();
            var added = new List<string>();
            foreach (var list in new[] { sized, published, fetched })
            {
                foreach (var d in list)
                {
                    if (SkipsBlackoutOnOsShutdown(d))
                    {
                        next.Add(d.Address);
                        if (_shutdownSkipLogged.Add(d.Location))
                        {
                            added.Add(d.Name);
                        }
                    }
                }
            }
            _shutdownSkipCache = (sized, published, fetched, next);
            if (added.Count > 0)
            {
                ServiceLog.Info($"[rgb-bridge] shutdown blank skips {string.Join(", ", added)}");
            }
            return next;
        }
    }

    private static readonly IReadOnlySet<int> EmptyAddresses = new HashSet<int>();

    private bool SkipsWriteDuringShutdown(RgbDevice d) => _shutdownBlankStarted && SkipsBlackoutOnOsShutdown(d);

    private bool SkipsWriteDuringShutdown(IReadOnlyList<RgbDevice> devices, int address)
    {
        if (!_shutdownBlankStarted)
        {
            return false;
        }
        foreach (var d in devices)
        {
            if (d.Address == address && SkipsBlackoutOnOsShutdown(d))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Controllers whose last-moment write races the power-off: the Fusion 2 USB motherboard controller and the Fusion 2 Blackwell GPU controller.</summary>
    internal static bool SkipsBlackoutOnOsShutdown(RgbDevice d)
    {
        if (!string.Equals(d.Vendor, "Gigabyte", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return d.Location.Contains("VID_048D&PID_5711", StringComparison.OrdinalIgnoreCase)
            || (d.Location.StartsWith("I2C:", StringComparison.Ordinal)
                && d.Location.EndsWith(", address 0x75", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True while a detection pass or the refresh that commits its device list is outstanding; a rescan with no COMPLETE past the stall limit no longer counts.</summary>
    internal bool DeviceListIsSettling => DeviceListSettling();

    private bool DeviceListSettling()
    {
        var requested = Interlocked.Read(ref _redetectRequestedTicks);
        var requestedLive = requested != 0 && DateTime.UtcNow.Ticks - requested <= DetectionStallLimit.Ticks;
        return DetectionInProgress()
            || requestedLive
            || Volatile.Read(ref _refreshPending) != 0
            || _refreshSemaphore.CurrentCount == 0;
    }

    private async Task<BlackoutReport> BlackoutCoreAsync(DateTime? settleUntilUtc, CancellationToken ct, bool persistOff = false)
    {
        if (!IsActive)
        {
            return new BlackoutReport(0, 0, BlackoutSkip.Inactive);
        }
        var unsettled = false;
        if (settleUntilUtc is { } until)
        {
            var confirmed = false;
            while (IsActive && DateTime.UtcNow < until && !ct.IsCancellationRequested)
            {
                if (DeviceListSettling())
                {
                    confirmed = false;
                }
                else if (confirmed)
                {
                    break;
                }
                else
                {
                    // The completion handler clears its flags a moment before the
                    // refresh that commits the list raises its own; one more poll
                    // tells that gap from settled.
                    confirmed = true;
                }
                try { await Task.Delay(BlackoutSettlePoll, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            unsettled = IsActive && DeviceListSettling();
        }
        if (!_controller.IsConnected)
        {
            return new BlackoutReport(0, _phys.Buffers.Count, BlackoutSkip.Disconnected);
        }
        var pushed = 0;
        var phys = _phys;
        var shutdownSkips = ShutdownSkipAddresses(phys);
        var known = phys.Buffers.Count - phys.Buffers.Keys.Count(shutdownSkips.Contains);
        // Local scratch, not the _physFullyUncontrolled field OnFrame owns:
        // this runs on the power-event thread while the engine may still tick.
        var fullyUncontrolled = new Dictionary<int, bool>();
        ComputeFullyUncontrolledPhysicals(
            _engine.Devices, _bridgeFrameIds, _store.Load().Devices.UncontrolledLightingDevices, fullyUncontrolled);
        foreach (var kv in phys.Buffers)
        {
            // PushFrameAsync swallows its own failures (cancellation included)
            // and drops the socket, so this is the only place the budget is
            // honoured - and the only reason a partial run is safe: resume
            // bounces the subprocess, which reconnects from scratch.
            ct.ThrowIfCancellationRequested();
            if (!_controller.IsConnected)
            {
                return new BlackoutReport(pushed, known, BlackoutSkip.Disconnected);
            }
            if (fullyUncontrolled.TryGetValue(kv.Key, out var skip) && skip)
            {
                continue;
            }
            if (shutdownSkips.Contains(kv.Key))
            {
                continue;
            }
            var buffer = kv.Value;
            Array.Clear(buffer, 0, buffer.Length);
            await _controller.PushFrameAsync(kv.Key, buffer, ct).ConfigureAwait(false);
            pushed++;
        }

        // This path wrote black outside OnFrame's bookkeeping; drop the
        // baselines so the first frame after resume always reaches hardware.
        _lastPushed.Clear();
        _lastPushTicks.Clear();
        var (persisted, persistTargets) = persistOff
            ? await PersistOffOnShutdownAsync(fullyUncontrolled, shutdownSkips, phys.Devices, ct).ConfigureAwait(false)
            : (0, 0);
        return new BlackoutReport(pushed, known, unsettled ? BlackoutSkip.Unsettled : BlackoutSkip.None, persisted, persistTargets);
    }

    /// <summary>
    /// OS shutdown only: commits "Off" to the Logitech G560 itself. Its live black is volatile and does
    /// not hold once the host stops feeding it, so the speaker's LEDs stay lit through power-off. Each
    /// save awaits the daemon's ACK, which comes after the controller thread ran it. The next start
    /// takes the speaker back through the normal direct-mode claim. Bounded by <paramref name="ct"/>.
    /// </summary>
    private async Task<(int Persisted, int Targets)> PersistOffOnShutdownAsync(
        Dictionary<int, bool> fullyUncontrolled, IReadOnlySet<int> shutdownSkips, IReadOnlyList<RgbDevice> targetsFrom, CancellationToken ct)
    {
        // A restore still running must finish first, or it could land after this Off and undo it.
        try { await _restoreGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (0, 0); }
        try
        {
            return await PersistOffHoldingGateAsync(fullyUncontrolled, shutdownSkips, targetsFrom, ct).ConfigureAwait(false);
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    private async Task<(int Persisted, int Targets)> PersistOffHoldingGateAsync(
        Dictionary<int, bool> fullyUncontrolled, IReadOnlySet<int> shutdownSkips, IReadOnlyList<RgbDevice> targetsFrom, CancellationToken ct)
    {
        var persisted = 0;
        var targets = 0;
        foreach (var device in targetsFrom)
        {
            if (!device.IsLogitechG560
                || shutdownSkips.Contains(device.Address)
                || (fullyUncontrolled.TryGetValue(device.Address, out var skip) && skip)
                || device.FindOffMode() is not { } off)
            {
                continue;
            }
            targets++;
            try
            {
                if (_controller.IsConnected && await _controller.SaveModeAsync(device.Address, off, ct).ConfigureAwait(false))
                {
                    persisted++;
                    var id = device.StableId;
                    _store.Update(st =>
                    {
                        if (!st.Devices.OffSavedLightingDevices.Contains(id))
                        {
                            st.Devices.OffSavedLightingDevices = [.. st.Devices.OffSavedLightingDevices, id];
                        }
                    });
                    _store.FlushNow();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return (persisted, targets);
    }

    private readonly SemaphoreSlim _restoreGate = new(1, 1);

    private string? _restoreSeen;
    private int _restorePending;

    /// <summary>The latest queued background restore, for tests to await.</summary>
    internal Task PendingRestore { get; private set; } = Task.CompletedTask;

    /// <summary>The deferred OpenRGB spawn the last <see cref="Activate"/> scheduled; it resets the loader-failure count.</summary>
    internal Task PendingStart
    {
        get
        {
            lock (_lock)
            {
                return _pendingStart ?? Task.CompletedTask;
            }
        }
    }

    private void OnStoreChangedRestoreOff()
    {
        if (!IsActive)
        {
            return;
        }
        var settings = _store.Load();
        if (settings.Devices.OffSavedLightingDevices.Count == 0)
        {
            return;
        }
        var key = $"{settings.Lighting.SleepBlackout}|{string.Join('\n', settings.Devices.UncontrolledLightingDevices)}";
        if (Interlocked.Exchange(ref _restoreSeen, key) == key)
        {
            return;
        }
        QueueRestore();
    }

    /// <summary>At most one run waits behind the one in flight; a change that lands mid-run schedules the next.</summary>
    private void QueueRestore()
    {
        if (Interlocked.Exchange(ref _restorePending, 1) == 1)
        {
            return;
        }
        PendingRestore = Task.Run(async () =>
        {
            try
            {
                Volatile.Write(ref _restorePending, 0);
                using var cts = new CancellationTokenSource(RestoreOffBudget);
                await RestoreSavedOffAsync(lightingOff: false, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[rgb-bridge] restoring saved off failed: {ex.Message}");
            }
        });
    }

    private static readonly TimeSpan RestoreOffBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LightingOffRestoreBudget = TimeSpan.FromSeconds(2);

    /// <summary>Lighting feature turned off: the daemon is about to stop, so undo any saved Off first. Skips at once when nothing is flagged or the daemon is not connected; a failure keeps the flag.</summary>
    internal void RestoreSavedOffForLightingOff()
    {
        if (_store.Load().Devices.OffSavedLightingDevices.Count == 0)
        {
            return;
        }
        if (!_controller.IsConnected)
        {
            ServiceLog.Warn("[rgb-bridge] saved off on the G560 not undone for lighting-off: OpenRGB is not connected");
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(LightingOffRestoreBudget);
            RestoreSavedOffAsync(lightingOff: true, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[rgb-bridge] restoring saved off on lighting-off failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Undoes a shutdown-saved Off on each flagged G560 that Nexus no longer drives for a blackout: sleep
    /// blackout off, the device uncontrolled, or <paramref name="lightingOff"/>. See
    /// <see cref="RgbDevice.FindRestoreMode"/> for the mode; the reported active_mode is not used because the
    /// daemon never sets it for this controller. The flag clears only on the daemon's ACK.
    /// </summary>
    internal async Task<int> RestoreSavedOffAsync(bool lightingOff, CancellationToken ct)
    {
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _store.Load();
            var saved = settings.Devices.OffSavedLightingDevices;
            if (saved.Count == 0 || !_controller.IsConnected)
            {
                return 0;
            }
            var blackoutOff = !settings.Lighting.SleepBlackout;
            var restored = 0;
            foreach (var device in Devices)
            {
                var id = device.StableId;
                if (!device.IsLogitechG560
                    || !saved.Contains(id)
                    || !(lightingOff || blackoutOff || OpenRgbZoneSupport.IsFullyUncontrolled(device, settings)))
                {
                    continue;
                }
                if (device.FindRestoreMode() is not { } mode)
                {
                    ServiceLog.Warn($"[rgb-bridge] saved off on {id} not undone: the controller lists no colors-none mode");
                    continue;
                }
                // The effect saved must read black to fall back to the factory cycle, and the daemon saves what is in its LED buffer.
                var blackLength = _phys.Buffers.TryGetValue(device.Address, out var live) ? live.Length : device.LedCount;
                await _controller.PushFrameAsync(device.Address, new RgbColor[blackLength], ct).ConfigureAwait(false);
                if (!await _controller.SaveModeAsync(device.Address, mode, ct).ConfigureAwait(false))
                {
                    ServiceLog.Warn($"[rgb-bridge] saved off on {id} not undone: the save was not acknowledged");
                    continue;
                }
                _store.Update(st => st.Devices.OffSavedLightingDevices = st.Devices.OffSavedLightingDevices.FindAll(x => x != id));
                _store.FlushNow();
                // The save made the restored effect the daemon's active mode; a device Nexus still drives must go back to direct
                // or every frame replays that effect.
                lock (_lock)
                {
                    _directModeApplied.Remove(device.Address);
                }
                if (!lightingOff && !OpenRgbZoneSupport.IsFullyUncontrolled(device, settings))
                {
                    try
                    {
                        await _controller.SetDirectModeAsync(device, ct).ConfigureAwait(false);
                        lock (_lock)
                        {
                            _directModeApplied.Add(device.Address);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ServiceLog.Warn($"[rgb-bridge] direct mode after restoring {id} failed: {ex.Message}");
                    }
                }
                restored++;
            }
            return restored;
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    /// <summary>
    /// Triggered by the OS power-resume event handler. Tears down and restarts
    /// the subprocess so devices re-init after the USB stack re-enumerates.
    /// </summary>
    public void OnSystemResume()
    {
        int known;
        lock (_lock)
        {
            ResetWatchdogLocked();
            // A second resume before the daemon relisted must not forget the devices the first one knew.
            known = Math.Max(_devices.Count, Volatile.Read(ref _expectedDevices));
        }
        Volatile.Write(ref _devicesAtResume, known);
        Interlocked.Exchange(ref _resumeTicks, NowTicks());
        _ramBus.RequestRecheck();
        BounceSubprocess("system-resume");
    }

    /// <summary>User-initiated rescan: re-runs detection inside the daemon (restarting it only when that cannot work).</summary>
    public void ForceRescan()
    {
        lock (_lock)
        { ResetWatchdogLocked(); }
        _ramBus.RequestRecheck();
        Redetect("user-rescan", detectorsChanged: false);
    }

    /// <summary>A competing RGB app exited: re-run detection for the controllers it held. Resets the watchdog, as the app may have been what the daemon was failing on.</summary>
    public void RecoverAfterConflictExit()
    {
        lock (_lock)
        { ResetWatchdogLocked(); }
        _ramBus.RequestRecheck();
        Redetect("conflict-exit", detectorsChanged: false);
    }

    private void ResetWatchdogLocked()
    {
        _watchdogGaveUp = false;
        _watchdogBouncesInWindow = 0;
        _watchdogWindowStartTicks = 0;
        _connectFailureLogged = false;
        Interlocked.Exchange(ref _daemonFailures, 0);
    }

    /// <summary>Restarts the daemon so it re-reads OpenRGB.json; manual device registrations are only picked up at launch.</summary>
    public void BounceForManualDevices() => BounceSubprocess("manual-devices");

    /// <summary>Queues a resize for the device with this stable id; its controller address is looked up when the resize is applied.</summary>
    public void RequestZoneResizeById(string deviceId, int zoneIndex, int newSize)
    {
        if (string.IsNullOrEmpty(deviceId) || zoneIndex < 0 || newSize < 0)
            return;
        _pendingIdZoneResizes.Enqueue(new PendingIdResize(deviceId, zoneIndex, newSize, DateTime.UtcNow.Ticks));
        if (IsActive && _controller.IsConnected)
        {
            _ = Task.Run(async () =>
            {
                try
                { await RefreshDevicesAsync().ConfigureAwait(false); }
                catch (Exception ex) { Console.Error.WriteLine($"[rgb-bridge] resize-triggered refresh failed: {ex.Message}"); }
            });
        }
    }

    /// <summary>The controller address of the device with this stable id, or -1 when it is not in the list.</summary>
    internal static int AddressOfDevice(IReadOnlyList<RgbDevice> devices, string deviceId)
    {
        foreach (var d in devices)
        {
            if (d.StableId == deviceId)
                return d.Address;
        }
        return -1;
    }

    /// <summary>
    /// Queue a motherboard ARGB zone resize. Applied via OpenRGB's RESIZEZONE
    /// opcode on the next refresh pass under the refresh semaphore, so it never
    /// collides with an in-flight frame push. Idempotent.
    /// </summary>
    public void RequestZoneResize(int physicalIndex, int zoneIndex, int newSize)
    {
        if (physicalIndex < 0 || zoneIndex < 0 || newSize < 0)
            return;
        _pendingZoneResizes.Enqueue((physicalIndex, zoneIndex, newSize));
        if (IsActive && _controller.IsConnected)
        {
            _ = Task.Run(async () =>
            {
                try
                { await RefreshDevicesAsync().ConfigureAwait(false); }
                catch (Exception ex) { Console.Error.WriteLine($"[rgb-bridge] resize-triggered refresh failed: {ex.Message}"); }
            });
        }
    }

    /// <summary>
    /// Start identifying a logical lighting device (whole OpenRGB device or a
    /// single motherboard zone). OnFrame consults the override and flashes the
    /// zone's slice white on / off until the duration elapses. The active
    /// lighting effect keeps running underneath; identify recovers automatically
    /// when the window closes.
    /// </summary>
    public void BeginIdentify(string id, int durationMs)
    {
        if (string.IsNullOrEmpty(id))
            return;
        durationMs = Math.Clamp(durationMs, 250, 10000);
        var now = DateTime.UtcNow.Ticks;
        var expiration = now + TimeSpan.FromMilliseconds(durationMs).Ticks;
        _identifyOverrides[id] = (now, expiration);
    }

    /// <summary>
    /// Re-run detection inside the running daemon: push the rewritten detector
    /// settings when they changed, then REQUEST_RESCAN, which closes every
    /// controller and detects again. Falls back to a restart when there is no
    /// connection, the daemon refuses, or the previous pass never completed
    /// (a wedged pass makes every later rescan a no-op).
    /// </summary>
    private void Redetect(string reason, bool detectorsChanged, bool release = false)
    {
        if (release)
        {
            Volatile.Write(ref _pendingRelease, 1);
        }
        if (RefuseRestartDuringShutdown(reason))
        {
            return;
        }
        if (!IsActive)
        {
            ServiceLog.Info($"[rgb-bridge] re-detect skipped ({reason}): bridge not active");
            return;
        }
        Task? pendingStart;
        lock (_lock)
        { pendingStart = _pendingStart; }
        if (pendingStart is not null && !pendingStart.IsCompleted)
        {
            ServiceLog.Info($"[rgb-bridge] re-detect skipped ({reason}): deferred spawn still pending");
            return;
        }
        var requested = Interlocked.Read(ref _redetectRequestedTicks);
        if (!_controller.IsConnected || (requested != 0 && DateTime.UtcNow.Ticks - requested > DetectionStallLimit.Ticks))
        {
            BounceSubprocess(reason, release);
            return;
        }
        HoldUnfinishedFirstPass();
        if (DetectionInProgress())
        {
            // The daemon skips a rescan while a pass runs, and that pass may have
            // read the detector settings before this change.
            lock (_lock)
            {
                _deferredRedetectReason = reason;
                _deferredDetectorsChanged |= detectorsChanged;
            }
            ServiceLog.Info($"[rgb-bridge] re-detect ({reason}) deferred until the running detection completes");
            return;
        }

        lock (_lock)
        {
            if (reason is "user-rescan" or "conflict-exit")
            {
                _loggedDeviceSignatures.Clear();
            }
            _loggedResizeOutcomes.Clear();
        }
        detectorsChanged |= _proc.RamDetectorsStale;
        ServiceLog.Info($"[rgb-bridge] re-detecting in place ({reason})");
        MarkDetectionActivity();
        Interlocked.Exchange(ref _redetectRequestedTicks, DateTime.UtcNow.Ticks);
        _ = Task.Run(async () =>
        {
            try
            {
                // Read before the wait: a kill that ends meanwhile must still count as having held this rescan.
                var held = SmbusKillActive();
                var gate = WaitForSmbusKillGateAsync();
                if (held || !gate.IsCompleted)
                {
                    await gate.ConfigureAwait(false);
                    // The OS shutdown check comes first: it also drops the state the lights-off would wait on.
                    if (!IsActive || RefuseRestartDuringShutdown(reason))
                    {
                        return;
                    }
                    if (_proc.KillGate.IsStopping)
                    {
                        DropPendingDetection();
                        return;
                    }
                    MarkDetectionActivity();
                    Interlocked.Exchange(ref _redetectRequestedTicks, DateTime.UtcNow.Ticks);
                }
                if (detectorsChanged)
                {
                    var detectors = _proc.RefreshDetectorOverrides(out var launch);
                    if (detectors is null || !await _controller.SetSettingsAsync("Detectors", detectors, () => _proc.IsCurrentLaunch(launch)).ConfigureAwait(false))
                    {
                        if (!_proc.IsCurrentLaunch(launch) && _proc.IsRunningAfterPendingStart())
                        {
                            ServiceLog.Info($"[rgb-bridge] re-detect ({reason}) dropped: the daemon was relaunched, which applies the detector settings and detects");
                            return;
                        }
                        ServiceLog.Warn($"[rgb-bridge] re-detect ({reason}): daemon did not take the detector settings, restarting it");
                        BounceSubprocess(reason, release);
                        return;
                    }
                }
                if (await _controller.RescanAsync().ConfigureAwait(false))
                {
                    // The daemon closes every controller on a rescan, which hands them back.
                    Volatile.Write(ref _pendingRelease, 0);
                }
                else
                {
                    ServiceLog.Warn($"[rgb-bridge] re-detect ({reason}): rescan refused, restarting the daemon");
                    BounceSubprocess(reason, release);
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[rgb-bridge] re-detect ({reason}) failed: {ex.Message}; restarting the daemon");
                BounceSubprocess(reason, release);
            }
        });
    }

    /// <summary>
    /// A device with neither serial nor location (an RTX Founders Edition) would
    /// take its id from its list position, which moves whenever a device ahead of
    /// it comes or goes and drags every per-device setting with it. Each keeps the
    /// id it first had, pinned by name and same-name ordinal. Runs before
    /// anything reads <see cref="RgbDevice.StableId"/>, which is cached.
    /// </summary>
    private void PinFallbackIds(IReadOnlyList<RgbDevice> devices)
    {
        SettleSmbusIds(devices);
        var added = OpenRgbPinnedIds.Assign(devices, _store.Load().Devices.OpenRgbPinnedIds);
        if (added.Count == 0)
        {
            return;
        }
        _store.Update(s =>
        {
            var next = new Dictionary<string, string>(s.Devices.OpenRgbPinnedIds, StringComparer.Ordinal);
            foreach (var kv in added)
            {
                next[kv.Key] = kv.Value;
            }
            s.Devices.OpenRgbPinnedIds = next;
        });
    }

    private readonly SmbusIdSettlement.Session _smbusIds = new();

    /// <summary>Profile files the Linux i2c id move rewrites; it waits until this is set.</summary>
    public ProfileManager? Profiles { get; set; }

    private void SettleSmbusIds(IReadOnlyList<RgbDevice> devices)
    {
        try
        {
            SmbusIdSettlement.Apply(devices, _store, _sceneStore, Profiles, _smbusIds, DetectionInProgress());
        }
        catch (Exception ex)
        {
            _smbusIds.Failed = true;
            ServiceLog.Warn($"[openrgb] Linux i2c id move failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Whether the OS is going down; replaceable so a test need not flip the process-wide flag.</summary>
    internal Func<bool> OsShuttingDown { get; set; } = () => Lifecycle.HostShutdown.IsOsShutdown;

    /// <summary>Once the OS is going down, a daemon restart or rescan only competes with the lights-off.</summary>
    private bool RefuseRestartDuringShutdown(string reason)
    {
        if (!OsShuttingDown())
        {
            return false;
        }
        ServiceLog.Info($"[rgb-bridge] {reason} skipped: OS shutting down");
        DropPendingDetection();
        return true;
    }

    // A rescan or spawn that will not happen gets no COMPLETE to clear these, so the lights-off must not wait on them.
    // A rescan already requested cannot be retried by the bounce it falls back to either.
    private void DropPendingDetection()
    {
        Interlocked.Exchange(ref _redetectRequestedTicks, 0);
        Interlocked.Exchange(ref _detectionActivityTicks, 0);
        Volatile.Write(ref _detectionStartedSeen, 0);
        OpenRgbDetectorMap.EndHold();
    }

    internal Func<bool> SmbusKillActive { get; set; } = () => SmbusKillGate.Shared.IsActive;

    /// <summary>Waits for an SMBus app's kill to release the mutex before a rescan; replaceable in tests.</summary>
    internal Func<Task> WaitForSmbusKillGateAsync { get; set; } = () => SmbusKillGate.Shared.WaitIfActiveAsync();

    private void StartDaemon()
    {
        var held = SmbusKillActive();
        // Also armed by the spawn itself; a missing daemon binary spawns nothing.
        ArmInitialDetection();
        _proc.Start();
        if (!held)
        {
            return;
        }
        // A stop that ended the hold also refused the spawn.
        if (_proc.KillGate.IsStopping)
        {
            DropPendingDetection();
        }
        else
        {
            // Time spent held back by a kill must not use up the detection quiet window.
            MarkDetectionActivity();
        }
    }

    private void ArmInitialDetection()
    {
        Interlocked.Exchange(ref _initialActivityTicks, NowTicks());
        Volatile.Write(ref _initialProgressSeen, 0);
        Volatile.Write(ref _initialDetectionPending, 1);
    }

    // A missed COMPLETE must not leave the first pass open for a later hotplug's PROGRESS to extend.
    private bool FirstPassStillRunning()
    {
        if (Volatile.Read(ref _initialDetectionPending) == 0)
        {
            return false;
        }
        if (NowTicks() - Interlocked.Read(ref _initialActivityTicks) < DetectionStallLimit.Ticks)
        {
            return true;
        }
        Volatile.Write(ref _initialDetectionPending, 0);
        return false;
    }

    /// <summary>
    /// A daemon's first pass can start before we connect, so no STARTED is seen and a slow detector outlasts the quiet
    /// window. A rescan asked for then would be skipped by the daemon, so progress seen within the stall limit holds it
    /// until COMPLETE. Only a rescan request does this; the device list commits as before.
    /// </summary>
    private void HoldUnfinishedFirstPass()
    {
        if (FirstPassStillRunning() && Volatile.Read(ref _initialProgressSeen) != 0)
        {
            Volatile.Write(ref _detectionStartedSeen, 1);
            MarkDetectionActivity();
        }
    }

    private void MarkDetectionActivity()
    {
        Interlocked.Exchange(ref _detectionActivityTicks, NowTicks());
        OpenRgbDetectorMap.BeginHold();
    }

    /// <summary>True while detection is visibly running, so a commit would show a half-detected list.</summary>
    private bool DetectionInProgress()
    {
        var holdGeneration = OpenRgbDetectorMap.HoldGeneration;
        var last = Interlocked.Read(ref _detectionActivityTicks);
        var holds = last != 0
            && DetectionHolds(TimeSpan.FromTicks(NowTicks() - last), Volatile.Read(ref _detectionStartedSeen) != 0, _controller.IsConnected);
        if (!holds && OpenRgbDetectorMap.HoldActive)
        {
            OpenRgbDetectorMap.EndHold(holdGeneration);
        }
        return holds;
    }

    /// <summary>A detector can run long with no progress packet, so a seen STARTED holds until COMPLETE (or the stall limit); without one only the quiet window holds.</summary>
    internal static bool DetectionHolds(TimeSpan sinceActivity, bool startedSeen, bool connected)
        => sinceActivity < DetectionQuietWindow || (startedSeen && connected && sinceActivity < DetectionStallLimit);

    /// <summary>
    /// Progress only extends a pass already under way. Hotplug runs a detector
    /// for the arriving device with no STARTED around it, and holding the list
    /// for that would keep the new device undriven for the whole window.
    /// </summary>
    private void OnDetectionProgress()
    {
        if (FirstPassStillRunning())
        {
            Interlocked.Exchange(ref _initialActivityTicks, NowTicks());
            Volatile.Write(ref _initialProgressSeen, 1);
        }
        if (DetectionInProgress())
        {
            MarkDetectionActivity();
        }
    }

    private void OnDetectionStateChanged(bool detecting)
    {
        if (detecting)
        {
            Volatile.Write(ref _detectionStartedSeen, 1);
            MarkDetectionActivity();
            return;
        }
        Volatile.Write(ref _detectionStartedSeen, 0);
        Volatile.Write(ref _initialDetectionPending, 0);
        RaiseDaemonStateReset();
        OpenRgbDetectorMap.EndHold();
        Interlocked.Exchange(ref _detectionActivityTicks, 0);
        Interlocked.Exchange(ref _redetectRequestedTicks, 0);
        // A finished pass is the truth for this daemon, even an empty one.
        if (Volatile.Read(ref _expectedDevices) > 0)
        {
            ServiceLog.Info($"[resume] detection pass finished; {Volatile.Read(ref _expectedDevices)} devices were known before the restart");
        }
        DisarmSettleStall();
        string? deferred;
        bool deferredDetectors;
        lock (_lock)
        {
            deferred = _deferredRedetectReason;
            deferredDetectors = _deferredDetectorsChanged;
            _deferredRedetectReason = null;
            _deferredDetectorsChanged = false;
        }
        if (!IsActive)
        {
            return;
        }
        if (deferred is not null && !OsShuttingDown())
        {
            Redetect(deferred, deferredDetectors);
            return;
        }
        ScheduleRefresh();
    }

    /// <summary>A refused write means our map of the daemon is wrong (sizes or ids): re-read it.</summary>
    private void OnWriteRejected(int address, uint packetId, uint status)
    {
        // During a rescan every push targets ids that no longer exist; COMPLETE re-reads.
        if (!IsActive || DetectionInProgress())
        {
            return;
        }
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastRejectLogTicks);
        if (now - last > TimeSpan.FromSeconds(30).Ticks && Interlocked.CompareExchange(ref _lastRejectLogTicks, now, last) == last)
        {
            ServiceLog.Warn($"[rgb-bridge] daemon refused packet {packetId} for controller {address} (status {status}); re-reading the device list");
        }
        // Bounded, so a refusal that survives a re-read cannot turn into a fetch per frame.
        var lastRefresh = Interlocked.Read(ref _lastRejectRefreshTicks);
        if (now - lastRefresh > TimeSpan.FromSeconds(2).Ticks && Interlocked.CompareExchange(ref _lastRejectRefreshTicks, now, lastRefresh) == lastRefresh)
        {
            ScheduleRefresh();
        }
    }

    private void BounceSubprocess(string reason, bool release = false)
    {
        if (release)
        {
            Volatile.Write(ref _pendingRelease, 1);
        }
        if (RefuseRestartDuringShutdown(reason))
        {
            return;
        }
        if (!IsActive)
        {
            ServiceLog.Info($"[rgb-bridge] bounce skipped ({reason}): bridge not active");
            return;
        }

        Task? pendingStart;
        lock (_lock)
        { pendingStart = _pendingStart; }
        if (pendingStart is not null && !pendingStart.IsCompleted)
        {
            // The deferred spawn has not run yet. It performs the detection a
            // bounce would force, and starting the process here would skip the
            // SMBus wait that spawn exists for.
            ServiceLog.Info($"[rgb-bridge] bounce skipped ({reason}): deferred spawn still pending");
            return;
        }

        Interlocked.Exchange(ref _lastConnectAttemptTicks, 0);
        lock (_lock)
        {
            // A bounce reconstructs every controller, so an identical list is still
            // new information. Only these reasons can settle unchanged; a
            // topology or exclusion bounce alters the list, so its signature re-logs
            // on its own and clearing here would re-print the block on every flap.
            if (reason is "user-rescan" or "system-resume" or "watchdog" or "conflict-exit")
            {
                _loggedDeviceSignatures.Clear();
            }
            _loggedResizeOutcomes.Clear();
        }
        if (SettleStallEnabled && reason is "system-resume" or "watchdog" or "settle-stall")
        {
            // Only restarts that must bring the same devices back arm the stall check; a manual-device or
            // detector change can legitimately list fewer, down to none.
            lock (_lock)
            {
                if (_devices.Count > Volatile.Read(ref _expectedDevices))
                {
                    Volatile.Write(ref _expectedDevices, _devices.Count);
                }
            }
            if (reason != "settle-stall")
            {
                Volatile.Write(ref _settleStallBounces, 0);
            }
        }
        Interlocked.Increment(ref _bounceCount);
        ServiceLog.Info($"[rgb-bridge] bouncing subprocess ({reason})");
        Volatile.Write(ref _detectionStartedSeen, 0);
        MarkDetectionActivity();
        Interlocked.Exchange(ref _redetectRequestedTicks, 0);
        Interlocked.Exchange(ref _daemonFailures, 0);
        _ = Task.Run(async () =>
        {
            // A daemon that is wedged, or whose devices just re-enumerated after sleep, has no writes worth waiting for.
            await StopForBounceAsync(reason).ConfigureAwait(false);
            // Failures counted against the old daemon (a reconnect during its exit, a refused write) say nothing about the new one.
            Interlocked.Exchange(ref _daemonFailures, 0);
            try
            { await _controller.DisconnectAsync().ConfigureAwait(false); }
            catch { }
            await Task.Delay(500).ConfigureAwait(false);
            _proc.ResetLoaderFailures();
            StartDaemon();
            // The one deadline that notices a daemon which never lists its devices; the commit or a finished pass disarms it.
            if (Volatile.Read(ref _expectedDevices) > 0)
            {
                Volatile.Write(ref _settleWaitsForConnect, 0);
                ArmSettleCheck(SettleStallTimeout, fresh: true);
            }
            // The relaunch rewrote the overrides and detects from scratch.
            lock (_lock)
            {
                _deferredRedetectReason = null;
                _deferredDetectorsChanged = false;
            }
            ServiceLog.Info($"[rgb-bridge] bounce ({reason}): daemon restarted, reconnecting");
            await EnsureConnectedAsync().ConfigureAwait(false);
        });
    }

    /// <summary>
    /// The daemon stop of a bounce. A forced stop (wedged daemon, resume) cannot ask for anything and leaves a pending
    /// release for the next stop that can; a graceful one carries it, and it is spent only once the daemon exited by itself
    /// without reporting a controller left unreleased.
    /// </summary>
    internal async Task StopForBounceAsync(string reason)
    {
        var graceful = reason is not ("watchdog" or "settle-stall" or "lhm-stall" or "system-resume");
        var carry = graceful && Volatile.Read(ref _pendingRelease) != 0;
        var outcome = await StopDaemonAsync(graceful, release: carry).ConfigureAwait(false);
        if (carry && outcome == OpenRgbProcessManager.GracefulStopOutcome.Exited)
        {
            Volatile.Write(ref _pendingRelease, 0);
        }
    }

    /// <summary>Test seam: ask for a release the way a device leaving Nexus control does.</summary>
    internal void RequestReleaseForTest() => Volatile.Write(ref _pendingRelease, 1);

    internal bool PendingReleaseForTest => Volatile.Read(ref _pendingRelease) != 0;

    /// <summary>One connect/refresh failure; past the threshold and outside the floor and per-window cap, bounces the daemon.</summary>
    private void RecordDaemonFailure(string what, string detail)
    {
        var uptime = (DaemonUptimeProbe ?? (() => _proc.Uptime))();
        if (uptime < DaemonWarmup)
        {
            return;
        }
        var now = DateTime.UtcNow.Ticks;
        lock (_lock)
        {
            // A fresh window re-arms a watchdog that gave up in the previous one.
            if (_watchdogWindowStartTicks == 0 || now - _watchdogWindowStartTicks > WatchdogWindow.Ticks)
            {
                _watchdogWindowStartTicks = now;
                _watchdogBouncesInWindow = 0;
                _watchdogGaveUp = false;
            }
            if (_watchdogGaveUp)
            {
                return;
            }
        }
        var failures = Interlocked.Increment(ref _daemonFailures);
        ServiceLog.Warn($"[rgb-bridge] daemon {what} failed ({failures}/{WatchdogFailureThreshold}, daemon up {uptime.TotalSeconds:F0}s): {detail}");
        if (failures < WatchdogFailureThreshold)
        {
            return;
        }
        Interlocked.Exchange(ref _daemonFailures, 0);

        if (!TryClaimWatchdogBounce(now, out var gaveUp))
        {
            if (gaveUp)
            {
                ScheduleSelfRestart("daemon watchdog budget exhausted");
            }
            return;
        }
        BounceSubprocess("watchdog");
    }

    /// <summary>Spends one of the shared watchdog restarts: false inside the floor, or once the window's cap is used (then the watchdog gives up until the next rescan).</summary>
    private bool TryClaimWatchdogBounce(long now, out bool gaveUp)
    {
        gaveUp = false;
        lock (_lock)
        {
            if (_watchdogWindowStartTicks == 0 || now - _watchdogWindowStartTicks > WatchdogWindow.Ticks)
            {
                _watchdogWindowStartTicks = now;
                _watchdogBouncesInWindow = 0;
                _watchdogGaveUp = false;
            }
            if (_lastWatchdogBounceTicks != 0 && now - _lastWatchdogBounceTicks < WatchdogFloor.Ticks)
            {
                return false;
            }
            if (_watchdogBouncesInWindow >= WatchdogMaxBounces)
            {
                _watchdogGaveUp = true;
                gaveUp = true;
                ServiceLog.Warn($"[rgb-bridge] watchdog: {WatchdogMaxBounces} restarts in {WatchdogWindow.TotalMinutes:F0} min and the daemon keeps wedging; giving up until the next rescan");
                return false;
            }
            _watchdogBouncesInWindow++;
            _lastWatchdogBounceTicks = now;
            return true;
        }
    }

    /// <summary>Walk age for the [resume] lines: the running walk if any, else time since the last one.</summary>
    internal static string LhmWalkSummary(LhmWalkWatch? source = null)
    {
        var watch = source ?? LhmWalkWatch.Shared;
        if (watch.CurrentWalkAge is { } running)
        {
            var item = watch.CurrentItem is { } at ? $", inside {at.Item} for {at.Age.TotalSeconds:F0}s" : "";
            return $"lhm walk running {running.TotalSeconds:F0}s{item}, stale={watch.IsStale}";
        }
        return watch.SinceLastWalk is { } since ? $"lhm last walk {since.TotalSeconds:F0}s ago, stale={watch.IsStale}" : "lhm no walk yet";
    }

    /// <summary>
    /// Every condition must hold: a hook is wired, a resume happened within the window, devices were known
    /// before it, the SMBus mutex is held, and this resume has not already restarted the service.
    /// </summary>
    internal bool MaybeSelfRestart(string source)
    {
        if (!SelfRestartPreconditions(out var restart, out var resume, out var devices) || !MutexHeldForWindow(resume))
        {
            return false;
        }
        if (Interlocked.Exchange(ref _selfRestartResumeTicks, resume) == resume)
        {
            return false;
        }
        return restart($"{source}, {devices} devices known before the suspend, smbus mutex=held, {LhmWalkSummary(WalkWatch)}");
    }

    private bool SelfRestartPreconditions(out Func<string, bool> restart, out long resume, out int devices)
    {
        restart = SelfRestart!;
        resume = Interlocked.Read(ref _resumeTicks);
        devices = Volatile.Read(ref _devicesAtResume);
        return SelfRestart is not null && resume != 0 && NowTicks() - resume <= SelfRestartWindow.Ticks && devices > 0;
    }

    /// <summary>
    /// First settle failure with the mutex held: a daemon restart has never released a held mutex, so restart the service now.
    /// True means a self-restart is being decided and the daemon restart is skipped; a wait that finds the mutex free hands the
    /// resume back to the daemon-restart path.
    /// </summary>
    private bool EarlySelfRestart()
    {
        if (!SelfRestartPreconditions(out _, out var resume, out _)
            || Interlocked.Read(ref _selfRestartRefusedResume) == resume)
        {
            return false;
        }
        if (Interlocked.CompareExchange(ref _selfRestartDeciding, 1, 0) != 0)
        {
            return true;
        }
        _ = Task.Run(() =>
        {
            var restarted = false;
            try
            {
                restarted = MaybeSelfRestart("settle-stall, mutex held on the first settle check");
            }
            catch (Exception ex)
            {
                // A failed decision is a refusal: the daemon restart must still happen.
                ServiceLog.Warn($"[resume] service self-restart decision failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _selfRestartDeciding, 0);
            }
            if (!restarted)
            {
                Interlocked.Exchange(ref _selfRestartRefusedResume, resume);
                // Hand the resume back to the daemon restart right away.
                ArmSettleCheck(TimeSpan.Zero);
            }
        });
        return true;
    }

    internal LhmWalkWatch WalkWatch { get; set; } = LhmWalkWatch.Shared;

    internal string? MutexWaitSummary { get; private set; }

    /// <summary>How long the mutex must stay unavailable before a service restart is justified; a brief hold by a monitoring tool ends the wait early.</summary>
    internal TimeSpan SelfRestartMutexWindow { get; set; } = TimeSpan.FromMilliseconds(4500);

    /// <summary>Waits the window out on the mutex itself: the wait ends the moment the mutex frees, and a timeout means it was held throughout.</summary>
    private bool MutexHeldForWindow(long resume)
    {
        var walkAtStart = LhmWalkSummary(WalkWatch);
        // One wait: a released mutex goes to its first waiter, so a holder with gaps would let the daemon's detection in. A timeout means a continuous hold.
        var state = SmbusMutexWait(SelfRestartMutexWindow);
        var walkAtEnd = LhmWalkSummary(WalkWatch);
        // Our own conflict kill holds the mutex for as long as the app takes to die.
        var held = state == "held" && !SmbusKillActive();
        MutexWaitSummary = $"smbus mutex wait {SelfRestartMutexWindow.TotalSeconds:F1}s: {state} (restart={held}); walk at start: {walkAtStart}; at end: {walkAtEnd}";
        if (Interlocked.Exchange(ref _heldDiagResume, resume) != resume)
        {
            ServiceLog.Info($"[resume] {MutexWaitSummary}; holder process is not obtainable in-process");
        }
        if (held && Interlocked.Exchange(ref _quiesceProbeResume, resume) != resume)
        {
            ProbeHolderByQuiesce();
        }
        return held;
    }

    /// <summary>Pauses our own DIMM reads, waits for the walk to leave its memory item, and samples once: free means our reads held it, held means another process does.</summary>
    private void ProbeHolderByQuiesce()
    {
        WalkWatch.QuiesceSpdFor(SelfRestartQuiesceWait + QuiesceExpiryMargin);
        var started = Stopwatch.GetTimestamp();
        var left = WalkWatch.WaitUntilOutsideSmbusItem(SelfRestartQuiesceWait);
        var waited = Stopwatch.GetElapsedTime(started);
        var state = SmbusMutexProbe();
        HolderProbeResult = left
            ? $"{state}; {(state == "held" ? "still held with our DIMM reads paused, so not our DIMM reads" : "free once our DIMM reads paused, or the hold ended on its own")}"
            : $"{state}; inconclusive, the walk was still inside {WalkWatch.CurrentItem?.Item ?? "a memory item"} after {waited.TotalSeconds:F1}s";
        ServiceLog.Info($"[resume] smbus mutex after pausing our DIMM reads: {HolderProbeResult}");
    }

    internal string? HolderProbeResult { get; private set; }

    /// <summary>How much longer than the wait our DIMM reads stay paused, so a restart that refuses cannot leave them paused for long.</summary>
    private static readonly TimeSpan QuiesceExpiryMargin = TimeSpan.FromSeconds(7);

    internal TimeSpan SelfRestartQuiesceWait { get; set; } = TimeSpan.FromSeconds(3);

    private void ScheduleSelfRestart(string source) => _ = Task.Run(() => MaybeSelfRestart(source));

    internal Func<string> SmbusMutexProbe { get; set; } = ProbeSmbusMutex;

    /// <summary>Blocks up to the timeout on the SMBus mutex: "held" on timeout, otherwise the state it was acquired in.</summary>
    internal Func<TimeSpan, string> SmbusMutexWait { get; set; } = SmbusMutexReader.Wait;

    /// <summary>A wedged LHM walk may hold the SMBus mutex the daemon's DIMM detection waits on; a daemon-held mutex is released by restarting it.</summary>
    internal void OnLhmWalkStalled(TimeSpan age)
    {
        if (!IsActive)
        {
            return;
        }
        // A walk stuck on hardware outside a memory item or the SPD gate cannot hold the mutex, so the daemon is innocent.
        if (WalkWatch.CurrentItem is { } stuckAt && !LhmWalkWatch.IsSmbusItem(stuckAt.Item))
        {
            ServiceLog.Info($"[resume] LHM walk stalled {age.TotalSeconds:F0}s inside {stuckAt.Item}, not an SMBus item; daemon left running");
            return;
        }
        var mutex = SmbusMutexProbe();
        if (mutex != "held")
        {
            ServiceLog.Info($"[resume] LHM walk stalled {age.TotalSeconds:F0}s, smbus mutex={mutex}; daemon left running");
            return;
        }
        if (!TryClaimWatchdogBounce(NowTicks(), out var gaveUp))
        {
            ServiceLog.Warn($"[resume] LHM walk stalled {age.TotalSeconds:F0}s with the smbus mutex held; no daemon restart budget left");
            if (gaveUp)
            {
                ScheduleSelfRestart("LHM stall, daemon restart budget exhausted");
            }
            return;
        }
        ServiceLog.Warn($"[resume] LHM walk stalled {age.TotalSeconds:F0}s with the smbus mutex held; restarting the daemon in case it is the holder");
        BounceSubprocess("lhm-stall");
    }

    private void DisarmSettleStall()
    {
        Volatile.Write(ref _expectedDevices, 0);
        Volatile.Write(ref _settleStallBounces, 0);
        Volatile.Write(ref _settleWaitsForConnect, 0);
        lock (_settleTimerLock)
        {
            _settleTimer?.Disarm();
        }
    }

    private readonly object _settleTimerLock = new();
    private IOneShot? _settleTimer;
    // 1 while a settle check found no daemon session and waits for the connect; Interlocked.
    private int _settleWaitsForConnect;
    // Looks that found the stall due and could not act; reset by a fresh arm and capped so a daemon that never answers is not re-checked forever. Guarded by _settleTimerLock.
    private int _settleRechecks;
    private const int SettleMaxRechecks = 12;
    internal Task? LastSettleDeadlineCheck { get; private set; }
    private int _settleLooks;
    internal int SettleLookCount => Volatile.Read(ref _settleLooks);
    internal bool RefreshInFlight => _refreshSemaphore.CurrentCount == 0;

    /// <summary>Creates the deadline timers; replaceable so tests fire them by hand.</summary>
    internal Func<Action, IOneShot> OneShotFactory { get; set; } = fire => new TimerOneShot(fire);

    // Bumped by every arm that did not come from a look finishing, so a look that raced one never replaces it; guarded by _settleTimerLock.
    private int _settleGeneration;
    private bool _settleTimerClosed;
    // 0 idle, 1 a look runs, 2 a look runs and another arrived meanwhile; Interlocked.
    private int _lookState;

    private void ArmSettleCheck(TimeSpan due, bool fresh = false)
    {
        lock (_settleTimerLock)
        {
            if (_settleTimerClosed || Volatile.Read(ref _expectedDevices) == 0)
            {
                return;
            }
            _settleGeneration++;
            if (fresh)
            {
                _settleRechecks = 0;
            }
            (_settleTimer ??= OneShotFactory(OnSettleDeadline)).Arm(due);
        }
    }

    /// <summary>Arms the next look a finished look asked for, unless a newer arm landed while it ran. A look that was only deferred is not counted against the cap.</summary>
    private void RearmSettleCheck(int generation, TimeSpan due, bool counted)
    {
        lock (_settleTimerLock)
        {
            if (_settleTimerClosed || generation != _settleGeneration || Volatile.Read(ref _expectedDevices) == 0)
            {
                return;
            }
            if (counted && ++_settleRechecks > SettleMaxRechecks)
            {
                ServiceLog.Warn($"[resume] settle check stopped after {SettleMaxRechecks} looks that found the stall due and could not act; the next daemon restart arms it again");
                return;
            }
            (_settleTimer ??= OneShotFactory(OnSettleDeadline)).Arm(due);
        }
    }

    /// <summary>One look at a time; a deadline that fires during a look is coalesced into exactly one more look after it.</summary>
    private void OnSettleDeadline()
    {
        for (;;)
        {
            var state = Volatile.Read(ref _lookState);
            if (state == 0)
            {
                if (Interlocked.CompareExchange(ref _lookState, 1, 0) == 0)
                {
                    LastSettleDeadlineCheck = Task.Run(RunSettleLooksAsync);
                    return;
                }
            }
            else if (state == 2 || Interlocked.CompareExchange(ref _lookState, 2, 1) == 1)
            {
                return;
            }
        }
    }

    private async Task RunSettleLooksAsync()
    {
        do
        {
            try
            {
                int generation;
                lock (_settleTimerLock)
                {
                    generation = _settleGeneration;
                }
                var (next, counted) = await LookAtSettleAsync().ConfigureAwait(false);
                if (next is { } due)
                {
                    RearmSettleCheck(generation, due, counted);
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[resume] settle check failed: {ex.Message}");
            }
        }
        while (Interlocked.CompareExchange(ref _lookState, 0, 1) != 1 && Interlocked.Exchange(ref _lookState, 1) == 2);
    }

    /// <summary>
    /// The settle deadline: one look at a daemon restarted with devices known. Returns when to look again, or null when the
    /// stall was handled or no longer applies; the commit, a finished pass and the give-up all disarm it.
    /// </summary>
    internal async Task<TimeSpan?> EvaluateSettleStallAsync() => (await LookAtSettleAsync().ConfigureAwait(false)).Next;

    /// <summary>The look itself. Counted is false for a look that only found the stall not yet due, which says nothing about a stuck daemon.</summary>
    private async Task<(TimeSpan? Next, bool Counted)> LookAtSettleAsync()
    {
        Interlocked.Increment(ref _settleLooks);
        if (!IsActive || Volatile.Read(ref _expectedDevices) == 0)
        {
            return (null, false);
        }
        if (!SettleStallDue(out _, out var sinceSpawn, out _))
        {
            return (Volatile.Read(ref _expectedDevices) == 0 ? null : SettleRecheckDelay(sinceSpawn), false);
        }
        // A dropped session is the reconnect path; the connect arms the next look.
        if (!_controller.IsConnected)
        {
            return (WaitForConnect(), true);
        }
        // A full fetch in flight must not be queued behind.
        if (_refreshSemaphore.CurrentCount == 0)
        {
            return (DetectionQuietWindow, true);
        }
        IReadOnlyList<int> addresses;
        try
        {
            addresses = await _controller.GetControllerAddressesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordDaemonFailure("refresh", ex.Message);
            return (DetectionQuietWindow, true);
        }
        if (!_controller.IsConnected)
        {
            return (WaitForConnect(), true);
        }
        if (addresses.Count > 0)
        {
            // Devices are listed; the refresh that commits them disarms the check.
            return (null, true);
        }
        if (RecoverSettleStall())
        {
            return (null, true);
        }
        return (Volatile.Read(ref _expectedDevices) == 0 ? null : WatchdogFloor, true);
    }

    /// <summary>Records that a look found no session. A connect that landed meanwhile is looked at now instead of missed.</summary>
    private TimeSpan? WaitForConnect()
    {
        Volatile.Write(ref _settleWaitsForConnect, 1);
        return _controller.IsConnected && Interlocked.Exchange(ref _settleWaitsForConnect, 0) == 1 ? TimeSpan.Zero : null;
    }

    /// <summary>Added to a computed look time so the look lands just after the condition it waits for.</summary>
    private static readonly TimeSpan SettleDeadlineSlack = TimeSpan.FromMilliseconds(10);

    /// <summary>When the settle check can next be due: the spawn timeout, or the end of the detection quiet window.</summary>
    private TimeSpan SettleRecheckDelay(TimeSpan sinceSpawn)
    {
        var slack = SettleDeadlineSlack;
        if (sinceSpawn < SettleStallTimeout)
        {
            return SettleStallTimeout - sinceSpawn + slack;
        }
        var last = Interlocked.Read(ref _detectionActivityTicks);
        if (Volatile.Read(ref _settleStallBounces) == 0 && last != 0)
        {
            var remaining = DetectionQuietWindow - TimeSpan.FromTicks(NowTicks() - last);
            if (remaining > TimeSpan.Zero)
            {
                return remaining + slack;
            }
        }
        return DetectionQuietWindow;
    }

    /// <summary>
    /// A daemon restarted with devices known (resume or watchdog bounce) that is connected and still lists
    /// nothing was seen to wedge before its detection finished; the bridge otherwise reads the
    /// empty list as unchanged and waits forever. Restarts it within the watchdog budget.
    /// </summary>
    private bool RecoverSettleStall()
    {
        if (!SettleStallDue(out var expected, out var sinceSpawn, out var gate))
        {
            return false;
        }
        if (EarlySelfRestart())
        {
            return true;
        }
        if (!TryClaimWatchdogBounce(NowTicks(), out var gaveUp))
        {
            if (gaveUp)
            {
                ScheduleSelfRestart("settle-stall budget exhausted");
                // Out of restarts: the devices may genuinely be gone, so stop expecting them.
                DisarmSettleStall();
            }
            return false;
        }
        var attempt = Interlocked.Increment(ref _settleStallBounces);
        ServiceLog.Warn($"[resume] daemon never settled after restart (attempt {attempt}, gate={gate}, daemon up {sinceSpawn.TotalSeconds:F0}s, "
            + $"0 controllers listed, {expected} known before the restart, detection started seen={Volatile.Read(ref _detectionStartedSeen) != 0}, "
            + $"smbus mutex={SmbusMutexProbe()}, {LhmWalkSummary(WalkWatch)}); restarting it");
        BounceSubprocess("settle-stall");
        return true;
    }

    /// <summary>
    /// Due once devices were known before a restart and the daemon is past the settle timeout. The
    /// first restart of an arming only needs the quiet window, so a daemon silent after STARTED is
    /// not held for the stall limit; later ones respect the normal detection hold, so a machine whose
    /// detection is slow but alive is not killed over and over.
    /// </summary>
    private bool SettleStallDue(out int expected, out TimeSpan sinceSpawn, out string gate)
    {
        gate = "";
        expected = Volatile.Read(ref _expectedDevices);
        sinceSpawn = TimeSpan.Zero;
        if (expected == 0)
        {
            return false;
        }
        sinceSpawn = (DaemonUptimeProbe ?? (() => _proc.SinceLastSpawn))();
        if (sinceSpawn < SettleStallTimeout)
        {
            return false;
        }
        if (Volatile.Read(ref _settleStallBounces) > 0)
        {
            gate = "detection-hold";
            return !DetectionInProgress();
        }
        gate = "quiet-window";
        var last = Interlocked.Read(ref _detectionActivityTicks);
        return last == 0 || TimeSpan.FromTicks(NowTicks() - last) >= DetectionQuietWindow;
    }

    /// <summary>One non-blocking look at the SMBus mutex: held (unavailable to this thread), free, abandoned, absent, or n/a.</summary>
    internal static string ProbeSmbusMutex() => SmbusMutexReader.Wait(TimeSpan.Zero);

    /// <summary>True while the daemon is detecting. Exposed via /lighting/status for the rescan spinner.</summary>
    public bool IsRescanning => DetectionInProgress();

    /// <summary>
    /// Debounced refresh trigger for DEVICE_LIST_UPDATED bursts. OpenRGB can
    /// fire several in quick succession (one per detected plugin result); we
    /// only want to query the device list once per burst.
    /// </summary>
    private void OnDeviceListChanged()
    {
        OpenRgbDetectorMap.Invalidate();
        ScheduleRefresh();
    }

    /// <summary>
    /// Schedule a debounced device refresh. Coalesces using a 0/1 flag: the
    /// first call schedules the refresh, subsequent calls while the delay is
    /// running or the refresh is in flight are no-ops.
    /// </summary>
    private void ScheduleRefresh()
    {
        if (Interlocked.CompareExchange(ref _refreshPending, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RefreshDebounce).ConfigureAwait(false);
                Interlocked.Exchange(ref _refreshPending, 0);
                if (IsActive)
                {
                    await RefreshDevicesAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _refreshPending, 0);
                Console.Error.WriteLine($"[rgb-bridge] scheduled refresh failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Connect (if not already), fetch the device list, and switch any newly
    /// seen devices to direct mode. Idempotent and rate-limited so a flood of
    /// frame ticks doesn't spam connect attempts.
    /// </summary>
    private async Task EnsureConnectedAsync()
    {
        if (!IsActive)
        {
            return;
        }

        // Atomic cooldown: only the thread that swaps the timestamp gets to attempt.
        var now = DateTime.UtcNow.Ticks;
        var prev = Interlocked.Read(ref _lastConnectAttemptTicks);
        var sinceSpawn = (DaemonUptimeProbe ?? (() => _proc.SinceLastSpawn))();
        var starting = sinceSpawn > TimeSpan.Zero && sinceSpawn < DaemonWarmup;
        if (!_controller.IsConnected && (now - prev) < (starting ? ListenRetry : ReconnectCooldown).Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastConnectAttemptTicks, now, prev) != prev)
        {
            return;
        }

        if (!_controller.IsConnected)
        {
            // A new daemon may number its controllers differently, so nothing is
            // pushed until a refresh commits this daemon's own list. A restarted
            // daemon reuses ids from 0, so the committed id list is reset too or
            // the poll would read the new list as unchanged.
            lock (_lock)
            {
                _connectionGen++;
                _phys = PhysicalState.Empty;
                _fetchedList = Array.Empty<RgbDevice>();
                _committedAddresses = Array.Empty<int>();
            }
            RaiseDaemonStateReset();
            bool connected;
            try
            { connected = await _controller.TryConnectAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                RecordDaemonFailure("connect", $"{ex.GetType().Name}: {ex.Message}");
                return;
            }
            if (!connected)
            {
                if (!_connectFailureLogged)
                {
                    _connectFailureLogged = true;
                    ServiceLog.Info($"[rgb-bridge] connect to daemon failed (running={_proc.IsRunning}, spawned {sinceSpawn.TotalSeconds:F1}s ago); retrying");
                }
                RecordDaemonFailure("connect", "no SDK handshake");
                if (starting)
                {
                    // A refused connect inside warm-up raced the daemon's bind; poll until it accepts.
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(ListenRetry).ConfigureAwait(false);
                        await EnsureConnectedAsync().ConfigureAwait(false);
                    });
                }
                return;
            }
            _connectFailureLogged = false;
            // A settle check that found no session waits for this event instead of retrying.
            if (Interlocked.Exchange(ref _settleWaitsForConnect, 0) == 1)
            {
                ArmSettleCheck(TimeSpan.Zero);
            }

            // Subprocess restarted (crash recovery or explicit bounce): every
            // controller in the new OpenRGB instance is in its cold-start mode.
            // Clear _directModeApplied so RefreshDevicesAsync re-issues
            // SetCustomMode for each device. Critical for ENE DRAM - without
            // re-issuing, the controller stays in whatever hardware preset
            // mode it boots into (typically a rainbow/breathing effect) and
            // silently ignores per-LED UpdateLEDs writes.
            lock (_lock)
            {
                _directModeApplied = new();
            }
        }

        await RefreshDevicesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Re-query the device list from the controller and apply direct mode to
    /// any new devices. Called on a timer and on initial connect. While the
    /// controller is not connected it only republishes first-party contributor
    /// frames (see <see cref="PublishContributorFramesOnlyAsync"/>).
    /// </summary>
    private async Task RefreshDevicesAsync()
    {
        if (!IsActive)
        {
            return;
        }

        if (!_controller.IsConnected)
        {
            await PublishContributorFramesOnlyAsync().ConfigureAwait(false);
            return;
        }

        await _refreshSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsActive || !_controller.IsConnected)
            {
                return;
            }

            var connectionGen = Volatile.Read(ref _connectionGen);

            // A rescan empties the daemon's list and refills it, so a shown list
            // holds still while detection runs; the COMPLETE handler refreshes.
            // An empty shown list (first start) takes devices as they arrive.
            // Frames meanwhile carry the old ids, which no longer exist after a
            // rescan, and a restarted daemon starts with no push buffers at all.
            if (DetectionInProgress())
            {
                lock (_lock)
                {
                    if (_devices.Count > 0)
                    {
                        return;
                    }
                }
            }

            IReadOnlyList<RgbDevice> devices;
            try
            {
                devices = await _controller.GetDevicesAsync().ConfigureAwait(false);
                PinFallbackIds(devices);
                NoteFetchedList(devices, connectionGen);
            }
            catch (Exception ex)
            {
                // The controller dropped the socket on the way out; the next tick reconnects.
                RecordDaemonFailure("refresh", ex.Message);
                return;
            }
            Interlocked.Exchange(ref _daemonFailures, 0);

            // Run the older split-motherboard migration before the MS-7E56 JAF
            // remap, and run both before ApplyZoneResizesAsync reads
            // ZoneLedCounts or uncontrolled checks and frame building run.
            var preResizeSettings = _store.Load();
            if (SplitMotherboardDeviceMigration.NeedsApply(preResizeSettings, devices))
            {
                _store.Update(s => SplitMotherboardDeviceMigration.Apply(s, devices));
                preResizeSettings = _store.Load();
            }
            if (Msi761JafRemovedMigration.NeedsApply(preResizeSettings, devices))
            {
                _store.Update(s => Msi761JafRemovedMigration.Apply(s, devices));
            }
            // Scene remap runs outside _store.Update so LightingSceneStore.Save's Changed
            // event never nests LightingSceneService's lock inside the config store lock.
            Msi761JafRemovedMigration.ApplyScene(_sceneStore, devices, _store.Load().Devices.Msi761JafRemovedRemapped);

            // Apply any queued or persisted motherboard zone resizes BEFORE the
            // device list becomes the engine's source of truth. Re-fetch the
            // list afterwards so zone LED counts reflect the new sizes.
            var resizeAttempts = await ApplyZoneResizesAsync(devices).ConfigureAwait(false);
            var resizeTook = false;
            if (resizeAttempts.Count > 0)
            {
                var refetched = false;
                try
                {
                    devices = await _controller.GetDevicesAsync().ConfigureAwait(false);
                    PinFallbackIds(devices);
                    NoteFetchedList(devices, connectionGen);
                    refetched = true;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rgb-bridge] re-fetch after resize failed: {ex.Message}");
                }
                // The pre-resize list reports every attempt as failed, and the
                // transient empty the block below absorbs reports -1.
                if (refetched && devices.Count > 0)
                {
                    LogZoneResizeOutcomes(resizeAttempts, devices);
                    resizeTook = AnyResizeTook(resizeAttempts, devices);
                }
            }

            // Apply direct mode to any device we haven't seen yet. A fully
            // uncontrolled device is skipped (and left out of _directModeApplied)
            // so its firmware/vendor lighting stays live; the next refresh
            // tick retries, so re-enabling controlled claims it within one
            // refresh interval without a service restart.
            var settingsSnapshot = _store.Load();
            foreach (var dev in devices)
            {
                bool isNew;
                lock (_lock)
                {
                    isNew = !_directModeApplied.Contains(dev.Address);
                }

                if (!isNew)
                {
                    continue;
                }

                if (OpenRgbZoneSupport.IsFullyUncontrolled(dev, settingsSnapshot) || SkipsWriteDuringShutdown(dev))
                {
                    continue;
                }

                try
                {
                    await _controller.SetDirectModeAsync(dev).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _directModeApplied.Add(dev.Address);
                    }
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[rgb-bridge] SetDirectMode controller {dev.Address} failed: {ex.Message}");
                }
            }

            IReadOnlyList<RgbDevice> finalList = devices;
            var inDetection = DetectionInProgress();

            // Settled commits reconcile detector exclusions: a device the user
            // fully un-controlled gets snapshotted + denylisted (and re-detected
            // to release it); a re-controlled one gets its exclusion lifted the
            // same way.
            if (!inDetection)
            {
                LogSettledDevices(finalList);
                ReconcileDetectorExclusions(finalList, settingsSnapshot);
            }

            // Sync engine's DeviceFrame array with the current hardware list. For a
            // device that's still present at the same LED count, we REUSE the existing
            // DeviceFrame instance - its LED buffer keeps its last rendered colors so
            // the device doesn't flash black for one tick while the engine re-samples.
            // Only new or reshaped devices get a fresh DeviceFrame.
            //
            // One frame per zone of the device's partition. With no custom
            // partition this is the legacy emission: split motherboards get
            // one frame per ARGB header, everything else one whole-device
            // frame. Custom zones are contiguous device-space runs (validator
            // rule), so offset + count still describes each frame's slice of
            // the physical buffer.
            var existingFrames = _engine.Devices;
            var framesList = new List<DeviceFrame>(devices.Count);
            var layouts = settingsSnapshot.Lighting.DeviceLayouts;
            int logicalOrdinal = 0;
            int cardSlot = 0;
            int stripSlot = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                var framesBefore = framesList.Count;
                var ordinalBefore = logicalOrdinal;
                var cardBefore = cardSlot;
                var stripBefore = stripSlot;
                try
                {
                    var d = devices[i];
                    if (IsOwnedByFirstParty(d)) continue;
                    // Excluded devices render from their persisted snapshot; a live
                    // entry fetched before the exclusion's re-detect must not occupy
                    // an engine frame or a canvas slot.
                    if (settingsSnapshot.Devices.OpenRgbDetectorExclusions.ContainsKey(d.StableId)) continue;
                    var baseId = d.StableId;

                    // A split motherboard is one device per ARGB header, so each
                    // port resolves its OWN partition: a chain wired to one header
                    // emits a frame per product while the others keep their single
                    // frame. Resolving the board instead would find no partition
                    // (chains are stored under the port id) and every chained card
                    // would go frameless - visible as cards that never light.
                    if (OpenRgbZoneSupport.IsSplitMotherboard(d))
                    {
                        foreach (var port in OpenRgbZoneSupport.BuildStructures(d, settingsSnapshot))
                        {
                            // A chain's slices are in the port's EFFECTIVE count,
                            // which only equals the hardware count once the header
                            // accepted the RESIZEZONE. On one that ignores it (the
                            // 12V case) the later links would otherwise resolve
                            // past this header and write the next one's LEDs, so
                            // the port's own region is a hard wall.
                            var portEnd = port.FrameBaseOffset + port.Segments[0].FrameLedCount;
                            foreach (var portZone in Nexus.Service.Lighting.Zones.ZoneResolution.Resolve(port, settingsSnapshot))
                            {
                                var frameOffset = Nexus.Service.Lighting.Zones.ZoneResolution.FrameOffset(port, portZone);
                                BuildOrReuseFrame(portZone.Id, d, physicalIndex: d.Address,
                                    zoneIndex: portZone.IsDefault
                                        ? portZone.LegacyZoneIndex
                                        : Nexus.Service.Lighting.Zones.ZoneResolution.WholeResizableSegment(port, portZone, settingsSnapshot),
                                    zoneOffset: Math.Min(frameOffset, portEnd),
                                    zoneLedCount: Math.Max(0, Math.Min(portZone.FrameLedCount, portEnd - frameOffset)),
                                    existingFrames, layouts, stripSlot, logicalOrdinal, framesList,
                                    isStrip: true, settingsSnapshot, port, portZone);
                                stripSlot++;
                                logicalOrdinal++;
                            }
                        }
                        continue;
                    }

                    var structure = OpenRgbZoneSupport.BuildStructure(d, settingsSnapshot);
                    var zones = Nexus.Service.Lighting.Zones.ZoneResolution.Resolve(structure, settingsSnapshot);
                    var isDefault = zones.Count > 0 && zones[0].IsDefault;

                    if (isDefault)
                    {
                        BuildOrReuseFrame(baseId, d, physicalIndex: d.Address, zoneIndex: -1, zoneOffset: 0, zoneLedCount: d.LedCount,
                            existingFrames, layouts, cardSlot, logicalOrdinal, framesList, isStrip: false, settingsSnapshot,
                            structure, zones[0]);
                        cardSlot++;
                        logicalOrdinal++;
                        continue;
                    }

                    foreach (var zone in zones)
                    {
                        var frameOffset = Nexus.Service.Lighting.Zones.ZoneResolution.FrameOffset(structure, zone);
                        var wholeSegment = Nexus.Service.Lighting.Zones.ZoneResolution.WholeResizableSegment(structure, zone, settingsSnapshot);
                        BuildOrReuseFrame(zone.Id, d, physicalIndex: d.Address, zoneIndex: wholeSegment, zoneOffset: frameOffset,
                            zoneLedCount: zone.FrameLedCount, existingFrames, layouts,
                            cardSlot, logicalOrdinal, framesList,
                            isStrip: false, settingsSnapshot, structure, zone);
                        cardSlot++;
                        logicalOrdinal++;
                    }
                }
                catch (Exception ex)
                {
                    // One device with a malformed shape (a keyboard reporting a garbage zone size) must not
                    // abort the pass: every other OpenRGB and first-party frame would stay unseeded.
                    framesList.RemoveRange(framesBefore, framesList.Count - framesBefore);
                    logicalOrdinal = ordinalBefore;
                    cardSlot = cardBefore;
                    stripSlot = stripBefore;
                    ServiceLog.Warn($"[rgb-bridge] skipped device '{devices[i].Name}' ({devices[i].StableId}): {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Rebuild per-physical LED buffers sized to the OpenRGB device's full
            // length. OnFrame writes each zone's slice into the corresponding offset
            // and then pushes once per physical device. First, so the shutdown skip
            // set that rides with the buffers is the new list's before any frame
            // can push to a new address.
            // A list fetched from a daemon the bridge has since reconnected to installs nothing.
            lock (_lock)
            {
                if (connectionGen != _connectionGen)
                {
                    return;
                }
                SyncPhysicalBuffers(devices);
            }
            var setChanged = PublishFrames(framesList, settingsSnapshot);

            // Last: every reader of the published list finds frames and buffers built from it.
            var committed = TryCommitList(finalList, connectionGen);
            if (committed)
            {
                Interlocked.Exchange(ref _listCommitted, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                if (_store.Load().Devices.OffSavedLightingDevices.Count > 0)
                {
                    QueueRestore();
                }
                // After the commit, so the refetch this triggers reads the new count.
                if (resizeTook)
                {
                    ZoneResizeApplied?.Invoke();
                }
            }
            if (!committed)
            {
                _deviceSetAnnouncePending |= setChanged;
            }
            else if (setChanged || _deviceSetAnnouncePending)
            {
                _deviceSetAnnouncePending = false;
                DeviceSetChanged?.Invoke();
            }
        }
        finally
        {
            _refreshSemaphore.Release();
        }
    }

    /// <summary>Records a fetched list for the shutdown skip unless the bridge reconnected since the fetch began.</summary>
    private void NoteFetchedList(IReadOnlyList<RgbDevice> devices, int connectionGen)
    {
        lock (_lock)
        {
            if (connectionGen == _connectionGen)
            {
                _fetchedList = devices;
            }
        }
    }

    /// <summary>Publishes <paramref name="finalList"/> unless the bridge reconnected since the refresh fetched it.</summary>
    private bool TryCommitList(IReadOnlyList<RgbDevice> finalList, int connectionGen)
    {
        lock (_lock)
        {
            if (connectionGen != _connectionGen)
            {
                return false;
            }
            _devices = finalList;
            var addresses = new int[finalList.Count];
            for (var i = 0; i < addresses.Length; i++)
            {
                addresses[i] = finalList[i].Address;
            }
            _committedAddresses = addresses;
            if (addresses.Length > 0)
            {
                if (Volatile.Read(ref _expectedDevices) > 0)
                {
                    ServiceLog.Info($"[resume] daemon settled with {addresses.Length} devices ({Volatile.Read(ref _expectedDevices)} before the restart, "
                        + $"settle-stall restarts used {Volatile.Read(ref _settleStallBounces)}): recovered");
                }
                DisarmSettleStall();
            }
            // Ids are never reused within a daemon run, so ones gone from the list are dead.
            _directModeApplied.IntersectWith(addresses);
            return true;
        }
    }

    /// <summary>
    /// Appends first-party contributor frames to the bridge's own OpenRGB frames and hands the
    /// whole set to the engine. Shared by the connected refresh and the daemon-down path. Returns true when
    /// the frame set changed; the caller announces it once the device list it belongs to is committed.
    /// </summary>
    private bool PublishFrames(List<DeviceFrame> framesList, NexusSettings settingsSnapshot)
    {
        var bridgeFrameIds = new HashSet<string>(framesList.Count, StringComparer.Ordinal);
        foreach (var f in framesList)
        {
            bridgeFrameIds.Add(f.Id);
        }
        _bridgeFrameIds = bridgeFrameIds;

        // Pre-resolve the zone layout of contributor devices that expose
        // structures (keeb) so each contributed frame's user overrides
        // resolve through its zone's segment slices.
        List<(Nexus.Service.Lighting.Zones.DeviceStructure structure, IReadOnlyList<Nexus.Service.Lighting.Zones.ResolvedZone> zones)>? contributorZones = null;
        foreach (var contributor in _frameContributors)
        {
            if (contributor is not Nexus.Service.Lighting.Zones.IDeviceStructureSource source)
                continue;
            foreach (var s in source.GetStructures())
            {
                (contributorZones ??= new()).Add((s, Nexus.Service.Lighting.Zones.ZoneResolution.Resolve(s, settingsSnapshot)));
            }
        }

        // Append device frames contributed by non-OpenRGB lighting
        // subsystems (NP50 and other hubs). They start at the next ordinal
        // so SerializeAndBroadcast's per-device Index space stays packed
        // and SampleDevicesFromCanvas processes them in one pass.
        // Each contributed frame then gets the resolver stack applied
        // (provider defaults -> applied mapping -> user deltas) so custom
        // layouts survive topology rebuilds; structure-authored segment
        // defaults seed zone-backed frames, and frame-authored UVs are
        // snapshotted as the pristine baseline for the rest.
        foreach (var contributor in _frameContributors)
        {
            var extra = contributor.BuildFrames(framesList.Count);
            for (var i = 0; i < extra.Count; i++)
            {
                if (FindContributorZone(contributorZones, extra[i].Id) is { } hit)
                {
                    var (seedU, seedV) = Nexus.Service.Lighting.Zones.ZoneResolution.DefaultUv(hit.Structure, hit.Zone);
                    _contributorLayouts.Refresh(extra[i], settingsSnapshot,
                        Nexus.Service.Lighting.Zones.ZoneResolution.ContextOf(hit.Structure, hit.Zone), seedU, seedV);
                }
                else
                {
                    _contributorLayouts.Refresh(extra[i], settingsSnapshot);
                }
                framesList.Add(extra[i]);
            }
        }

        var frames = framesList.ToArray();
        if (settingsSnapshot.MaximizedCanvasDefaults)
        {
            // Under the store lock: preset load and batch layouts Clear() and refill DeviceLayouts in place.
            _store.Read(s => CanvasGridLayout.MaximizeUnplaced(frames, s.Lighting.DeviceLayouts));
        }
        var liveIds = new List<string>(frames.Length);
        foreach (var f in frames) liveIds.Add(f.Id);
        _contributorLayouts.Prune(liveIds);
        _engine.UpdateDevices(frames);

        // The LED bit counts: a 0-LED device shows as an unavailable card until its LEDs arrive.
        var setKeys = new string[frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            // The frame index rides in the key: clients map ids to frame bytes
            // through it, so a reorder with the same ids must notify too.
            setKeys[i] = (frames[i].LedCount > 0 ? frames[i].Id : frames[i].Id + "#0") + "@" + frames[i].Index;
        }
        Array.Sort(setKeys, StringComparer.Ordinal);
        var signature = string.Join('\n', setKeys);
        if (signature != _frameIdSignature)
        {
            _frameIdSignature = signature;
            return true;
        }
        return false;
    }

    /// <summary>
    /// The daemon is not connected (never started, blocked, or between restarts): first-party
    /// contributors still need their frames in the engine or their writers see an empty list.
    /// Frames from an earlier connected pass stay, so a daemon blip does not drop them.
    /// </summary>
    private async Task PublishContributorFramesOnlyAsync()
    {
        await _refreshSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // Connected meanwhile: the connect path runs the full refresh.
            if (!IsActive || _controller.IsConnected)
            {
                return;
            }

            var settingsSnapshot = _store.Load();
            var kept = _bridgeFrameIds;
            var framesList = new List<DeviceFrame>();
            foreach (var f in _engine.Devices)
            {
                if (kept.Contains(f.Id))
                {
                    framesList.Add(f);
                }
            }
            if (PublishFrames(framesList, settingsSnapshot))
            {
                _deviceSetAnnouncePending = false;
                DeviceSetChanged?.Invoke();
            }
        }
        finally
        {
            _refreshSemaphore.Release();
        }
    }

    private void BuildOrReuseFrame(string id, RgbDevice physicalDevice, int physicalIndex, int zoneIndex, int zoneOffset, int zoneLedCount,
        DeviceFrame[] existingFrames, Dictionary<string, DeviceLayout> layouts, int canvasSlot, int logicalOrdinal,
        List<DeviceFrame> framesList, bool isStrip, NexusSettings settings,
        Nexus.Service.Lighting.Zones.DeviceStructure? structure = null,
        Nexus.Service.Lighting.Zones.ResolvedZone? zone = null)
    {
        // Match on id so a motherboard zone keeps its existing buffer across refreshes
        // (no flash-black tick on unrelated hardware changes).
        DeviceFrame? existing = null;
        for (int i = 0; i < existingFrames.Length; i++)
        {
            if (existingFrames[i].Id == id)
            {
                existing = existingFrames[i];
                break;
            }
        }
        if (existing is not null && existing.LedCount == zoneLedCount
            && existing.PhysicalIndex == physicalIndex && existing.ZoneIndex == zoneIndex
            && existing.ZoneOffset == zoneOffset && existing.Index == logicalOrdinal)
        {
            existing.Archetype = ArchetypeForDevice(physicalDevice);
            existing.DeviceId = structure?.DeviceId ?? id;
            framesList.Add(existing);
            return;
        }

        layouts.TryGetValue(id, out var layout);
        var rot = existing?.Rotation ?? layout?.Rotation ?? 0;
        rot = ((rot % 360) + 360) % 360;
        // Defaults come from the same helpers the HTTP DTO uses, so DeviceFrame
        // + LightingDevice agree on on-canvas size/position when nothing's been
        // persisted yet.
        var (dx, dy, dw, dh) = isStrip
            ? OpenRgbLightingDeviceProvider.DefaultStripLayout(canvasSlot)
            : OpenRgbLightingDeviceProvider.DefaultCardLayout(canvasSlot, physicalDevice);
        var frame = new DeviceFrame(
            index: logicalOrdinal,
            id: id,
            ledCount: zoneLedCount,
            x: existing?.X ?? layout?.X ?? dx,
            y: existing?.Y ?? layout?.Y ?? dy,
            w: existing?.W ?? layout?.W ?? dw,
            h: existing?.H ?? layout?.H ?? dh,
            rotation: rot,
            physicalIndex: physicalIndex,
            zoneIndex: zoneIndex,
            zoneOffset: zoneOffset);
        // Full resolver stack (defaults -> applied mapping -> user deltas).
        // Default-partition zones keep the legacy zone-index resolution with
        // overrides mapped through their slices; custom zones resolve through
        // the partition-aware path.
        Nexus.Service.Lighting.Mappings.ResolvedLedLayout resolved;
        if (structure is not null && zone is not null && !zone.IsDefault)
        {
            resolved = Nexus.Service.Lighting.Mappings.LedLayoutResolver.ResolveZoneOpenRgb(
                physicalDevice, structure, zone, settings);
        }
        else
        {
            var ctx = structure is not null && zone is not null
                ? Nexus.Service.Lighting.Zones.ZoneResolution.ContextOf(structure, zone)
                : null;
            resolved = Nexus.Service.Lighting.Mappings.LedLayoutResolver.ResolveOpenRgb(
                physicalDevice, zoneIndex, id, settings, ctx);
        }
        Nexus.Service.Lighting.Mappings.LedLayoutResolver.ApplyToFrame(frame, resolved);
        frame.Archetype = ArchetypeForDevice(physicalDevice);
        frame.DeviceId = structure?.DeviceId ?? id;
        if (frame.Archetype == "keyboard")
        {
            frame.LedKeys = zone is null || zone.IsDefault
                ? LedNameSlice(physicalDevice, resolved.GlobalOffset, zoneLedCount)
                : LedNamesForSlices(physicalDevice, zone.Slices, zoneLedCount);
        }
        framesList.Add(frame);
    }

    private static string?[]? LedNameSlice(RgbDevice d, int offset, int count)
    {
        if (offset < 0 || count <= 0 || d.LedNames.Count < offset + count) return null;
        var names = new string?[count];
        for (var i = 0; i < count; i++) names[i] = d.LedNames[offset + i];
        return names;
    }

    /// <summary>Names for a custom partition: each slice is a run inside one OpenRGB zone, whose LEDs start after every earlier zone's.</summary>
    private static string?[] LedNamesForSlices(RgbDevice d, IReadOnlyList<ZoneSlice> slices, int count)
    {
        var names = new string?[Math.Max(0, count)];
        var pos = 0;
        foreach (var slice in slices)
        {
            var zoneStart = 0;
            for (var z = 0; z < slice.Segment && z < d.Zones.Count; z++) zoneStart += d.Zones[z].BufferLedCount;
            for (var i = 0; i < slice.Count && pos + i < names.Length; i++)
            {
                var led = zoneStart + slice.Start + i;
                if (led >= 0 && led < d.LedNames.Count) names[pos + i] = d.LedNames[led];
            }
            pos += slice.Count;
        }
        return names;
    }

    /// <summary>A device Nexus drives through OpenRGB: not claimed by a native provider, not detector-excluded and not left uncontrolled.</summary>
    internal bool IsSizableDevice(RgbDevice d, NexusSettings settings)
        => !IsOwnedByFirstParty(d)
            && !settings.Devices.OpenRgbDetectorExclusions.ContainsKey(d.StableId)
            && !OpenRgbZoneSupport.IsFullyUncontrolled(d, settings);

    internal bool IsOwnedByFirstParty(RgbDevice d)
    {
        for (int i = 0; i < _deviceOwners.Count; i++)
        {
            if (_deviceOwners[i].OwnsOpenRgbDevice(d))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ArchetypeForDevice(RgbDevice d) => OpenRgbZoneSupport.OpenRgbTypeName(d.Type) switch
    {
        "keyboard" => "keyboard",
        "mouse" => "mouse",
        "mousemat" => "mousepad",
        "headset" => "headset",
        _ => null
    };

    private static (Nexus.Service.Lighting.Zones.DeviceStructure Structure, Nexus.Service.Lighting.Zones.ResolvedZone Zone)? FindContributorZone(
        List<(Nexus.Service.Lighting.Zones.DeviceStructure structure, IReadOnlyList<Nexus.Service.Lighting.Zones.ResolvedZone> zones)>? contributorZones,
        string frameId)
    {
        if (contributorZones is null)
            return null;
        foreach (var (structure, zones) in contributorZones)
        {
            foreach (var zone in zones)
            {
                if (zone.Id == frameId)
                    return (structure, zone);
            }
        }
        return null;
    }

    /// <summary>
    /// Re-run the device/frame sync after a zone partition change so cards
    /// and engine frames reflect the new zones without waiting for the next
    /// poll tick. No-op while the bridge is inactive (no frames exist then).
    /// When the bridge is active but the controller is transiently
    /// disconnected, the request falls back to <see cref="ScheduleRefresh"/>
    /// so the rebuild is queued rather than dropped; if the controller is
    /// still down when the debounce elapses, that refresh republishes the
    /// first-party contributor frames only, and the reconnect path
    /// (<see cref="EnsureConnectedAsync"/>) rebuilds all frames from current
    /// settings as soon as the connection returns.
    /// </summary>
    public void RequestTopologyRefresh()
    {
        if (!IsActive)
            return;
        if (!_controller.IsConnected)
        {
            ScheduleRefresh();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            { await RefreshDevicesAsync().ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"[rgb-bridge] topology refresh failed: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Logs each distinct settled list once, so a boot and each rescan are directly
    /// comparable. Location is the transport path the daemon opened, the only signal
    /// saying which of a device's matching HID collections it bound - identity reads
    /// look plausible over any of them. Zero devices logs too: that is a diagnosis.
    /// </summary>
    private void LogSettledDevices(IReadOnlyList<RgbDevice> devices)
    {
        var current = BuildDeviceSignature(devices);
        lock (_lock)
        {
            if (!TryMarkLogged(_loggedDeviceSignatures, current))
            {
                return;
            }
        }

        ServiceLog.Info($"[rgb-bridge] settled on {devices.Count} device(s):");
        foreach (var d in devices)
        {
            ServiceLog.Info($"[rgb-bridge]   [{d.Index}] id={d.Address} {d.Name} leds={d.LedCount}{DescribeZones(d)}"
                + $" sn={(string.IsNullOrEmpty(d.Serial) ? "-" : d.Serial)}"
                + $" loc={(string.IsNullOrEmpty(d.Location) ? "-" : d.Location)}");
            var zoneTotal = SumZoneLeds(d);
            if (d.Zones.Count > 0 && zoneTotal != d.LedCount)
            {
                // These diverge when a RESIZEZONE changed a zone's count without the
                // controller rebuilding its LED buffer, leaving every later zone
                // reading at a stale offset.
                ServiceLog.Warn($"[rgb-bridge]   [{d.Index}] {d.Name} zone total {zoneTotal} != device leds {d.LedCount}: zone data lands at the wrong offsets on this device");
            }
        }
    }

    /// <summary>
    /// Records a signature as logged, returning false when it already was. Forgets
    /// everything once the set outgrows its cap so churn cannot grow without bound.
    /// </summary>
    internal static bool TryMarkLogged(HashSet<string> logged, string signature, int cap = MaxLoggedDeviceSignatures)
    {
        if (!logged.Add(signature))
        {
            return false;
        }
        if (logged.Count > cap)
        {
            logged.Clear();
            logged.Add(signature);
        }
        return true;
    }

    /// <summary>
    /// Change key for the settled list. Covers every field the log line carries, so
    /// a device that re-enumerates onto a different transport path re-logs even
    /// though its name, index and LED count are unchanged. Zone counts are included
    /// because a controller can hold its device LED count steady while its zone
    /// table moves.
    /// </summary>
    internal static string BuildDeviceSignature(IReadOnlyList<RgbDevice> devices)
    {
        var signature = new StringBuilder();
        foreach (var d in devices)
        {
            signature.Append(d.Index).Append('|').Append(d.Name).Append('|').Append(d.LedCount)
                .Append('|').Append(d.Serial).Append('|').Append(d.Location)
                .Append('|').Append(DescribeZones(d)).Append('\n');
        }
        return signature.ToString();
    }

    /// <summary>
    /// Persist the exclusion delta computed from a settled device list, then
    /// re-detect with the rewritten denylist.
    /// </summary>
    private void ReconcileDetectorExclusions(IReadOnlyList<RgbDevice> settledList, NexusSettings settingsSnapshot)
    {
        OpenRgbDetectorExclusions.Delta delta;
        try
        {
            // Reloaded per reconcile: the daemon rewrites the map whenever its
            // device list changes, including after this pass started.
            var configDir = OpenRgbProcessManager.ActiveConfigDir;
            var detectorMap = OpenRgbDetectorMap.Load(configDir);
            delta = OpenRgbDetectorExclusions.Compute(settledList, settingsSnapshot, detectorMap, OpenRgbDetectorExclusions.LoadRegisteredDetectors(configDir));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rgb-bridge] exclusion compute failed: {ex.Message}");
            return;
        }
        if (delta.IsEmpty)
        {
            // Steady state. A drivable device still live under an existing
            // exclusion means the denylisted name did not match a detector
            // string and detector-map.json could not correct it (an old daemon
            // writes no map; a device detected after the map was written is
            // missing from it) - the denylist write is then a silent no-op in
            // the daemon, so surface it once per device. Skipped while the
            // exclusion's own re-detect is outstanding, so a list fetched before
            // it ran never spends the one warn per id.
            if (Interlocked.Read(ref _redetectRequestedTicks) == 0)
            {
                foreach (var d in settledList)
                {
                    if (d.LedCount > 0
                        && settingsSnapshot.Devices.OpenRgbDetectorExclusions.TryGetValue(d.StableId, out var exclusion)
                        && _warnedIneffectiveExclusions.Add(d.StableId))
                    {
                        ServiceLog.Warn(exclusion.PerDevice
                            ? $"[rgb-bridge] '{d.Name}' is still detected despite its release; the daemon does not release by location"
                            : $"[rgb-bridge] '{d.Name}' is still detected despite its detector exclusion; detector-map.json has no entry naming its detector");
                    }
                }
            }
            return;
        }

        _store.Update(s => OpenRgbDetectorExclusions.Apply(s, delta));
        // Marking a held-off card uncontrolled again changes no detector, so there is nothing to re-detect.
        if (delta.Add.Count == 0 && delta.Remove.Count == 0)
        {
            return;
        }
        ServiceLog.Info($"[rgb-bridge] detector exclusions changed (+{delta.Add.Count}/-{delta.Remove.Count}), applying");
        Interlocked.Exchange(ref _lastBounceTicks, DateTime.UtcNow.Ticks);
        Redetect("detector-exclusions", detectorsChanged: true, release: delta.Add.Count > 0);
    }

    /// <summary>Drops the dedup baseline so the next frame always pushes, e.g. when a device re-enters control.</summary>
    internal void ForgetBaseline(int physIdx)
    {
        _lastPushed.TryRemove(physIdx, out _);
        _lastPushTicks.TryRemove(physIdx, out _);
    }

    /// <summary>True when this device's bytes differ from the last push, or the
    /// heartbeat is due (never for <paramref name="saveOnly"/>: its writes hit
    /// device memory, so only changed bytes push). Records what it approves as the new baseline.
    /// Compares as bytes: RgbColor has no IEquatable, so Span.SequenceEqual over
    /// the structs themselves would fall back to reflective ValueType.Equals and
    /// cost more than the push it saves.</summary>
    // Set by the last ShouldPush call: the frame was held back by the rate cap, not by dedupe.
    private bool _pushDroppedByCap;

    // Test seam: replaces the wall clock that dedupe, heartbeat and the rate cap read.
    internal Func<long>? ClockMs { get; set; }

    internal bool ShouldPush(int physIdx, RgbColor[] buf, int capHz = 0, long? nowMs = null, bool saveOnly = false)
    {
        var now = nowMs ?? ClockMs?.Invoke() ?? Environment.TickCount64;
        _pushDroppedByCap = false;
        if (_lastPushed.TryGetValue(physIdx, out var last)
            && last.Length == buf.Length
            && _lastPushTicks.TryGetValue(physIdx, out var when)
            && (saveOnly || now - when < HeartbeatMs)
            && System.Runtime.InteropServices.MemoryMarshal.AsBytes(buf.AsSpan())
                .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(last.AsSpan())))
        {
            return false;
        }

        // After the dedupe so an identical frame never spends the gap. A frame
        // dropped here is not recorded as pushed, so the next OnFrame offers
        // the then-current buffer again and sends it once the gap has elapsed.
        if (capHz > 0 && !_pushLimiter.TryPass(physIdx, capHz, now))
        {
            _pushDroppedByCap = true;
            return false;
        }

        var copy = last is not null && last.Length == buf.Length ? last : new RgbColor[buf.Length];
        buf.AsSpan().CopyTo(copy);
        _lastPushed[physIdx] = copy;
        _lastPushTicks[physIdx] = now;
        return true;
    }

    /// <summary>
    /// Fills <paramref name="caps"/> (cleared first) with physical index -> Hz for
    /// every bridge frame whose owning device has a cap. The cap is keyed by the
    /// physical device, so all zone frames sharing a push resolve the same value.
    /// </summary>
    internal static void ComputePhysicalCaps(
        IReadOnlyList<DeviceFrame> deviceFrames,
        IReadOnlySet<string> bridgeFrameIds,
        IReadOnlyDictionary<int, string> physStableIds,
        IReadOnlyDictionary<string, int> maxRates,
        Dictionary<int, int> caps,
        IReadOnlyDictionary<string, int>? defaultRates = null,
        IReadOnlyDictionary<string, int>? ceilings = null)
    {
        caps.Clear();
        if (maxRates.Count == 0 && (defaultRates is null || defaultRates.Count == 0))
        {
            return;
        }
        foreach (var f in deviceFrames)
        {
            if (IsBridgeFrame(f, bridgeFrameIds)
                && physStableIds.TryGetValue(f.PhysicalIndex, out var key)
                && (maxRates.TryGetValue(key, out var hz) || (defaultRates?.TryGetValue(key, out hz) ?? false))
                && hz > 0)
            {
                caps[f.PhysicalIndex] = ceilings?.TryGetValue(key, out var ceiling) == true ? Math.Min(hz, ceiling) : hz;
            }
        }
    }

    internal void SyncPhysicalBuffers(IReadOnlyList<RgbDevice> devices)
    {
        // Indices are being re-derived, so every dedup baseline is suspect.
        _lastPushed.Clear();
        _lastPushTicks.Clear();
        _pushLimiter.Reset();
        var stableIds = new Dictionary<int, string>();
        var saveOnly = new HashSet<int>();
        var defaultRates = new Dictionary<string, int>();
        var rateCeilings = new Dictionary<string, int>();
        foreach (var d in devices)
        {
            if (d.LedCount > 0)
            {
                stableIds[d.Address] = d.StableId;
                if (d.IsSaveOnly)
                {
                    saveOnly.Add(d.Address);
                }
                if (d.DefaultMaxRateHz is int defaultHz)
                {
                    defaultRates[d.StableId] = defaultHz;
                }
                if (d.MaxRateCeilingHz is int ceilingHz)
                {
                    rateCeilings[d.StableId] = ceilingHz;
                }
            }
        }
        var buffers = new ConcurrentDictionary<int, RgbColor[]>(_phys.Buffers);
        SizePhysicalBuffers(buffers, devices);
        _phys = new PhysicalState(devices, buffers, saveOnly, defaultRates, rateCeilings, stableIds);
    }

    /// <summary>
    /// One buffer per drivable index, sized to exactly its LED count: the daemon
    /// rejects an UpdateLEDs carrying more colours than the controller has, so a
    /// buffer left by a larger device that held the index before a reshuffle
    /// would silence the device now there.
    /// </summary>
    internal static void SizePhysicalBuffers(ConcurrentDictionary<int, RgbColor[]> buffers, IReadOnlyList<RgbDevice> devices)
    {
        var drivable = new HashSet<int>();
        foreach (var d in devices)
        {
            if (d.LedCount <= 0)
                continue;
            drivable.Add(d.Address);
            if (!buffers.TryGetValue(d.Address, out var buf) || buf.Length != d.LedCount)
            {
                buffers[d.Address] = new RgbColor[d.LedCount];
            }
        }
        foreach (var k in buffers.Keys)
        {
            if (!drivable.Contains(k))
                buffers.TryRemove(k, out _);
        }
    }

    /// <summary>
    /// Typical ARGB strip is 30 LEDs/metre; 60 covers two metres / most case loops.
    /// First-time-seen addressable motherboard zones get this value auto-applied so
    /// the user's default experience lights something up rather than showing a row
    /// of "0 LEDs" cards.
    /// </summary>
    private const int DefaultArgbZoneLedCount = 60;

    /// <summary>
    /// A header we may seed with <see cref="DefaultArgbZoneLedCount"/>: a single or
    /// linear zone with nothing configured yet. ZoneType alone does not mean
    /// resizable, so zones the controller pins are excluded: ASRock Polychrome
    /// stamps every zone linear, including 12V headers fixed at one LED.
    /// </summary>
    internal static bool CanSeedDefaultZoneCount(RgbZone zone)
        => (zone.ZoneType == 0 || zone.ZoneType == 1) && zone.LedCount <= 1 && !zone.IsFixedSize;

    /// <summary>
    /// Drain queued zone resize requests, apply persisted ZoneLedCounts, and apply
    /// the default LED count (60) to any resizable linear motherboard zone that
    /// OpenRGB reports as 0 AND the user has never configured. ARGB is one-way so
    /// OpenRGB's reported 0 is really "unset"; the default lights the strip
    /// without the user configuring it first.
    /// Returns every resize sent, so the caller can re-fetch and report the outcome.
    /// </summary>
    private async Task<List<ZoneResizeAttempt>> ApplyZoneResizesAsync(IReadOnlyList<RgbDevice> devices)
    {
        var attempts = new List<ZoneResizeAttempt>();

        var drained = new List<PendingIdResize>();
        while (_pendingIdZoneResizes.TryDequeue(out var byId))
        {
            drained.Add(byId);
        }
        if (drained.Count > 0)
        {
            var resolved = new List<(int physIdx, int zoneIdx, int newSize)>();
            var waiting = new List<PendingIdResize>();
            var expired = new List<PendingIdResize>();
            PartitionPendingResizes(devices, drained, DateTime.UtcNow.Ticks, resolved, waiting, expired);
            var settings = _store.Load();
            foreach (var r in resolved)
            {
                var target = FindDevice(devices, r.physIdx);
                if (target is null || !IsSizableDevice(target, settings))
                {
                    ServiceLog.Warn($"[rgb-bridge] resize of controller {r.physIdx} zone {r.zoneIdx} dropped: the device is no longer sizable through OpenRGB");
                    continue;
                }
                _pendingZoneResizes.Enqueue(r);
            }
            foreach (var w in waiting)
            {
                _pendingIdZoneResizes.Enqueue(w);
            }
            foreach (var e in expired)
            {
                ServiceLog.Warn($"[rgb-bridge] resize of {e.DeviceId} zone {e.ZoneIdx} to {e.NewSize} discarded: the device did not appear within {PendingResizeLifetime.TotalSeconds:0}s");
            }
        }

        while (_pendingZoneResizes.TryDequeue(out var req))
        {
            if (SkipsWriteDuringShutdown(devices, req.physIdx))
            {
                continue;
            }
            var queued = DescribeZone(devices, req.physIdx, req.zoneIdx);
            try
            {
                await _controller.ResizeZoneAsync(req.physIdx, req.zoneIdx, req.newSize).ConfigureAwait(false);
                attempts.Add(new ZoneResizeAttempt(req.physIdx, req.zoneIdx, queued.Name, queued.Current, req.newSize, "queued"));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[rgb-bridge] queued resize dev={req.physIdx} zone={req.zoneIdx} -> {req.newSize} failed: {ex.Message}");
            }
        }

        var persisted = _store.Load().Devices.ZoneLedCounts;

        // Apply user-configured counts.
        foreach (var d in devices)
        {
            if (!OpenRgbZoneSupport.IsSplitMotherboard(d) || SkipsWriteDuringShutdown(d))
                continue;
            for (int z = 0; z < d.Zones.Count; z++)
            {
                var zoneId = $"{d.StableId}-{z}";
                if (!persisted.TryGetValue(zoneId, out var desired))
                    continue;
                // Covers counts persisted before the cap or edited by hand.
                desired = OpenRgbZoneSupport.ClampPortLedCount(d, z, desired);
                if (desired == d.Zones[z].LedCount)
                    continue;
                // Resizing a zone the controller pins never holds, and this pass
                // reruns every refresh, so an unsatisfiable count would retry forever.
                if (d.Zones[z].IsFixedSize)
                    continue;
                try
                {
                    await _controller.ResizeZoneAsync(d.Address, z, desired).ConfigureAwait(false);
                    attempts.Add(new ZoneResizeAttempt(d.Address, z, ZoneName(d.Zones[z], z), d.Zones[z].LedCount, desired, "persisted"));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rgb-bridge] apply persisted size {zoneId} -> {desired} failed: {ex.Message}");
                }
            }
        }

        // Auto-default motherboard zones the user hasn't touched yet. Both
        // single (12V RGB) and linear (5V ARGB) headers get the default when
        // OpenRGB reports "nothing configured" state (<= 1 LED), which on most
        // boards is a placeholder LED on an unconfigured digital header (AORUS
        // B850I etc.). A header genuinely fixed at one LED reports leds_min ==
        // leds_max and is excluded; the user can override the seeded count via
        // the LED-count editor. Port controllers are never seeded: a hardware-counted
        // one (NZXT Hue+) reporting 0 would have the guess saved over its own count.
        var toDefault = new List<(int physIdx, int zoneIdx, string id)>();
        foreach (var d in devices)
        {
            if (d.Type != 0 || d.Zones.Count < 2)
                continue;
            for (int z = 0; z < d.Zones.Count; z++)
            {
                var zone = d.Zones[z];
                var zoneId = $"{d.StableId}-{z}";
                if (!CanSeedDefaultZoneCount(zone))
                    continue;
                Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(zoneId, DefaultArgbZoneLedCount);
                if (persisted.ContainsKey(zoneId))
                    continue;
                toDefault.Add((d.Address, z, zoneId));
            }
        }
        if (toDefault.Count > 0)
        {
            _store.Update(s =>
            {
                foreach (var t in toDefault)
                {
                    s.Devices.ZoneLedCounts[t.id] = DefaultArgbZoneLedCount;
                }
            });
            foreach (var t in toDefault)
            {
                if (SkipsWriteDuringShutdown(devices, t.physIdx))
                {
                    continue;
                }
                try
                {
                    await _controller.ResizeZoneAsync(t.physIdx, t.zoneIdx, DefaultArgbZoneLedCount).ConfigureAwait(false);
                    var seeded = DescribeZone(devices, t.physIdx, t.zoneIdx);
                    attempts.Add(new ZoneResizeAttempt(t.physIdx, t.zoneIdx, seeded.Name, seeded.Current, DefaultArgbZoneLedCount, "default"));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rgb-bridge] default size {t.id} -> {DefaultArgbZoneLedCount} failed: {ex.Message}");
                }
            }
        }

        return attempts;
    }

    /// <summary>One RESIZEZONE we sent, carried to the post-refetch pass that reports whether it took.</summary>
    internal readonly record struct ZoneResizeAttempt(int PhysIdx, int ZoneIdx, string ZoneName, int From, int To, string Source);

    /// <summary>
    /// RESIZEZONE has no reply, so a re-read is the only confirmation. Both totals
    /// print because a controller can accept the zone change and leave its device
    /// LED buffer at the old size, which verifies fine per zone and is still wrong.
    /// </summary>
    private void LogZoneResizeOutcomes(IReadOnlyList<ZoneResizeAttempt> attempts, IReadOnlyList<RgbDevice> devices)
    {
        foreach (var a in attempts)
        {
            var observed = DescribeZone(devices, a.PhysIdx, a.ZoneIdx).Current;
            var device = FindDevice(devices, a.PhysIdx);
            var deviceLeds = device is null ? -1 : device.LedCount;
            var zoneTotal = device is null ? -1 : SumZoneLeds(device);
            lock (_lock)
            {
                if (!TryMarkLogged(_loggedResizeOutcomes, $"{a.PhysIdx}:{a.ZoneIdx}:{a.To}:{observed == a.To}", MaxLoggedResizeOutcomes))
                {
                    continue;
                }
            }
            var zone = device is not null && a.ZoneIdx < device.Zones.Count ? device.Zones[a.ZoneIdx] : null;
            if (zone is not null && zone.IsFixedSize)
            {
                ServiceLog.Warn($"[rgb-bridge] dev={a.PhysIdx} zone={a.ZoneIdx} '{a.ZoneName}' advertises leds_min=leds_max={zone.LedsMin}, so it is not resizable and the resize we sent it cannot hold");
            }
            var what = $"dev={a.PhysIdx} zone={a.ZoneIdx} '{a.ZoneName}' {a.From} -> {a.To} ({a.Source})";
            var totals = $"device leds={deviceLeds}, zone total={zoneTotal}";
            if (observed == a.To)
            {
                ServiceLog.Info($"[rgb-bridge] resize took: {what}; {totals}");
            }
            else
            {
                ServiceLog.Warn($"[rgb-bridge] resize did not take: {what}, zone still reports {observed}; {totals}");
            }
        }
    }

    /// <summary>True when any attempted resize now reads back as its requested count.</summary>
    internal static bool AnyResizeTook(IReadOnlyList<ZoneResizeAttempt> attempts, IReadOnlyList<RgbDevice> devices)
    {
        foreach (var a in attempts)
        {
            if (DescribeZone(devices, a.PhysIdx, a.ZoneIdx).Current == a.To)
            {
                return true;
            }
        }
        return false;
    }

    private static RgbDevice? FindDevice(IReadOnlyList<RgbDevice> devices, int address)
    {
        foreach (var d in devices)
        {
            if (d.Address == address)
            {
                return d;
            }
        }
        return null;
    }

    private static string ZoneName(RgbZone zone, int zoneIdx)
        => string.IsNullOrWhiteSpace(zone.Name) ? $"zone {zoneIdx}" : zone.Name;

    /// <summary>Zone name and current LED count, or a placeholder when the index is gone.</summary>
    private static (string Name, int Current) DescribeZone(IReadOnlyList<RgbDevice> devices, int physIdx, int zoneIdx)
    {
        var d = FindDevice(devices, physIdx);
        if (d is not null && zoneIdx >= 0 && zoneIdx < d.Zones.Count)
        {
            return (ZoneName(d.Zones[zoneIdx], zoneIdx), d.Zones[zoneIdx].LedCount);
        }
        return ($"zone {zoneIdx}", -1);
    }

    /// <summary>LEDs the zones hold in the device's color buffer, so it matches the device's LED count on a healthy controller.</summary>
    internal static int SumZoneLeds(RgbDevice d)
    {
        var total = 0;
        foreach (var z in d.Zones)
        {
            total += z.BufferLedCount;
        }
        return total;
    }

    /// <summary>Per-zone LED counts for the log. Omitted below two zones, where the device total already says it.</summary>
    internal static string DescribeZones(RgbDevice d)
    {
        if (d.Zones.Count < 2)
        {
            return "";
        }
        var sb = new StringBuilder(" zones=[");
        for (int i = 0; i < d.Zones.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            var z = d.Zones[i];
            sb.Append(z.LedCount);
            // Printing the bound, not just "fixed", is what shows a count the
            // controller cannot be holding: a zone pinned at 1 reporting 60.
            if (z.IsFixedSize)
            {
                sb.Append("(fixed@").Append(z.LedsMin).Append(')');
            }
            else if (z.LedsMax > 0 && (z.LedCount < z.LedsMin || z.LedCount > z.LedsMax))
            {
                sb.Append('(').Append(z.LedsMin).Append('-').Append(z.LedsMax).Append(')');
            }
        }
        return sb.Append(']').ToString();
    }

    /// <summary>
    /// Periodic refresh. Does double duty: the GetDevicesAsync call inside
    /// RefreshDevicesAsync drains any unsolicited DEVICE_LIST_UPDATED packets
    /// OpenRGB pushed since last poll (they fire the DeviceListChanged event
    /// which in turn schedules a debounced second refresh). Diff-based reuse
    /// leaves stable devices unchanged, so each poll is low-cost.
    /// </summary>
    private async Task DeviceRefreshLoopAsync(CancellationToken ct)
    {
        var tick = 0;
        try
        {
            while (!ct.IsCancellationRequested && IsActive)
            {
                try
                { await Task.Delay(RefreshInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (!IsActive || ct.IsCancellationRequested)
                {
                    return;
                }
                if (!_controller.IsConnected)
                {
                    // With no effect publishing frames this is the only reconnect path; it rate-limits itself.
                    await EnsureConnectedAsync().ConfigureAwait(false);
                    continue;
                }
                await PollAsync().ConfigureAwait(false);
                Interlocked.Increment(ref _pollsDone);

                // USB hot-plug watcher: cheap-ish enumeration every other tick.
                if (++tick % UsbCheckEveryNTicks == 0)
                {
                    CheckUsbTopology();
                    CheckHeldOffGamepads();
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rgb-bridge] refresh loop crashed: {ex.Message}");
        }
    }

    private long _pollsDone;

    /// <summary>Polls of a connected daemon that ran to their end, for a test to wait on.</summary>
    internal long PollsDone => Interlocked.Read(ref _pollsDone);

    /// <summary>Replaceable so a test need not wait out the real cadence.</summary>
    internal TimeSpan RefreshInterval { get; init; } = DeviceRefreshInterval;

    /// <summary>Devices known before a restart that no completed or committed list has replaced yet.</summary>
    internal int ExpectedDevices => Volatile.Read(ref _expectedDevices);

    /// <summary>
    /// Liveness and change check on the refresh cadence. The controller-count
    /// request takes no controller lock, so a controller stuck on a contended bus
    /// cannot time it out and restart the daemon the way a full per-controller
    /// fetch every tick could. The full fetch runs when the id list moved;
    /// events (list updated, detection complete, a refused write) trigger it too.
    /// </summary>
    private async Task PollAsync()
    {
        if (DetectionInProgress())
        {
            return;
        }
        // A COMPLETE can be missed (session dropped mid-pass, or connected after it).
        string? deferred;
        bool deferredDetectors;
        lock (_lock)
        {
            deferred = _deferredRedetectReason;
            deferredDetectors = _deferredDetectorsChanged;
            _deferredRedetectReason = null;
            _deferredDetectorsChanged = false;
        }
        if (deferred is not null && !OsShuttingDown())
        {
            Redetect(deferred, deferredDetectors);
            return;
        }
        RescanForRecoveredRamBus();
        // A full fetch holds the socket for one request per controller; waiting
        // behind it would read as a daemon failure and restart a healthy daemon.
        if (_refreshSemaphore.CurrentCount == 0)
        {
            return;
        }
        IReadOnlyList<int> addresses;
        try
        {
            addresses = await _controller.GetControllerAddressesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordDaemonFailure("refresh", ex.Message);
            return;
        }
        Interlocked.Exchange(ref _daemonFailures, 0);
        bool changed;
        lock (_lock)
        {
            changed = !SameAddresses(addresses, _committedAddresses);
        }
        if (changed)
        {
            await RefreshDevicesAsync().ConfigureAwait(false);
        }
    }

    private static bool SameAddresses(IReadOnlyList<int> a, int[] b)
    {
        if (a.Count != b.Length)
        {
            return false;
        }
        for (var i = 0; i < b.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>True when every arrived "VVVV:PPPP:..." key has a committed device whose HID path names that vid/pid.</summary>
    private bool IsListed(List<string> arrivals)
    {
        lock (_lock)
        {
            foreach (var key in arrivals)
            {
                if (key.Length < 9)
                {
                    return false;
                }
                var token = $"VID_{key.Substring(0, 4)}&PID_{key.Substring(5, 4)}";
                var found = false;
                foreach (var d in _devices)
                {
                    if (d.Location.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>Shows or drops the off card of each held-off device (<see cref="OpenRgbGamepadDefaults"/>) as it comes and goes. HID enumeration sees Bluetooth pads too and opens at most query-only, never sending a report.</summary>
    private void CheckHeldOffGamepads()
    {
        if (_hid is null)
        {
            return;
        }
        var heldOff = OpenRgbGamepadDefaults.HeldOffDetectors(_store.Load());
        if (heldOff.Count == 0)
        {
            return;
        }
        var present = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var e in OpenRgbGamepadDefaults.Entries)
            {
                if (heldOff.Contains(e.Detector) && !present.Contains(e.Detector) && _hid.Find(e.VendorId, e.ProductId).Count > 0)
                {
                    present.Add(e.Detector);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rgb-bridge] gamepad presence check failed: {ex.Message}");
            return;
        }
        // Update marks settings dirty (flush + profile upload), so only when the cards move.
        if (!OpenRgbGamepadDefaults.PresenceChanges(_store.Load(), present))
        {
            return;
        }
        var changed = false;
        _store.Update(s => changed = OpenRgbGamepadDefaults.ApplyPresence(s, present));
        if (changed)
        {
            ServiceLog.Info($"[rgb-bridge] held-off devices present: {(present.Count == 0 ? "none" : string.Join(", ", present))}");
            RequestTopologyRefresh();
        }
    }

    private void CheckUsbTopology()
    {
        Dictionary<string, int> current;
        try
        {
            current = UsbTopologyFilter.BuildKeys(_usb.Enumerate());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rgb-bridge] usb enumerate failed: {ex.Message}");
            return;
        }

        var previous = _lastUsbKeys;
        _lastUsbKeys = current;
        if (previous is null)
        {
            return;
        }

        var (added, removed, _) = UsbTopologyFilter.Classify(previous, current, Nexus.Service.Peripherals.LightingDevicesCatalog.UsbVendorIds);
        if (added == 0 && removed == 0)
        {
            return;
        }
        // Every detection pass walks every HID device on the bus, which USB
        // audio devices have been seen to choke on, so one is spent only on a
        // known RGB device the daemon's own hotplug did not pick up.
        var arrivals = UsbTopologyFilter.KnownRgbArrivals(previous, current, Nexus.Service.Peripherals.LightingDevicesCatalog.OpenRgbUsbIds);
        var settings = _store.Load();
        arrivals.RemoveAll(key => UsbTopologyFilter.TryParseVidPid(key, out var vid, out var pid) && OpenRgbGamepadDefaults.IsHeldOff(settings, vid, pid));
        if (arrivals.Count == 0)
        {
            ServiceLog.Info($"[rgb-bridge] usb topology changed (+{added}/-{removed}), no known RGB device arrived, no re-detect");
            return;
        }
        _ = Task.Run(async () =>
        {
            // The daemon's hotplug often registers the device before this poll
            // even sees it arrive, so the test is presence, not a fresh event.
            var deadline = DateTime.UtcNow + HotplugGrace;
            var registered = IsListed(arrivals);
            while (!registered && IsActive)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }
                var committed = Volatile.Read(ref _listCommitted).Task;
                await Task.WhenAny(committed, Task.Delay(remaining)).ConfigureAwait(false);
                registered = IsListed(arrivals);
            }
            if (!IsActive)
            {
                return;
            }
            if (registered)
            {
                ServiceLog.Info($"[rgb-bridge] usb arrival {arrivals[0]} registered by the daemon's hotplug, no re-detect");
                return;
            }
            var now = DateTime.UtcNow.Ticks;
            var lastBounce = Interlocked.Read(ref _lastBounceTicks);
            if (lastBounce != 0 && now - lastBounce < BounceCooldown.Ticks)
            {
                return;
            }
            Interlocked.Exchange(ref _lastBounceTicks, now);
            ServiceLog.Info($"[rgb-bridge] usb arrival {arrivals[0]} not registered within {HotplugGrace.TotalSeconds:F0}s, re-detecting");
            _ramBus.RequestRecheck();
            Redetect("usb-topology", detectorsChanged: false);
        });
    }

    internal void OnFrame(ReadOnlyMemory<byte> frameMem)
    {
        if (!IsActive)
        {
            return;
        }

        if (!_controller.IsConnected)
        { _ = Task.Run(EnsureConnectedAsync); return; }

        var frame = frameMem.Span;
        int pos;
        if (frame.Length >= 5 && frame[0] == 0x03)
        {
            var cw = (ushort)(frame[1] | (frame[2] << 8));
            var ch = (ushort)(frame[3] | (frame[4] << 8));
            pos = 5 + cw * ch * 3;
        }
        else if (frame.Length >= 2 && frame[0] == 0x02)
        {
            pos = 2;
        }
        else
        {
            return;
        }

        if (pos >= frame.Length)
        {
            return;
        }

        // engine.Devices is a volatile DeviceFrame[]; read once for a stable
        // view of this frame. Each DeviceFrame carries its physical OpenRGB
        // index + zone offset so we can aggregate split motherboard zones back
        // into a single per-physical-device push.
        var deviceFrames = _engine.Devices;
        if (deviceFrames.Length == 0)
        {
            return;
        }

        // Read once: the buffers written below and the skip set applied at the push come from the same device list.
        var phys = _phys;

        // Safe because SetPower/SetDisabled replace the list reference rather than
        // mutating in place - whatever we read here won't change under us.
        var settings = _store.Load();
        var disabled = settings.Devices.DisabledLightingDevices;
        var disabledCount = disabled.Count;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var uncontrolledCount = uncontrolled.Count;
        var devicePrefs = settings.Devices.LightingDevicePrefs;
        var globalBrightness = MasterBrightness.Resolve(settings);
        var nowTicks = DateTime.UtcNow.Ticks;

        _touchedPhysicals.Clear();
        _liveStaged.Clear();
        _liveCapped.Clear();
        ComputeFullyUncontrolledPhysicals(deviceFrames, _bridgeFrameIds, uncontrolled, _physFullyUncontrolled);
        ComputePhysicalCaps(deviceFrames, _bridgeFrameIds, phys.StableIds, settings.Devices.LightingMaxRates, _physCapsHz, phys.DefaultRatesHz, phys.RateCeilingsHz);

        var deviceCount = frame[pos++];
        for (int d = 0; d < deviceCount && pos + 3 <= frame.Length; d++)
        {
            var logicalIndex = frame[pos++];
            var ledCount = (ushort)(frame[pos] | (frame[pos + 1] << 8));
            pos += 2;
            var rgbSize = ledCount * 3;
            if (pos + rgbSize > frame.Length)
            {
                break;
            }

            DeviceFrame? dev = null;
            for (int i = 0; i < deviceFrames.Length; i++)
            {
                if (deviceFrames[i].Index == logicalIndex)
                { dev = deviceFrames[i]; break; }
            }
            if (dev is null || dev.LedCount <= 0
                || !IsBridgeFrame(dev, _bridgeFrameIds)
                || !phys.Buffers.TryGetValue(dev.PhysicalIndex, out var buffer) || buffer is null)
            {
                pos += rgbSize;
                continue;
            }

            var zoneOffset = dev.ZoneOffset;
            var writeLen = Math.Min(Math.Min(dev.LedCount, ledCount), buffer.Length - zoneOffset);
            if (writeLen <= 0)
            {
                pos += rgbSize;
                continue;
            }

            if (uncontrolledCount > 0 && _physFullyUncontrolled.TryGetValue(dev.PhysicalIndex, out var physUncontrolled) && physUncontrolled)
            {
                ForgetBaseline(dev.PhysicalIndex);
                _engine.Live.ReportNone(dev.Id);
                pos += rgbSize;
                continue;
            }

            var isOff = (disabledCount > 0 && disabled.Contains(dev.Id))
                || (uncontrolledCount > 0 && uncontrolled.Contains(dev.Id));
            var hasIdentify = _identifyOverrides.TryGetValue(dev.Id, out var idOverride)
                && nowTicks < idOverride.expirationTicks;
            if (!hasIdentify && idOverride.expirationTicks != 0)
            {
                _identifyOverrides.TryRemove(dev.Id, out _);
            }

            // Effective brightness multiplier: the master level caps the
            // per-device slider, so a zone never renders brighter than master
            // (effective = min(device/100, global)). Identify ignores brightness
            // so the flash always reads as max-bright white even when the user
            // has dimmed the device or the master level.
            // The Dictionary<,> on LightingDevicePrefs is mutated in place by
            // SetBrightness writers; a concurrent insert during this read can
            // throw InvalidOperationException. Catch it and fall back to full
            // brightness for this frame; the next frame will see the new state.
            // One lookup feeds both the brightness and the colour trim.
            int devBrightness;
            var adjust = Nexus.Service.Lighting.DeviceColorAdjust.Identity;
            try
            {
                if (devicePrefs.TryGetValue(dev.Id, out var pref) && pref is not null)
                {
                    devBrightness = pref.Brightness;
                    adjust = Nexus.Service.Lighting.DeviceColorAdjust.For(pref);
                }
                else
                {
                    devBrightness = 100;
                }
            }
            catch (InvalidOperationException) { devBrightness = 100; }
            var brightnessMul = globalBrightness.Combine(Math.Clamp(devBrightness, 0, 100) / 100.0);

            if (isOff)
            {
                for (int led = 0; led < writeLen; led++)
                {
                    buffer[zoneOffset + led] = RgbColor.Black;
                }
            }
            else if (hasIdentify)
            {
                // 500ms cycle (250ms on, 250ms off) -> 4 flashes per 2s window.
                // Math.Max guards against the const ever being lowered below 2,
                // which would zero the integer divisor and throw DivideByZero.
                var elapsedMs = (nowTicks - idOverride.startTicks) / TimeSpan.TicksPerMillisecond;
                var halfPeriod = Math.Max(1, IdentifyFlashPeriodMs / 2);
                var on = (elapsedMs / halfPeriod) % 2 == 0;
                var flash = on ? new RgbColor(255, 255, 255) : RgbColor.Black;
                for (int led = 0; led < writeLen; led++)
                {
                    buffer[zoneOffset + led] = flash;
                }
            }
            else if (!adjust.IsIdentity && brightnessMul > 0.0)
            {
                for (int led = 0; led < writeLen; led++)
                {
                    var off2 = pos + led * 3;
                    adjust.Apply(frame[off2], frame[off2 + 1], frame[off2 + 2], brightnessMul,
                        out var ar, out var ag, out var ab);
                    buffer[zoneOffset + led] = new RgbColor(ar, ag, ab);
                }
            }
            else if (brightnessMul >= 0.999)
            {
                for (int led = 0; led < writeLen; led++)
                {
                    var off2 = pos + led * 3;
                    buffer[zoneOffset + led] = new RgbColor(frame[off2], frame[off2 + 1], frame[off2 + 2]);
                }
            }
            else if (brightnessMul <= 0.0)
            {
                for (int led = 0; led < writeLen; led++)
                {
                    buffer[zoneOffset + led] = RgbColor.Black;
                }
            }
            else
            {
                for (int led = 0; led < writeLen; led++)
                {
                    var off2 = pos + led * 3;
                    buffer[zoneOffset + led] = new RgbColor(frame[off2], frame[off2 + 1], frame[off2 + 2]).Scale(brightnessMul);
                }
            }
            if (_engine.Live.Enabled)
            {
                _engine.Live.Stage(dev.Id, frame.Slice(pos, writeLen * 3), writeLen, isOff ? 0.0 : brightnessMul, adjust,
                    hasIdentify && !isOff, idOverride.startTicks, nowTicks, Math.Max(1, IdentifyFlashPeriodMs / 2));
                _liveStaged.Add((dev.PhysicalIndex, dev.Id));
            }
            _touchedPhysicals.Add(dev.PhysicalIndex);
            pos += rgbSize;
        }

        var shutdownSkips = ShutdownSkipAddresses(phys);
        foreach (var physIdx in _touchedPhysicals)
        {
            if (shutdownSkips.Contains(physIdx))
            {
                continue;
            }
            _pushDroppedByCap = false;
            if (phys.Buffers.TryGetValue(physIdx, out var buf)
                && ShouldPush(physIdx, buf, _physCapsHz.GetValueOrDefault(physIdx), saveOnly: phys.SaveOnly.Contains(physIdx)))
            {
                _ = _controller.PushFrameAsync(physIdx, buf);
            }
            else if (_pushDroppedByCap)
            {
                _liveCapped.Add(physIdx);
            }
        }

        // A deduped frame equals the last push, so it publishes; only a rate-capped one keeps the previous output on show.
        foreach (var (physIdx, id) in _liveStaged)
        {
            if (_liveCapped.Contains(physIdx))
            {
                _engine.Live.Touch(id);
            }
            else
            {
                _engine.Live.Commit(id);
            }
        }
    }

    // Per-frame scratch for the dashboard copy; OnFrame is serialized by the engine.
    private readonly List<(int Phys, string Id)> _liveStaged = new();
    private readonly HashSet<int> _liveCapped = new();

    /// <summary>
    /// True when a wire-frame-matched DeviceFrame is one of this bridge's own
    /// OpenRGB frames. A contributor frame (NP50, Keeb, hubs) defaults its
    /// PhysicalIndex to the engine ordinal, which can equal a real OpenRGB
    /// device index once first-party-owned devices are excluded from seeding;
    /// without this check its bytes would land in that device's buffer and
    /// push to the wrong hardware. Keyed on frame id, not physical index,
    /// because split-motherboard zone frames legitimately share one physical
    /// index. Static and bridge-free so tests cover it with fake frame data.
    /// </summary>
    internal static bool IsBridgeFrame(DeviceFrame dev, IReadOnlySet<string> bridgeFrameIds) =>
        bridgeFrameIds.Contains(dev.Id);

    /// <summary>
    /// Fills <paramref name="result"/> (cleared first) with physical index ->
    /// true when every bridge-built zone frame mapped to it is uncontrolled.
    /// Frames whose id is absent from <paramref name="bridgeFrameIds"/> are
    /// skipped: see <see cref="IsBridgeFrame"/> for why a controlled contributor
    /// must not veto an uncontrolled OpenRGB device sharing its index.
    /// </summary>
    internal static void ComputeFullyUncontrolledPhysicals(
        IReadOnlyList<DeviceFrame> deviceFrames,
        IReadOnlySet<string> bridgeFrameIds,
        IReadOnlyList<string> uncontrolled,
        Dictionary<int, bool> result)
    {
        result.Clear();
        if (uncontrolled.Count == 0)
        {
            return;
        }
        foreach (var df in deviceFrames)
        {
            if (!bridgeFrameIds.Contains(df.Id))
            {
                continue;
            }
            var zoneUncontrolled = uncontrolled.Contains(df.Id);
            result[df.PhysicalIndex] = result.TryGetValue(df.PhysicalIndex, out var allSoFar)
                ? allSoFar && zoneUncontrolled
                : zoneUncontrolled;
        }
    }

    public void Dispose()
    {
        if (_controlGate is { } gate)
        {
            gate.Changed -= OnControlGateChanged;
        }
        _store.OnChanged -= OnStoreChangedRestoreOff;
        _controller.DetectionStateChanged -= OnDetectionStateChanged;
        _controller.DetectionProgress -= OnDetectionProgress;
        _proc.Spawning -= ArmInitialDetection;
        _controller.WriteRejected -= OnWriteRejected;
        LhmWalkWatch.Shared.Stalled -= OnLhmWalkStalled;
        _ramBus.Recovered -= RescanForRecoveredRamBus;
        lock (_settleTimerLock)
        {
            _settleTimerClosed = true;
            _settleTimer?.Dispose();
            _settleTimer = null;
        }
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }
        Deactivate(release: DaemonReleaseMarker.TryConsume());
        // The process exits right after disposal; without the join the drain and the kill race it.
        AwaitShutdown(DaemonExitDeadline + StopTaskSlack);
    }
}

/// <summary>Why a blackout push wrote nothing, stopped short, or ran against an unsettled device list.</summary>
internal enum BlackoutSkip
{
    None,
    Inactive,
    Disconnected,
    Unsettled,
}

/// <summary>What a blackout push did: physicals written, physicals known, and why it stopped short if it did.</summary>
internal readonly record struct BlackoutReport(int Pushed, int Known, BlackoutSkip Skipped, int Persisted = 0, int PersistTargets = 0)
{
    public override string ToString() => PersistTargets == 0 ? Base() : $"{Base()}, saved off {Persisted}/{PersistTargets}";

    private string Base() => Skipped switch
    {
        BlackoutSkip.None => $"pushed {Pushed}/{Known}",
        BlackoutSkip.Inactive => "skipped:inactive",
        BlackoutSkip.Disconnected => $"skipped:disconnected (pushed {Pushed}/{Known})",
        _ => $"pushed {Pushed}/{Known} (device list still settling)",
    };
}
