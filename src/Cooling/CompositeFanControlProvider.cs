using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Plugins;

namespace Nexus.Service.Cooling;

/// <summary>
/// Aggregates the motherboard fan provider (LibreHardwareMonitor on Windows,
/// hwmon on Linux, stub on macOS) with the HYTE NP50 and MiniHub hub providers,
/// plus any platform "extra" sources (Linux adds liquidctl USB coolers and
/// NVIDIA GPU fans). Acts as the single <see cref="IFanControlProvider"/> +
/// <see cref="ICoolingProvider"/> the rest of the service consumes, so the curve
/// engine, REST routes, and WebSocket broadcasts stay unchanged.
///
/// Routing is by channel-id prefix: <c>np50:</c> → NP50, <c>minihub:</c> →
/// MiniHub, each extra source owns its own prefix (<c>liquidctl:</c>,
/// <c>nvidia:</c>); everything else goes to the motherboard provider.
///
/// Calibration only runs against the motherboard side - hub / USB-cooler / GPU
/// fans report stable duty and don't benefit from the ramp/hold dance.
/// </summary>
public sealed class CompositeFanControlProvider : IFanControlProvider, ICoolingProvider
{
    /// <summary>An extra prefixed fan source layered on top of the motherboard provider.</summary>
    public readonly record struct FanSource(Func<string, bool> Owns, IFanControlProvider Provider);

    private readonly IFanControlProvider _motherboard;
    private readonly ICoolingProvider? _motherboardCooling;
    private readonly Np50CoolingProvider _np50;
    private readonly MiniHubCoolingProvider _miniHub;
    private readonly FanSource[] _extras;
    private readonly PluginProviderRegistry _registry;
    private readonly IConfigStore? _store;
    private readonly ConditionalWeakTable<IFanControlProvider, SourceGate> _gates = new();
    private readonly PumpHeaderMatcher _pumpHeader = new();
    // Writes a stalled source was not given, or has not confirmed.
    private readonly UnsentWrites _unsent = new();
    // Set when the stop hand-back begins: on a Windows service stop the curve engine keeps ticking until the process exits,
    // and a drive or release after the hand-back would undo it.
    private volatile bool _stopped;
    // Calls into a source count in and then test the latch (SourceGate.InFlight), so a write that passed the latch before it
    // flipped is seen by that source's drain, and one that comes after is refused.
    private readonly SourceGate _motherboardGate = new();

    /// <summary>How long a hub or USB cooler may take to answer before callers stop waiting on it.</summary>
    internal TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(5);

    public CompositeFanControlProvider(
        IFanControlProvider motherboard,
        Np50CoolingProvider np50,
        MiniHubCoolingProvider miniHub,
        PluginProviderRegistry registry,
        params FanSource[] extras)
        : this(motherboard, np50, miniHub, registry, (IConfigStore?)null, extras)
    {
    }

    public CompositeFanControlProvider(
        IFanControlProvider motherboard,
        Np50CoolingProvider np50,
        MiniHubCoolingProvider miniHub,
        PluginProviderRegistry registry,
        IConfigStore? store,
        params FanSource[] extras)
    {
        _motherboard = motherboard;
        _motherboardCooling = motherboard as ICoolingProvider;
        _np50 = np50;
        _miniHub = miniHub;
        _registry = registry;
        _store = store;
        _extras = extras ?? Array.Empty<FanSource>();
    }

    /// <summary>
    /// A channel the user marked not controlled takes no duty write from any
    /// caller. Enforced here rather than per-provider so a curve apply, a REST
    /// speed call, a deck action and a plugin all hit the same gate - the same
    /// reason the [0,100] clamp lives here. Release still passes: handing the
    /// channel back to the motherboard is the state this flag asks for.
    /// </summary>
    private bool IsUncontrolled(string channelId)
        => _store is not null && !FanControlledState.IsControlled(channelId, _store.Load());

    /// <summary>
    /// All extra prefixed sources layered on the motherboard: the platform's
    /// first-party extras (SmartHub / liquidctl / NVIDIA, fixed at construction)
    /// followed by the registry's plugin sources (a lock-free snapshot, empty
    /// until the broker registers one). Plugin sources are prefix-scoped, so a
    /// plugin can never route to a first-party channel.
    /// </summary>
    private IEnumerable<FanSource> Extras()
    {
        foreach (var e in _extras) yield return e;
        foreach (var e in _registry.FanSources) yield return e;
    }

