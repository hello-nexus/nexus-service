using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Models.Conflicts;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Microsoft.Extensions.Hosting;

namespace Nexus.Service.Conflicts;

/// <summary>
/// Read-only view of the conflict watcher's detected-app state, exposed so
/// other services can gate behavior on whether a competing app is running
/// without depending on the watcher's broadcast/hosted-service surface.
/// </summary>
public interface IConflictDetector
{
    /// <summary>True if the competing app with this <see cref="ConflictAppCatalog"/> id is currently running, whatever the Lighting and Cooling pillars say.</summary>
    bool IsAppRunning(string appId);

    /// <summary>Every competing app currently running that matters under the current pillars, for callers that report the set rather than test one id.</summary>
    IReadOnlyList<DetectedConflict> GetConflicts();

    /// <summary>Every catalog app currently running, before pillar and device-presence filters, for diagnostics and exit detection.</summary>
    IReadOnlyList<DetectedConflict> GetAllRunning();

    /// <summary>Whether an automatic end path may terminate <paramref name="def"/> right now (always true for non-handler-gated apps; for dedicated-device apps, requires a connected device with Nexus Control on).</summary>
    bool CanAutoEnd(ConflictAppDefinition def);

    /// <summary>Ids of every catalog window app (or setting/installer) running at the last scan, before the pillar filter and excluding background-service-only matches; a consumer tracking launches uses it to tell an app that was running all along from one that just started.</summary>
    IReadOnlyCollection<string> RunningIds => GetConflicts().Where(c => !c.ServiceProcessOnly).Select(c => c.Id).ToArray();

    /// <summary>False until the first process scan completes, so callers do not treat "not yet scanned" as "no apps running".</summary>
    bool DetectionReady { get; }
}

/// <summary>
/// Background service that polls the running process list every 5 s, matches
/// it against <see cref="ConflictAppCatalog.All"/>, and broadcasts the
/// current snapshot on the multiplex topic <c>conflicts</c> whenever the
/// detected set changes.
///
/// Scanning walks process names only and never queries CPU% / memory /
/// handles, so it runs regardless of subscriber count. Registers a snapshot
/// provider so newly-subscribing clients receive the current state without
/// waiting for the next change tick.
/// </summary>
public sealed class ConflictWatcher : BackgroundService, IConflictDetector
{
    public const string Topic = "conflicts";

    private readonly MultiplexHub _hub;
    private readonly OpenRgbProcessManager? _openRgb;
    private readonly FeatureGates _gates;
    private readonly Func<string, bool>? _displayInUse;
    private readonly Func<string, bool>? _handlerInUse;
    private readonly Func<string, bool>? _handlerPresent;
    private readonly Func<Dictionary<string, List<(int Pid, string? Path)>>>? _processIndex;
    private readonly ConflictSignerGate _signerGate;
    private readonly Func<WindowsDynamicLightingState> _dynamicLighting;

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A gap longer than this between scans means scanning had stopped, so the
    /// next pass restates what is running instead of dating every app's launch
    /// to the moment scanning resumed.
    /// </summary>
    private static readonly TimeSpan TransitionGapLimit = TimeSpan.FromSeconds(30);

    /// <summary>Transitions one app may log per <see cref="FlapWindow"/> before it is summarised instead.</summary>
    private const int MaxTransitionsPerWindow = 6;

    private static readonly TimeSpan FlapWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Last-published snapshot. Reads on broadcaster thread, also read on
    /// receive threads via <see cref="GetCachedSnapshotEnvelope"/>; the byte
    /// array is replaced atomically (volatile reference-assignment is atomic
    /// on every supported runtime).
    /// </summary>
    private volatile byte[]? _cachedEnvelope;

    /// <summary>Every catalog window app (or setting/installer) running at the last scan, before the pillar filter. Excludes background-service-only matches.</summary>
    private volatile IReadOnlyList<DetectedConflict> _all = Array.Empty<DetectedConflict>();