    // ── IFanControlProvider ──

    public IReadOnlyList<FanChannel> GetFanChannels()
    {
        var combined = new List<FanChannel>(_motherboard.GetFanChannels());
        foreach (var source in GatedSources())
            combined.AddRange(Call(source, "a fan read", source.GetFanChannels, Array.Empty<FanChannel>()));
        _pumpHeader.Label(combined, PumpTachRpm());
        foreach (var ch in combined)
            InferPumpKind(ch);
        MarkAioDevices(combined);
        return combined;
    }

    // A cooler that reads its pump's tach over USB while a motherboard header drives the pump
    // (Tryx): the header whose tach tracks it is labeled "/ Pump" before the inference below runs.
    private int? PumpTachRpm()
    {
        foreach (var e in Extras())
        {
            if (e.Provider is IPumpTachSource tach && tach.PumpRpm is { } rpm) return rpm;
        }
        return null;
    }

    // A generic provider (motherboard) surfaces an AIO pump head as an ordinary
    // channel without classifying it; a hardware-reported name containing "pump"
    // marks it a pump. Runs on the hardware name, before the route overlays a
    // user rename, so renaming a fan to "pump" does not flip its kind.
    private static void InferPumpKind(FanChannel ch)
    {
        if (ch.Kind == FanKinds.Fan
            && !string.IsNullOrEmpty(ch.Name)
            && ch.Name.Contains("pump", StringComparison.OrdinalIgnoreCase))
        {
            ch.Kind = FanKinds.Pump;
        }
    }

    // A device that exposes a pump head is an AIO, so every channel on it,
    // radiator fans included, is flagged IsAio (informational; it no longer
    // changes pinning). Runs after InferPumpKind so a name-inferred pump
    // counts. Motherboard channels carry no DeviceId, which is what keeps a
    // header called "pump" from dragging every case fan in with it.
    internal static void MarkAioDevices(List<FanChannel> channels)
    {
        var aioDevices = channels
            .Where(c => c.Kind == FanKinds.Pump && !string.IsNullOrEmpty(c.DeviceId))
            .Select(c => c.DeviceId!)
            .ToHashSet(StringComparer.Ordinal);
        if (aioDevices.Count == 0) return;
        foreach (var ch in channels)
        {
            if (ch.DeviceId is { } id && aioDevices.Contains(id)) ch.IsAio = true;
        }
    }

    public IReadOnlyList<TemperatureSource> GetTemperatureSources()
    {
        var combined = new List<TemperatureSource>(_motherboard.GetTemperatureSources());
        combined.AddRange(GetDeviceTemperatureSources());
        return combined;
    }

    /// <summary>
    /// Skips the motherboard provider, whose <see cref="GetTemperatureSources"/> refreshes the
    /// platform sensor library and then yields only sources this caller discards.
    /// </summary>
    public IReadOnlyList<TemperatureSource> GetDeviceTemperatureSources()
    {
        var combined = new List<TemperatureSource>();
        foreach (var source in GatedSources())
            combined.AddRange(Call(source, "a sensor read", source.GetTemperatureSources, Array.Empty<TemperatureSource>()));
        return combined;
    }

    public IReadOnlyList<FanChannel> GetDevicePumpChannels() => GetDeviceCoolingChannels().Pumps;

    public DeviceCoolingChannels GetDeviceCoolingChannels()
    {
        var pumps = new List<FanChannel>();
        var fans = new List<FanChannel>();
        foreach (var source in GatedSources())
        {
            var channels = Call(source, "a device channel read", source.GetFanChannels, Array.Empty<FanChannel>());
            foreach (var ch in channels)
                InferPumpKind(ch);
            DeviceCoolingChannels.Split(channels, source as IFanSensorOmissions, pumps, fans);
        }
        // A copy: the routes edit the live map in place.
        var names = _store is null ? null : CoolingSnapshots.FanNames(_store.Load().Cooling);
        return new DeviceCoolingChannels(pumps, fans, names is { Count: > 0 } ? names : null);
    }