    /// <summary>Background-service-only matches (no window app running), gated to driven handlers in <see cref="Filtered"/>.</summary>
    private volatile IReadOnlyList<DetectedConflict> _serviceOnly = Array.Empty<DetectedConflict>();

    /// <summary>Set of conflict ids currently detected. Used to detect changes.</summary>
    private string[] _lastDetectedIds = Array.Empty<string>();

    private volatile bool _detectionReady;

    /// <summary>
    /// Ids logged as present by the last transition pass. Separate from
    /// <see cref="_lastDetectedIds"/>, which keys on id:pid so the UI sees a
    /// restart; the log wants open/close, not a pid churn.
    /// </summary>
    private string[] _lastLoggedIds = Array.Empty<string>();

    /// <summary>Tick of the scan that produced <see cref="_lastLoggedIds"/>.</summary>
    private long _lastLoggedTicks;

    /// <summary>Transitions logged per app in the open flap window, and when it opened.</summary>
    private readonly Dictionary<string, int> _transitionCounts = new(StringComparer.OrdinalIgnoreCase);
    private long _flapWindowTicks;
    private readonly object _scanLock = new();
    private long _lastScanTicks = long.MinValue / 2;

    public ConflictWatcher(
        MultiplexHub hub,
        OpenRgbProcessManager? openRgb = null,
        FeatureGates? gates = null,
        Func<string, bool>? displayInUse = null,
        Func<string, bool>? handlerInUse = null,
        Func<string, bool>? handlerPresent = null)
        : this(hub, openRgb, gates, displayInUse, null, handlerInUse, null, null, handlerPresent)
    {
    }

    internal ConflictWatcher(
        MultiplexHub hub,
        OpenRgbProcessManager? openRgb,
        FeatureGates? gates,
        Func<string, bool>? displayInUse,
        Func<Dictionary<string, List<(int Pid, string? Path)>>>? processIndex,
        Func<string, bool>? handlerInUse = null,
        ConflictSignerGate? signerGate = null,
        Func<WindowsDynamicLightingState>? dynamicLighting = null,
        Func<string, bool>? handlerPresent = null)
    {
        // An injected process index means a test is driving the scan, which must not read the host's registry.
        _dynamicLighting = dynamicLighting
            ?? (processIndex is null && WindowsDynamicLighting.IsSupported() ? ReadDynamicLighting : () => new WindowsDynamicLightingState());
        _signerGate = signerGate ?? ConflictSignerGate.Default;
        _handlerInUse = handlerInUse;
        _handlerPresent = handlerPresent;
        _hub = hub;
        _openRgb = openRgb;
        _gates = gates ?? FeatureGates.AllEnabled;
        _displayInUse = displayInUse;
        _processIndex = processIndex;
        _hub.RegisterSnapshotProvider(Topic, GetCachedSnapshotEnvelope);
    }

    /// <summary>The running catalog apps that compete under the current pillars; read live, so a pillar change shows at once.</summary>
    public IReadOnlyList<DetectedConflict> GetConflicts()
    {
        EnsureFresh();
        return Filtered();
    }

    /// <summary>Unfiltered running catalog apps, for diagnostics and exit recovery.</summary>
    public IReadOnlyList<DetectedConflict> GetAllRunning()
    {
        EnsureFresh();
        return _all;
    }

    /// <summary>Whether an automatic end path may terminate <paramref name="def"/> right now.</summary>
    public bool CanAutoEnd(ConflictAppDefinition def)
    {
        if (def.Handlers.Length == 0) return true;
        lock (_filterLock)
        {
            var handlers = HandlerSnapshot();
            return ConflictAppCatalog.CanAutoEnd(def, h => handlers.TryGetValue("h:" + h, out var inUse) && inUse);
        }
    }