    public float? ReadTemperature(string sensorId)
    {
        var source = Route(sensorId);
        return Call(source, "a sensor read", () => source.ReadTemperature(sensorId), (float?)null);
    }

    public float? ReadTemperature(string sensorId, out bool ramReadsBlocked)
    {
        var source = Route(sensorId);
        (var value, ramReadsBlocked) = Call(source, "a sensor read", () => (source.ReadTemperature(sensorId, out var blocked), blocked), ((float?)null, false));
        return value;
    }

    // The single fan-write chokepoint: every duty that reaches hardware - from a
    // curve apply, a direct speed call, or a plugin-guided write - is clamped to
    // [0,100] here, so no caller can drive a fan out of range.
    public int SetFanSpeed(string channelId, int dutyPercent)
    {
        var clamped = CoolingSafety.ClampDuty(dutyPercent);
        if (_stopped) return clamped;
        // Report the clamped value back rather than the live duty: the caller
        // asked for it, nothing rejected it, and the channel simply is not ours
        // to drive. A read of the channel still shows what the hardware does.
        if (IsUncontrolled(channelId)) return clamped;
        var source = Route(channelId);
        var applied = Call(source, "a fan write", () => (int?)source.SetFanSpeed(channelId, clamped), null, gate => SupersedeRelease(gate, channelId), write: true);
        if (applied is null) _unsent.Add(channelId);
        return applied ?? clamped;
    }

    public void DriveFanSpeed(string channelId, int dutyPercent)
    {
        if (_stopped || IsUncontrolled(channelId)) return;
        var source = Route(channelId);
        var clamped = CoolingSafety.ClampDuty(dutyPercent);
        if (!Run(source, "a fan write", () => source.DriveFanSpeed(channelId, clamped), gate => SupersedeRelease(gate, channelId), write: true))
            _unsent.Add(channelId);
    }

    // Reads memory only, so it needs no stall gate.
    public IReadOnlyCollection<string> TakeUnsentWrites()
    {
        var unsent = new List<string>(_unsent.Take());
        foreach (var source in GatedSources())
            unsent.AddRange(source.TakeUnsentWrites());
        return unsent;
    }

    public bool ReleaseRestoresHardwareControl(string channelId) =>
        Route(channelId).ReleaseRestoresHardwareControl(channelId);

    public void ReleaseFan(string channelId)
    {
        if (_stopped) return;
        var source = Route(channelId);
        Run(source, "a fan release", () => source.ReleaseFan(channelId),
            gate =>
            {
                gate.FullDriveMissed?.Remove(channelId);
                (gate.ReleasesMissed ??= new HashSet<string>(StringComparer.Ordinal)).Add(channelId);
            }, write: true);
    }

    // Every provider is attempted: one that throws must not leave the others holding a
    // Nexus duty. The first failure is logged and nothing is rethrown.
    public void ReleaseAll() => ReleaseEverything(keepDrivenPorts: false);

    public void ReleaseAllKeepingDrivenPorts() => ReleaseEverything(keepDrivenPorts: true);