    /// <summary>Unfiltered window-app ids, like <see cref="IsAppRunning"/>; excludes background-service-only matches so a window launch still fires a notice.</summary>
    public IReadOnlyCollection<string> RunningIds
    {
        get
        {
            EnsureFresh();
            return _all.Select(c => c.Id).ToArray();
        }
    }

    /// <summary>Frames published to the conflicts topic so far; tests watch it.</summary>
    internal int PublishCount { get; private set; }

    /// <summary>How long the display- and handler-in-use answers are reused, since each can cost a USB enumeration. Tests set 0.</summary>
    internal long HandlerCacheMs { get; set; } = 2000;

    private static readonly string[] DisplayHandlerIds = ConflictAppCatalog.All.SelectMany(a => a.DisplayHandlers).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static readonly string[] HandlerIds = ConflictAppCatalog.All
        .SelectMany(a => a.Handlers.Concat(a.AlsoHandlers).Concat(a.DisplayHandlers))
        .Concat(Devices.DeviceControlPolicy.AllHandlersByApp().SelectMany(g => g))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
    private static readonly string[] PresentHandlerIds = ConflictAppCatalog.All.SelectMany(a => a.Handlers).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private readonly object _filterLock = new();
    private Dictionary<string, bool> _handlerCache = new();
    private long _handlerCacheAt = long.MinValue / 2;

    private Dictionary<string, bool> HandlerSnapshot()
    {
        var now = Environment.TickCount64;
        if (now - _handlerCacheAt < HandlerCacheMs) return _handlerCache;
        var snapshot = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in DisplayHandlerIds)
        {
            snapshot["d:" + id] = _displayInUse?.Invoke(id) == true;
        }
        foreach (var id in HandlerIds)
        {
            snapshot["h:" + id] = _handlerInUse?.Invoke(id) == true;
        }
        var presentProbe = _handlerPresent ?? _handlerInUse;
        foreach (var id in PresentHandlerIds)
        {
            snapshot["p:" + id] = presentProbe?.Invoke(id) == true;
        }
        _handlerCache = snapshot;
        _handlerCacheAt = now;
        return snapshot;
    }

    private IReadOnlyList<DetectedConflict> Filtered()
    {
        lock (_filterLock)
        {
            var lighting = _gates.Lighting;
            var cooling = _gates.Cooling;
            var all = _all;
            var serviceOnly = _serviceOnly;
            // Lazily snapshotted so USB enumeration only runs when a running app actually checks handler state.
            Dictionary<string, bool>? handlers = null;
            bool DisplayInUse(string h) => (handlers ??= HandlerSnapshot()).TryGetValue("d:" + h, out var inUse) && inUse;
            bool HandlerInUse(string h) => (handlers ??= HandlerSnapshot()).TryGetValue("h:" + h, out var inUse) && inUse;
            bool HandlerPresent(string h) => (handlers ??= HandlerSnapshot()).TryGetValue("p:" + h, out var present) && present;
            var kept = new List<DetectedConflict>(all.Count + serviceOnly.Count);
            foreach (var d in all)
            {
                if (FindById(d.Id) is { } def
                    && ConflictAppCatalog.Competes(def, lighting, cooling, DisplayInUse, HandlerInUse, HandlerPresent))
                {
                    kept.Add(d);
                }
            }
            foreach (var d in serviceOnly)
            {
                if (FindById(d.Id) is { } def
                    && ConflictAppCatalog.CompetesForServiceProcess(def, HandlerInUse))
                {
                    kept.Add(d);
                }
            }
            return kept;
        }
    }

    /// <summary>Rescans and republishes under the current pillars; called on a pillar change so subscribers and the next reader see the new list before the change returns.</summary>
    public void PillarsChanged()
    {
        lock (_scanLock)
        {
            ScanAndPublish();
        }
    }

    public bool DetectionReady
    {
        get
        {
            EnsureFresh();
            return _detectionReady;
        }
    }

    /// <summary>
    /// Scans if the cache is older than the poll interval. The background loop
    /// only scans while something is subscribed, so on an idle box (no
    /// dashboard) the process enumeration stops happening at all - but every
    /// reader still sees data no staler than it did when the loop ran
    /// unconditionally.
    /// </summary>
    private void EnsureFresh()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastScanTicks) < (long)PollInterval.TotalMilliseconds)
        {
            return;
        }

        lock (_scanLock)
        {
            if (Environment.TickCount64 - _lastScanTicks < (long)PollInterval.TotalMilliseconds)
            {
                return;
            }
            ScanAndPublish();
        }
    }

    /// <summary>Unfiltered: device pausing and hand-back must see a running vendor app whatever the pillars say.</summary>
    public bool IsAppRunning(string appId)
    {
        EnsureFresh();
        var latest = _all;
        foreach (var conflict in latest)
        {
            if (string.Equals(conflict.Id, appId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolve the catalog entry matching a given id (case-insensitive).
    /// Returns null when the id is unknown - used by ConflictRoutes to
    /// validate the kill payload before terminating anything.
    /// </summary>
    public static ConflictAppDefinition? FindById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        foreach (var def in ConflictAppCatalog.All)
        {
            if (string.Equals(def.Id, id, StringComparison.OrdinalIgnoreCase))
                return def;
        }
        return null;
    }

    private ReadOnlyMemory<byte>? GetCachedSnapshotEnvelope()
    {
        // A client subscribing after an idle stretch is a reader like any
        // other: without this it would be handed whatever the cache last held.
        EnsureFresh();
        var bytes = _cachedEnvelope;
        // Not a ternary: null would convert through byte[] into an empty, non-null envelope.
        if (bytes is null) return null;
        return new ReadOnlyMemory<byte>(bytes);
    }

    public override void Dispose()
    {
        try
        { _hub.UnregisterSnapshotProvider(Topic); }
        catch { }
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial delay to let the rest of the service finish boot - DI'd
        // dependencies (OpenRGB manager) may not have started their own work
        // yet, and a noisy first scan would race with the same processes we
        // are trying to ignore.
        try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
        catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Push updates exist for subscribers only. Everyone else reads
                // through EnsureFresh, which scans on demand.
                if (_hub.TopicHasSubscribers(Topic))
                {
                    lock (_scanLock)
                    {
                        ScanAndPublish();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[conflicts] scan failed: {ex.Message}");
            }

            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (TaskCanceledException) { break; }
        }
    }

    private void ScanAndPublish()
    {
        var (detected, serviceOnly) = DetectRunningConflicts();
        _all = detected;
        _serviceOnly = serviceOnly;
        var visible = Filtered();

        var ids = ChangeKey(visible);

        LogTransitions(detected, first: !_detectionReady);

        bool changed = !ArraysEqual(ids, _lastDetectedIds);
        _lastDetectedIds = ids;
        _detectionReady = true;
        Volatile.Write(ref _lastScanTicks, Environment.TickCount64);

        if (!changed && _cachedEnvelope is not null)
            return;

        var frame = new ConflictsFrame { Conflicts = FrameConflicts(visible) };
        var env = WsEnvelope.Build(Topic, frame, AppJsonContext.Default.ConflictsFrame);
        _cachedEnvelope = env.ToArray();
        PublishCount++;

        if (_hub.TopicHasSubscribers(Topic))
        {
            _ = _hub.BroadcastTopicAsync(Topic, env);
        }
    }

    private static List<DetectedConflict> FrameConflicts(IReadOnlyList<DetectedConflict> detected)
    {
#if DEV_TOOLS
        // Dev tools: simulated conflicts ride the push frame too (the real list stays untouched).
        return (Nexus.Service.Dev.DevSimEvents.Current?.ApplyConflicts(detected) ?? detected).ToList();
#else
        return detected.ToList();
#endif
    }

#if DEV_TOOLS
    /// <summary>Dev tools: rebuilds the pushed frame and the cached snapshot with the simulation applied, and broadcasts it.</summary>
    public void RepublishForSimulation()
    {
        lock (_scanLock)
        {
            var frame = new ConflictsFrame { Conflicts = FrameConflicts(Filtered()) };
            var env = WsEnvelope.Build(Topic, frame, AppJsonContext.Default.ConflictsFrame);
            _cachedEnvelope = env.ToArray();
            if (_hub.TopicHasSubscribers(Topic))
            {
                _ = _hub.BroadcastTopicAsync(Topic, env);
            }
        }
    }
#endif

    private static WindowsDynamicLightingState ReadDynamicLighting()
    {
#if WINDOWS
        return WindowsDynamicLighting.ReadCached();
#else
        return new WindowsDynamicLightingState();
#endif
    }

    /// <summary>Windows Dynamic Lighting is a conflict while it reads on and a LampArray is present; it has no process, so its pid is 0.</summary>
    private void AddDynamicLighting(List<DetectedConflict> result)
    {
        if (FindById(WindowsDynamicLighting.ConflictId) is not { } def) return;
        // Probed whatever the pillar and the whitelist say, like a process app is
        // listed in the unfiltered set: the launch notifier then reads a pillar
        // or whitelist change as a reveal, not as the setting being switched on.
        WindowsDynamicLightingState state;
        try { state = _dynamicLighting(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[conflicts] dynamic lighting probe failed: {ex.Message}");
            return;
        }
        if (!WindowsDynamicLighting.IsActiveConflict(state)) return;
        result.Add(new DetectedConflict
        {
            Id = def.Id,
            DisplayName = def.DisplayName,
            Category = def.Category,
            IsSetting = true,
        });
    }

    private enum MatchTier
    {
        WindowApp,
        BackgroundService,
        BackOffOnly,
    }

    private (List<DetectedConflict> Apps, List<DetectedConflict> ServiceOnly) DetectRunningConflicts()
    {
        var byName = _processIndex?.Invoke() ?? BuildProcessNameIndex();

        var bundledOpenRgbPath = _openRgb?.ExePath;
        var result = new List<DetectedConflict>();
        var serviceOnly = new List<DetectedConflict>();

        foreach (var def in ConflictAppCatalog.All)
        {
            DetectedConflict? best = null;
            MatchTier? bestTier = null;
            // Window app wins over background service, which wins over a back-off-only installer.
            void Consider(string[] names, MatchTier tier)
            {
                foreach (var procName in names)
                {
                    if (!byName.TryGetValue(procName, out var hits))
                        continue;

                    foreach (var hit in hits)
                    {
                        if (IsOurOwnOpenRgb(def.Id, hit.Pid, bundledOpenRgbPath))
                            continue;

                        // A bare name collides across vendors; a signer-pinned entry
                        // also needs the exe's identity to match.
                        if (!_signerGate.Matches(def, hit.Pid, hit.Path))
                            continue;

                        // Keep the highest-priority tier, and lowest pid within a tier,
                        // so the SPA shows a deterministic value across renders.
                        if (best is null || tier < bestTier || (tier == bestTier && hit.Pid < best.Pid))
                        {
                            bestTier = tier;
                            best = new DetectedConflict
                            {
                                Id = def.Id,
                                DisplayName = def.DisplayName,
                                Category = def.Category,
                                ProcessName = procName,
                                Pid = hit.Pid,
                                BackOffOnly = tier == MatchTier.BackOffOnly,
                                ServiceProcessOnly = tier == MatchTier.BackgroundService,
                                DeviceOverlapKnown = ConflictDeviceOwnership.DeviceOverlapKnown(def),
                                ClaimsAllRgb = def.ClaimsAllRgb,
                            };
                        }
                    }
                }
            }
            Consider(def.ProcessNames, MatchTier.WindowApp);
            Consider(def.ServiceProcessNames, MatchTier.BackgroundService);
            Consider(def.BackOffOnlyProcessNames, MatchTier.BackOffOnly);
            if (best is not null)
            {
                if (best.ServiceProcessOnly)
                {
                    serviceOnly.Add(best);
                }
                else
                {
                    result.Add(best);
                }
            }
        }
        AddDynamicLighting(result);
        return (result, serviceOnly);
    }

    /// <summary>
    /// Walk every running process exactly once and group by ProcessName so
    /// matching against the catalog is O(catalog × hits) instead of
    /// O(catalog × procs). OrdinalIgnoreCase matches how .NET casefolds
    /// Windows executable names. macOS returns an empty index - the catalog is
    /// Windows-only (see the #if MACOS arm).
    /// </summary>
    internal static Dictionary<string, List<(int Pid, string? Path)>> BuildProcessNameIndex()
    {
        var index = new Dictionary<string, List<(int Pid, string? Path)>>(StringComparer.OrdinalIgnoreCase);

#if MACOS
        // Every catalog entry is Windows hardware-control software, and a bare
        // process-name match collides with macOS's own always-running
        // "ControlCenter" system process - surfacing a phantom "MSI Control
        // Center" conflict. No catalog entry applies on macOS, so never scan:
        // the empty index makes DetectRunningConflicts report nothing.
        return index;
#else
        // Windows + everything else: Process.GetProcesses() is the most
        // portable cross-platform path. Dispose every Process handle the
        // moment we have what we need so we don't accumulate kernel objects.
        var processes = Process.GetProcesses();
        foreach (var proc in processes)
        {
            try
            {
                string name;
                int pid;
                try
                {
                    name = proc.ProcessName;
                    pid = proc.Id;
                }
                catch { continue; }

                if (string.IsNullOrEmpty(name))
                    continue;
                if (!index.TryGetValue(name, out var bucket))
                {
                    bucket = new List<(int, string?)>(1);
                    index[name] = bucket;
                }
                bucket.Add((pid, null));
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return index;
#endif
    }

    /// <summary>
    /// Suppress matches against the bundled headless OpenRGB subprocess that
    /// the lighting stack spawns inside our install directory. Without this
    /// the warning would fire on every install that uses RGB.
    /// </summary>
    private static bool IsOurOwnOpenRgb(string defId, int pid, string? bundledPath)
    {
        if (!string.Equals(defId, "openrgb", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrEmpty(bundledPath))
            return false;

        try
        {
            var modulePath = OwnNexusExe.ImagePathOf(pid);
            if (string.IsNullOrEmpty(modulePath))
                return false;
            return string.Equals(
                Path.GetFullPath(modulePath),
                Path.GetFullPath(bundledPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // MainModule access is denied for cross-session / elevated
            // processes. We can't prove the binary is ours, so let the
            // warning fire - even if the suspect is in fact our headless
            // OpenRGB.
            return false;
        }
    }

    /// <summary>
    /// What counts as a change worth republishing: id AND pid. A pid only moves
    /// when the app restarted, which clients read as "the kill did not stick",
    /// and keying on ids alone also left the cached envelope handing new
    /// subscribers pids that no longer exist.
    /// </summary>
    internal static string[] ChangeKey(IReadOnlyList<DetectedConflict> detected)
    {
        var ids = new string[detected.Count];
        for (int i = 0; i < detected.Count; i++)
            ids[i] = $"{detected[i].Id}:{detected[i].Pid}";
        Array.Sort(ids, StringComparer.Ordinal);
        return ids;
    }

    /// <summary>
    /// Log each competing app as it opens and closes. The service starts in
    /// session 0, so the vendor app that actually contends for the hardware
    /// launches at logon, minutes after the startup snapshot is written - without
    /// these lines a submitted log cannot say whether one was ever running.
    /// </summary>
    private void LogTransitions(IReadOnlyList<DetectedConflict> detected, bool first)
    {
        var ids = SortedIds(detected);
        var previous = _lastLoggedIds;
        var previousTicks = _lastLoggedTicks;
        var now = Environment.TickCount64;
        _lastLoggedIds = ids;
        _lastLoggedTicks = now;

        // The loop scans only while the topic has subscribers, so a dashboard
        // opened hours after boot produces the first scan since startup. Diffing
        // across that gap would stamp every running app as opened just now,
        // which reads as a launch time and sends a triager after the wrong hour.
        if (first || now - previousTicks > (long)TransitionGapLimit.TotalMilliseconds)
        {
            // An on-demand reader can force a scan at any cadence - every new topic
            // subscription does - so restate only when the set actually moved, or a
            // reconnect loop republishes the same baseline without bound.
            if (first || !ArraysEqual(ids, previous))
            {
                var scope = first ? " at startup" : "";
                ServiceLog.Info(detected.Count == 0
                    ? $"[conflicts] none running{scope}"
                    : $"[conflicts] running{scope}: {string.Join(", ", ids)}");
            }
            return;
        }

        foreach (var (id, message) in TransitionLines(previous, detected))
        {
            LogTransition(id, message);
        }
    }

    /// <summary>Ids of the detected set, sorted, for diffing one scan against the next.</summary>
    internal static string[] SortedIds(IReadOnlyList<DetectedConflict> detected)
    {
        var ids = new string[detected.Count];
        for (var i = 0; i < detected.Count; i++)
        {
            ids[i] = detected[i].Id;
        }
        Array.Sort(ids, StringComparer.OrdinalIgnoreCase);
        return ids;
    }

    /// <summary>
    /// The open/close lines one scan produces against the previous id set. Keys
    /// on id, not <see cref="ChangeKey"/>'s id:pid, so an app that restarted
    /// between scans does not read as having closed and reopened. Pure; the
    /// caller owns rate limiting and the log.
    /// </summary>
    internal static List<(string Id, string Message)> TransitionLines(
        IReadOnlyList<string> previous, IReadOnlyList<DetectedConflict> detected)
    {
        var lines = new List<(string, string)>();
        var current = SortedIds(detected);
        foreach (var conflict in detected)
        {
            if (!Contains(previous, conflict.Id))
            {
                lines.Add((conflict.Id, conflict.IsSetting
                    ? $"{conflict.DisplayName} turned on (id={conflict.Id})"
                    : $"{conflict.DisplayName} opened (id={conflict.Id} pid={conflict.Pid})"));
            }
        }
        foreach (var id in previous)
        {
            if (!Contains(current, id))
            {
                lines.Add((id, $"{FindById(id)?.DisplayName ?? id} {(FindById(id)?.IsSetting == true ? "turned off" : "closed")} (id={id})"));
            }
        }
        return lines;
    }

    /// <summary>
    /// One line per transition until an app has cycled past
    /// <see cref="MaxTransitionsPerWindow"/>, then one line saying so and silence
    /// until the window rolls. ServiceLog rotates per run and never by size, so
    /// an app restarting on a loop would otherwise bury what this logging exists
    /// to surface.
    /// </summary>
    private void LogTransition(string id, string message)
    {
        var now = Environment.TickCount64;
        if (now - _flapWindowTicks > (long)FlapWindow.TotalMilliseconds)
        {
            _flapWindowTicks = now;
            _transitionCounts.Clear();
        }

        _transitionCounts.TryGetValue(id, out var seen);
        _transitionCounts[id] = seen + 1;

        if (seen < MaxTransitionsPerWindow)
        {
            ServiceLog.Info($"[conflicts] {message}");
        }
        else if (seen == MaxTransitionsPerWindow)
        {
            ServiceLog.Info($"[conflicts] {FindById(id)?.DisplayName ?? id} is cycling; "
                + $"further transitions suppressed for {FlapWindow.TotalMinutes:0} min");
        }
    }

    private static bool Contains(IReadOnlyList<string> ids, string id)
    {
        foreach (var candidate in ids)
        {
            if (string.Equals(candidate, id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ArraysEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