    // Every source hands back at once on its own thread, all against one deadline, so a stalled source costs
    // only itself. A source still overrunning is skipped: its call would only queue behind the stuck one. One that
    // answered again and is replaying its missed releases is handed back once the replay ends, within the same deadline.
    // The composite stops accepting drive and release calls first, so a curve tick cannot undo what is written here.
    // Dedicated threads, because a teardown on a low-core host cannot wait on thread-pool injection.
    public void HandBackForShutdown(TimeSpan budget)
    {
        _stopped = true;
        // Fence: the latch is visible to every write's count-then-test before this thread reads any source's in-flight count.
        Interlocked.MemoryBarrier();
        var started = Environment.TickCount64;
        Volatile.Write(ref _stopDeadlineTick, started + (long)budget.TotalMilliseconds);
        TimeSpan Remaining()
        {
            var left = budget - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
        var pending = new List<(string Name, Task Task)>();
        void Start(string name, IFanControlProvider source, SourceGate gate)
        {
            pending.Add((name, Task.Factory.StartNew(() =>
            {
                try
                {
                    // A write past the latch before it flipped lands first, and a source replaying releases it missed while stalled
                    // finishes its replay: a replayed release on a no-header fan would stop it. Both waits come out of the shared
                    // budget and are this source's own, so one wedged source never costs the others their time.
                    lock (gate.Lock)
                    {
                        while (Volatile.Read(ref gate.InFlight) > 0 || gate.Replaying)
                        {
                            var left = Remaining();
                            if (left <= TimeSpan.Zero)
                            {
                                Console.Error.WriteLine($"[cooling] shutdown hand-back of {name} skipped: a write or a replay was still running");
                                gate.SkippedAtStop = true;
                                SkippedHook?.Invoke(name);
                                return;
                            }
                            WaitingHook?.Invoke(name);
                            Monitor.Wait(gate.Lock, left);
                        }
                        // Already handed back (an earlier call, or a late one): a second stop path must not run alongside it.
                        if (gate.HandedBack)
                        {
                            return;
                        }
                        gate.HandedBack = true;
                    }
                    source.HandBackForShutdown(Remaining());
                }
                catch (Exception ex) { Console.Error.WriteLine($"[cooling] shutdown hand-back of {name} failed: {ex.Message}"); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        }
        Start("the motherboard fans", _motherboard, _motherboardGate);
        try
        {
            foreach (var source in GatedSources())
            {
                var gate = _gates.GetValue(source, _ => new SourceGate());
                bool stalled;
                lock (gate.Lock)
                {
                    stalled = gate.Overruns > 0;
                    // A source skipped here that answers before the process exits is handed back late, by its recovery.
                    if (stalled) gate.SkippedAtStop = true;
                }
                if (stalled)
                {
                    Console.Error.WriteLine($"[cooling] shutdown hand-back of {source.GetType().Name} skipped: it is not answering");
                    continue;
                }
                Start(source.GetType().Name, source, gate);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cooling] listing providers to hand back failed: {ex.Message}");
        }
        Task.WaitAll(pending.Select(p => p.Task).ToArray(), Remaining());
        foreach (var (name, task) in pending)
        {
            if (!task.IsCompleted)
                Console.Error.WriteLine($"[cooling] shutdown hand-back of {name} did not finish within {budget.TotalMilliseconds:0} ms");
        }
    }

    // Absolute tick of the shared stop deadline, for a source handed back late.
    private long _stopDeadlineTick;

    /// <summary>Test seam: runs, under the source's gate, just before a hand-back thread waits for a write or replay to end.</summary>
    internal Action<string>? WaitingHook { get; set; }

    /// <summary>Test seam: runs, under the source's gate, when a hand-back thread gives up on a source at the deadline.</summary>
    internal Action<string>? SkippedHook { get; set; }

    public void RetakeControlAfterResume()
    {
        if (_stopped) return;
        Call(_motherboard, "a resume retake", () => { _motherboard.RetakeControlAfterResume(); return true; }, false, write: true);
        foreach (var e in Extras())
        {
            var source = e.Provider;
            Run(source, "a resume retake", source.RetakeControlAfterResume, write: true);
        }
    }

    // Cooling mode. Hubs and USB coolers are written first, each off-thread under CallBudget, so a
    // stalled motherboard path (whose calls run on this thread) can never keep them waiting.
    public void DriveFansToFull(IReadOnlyList<string> channelIds)
    {
        if (_stopped) return;
        var bySource = new Dictionary<IFanControlProvider, List<string>>();
        foreach (var id in channelIds)
        {
            if (IsUncontrolled(id)) continue;
            var source = Route(id);
            if (!bySource.TryGetValue(source, out var ids)) bySource[source] = ids = new List<string>();
            ids.Add(id);
        }
        foreach (var (source, ids) in bySource)
        {
            if (ReferenceEquals(source, _motherboard)) continue;
            try
            {
                Run(source, "a cooling-mode write", () => source.DriveFansToFull(ids),
                    gate => (gate.FullDriveMissed ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(ids), write: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[cooling] cooling-mode write to {source.GetType().Name} failed: {ex.Message}");
            }
        }
        if (bySource.TryGetValue(_motherboard, out var boardIds))
        {
            try { Call(_motherboard, "a cooling-mode write", () => { _motherboard.DriveFansToFull(boardIds); return true; }, false, write: true); }
            catch (Exception ex) { Console.Error.WriteLine($"[cooling] cooling-mode write to the motherboard fans failed: {ex.Message}"); }
        }
    }

    private void ReleaseEverything(bool keepDrivenPorts)
    {
        if (_stopped) return;
        var failureLogged = false;
        void Attempt(string what, Action release)
        {
            try { release(); }
            catch (Exception ex)
            {
                if (!failureLogged)
                {
                    failureLogged = true;
                    Console.Error.WriteLine($"[cooling] release of {what} failed: {ex.Message}");
                }
            }
        }
        Attempt("the motherboard fans", () => Call(_motherboard, "a release", () =>
        {
            if (keepDrivenPorts) _motherboard.ReleaseAllKeepingDrivenPorts(); else _motherboard.ReleaseAll();
            return true;
        }, false, write: true));
        List<IFanControlProvider> sources;
        try { sources = GatedSources().ToList(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cooling] listing providers to release failed: {ex.Message}");
            return;
        }
        foreach (var source in sources)
        {
            Attempt(source.GetType().Name, () => Run(source, "a release",
                keepDrivenPorts ? source.ReleaseAllKeepingDrivenPorts : source.ReleaseAll,
                gate =>
                {
                    gate.FullDriveMissed = null;
                    // A full release already skipped is the stronger intent.
                    if (!keepDrivenPorts) gate.ReleaseAllMissed = ReleaseAllKinds.Full;
                    else if (gate.ReleaseAllMissed == ReleaseAllKinds.None) gate.ReleaseAllMissed = ReleaseAllKinds.KeepingPorts;
                }, write: true));
        }
    }

    // A calibration ramp writes fans: refused once the stop began, and its start counted in flight. The ramp itself is
    // ended by the motherboard hand-back (its release revokes the calibration lease).
    public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds,
        IProgress<FanCalibrationProgress> progress,
        CancellationToken ct)
    {
        if (!EnterWrite(_motherboardGate, _motherboard))
            return Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
        try
        {
            return CalibrateCore(fanIds, progress, ct);
        }
        finally
        {
            ExitWrite(_motherboardGate, _motherboard);
        }
    }

    private Task<IReadOnlyList<FanCalibration>> CalibrateCore(
        IReadOnlyList<string> fanIds,
        IProgress<FanCalibrationProgress> progress,
        CancellationToken ct)
    {
        // Motherboard-only. Hub/USB/GPU providers no-op calibration, so filter
        // their ids out before delegating so the motherboard side doesn't fail
        // on unrecognized channels.
        // Calibration ramps duty 100%->0%, which is a write like any other: a
        // channel the user handed to the motherboard must not be spun by it.
        // An empty request means "everything", so that case has to be expanded
        // before it can be filtered.
        var uncontrolled = _store?.Load().Cooling.UncontrolledFanChannels;
        if (fanIds.Count == 0)
        {
            if (uncontrolled is null || uncontrolled.Count == 0)
                return _motherboard.CalibrateAsync(fanIds, progress, ct);
            fanIds = _motherboard.GetFanChannels().Select(c => c.Id).ToList();
        }
        var motherboardOnly = fanIds
            .Where(id => !IsExternalId(id) && (uncontrolled is null || !uncontrolled.Contains(id)))
            .ToList();
        // Empty means "all" to the motherboard provider, so a request naming only
        // hub fans must stop here: falling through would calibrate every
        // motherboard fan instead of none.
        if (motherboardOnly.Count == 0)
            return Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
        return _motherboard.CalibrateAsync(motherboardOnly, progress, ct);
    }

    // ── ICoolingProvider ──

    public IReadOnlyList<CoolingComponent> GetAll()
    {
        var combined = new List<CoolingComponent>(
            _motherboardCooling?.GetAll() ?? Array.Empty<CoolingComponent>());
        foreach (var source in GatedSources())
        {
            if (source is ICoolingProvider c)
                combined.AddRange(Call(source, "a status read", c.GetAll, Array.Empty<CoolingComponent>()));
        }
        return combined;
    }

    // ── stall isolation ──

    // A hub or USB cooler can block its caller until Windows removes the device (a wedged
    // WinUSB transfer), so its calls run off the caller's thread. One that overruns
    // CallBudget leaves the source reading as disconnected until every overrun call has
    // returned and the releases skipped meanwhile have run; the curve engine then re-drives
    // the channels as they reappear.
    private sealed class SourceGate
    {
        public readonly object Lock = new();
        public int Overruns;
        public bool Replaying;
        public ReleaseAllKinds ReleaseAllMissed;
        public HashSet<string>? ReleasesMissed;
        public HashSet<string>? FullDriveMissed;
        // Writes into this source past the stop latch and not yet returned (the hand-back drains them before it starts).
        public int InFlight;
        // Set at stop: the source was handed back, or was skipped as stalled and is owed a late hand-back if it recovers.
        public bool HandedBack;
        public bool SkippedAtStop;
    }

    private enum ReleaseAllKinds { None, KeepingPorts, Full }

    // A write skipped after a skipped release is the later intent; the engine re-drives it on recovery.
    private static void SupersedeRelease(SourceGate gate, string channelId)
    {
        gate.ReleasesMissed?.Remove(channelId);
        gate.FullDriveMissed?.Remove(channelId);
    }

    private IEnumerable<IFanControlProvider> GatedSources()
    {
        yield return _np50;
        yield return _miniHub;
        foreach (var e in Extras()) yield return e.Provider;
    }

    // False when the source was skipped or has not answered within the budget.
    private bool Run(IFanControlProvider source, string what, Action action, Action<SourceGate>? onSkipped = null, bool write = false)
        => Call(source, what, () => { action(); return true; }, false, onSkipped, write);

    // A write counts in and then tests the latch: either it sees the latch and backs out, or the source's drain sees it.
    private bool EnterWrite(SourceGate gate, IFanControlProvider source)
    {
        Interlocked.Increment(ref gate.InFlight);
        if (!_stopped) return true;
        ExitWrite(gate, source);
        return false;
    }

    private void ExitWrite(SourceGate gate, IFanControlProvider source)
    {
        if (Interlocked.Decrement(ref gate.InFlight) != 0 || !_stopped) return;
        bool late;
        lock (gate.Lock)
        {
            Monitor.PulseAll(gate.Lock);
            // The source was skipped at the deadline for a write that has now landed. A stalled or replaying one is left to its recovery.
            late = gate.SkippedAtStop && !gate.HandedBack && gate.Overruns == 0 && !gate.Replaying;
            if (late) gate.HandedBack = true;
        }
        if (late)
        {
            var name = source.GetType().Name;
            Task.Factory.StartNew(() => RunLateHandBack(source, name), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    // The hand-back a source missed at the deadline. What is left of the stop deadline is usually nothing by now, so it gets
    // the least a blocking write is given (ShutdownHandBack.WriteWait): the process is still alive, and the write is worth trying.
    private void RunLateHandBack(IFanControlProvider source, string name)
    {
        var left = TimeSpan.FromMilliseconds(Math.Max(0, Volatile.Read(ref _stopDeadlineTick) - Environment.TickCount64));
        try { source.HandBackForShutdown(ShutdownHandBack.WriteWait(left)); }
        catch (Exception ex) { Console.Error.WriteLine($"[cooling] {name} late shutdown hand-back failed: {ex.Message}"); }
    }

    /// <summary>Runs <paramref name="call"/> within <see cref="CallBudget"/>, or returns <paramref name="whileStalled"/> for a source that has not answered.</summary>
    private T Call<T>(IFanControlProvider source, string what, Func<T> call, T whileStalled, Action<SourceGate>? onSkipped = null, bool write = false)
    {
        var gate = ReferenceEquals(source, _motherboard) ? _motherboardGate : _gates.GetValue(source, _ => new SourceGate());
        if (write && !EnterWrite(gate, source))
            return whileStalled;
        try
        {
            return CallCore(source, gate, what, call, whileStalled, onSkipped);
        }
        finally
        {
            if (write) ExitWrite(gate, source);
        }
    }

    private T CallCore<T>(IFanControlProvider source, SourceGate gate, string what, Func<T> call, T whileStalled, Action<SourceGate>? onSkipped)
    {
        // A stalled motherboard path must stall the tick, so the watchdog hands those fans to the BIOS.
        if (ReferenceEquals(source, _motherboard))
            return call();
        lock (gate.Lock)
        {
            if (gate.Overruns > 0 || gate.Replaying)
            {
                onSkipped?.Invoke(gate);
                return whileStalled;
            }
        }
        var startedMs = Environment.TickCount64;
        var task = Task.Run(call);
        bool done;
        try { done = task.Wait(CallBudget); }
        catch (AggregateException) { done = true; }
        if (done)
            return task.GetAwaiter().GetResult();

        bool first;
        lock (gate.Lock) { first = ++gate.Overruns == 1 && !gate.Replaying; }
        var name = source.GetType().Name;
        if (first)
            Console.Error.WriteLine($"[cooling] {name} did not answer {what} within {CallBudget.TotalSeconds:0.#} s; treating it as disconnected until it does");
        task.ContinueWith(t =>
        {
            _ = t.Exception;
            Recover(source, gate, name, startedMs);
        }, TaskScheduler.Default);
        return whileStalled;
    }

    // Runs once an overrun call returns; the last one replays the skipped releases, then reopens the source.
    private void Recover(IFanControlProvider source, SourceGate gate, string name, long startedMs)
    {
        lock (gate.Lock)
        {
            if (--gate.Overruns > 0)
                return;
            gate.Replaying = true;
        }
        Console.Error.WriteLine($"[cooling] {name} answered again after {(Environment.TickCount64 - startedMs) / 1000.0:0.0} s");
        while (true)
        {
            ReleaseAllKinds all;
            HashSet<string>? ids;
            HashSet<string>? full;
            var late = false;
            lock (gate.Lock)
            {
                all = gate.ReleaseAllMissed;
                ids = gate.ReleasesMissed;
                full = gate.FullDriveMissed;
                gate.ReleaseAllMissed = ReleaseAllKinds.None;
                gate.ReleasesMissed = null;
                gate.FullDriveMissed = null;
                if (all == ReleaseAllKinds.None && ids is null && full is null)
                {
                    // A source skipped at stop that has answered since is owed its hand-back, which replaces any replay.
                    if (_stopped && gate.SkippedAtStop && !gate.HandedBack)
                    {
                        gate.HandedBack = true;
                        late = true;
                    }
                    else
                    {
                        gate.Replaying = false;
                        Monitor.PulseAll(gate.Lock);
                        return;
                    }
                }
            }
            if (late)
            {
                RunLateHandBack(source, name);
                lock (gate.Lock)
                {
                    gate.Replaying = false;
                    Monitor.PulseAll(gate.Lock);
                }
                return;
            }
            // After the stop hand-back began a replayed release would undo it (a release on a no-header fan stops it): dropped.
            if (_stopped)
            {
                continue;
            }
            try
            {
                if (all == ReleaseAllKinds.Full)
                    source.ReleaseAll();
                else if (all == ReleaseAllKinds.KeepingPorts)
                    source.ReleaseAllKeepingDrivenPorts();
                if (ids is not null && all != ReleaseAllKinds.Full)
                {
                    foreach (var id in ids) source.ReleaseFan(id);
                }
                if (full is not null)
                    source.DriveFansToFull(full.ToList());
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[cooling] {name} missed replay failed: {ex.Message}");
            }
        }
    }

    // ── routing ──

    private IFanControlProvider Route(string id)
    {
        if (IsNp50Id(id)) return _np50;
        if (MiniHubCoolingProvider.IsMiniHubId(id)) return _miniHub;
        foreach (var e in Extras())
            if (e.Owns(id)) return e.Provider;
        return _motherboard;
    }

    private bool IsExternalId(string id)
    {
        if (IsNp50Id(id) || MiniHubCoolingProvider.IsMiniHubId(id))
            return true;
        foreach (var e in Extras())
            if (e.Owns(id)) return true;
        return false;
    }

    private static bool IsNp50Id(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("np50:", StringComparison.Ordinal);
}
