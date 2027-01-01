using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;
using LibreHardwareMonitor.Hardware.Storage;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lifecycle;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.SPD;
using RAMSPDToolkit.Windows.Driver;
using RAMSPDToolkit.Windows.Driver.Interfaces;

namespace Nexus.Service.Sensors;

/// <summary>
/// Shared singleton wrapping the LibreHardwareMonitor Computer instance.
/// Both the sensor provider and the fan control provider share this to avoid
/// resource duplication and driver conflicts.
///
/// Thread safety: the lock in Update() ensures only one caller updates at a
/// time. Reads of sensor.Value after an Update() are safe without locking
/// (they return the last-cached value).
///
/// Boot semantics: LHM's <see cref="Computer.Open"/> loads its kernel driver,
/// walks ACPI / SMBIOS / PCI / SuperIO and costs ~50 MB working set plus 1–3 s
/// (2.5 s on T1 with IT8696E + nvidia GPU). To keep host startup off that
/// critical path, the ctor schedules Open() on the thread pool and returns
/// immediately. <see cref="Update"/> no-ops until Open() finishes, so any
/// /sensors or /cooling/* request issued in the warmup window returns empty
/// data instead of blocking - the dashboard hydrates on its next poll. On a
/// healthy boot the PawnIoBootGate wait below resolves in well under a
/// second; on an install/repair boot it holds Open until the driver is
/// usable. AutoRestoreOnStart waits for the open to finish before applying a
/// preset (via SignalLhmOpened), and CurveEngine re-drives channels as they
/// appear, so the delayed open never strands fan control.
/// </summary>
public sealed class LhmComputer : IDisposable, ISpdPageReset
{
    private readonly Computer _computer;
    private readonly Task _openTask;
    private readonly object _updateLock = new();
    private readonly object _readerLock = new();
    // Separate from _updateLock so a reader asking a cached answer never waits behind a hardware walk.
    private readonly object _rotationalLock = new();
    private readonly LhmWalkWatch _walkWatch = LhmWalkWatch.Shared;
    private long _lastUpdateTicks;
    private readonly LhmSlowWalkReport _slowWalk = new(() => Environment.TickCount64);
    private readonly LhmDimmBackoff _dimmBackoff = new(() => Environment.TickCount64);
    private readonly LhmSlowItemLog _slowItems = new(() => Environment.TickCount64);
    private readonly AmdGpuSensorDiag _amdSensorDiag = new();
    // Drive updates run here, never on the walk the curve engine drives, so one stuck drive cannot hold that walk.
    // A drive whose update runs past the overdue limit reads as missing until it returns, so a curve on its temperature falls back instead of steering by a frozen value.
    private readonly LhmStorageUpdater _storage = new(
        StorageStartGrace,
        StorageOverdue,
        (id, name, limit) =>
        {
            if (!LhmWalkWatch.IsUnidentifiable(id))
            {
                LhmWalkWatch.Shared.MarkHardwareStale(id, true);
            }
            ServiceLog.Warn($"[lhm] storage update for {name} ({id}) running > {limit.TotalSeconds:F0}s; its readings are paused until it returns");
        },
        (id, name) =>
        {
            if (!LhmWalkWatch.IsUnidentifiable(id))
            {
                LhmWalkWatch.Shared.MarkHardwareStale(id, false);
            }
            ServiceLog.Info($"[lhm] storage update for {name} ({id}) returned; its readings resumed");
        });
    // A USB-serial power monitor can block in a serial read for minutes. Same isolation as drives: its update runs on its own worker, and its readings read as missing while it is overdue.
    private readonly LhmStorageUpdater _powerMonitors = new(
        StorageStartGrace,
        StorageOverdue,
        (id, name, limit) =>
        {
            if (!LhmWalkWatch.IsUnidentifiable(id))
            {
                LhmWalkWatch.Shared.MarkHardwareStale(id, true);
            }
            ServiceLog.Warn($"[lhm] power monitor update for {name} ({id}) running > {limit.TotalSeconds:F0}s; its readings are paused until it returns");
        },
        (id, name) =>
        {
            if (!LhmWalkWatch.IsUnidentifiable(id))
            {
                LhmWalkWatch.Shared.MarkHardwareStale(id, false);
            }
            ServiceLog.Info($"[lhm] power monitor update for {name} ({id}) returned; its readings resumed");
        },
        "lhm-powermonitor");
    private static readonly TimeSpan StorageStartGrace = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan StorageOverdue = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StorageShutdownWait = TimeSpan.FromSeconds(2);
    // A forced walk waits this long, total, for the drive updates it queued itself, so an explicit refresh still reads fresh values from healthy drives.
    private static readonly TimeSpan StorageForceWait = TimeSpan.FromSeconds(3);
    private const long UpdateErrorLogIntervalMs = 60_000;
    private readonly Dictionary<string, long> _updateErrorLoggedAt = new(StringComparer.Ordinal);
    private readonly IConfigStore _config;
    private readonly Nexus.Service.Peripherals.Nzxt.KrakenHub? _kraken;
    private readonly DeviceControlGate _gate;
    private readonly FeatureGates _gates;
    private readonly Nexus.Service.Sockets.MultiplexHub? _hub;
    private readonly SmartActiveFlip _smartActive;
    private readonly HashSet<string> _smartSeeded = new(StringComparer.Ordinal);
    // Set only around a user-initiated health refresh, so a live-activity-off walk reads every drive then.
    private volatile bool _explicitStorageRefresh;
    // Guarded by _updateLock. Last walk tick each drive was updated, used only while live drive activity is off.
    private readonly Dictionary<string, long> _storageUpdatedAt = new(StringComparer.Ordinal);
    private volatile bool _spdActive;
    private volatile bool _settingSeen;
    private volatile bool _opened;
    private volatile bool _shuttingDown;
    private volatile bool _disposed;
    private readonly bool _testHost = Environment.GetEnvironmentVariable("NEXUS_TEST_HOST") == "1";
    private readonly Dictionary<string, bool?> _rotational = new(StringComparer.Ordinal);

    // Hard cap of one hardware walk per second. Measured from the walk's START,
    // not its end, so the cap is a real 1Hz rather than 1Hz-plus-walk-duration
    // (a walk costs ~100ms). 990 rather than 1000 so the 1s tickers
    // (CurveEngine, MetricsSampler, MonitoringBroadcaster) always clear it
    // despite timer jitter instead of beating against it and skipping every
    // other tick, which would age their data to 2s.
    private const long NormalFloorMs = 990;

    // Fan calibration samples RPM every 250ms to detect settle; the normal
    // floor would feed it the same cached value four times.
    private const long FastFloorMs = 100;

    public LhmComputer(IConfigStore config, DeviceControlGate gate, FeatureGates? gates = null, Nexus.Service.Sockets.MultiplexHub? hub = null, Nexus.Service.Peripherals.Nzxt.KrakenHub? kraken = null)
    {
        _hub = hub;
        _kraken = kraken;
        _smartActive = new SmartActiveFlip(() => { if (_hub is not null) Nexus.Service.Sockets.PanelTopics.BroadcastSmartPoll(_hub); });
        _gates = gates ?? FeatureGates.AllEnabled;
        _config = config;
        _gate = gate;
        // MemoryGroup probes 0x50-0x57 through its own PawnIO SMBus module at
        // Open and reads each DIMM thermal sensor per walk, which knocks iCUE
        // off the same bus. Seated before Open, the stub keeps the group's
        // RAM-usage sensors and skips the DIMM path.
        var startup = SpdReadPolicy.Decide(_gate.IsEnabled(SmbusDramHandler.HandlerId), config.Load().ReadRamTemperatures, currentlyActive: false);
        _settingSeen = config.Load().ReadRamTemperatures;
        // The integration-test host builds the real graph; it must never probe
        // the SMBus or open the hardware tree beside the installed service.
        var spdDisabled = !startup.Wanted || _testHost;
        _spdActive = startup.Wanted && !_testHost;
        if (spdDisabled)
        {
            DriverManager.Driver = NoSpdDriver.Instance;
            Console.WriteLine($"[lhm] DIMM SPD polling off: {startup.Reason}");
        }
        // With GPU disabled LHM never constructs its AMD/NVIDIA GPU nodes, so
        // no ADL FrameMetrics/PMLog session is opened and no per-node D3DKMT
        // statistics are queried for the process lifetime (the
        // DisableGpuMonitoring diagnostic switch - see NexusSettings).
        var gpuEnabled = !config.Load().DisableGpuMonitoring;
        if (!gpuEnabled)
        {
            Console.WriteLine("[lhm] GPU monitoring disabled by settings");
        }
        // The storage probe at Open and on device-change resets composite USB devices that expose a mass-storage interface.
        DiskInfoToolkit.Storage.ExcludeUsbDevices = true;
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = gpuEnabled,
            IsMemoryEnabled = true,
            IsStorageEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsNetworkEnabled = true,
            IsBatteryEnabled = true,
            IsPsuEnabled = true,
            // Opens matching STM32 serial ports to probe for a WireView Pro II.
            IsPowerMonitorEnabled = config.Load().PowerMonitorsEnabled,
        };
        RamBusState.Shared.Connect(() => LibreHardwareMonitor.Hardware.Memory.SmbusHealth.Stuck, LibreHardwareMonitor.Hardware.Memory.SmbusHealth.RequestRecheck);
        LibreHardwareMonitor.Hardware.Memory.SmbusHealth.Recovered += RamBusState.Shared.ReportRecovered;
        _openTask = Task.Run(async () =>
        {
            // Open() enumerates SuperIO and DIMM SPD exactly once, so a probe
            // lost to another SMBus master is a sensor missing for the whole
            // session. The user-configured window yields the boot-time bus
            // burst first; zero by default.
            await StartupDelayGate.Default.WaitAsync().ConfigureAwait(false);

            // Open() enumerates SuperIO exactly once, and it needs the PawnIO
            // device up - wait for the boot-time install/repair to finish so
            // a just-repaired driver yields motherboard sensors in the same
            // boot. Capped in the gate; no-op on unarmed hosts.
            await PawnIoBootGate.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            // At boot an SMBus app that is about to be ended goes first; completes at once when none is running.
            // False when a stop arrived during the hold: opening then would only hold up the shutdown.
            var openBus = _testHost || await SmbusKillGate.Shared.WaitIfActiveAsync().ConfigureAwait(false);

            var sw = Stopwatch.StartNew();
            try
            {
                if (!_testHost && openBus)
                {
                    // A mutex abandoned by an earlier OpenRGB child would otherwise be adopted by this process for good.
                    SmbusMutexReclaimer.Reclaim("before sensor open", wait: SmbusKillGate.Shared.ReclaimWait);
                    using (SmbusHolderTracker.Shared.Enter("lhm-open"))
                    {
                        _computer.Open();
                    }
                    _opened = true;
                    LogMissingAmdTemperatureSensors();
                    SuperIoDeadChipWatch.Shared.Arm("startup");
                    Console.WriteLine($"[lhm] background open complete in {sw.ElapsedMilliseconds}ms");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[lhm] background open failed after {sw.ElapsedMilliseconds}ms: {ex.Message}");
            }
            finally
            {
                PawnIoBootGate.SignalLhmOpened();
            }
        });
        _walkWatch.Stalled += OnWalkStalled;
        _gate.Changed += OnControlGateChanged;
        _config.OnChanged += OnConfigChanged;
        // A toggle between the reads above and these subscriptions would otherwise
        // hold until the next restart.
        ScheduleSpdApply();
        _ = _openTask.ContinueWith(_ => ApplyPowerMonitors(), TaskScheduler.Default);
    }

    public Computer Instance => _computer;

    private void LogMissingAmdTemperatureSensors()
    {
        try
        {
            IReadOnlyList<GpuAdapterLuids.Adapter>? adapters = null;
            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType != HardwareType.GpuAmd)
                {
                    continue;
                }

                try
                {
                    if (_amdSensorDiag.TryFormatDllInfoOnce(() => AmdAdlDllProbe.Probe(), out var dllLine))
                    {
                        ServiceLog.Info(dllLine);
                    }
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[amd-dll] diagnostic log failed: {ex.Message}");
                }

                var diag = hw as IAmdGpuDiagnostics;
                if (_amdSensorDiag.TryFormatAdapterListOnce(diag?.AdapterListDiagnostics, out var adapterListLine))
                {
                    ServiceLog.Info(adapterListLine);
                }

                bool hasTemp = hw.Sensors.Any(s => s.SensorType == SensorType.Temperature);
                if (hasTemp)
                {
                    continue;
                }

                adapters ??= GpuAdapterLuids.Enumerate();
                var pnpId = (hw as GenericGpu)?.DeviceId;
                var dxgi = AmdGpuSensorDiag.MatchDxgiAdapter(adapters, hw.Name, pnpId);

                var input = new AmdGpuDiagInput(
                    HardwareId: hw.Identifier.ToString(),
                    Name: hw.Name,
                    PnpDeviceId: pnpId,
                    PciDeviceId: dxgi?.DeviceId ?? 0,
                    DriverUmdVersion: dxgi?.UmdVersion ?? 0,
                    OverdriveApiLevel: diag?.OverdriveApiLevel ?? -1,
                    OverdriveApiSupported: diag?.OverdriveApiSupported ?? false,
                    AsicFamilyId: diag?.AsicFamilyId ?? 0,
                    PmLogStarted: diag?.PmLogStarted ?? false,
                    HasTemperatureSensor: false,
                    TotalSensorCount: hw.Sensors.Length,
                    InitDiagnostics: diag?.InitDiagnostics);

                if (_amdSensorDiag.TryFormatOnce(input, out var line))
                {
                    ServiceLog.Info(line);
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[amd-sensors] diagnostic log failed: {ex.Message}");
        }
    }

    /// <summary>True while DIMM reads are paused; the sticks' sensors hold their last value, so callers must not publish them.</summary>
    internal bool DimmReadsPaused => _dimmBackoff.Paused;

    /// <summary>True for a RAM stick whose last read was refused or failed, or whose reads are paused; one stick's loss leaves the others live.</summary>
    internal bool IsDimmReadBlocked(IHardware hw) =>
        hw is LibreHardwareMonitor.Hardware.Memory.ISpdDimmStatus stick && _dimmBackoff.Blocks(stick.LastReadTimedOut, stick.LastReadFailed, _walkWatch.SpdQuiesced);

    private void OnWalkStalled(TimeSpan age)
    {
        var inside = _walkWatch.CurrentItem is { } at ? $", inside {at.Item}" : "";
        ServiceLog.Warn($"[resume] LHM walk stalled for {age.TotalSeconds:F0}s{inside}; sensor readings reported as missing until it completes");
    }

    /// <summary>True for the LHM cooler the Kraken hub is driving; see <see cref="KrakenLhmSensors.IsHubDriven(Nexus.Service.Peripherals.Nzxt.KrakenHub?, string, int)"/>.</summary>
    internal bool IsHubDriven(IHardware hw) =>
        hw.HardwareType == HardwareType.Cooler
        && KrakenLhmSensors.IsHubDriven(_kraken, hw.Name, 1)
        && _computer.Hardware.Count(h => h.HardwareType == HardwareType.Cooler && h.Name == hw.Name) == 1;

    private void OnControlGateChanged(string handlerId, bool enabled)
    {
        if (!string.Equals(handlerId, SmbusDramHandler.HandlerId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        ScheduleSpdApply();
    }

    private void OnConfigChanged()
    {
        var snapshot = _config.Load();
        var setting = snapshot.ReadRamTemperatures;
        if (setting != _settingSeen)
        {
            _settingSeen = setting;
            ScheduleSpdApply();
        }
        _ = _openTask.ContinueWith(_ => ApplyPowerMonitors(), TaskScheduler.Default);
    }

    // Set while the setting is off but the group is still attached: the walk stops queuing monitor updates and removes the group once none is running. Guarded by _updateLock.
    private bool _powerMonitorsDraining;

    /// <summary>
    /// Adds or removes LHM's power monitor group; the update lock keeps RemoveType from closing the port mid-walk.
    /// Removal is left to the walk while a monitor update is running: closing the port blocks on the serial lock that update holds, and the walk would wait on this lock behind it.
    /// </summary>
    private void ApplyPowerMonitors()
    {
        if (_testHost)
        {
            return;
        }
        try
        {
            bool want;
            lock (_updateLock)
            {
                want = _config.Load().PowerMonitorsEnabled;
                if (_disposed)
                {
                    return;
                }
                _powerMonitorsDraining = !want && _computer.IsPowerMonitorEnabled;
                if (_computer.IsPowerMonitorEnabled == want || _powerMonitorsDraining && _powerMonitors.IsAnyBusy())
                {
                    return;
                }
                _powerMonitorsDraining = false;
                _computer.IsPowerMonitorEnabled = want;
            }
            Console.WriteLine(_opened
                ? $"[lhm] power monitors {(want ? "on" : "off")}"
                : $"[lhm] power monitors setting stored: {(want ? "on" : "off")}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[lhm] power monitor apply failed: {ex.Message}");
        }
    }

    // The swap needs Open() finished; the open task never faults, so the
    // continuation always runs. State is re-read under the lock rather than
    // captured here, so two racing toggles cannot land out of order.
    private void ScheduleSpdApply() => _ = _openTask.ContinueWith(_ => ApplySpdGate(), TaskScheduler.Default);

    /// <summary>Rebuilds the memory group live: IsMemoryEnabled removes and re-adds it on an open Computer, and the driver seated at that moment decides whether the new group probes SPD.</summary>
    private void ApplySpdGate()
    {
        if (_testHost)
        {
            return;
        }
        RamBusState.Mark ramBus = default;
        try
        {
            SpdDecision decision;
            lock (_updateLock)
            {
                decision = SpdReadPolicy.Decide(_gate.IsEnabled(SmbusDramHandler.HandlerId), _config.Load().ReadRamTemperatures, _spdActive);
                if (_shuttingDown || _disposed || !decision.Changed)
                {
                    return;
                }
                ramBus = RamBusState.Shared.Capture();
                _walkWatch.BeginWalk(sensorWalk: false);
                _walkWatch.SetItem("spd-gate");
                try
                {
                    // Page reset runs while the real driver is still seated.
                    if (!decision.Wanted)
                    {
                        ResetLocked(SpdLiveResetBudget);
                    }
                    // Group first (cancels its retry task, closes its DIMMs), then
                    // the driver swap. Re-enabling probes eight addresses
                    // synchronously under the lock.
                    _computer.IsMemoryEnabled = false;
                    // Detach, never UnloadDriver: Unload disposes the PawnIO modules,
                    // and the closed group's SPDAccessor finalizers reset the DIMM
                    // page through them later, dereferencing the disposed module on
                    // the finalizer thread and terminating the process. The old
                    // modules stay open until the next re-enable re-detects buses.
                    DriverManager.Driver = decision.Wanted ? null : NoSpdDriver.Instance;
                    _computer.IsMemoryEnabled = true;
                    _spdActive = decision.Wanted;
                }
                finally
                {
                    _walkWatch.EndWalk();
                }
            }
            Console.WriteLine(decision.Wanted
                ? $"[lhm] DIMM SPD polling on: {decision.Reason}"
                : $"[lhm] DIMM SPD polling off: {decision.Reason}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[lhm] DIMM SPD gate apply failed: {ex.Message}");
        }
        // With Memory off the RAM detectors stay off whatever the bus does, and turning it on sends them again.
        if (_gate.IsEnabled(SmbusDramHandler.HandlerId))
        {
            RamBusState.Shared.ReportIfDropped(ramBus);
        }
    }

    // Fan defaults are handed back by CurveEngine's shutdown ReleaseAll before this runs, so skipping Close loses only LHM's own driver teardown.
    private static readonly TimeSpan CloseWalkWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SpdDisposeBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SpdLiveResetBudget = TimeSpan.FromMilliseconds(750);

    /// <inheritdoc />
    public bool SpdActive => _spdActive;

    /// <summary>Stops RAM detection for the rest of the process without waiting for it, so its thread lets go of the SMBus lock well before the process ends. True when detection no longer owns the lock and cannot take it again; false while a pass or a wait for the lock is in progress.</summary>
    public static bool StopDetection() => LibreHardwareMonitor.Hardware.Memory.SmbusAccessGuard.StopDetection(TimeSpan.Zero);

    /// <inheritdoc />
    public void FenceWalks()
    {
        _shuttingDown = true;
        StopDetection();
    }

    /// <inheritdoc />
    public int ResetSpdPages(TimeSpan budget) => ResetSpdPagesCore(budget, underBusLock: false);

    /// <inheritdoc />
    public int ResetSpdPagesFinal(TimeSpan budget)
    {
        // No sensor walk and no late RAM detection may touch the SMBus after the final reset.
        _shuttingDown = true;
        return SpdFinalReset.Run(
            LibreHardwareMonitor.Hardware.Memory.SmbusAccessGuard.StopDetection,
            remaining => ResetSpdPagesCore(remaining, underBusLock: true),
            budget,
            Console.WriteLine);
    }

    private int ResetSpdPagesCore(TimeSpan budget, bool underBusLock)
    {
        if (!_spdActive)
        {
            return 0;
        }
        var clock = Stopwatch.StartNew();
        // Open() and ApplySpdGate rebuild the DIMM set under these. MemoryGroup's retry thread does not take them:
        // shutdown stops it before either pass, the final pass waits for it, and it rebuilds the bus list only while it has no DIMM.
        if (!_openTask.Wait(budget) || !Monitor.TryEnter(_updateLock, budget > clock.Elapsed ? budget - clock.Elapsed : TimeSpan.Zero))
        {
            Console.WriteLine("[lhm] DIMM SPD page reset skipped: LHM busy past the shutdown budget");
            return 0;
        }
        try
        {
            var remaining = budget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                Console.WriteLine("[lhm] DIMM SPD page reset skipped: shutdown budget spent waiting for LHM");
                return 0;
            }
            return ResetLocked(remaining, underBusLock);
        }
        finally
        {
            Monitor.Exit(_updateLock);
        }
    }

    private int ResetLocked(TimeSpan budget, bool underBusLock = false)
    {
        var clock = Stopwatch.StartNew();
        return SpdPageResetRunner.Run(_spdActive, expired => ResetDetectedDimms(expired, underBusLock ? budget - clock.Elapsed : null), budget, Console.WriteLine);
    }

    /// <param name="lockWait">Null takes the SMBus lock per transaction; otherwise one hold covers the whole reset, waiting at most this long.</param>
    private int ResetDetectedDimms(Func<bool> expired, TimeSpan? lockWait)
    {
        var addresses = new List<byte>();
        CollectDimmAddresses(_computer.Hardware, addresses);
        if (addresses.Count == 0)
        {
            return 0;
        }
        var buses = SMBusManager.RegisteredSMBuses.Select(b => (ISpdBus)new ToolkitSpdBus(b)).ToArray();
        if (lockWait is not { } wait)
        {
            return SpdPageReset.Run(buses, addresses, expired);
        }
        // One lock hold for every page switch and restore, so another SMBus user cannot run between them.
        return SpdResetUnderLock.Run(
            () => SpdPageReset.Run(buses, addresses, expired),
            wait,
            (Func<int> reset, out int result, TimeSpan timeout) =>
                LibreHardwareMonitor.Hardware.Memory.SmbusAccessGuard.TryRun(reset, out result, timeout),
            Console.WriteLine);
    }

    private static void CollectDimmAddresses(IEnumerable<IHardware> hardware, List<byte> addresses)
    {
        const string DimmPrefix = "/memory/dimm/";
        foreach (var h in hardware)
        {
            var id = h.Identifier.ToString();
            if (id.StartsWith(DimmPrefix, StringComparison.Ordinal)
                && int.TryParse(id.AsSpan(DimmPrefix.Length), out var index)
                && index is >= 0 and < 8
                && !addresses.Contains((byte)(0x50 + index)))
            {
                addresses.Add((byte)(0x50 + index));
            }
            CollectDimmAddresses(h.SubHardware, addresses);
        }
    }

    private sealed class ToolkitSpdBus : ISpdBus
    {
        private readonly SMBusInterface _bus;
        public ToolkitSpdBus(SMBusInterface bus) => _bus = bus;
        public int ReadByte(byte address, byte register) => _bus.i2c_smbus_read_byte_data(address, register);
        public bool ResetDdr5Page(byte address) => DDR5Accessor.IsAvailable(_bus, address);
        public void SelectDdr4Page0() => _bus.i2c_smbus_write_byte_data(0x36, 0, byte.MaxValue);
    }

    /// <summary>A RAMSPDToolkit driver that reports open so MemoryGroup keeps it instead of installing its PawnIO one, and fails to load because it is none of the three kinds DriverManager accepts, so no bus is ever detected.</summary>
    private sealed class NoSpdDriver : IDriver
    {
        public static readonly NoSpdDriver Instance = new();
        public bool IsOpen => true;
        public bool Load() => false;
        public void Unload() { }
    }

    /// <summary>
    /// Completes when the background <see cref="Computer.Open"/> has finished
    /// (or failed). Consumers that need fully-enumerated hardware before they
    /// read sensor / hardware-name data should await this. Completes even if
    /// Open() threw - callers should still handle empty Hardware collections.
    /// </summary>
    public Task OpenTask => _openTask;

    /// <summary>
    /// Update all hardware sensors. Walks are serialized, and a Normal reader that finds a walk
    /// running returns the values the previous walk cached instead of waiting for it.
    /// Capped at one hardware walk per second, which collapses the redundant
    /// updates from multiple callers (MonitoringBroadcaster, CurveEngine, HTTP
    /// handlers) into a single iteration; callers inside that window read the
    /// values the previous walk cached. <see cref="SensorRefresh.Fast"/> lowers
    /// the cap for fan calibration, <see cref="SensorRefresh.Force"/> bypasses
    /// it and refreshes every group.
    /// Returns immediately if the background <see cref="Computer.Open"/> hasn't
    /// finished yet - callers see an empty <see cref="Computer.Hardware"/>
    /// collection and degrade to "no sensors" until warmup completes.
    /// </summary>
    public void Update(SensorRefresh refresh = SensorRefresh.Normal) => UpdateCore(refresh, walkWait: null);

    /// <summary>
    /// False only when a forced reader gave up on a running walk after <paramref name="walkWait"/> (null waits without bound) or the open has not finished,
    /// so the caller's data is old. A Normal reader that finds a walk running is served by the walk's cached values and gets true.
    /// </summary>
    private bool UpdateCore(SensorRefresh refresh, TimeSpan? walkWait)
    {
        if (_shuttingDown || _disposed || !_openTask.IsCompletedSuccessfully) return false;

        var floorMs = refresh == SensorRefresh.Fast ? FastFloorMs : NormalFloorMs;
        if (refresh != SensorRefresh.Force && Environment.TickCount64 - Interlocked.Read(ref _lastUpdateTicks) < floorMs)
        {
            return true;
        }
        // Outside _updateLock: an IConfigStore.Update mutator can hold the store lock while waiting for it.
        var settings = _config.Load();
        var monitoring = settings.Monitoring;
        var smartDemand = SmartPollDemand.Capture(_gates, settings, SmartLiveConsumers.Any(_hub));
        _smartActive.Observe(smartDemand.IsActive(StorageIdentifiers()));

        // Normal readers never wait on a walk: while one runs they get the cached values. Forced and fast
        // readers need fresh data and wait, unless the walk is stale (wedged), when nobody waits.
        var held = false;
        // Jobs this walk queued itself; a drive already mid-update is not waited for.
        var queuedJobs = new List<LhmStorageUpdater.Job>();
        try
        {
            held = LhmWalkWatch.Acquire(_updateLock, refresh == SensorRefresh.Normal || _walkWatch.IsStale, walkWait);
            if (!held || _shuttingDown || _disposed)
            {
                return refresh == SensorRefresh.Normal && !_shuttingDown && !_disposed;
            }

            var now = Environment.TickCount64;
            if (refresh != SensorRefresh.Force && now - _lastUpdateTicks < floorMs)
            {
                return true;
            }

            Interlocked.Exchange(ref _lastUpdateTicks, now);
            // LibreHardwareMonitor's IntelCpu.Update sleeps 1ms per physical core
            // in its core-clock loop. At Windows' default 15.6ms timer tick that
            // is ~188ms on a 12-core part - 57% of the whole walk, all of it
            // sleeping. Holding 1ms resolution across the walk turns each of
            // those into ~1-2ms.
            // The test host walks an empty tree; it must not arm the shared deadline.
            if (!_testHost)
            {
                _walkWatch.BeginWalk();
            }
            _slowWalk.Begin();
            _dimmBackoff.BeginWalk();
            var walkStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                using (WindowsTimerResolution.Elevate())
                {
                    var presentStorage = new List<object>();
                    var presentPowerMonitors = new List<object>();
                    if (_powerMonitorsDraining && !_powerMonitors.IsAnyBusy())
                    {
                        _powerMonitorsDraining = false;
                        _computer.IsPowerMonitorEnabled = false;
                    }
                    foreach (var hw in _computer.Hardware)
                    {
                        // StorageDevice keeps its skip counter per instance and reads the cycle static
                        // at the top of its own Update. The walk only decides the value; the storage worker
                        // sets the static for each drive's update. Throughput and free space are on
                        // separate paths and still refresh every walk.
                        if (hw.HardwareType == HardwareType.Storage)
                        {
                            presentStorage.Add(hw);
                            var forceStorage = SmartPollDemand.StorageForce(
                                monitoring.LiveDriveActivity, refresh == SensorRefresh.Force, _explicitStorageRefresh);
                            var cycles = SmartCyclesFor(hw, monitoring, smartDemand, forceStorage);
                            if (!monitoring.LiveDriveActivity)
                            {
                                // Any Update() reads throughput and free space from the drive, so skip it
                                // unless SMART is due; the update that runs then reads SMART too.
                                var id = hw.Identifier.ToString();
                                long? last = _storageUpdatedAt.TryGetValue(id, out var t) ? t : null;
                                if (!SmartPollDemand.StorageUpdateDue(cycles, last, now, forceStorage))
                                {
                                    if (cycles == uint.MaxValue) _storageUpdatedAt.Remove(id);
                                    continue;
                                }
                                _storageUpdatedAt[id] = now;
                                cycles = 1;
                            }

                            var storageCycles = cycles;
                            if (_storage.Request(
                                hw,
                                hw.Identifier.ToString(),
                                hw.Name,
                                () => StorageDevice.SmartUpdateCycleCount = storageCycles,
                                () => UpdateOffWalk(hw)) is { } queued)
                            {
                                queuedJobs.Add(queued);
                            }
                            continue;
                        }

                        if (LhmComponentIdentifiers.IsPowerMonitor(hw.Identifier.ToString()))
                        {
                            presentPowerMonitors.Add(hw);
                            if (!_powerMonitorsDraining && _powerMonitors.Request(hw, hw.Identifier.ToString(), hw.Name, static () => { }, () => UpdateOffWalk(hw)) is { } queued)
                            {
                                queuedJobs.Add(queued);
                            }
                            continue;
                        }

                        TryUpdate(hw);
                        foreach (var sub in hw.SubHardware)
                            TryUpdate(sub);
                    }
                    _storage.Retain(presentStorage);
                    _powerMonitors.Retain(presentPowerMonitors);
                }
            }
            finally
            {
                if (_slowWalk.Finish((long)System.Diagnostics.Stopwatch.GetElapsedTime(walkStart).TotalMilliseconds) is { } slowLine)
                {
                    ServiceLog.Warn(slowLine);
                }
                switch (_dimmBackoff.EndWalk())
                {
                    case LhmDimmBackoff.Outcome.Paused:
                        ServiceLog.Warn($"[lhm] DIMM SPD reads blocked by another SMBus user ({_dimmBackoff.LastSlowestMs / 1000.0:F1}s per stick); pausing RAM temperature reads for {LhmDimmBackoff.PauseMs / 60_000} min");
                        break;
                    case LhmDimmBackoff.Outcome.Recovered:
                        ServiceLog.Info("[lhm] DIMM SPD reads fast again; RAM temperature reads resumed");
                        break;
                }
                if (!_testHost && _walkWatch.EndWalk())
                {
                    ServiceLog.Info("[resume] LHM walk completed again; sensor readings live");
                }
            }
        }
        finally
        {
            if (held)
            {
                Monitor.Exit(_updateLock);
            }
        }
        // Outside _updateLock and the walk's timing: a stuck drive costs this forced reader the wait, not the engine's walks.
        if (held && queuedJobs.Count > 0 && (refresh == SensorRefresh.Force || _explicitStorageRefresh))
        {
            var deadline = Environment.TickCount64 + (long)StorageForceWait.TotalMilliseconds;
            foreach (var job in queuedJobs)
            {
                job.Wait(TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64)));
            }
        }
        return held;
    }

    /// <summary>
    /// Runs <paramref name="read"/> on the drive's own worker, behind its updates, so it never overlaps one.
    /// Null means a read for that drive is already queued or running, or the service is shutting down.
    /// </summary>
    internal LhmStorageUpdater.Job? RequestStorageRead(IHardware drive, Action read) => _storage.RequestRead(drive, read);

    private void UpdateOffWalk(IHardware hw)
    {
        TryUpdate(hw, onWalk: false);
        foreach (var sub in hw.SubHardware)
        {
            TryUpdate(sub, onWalk: false);
        }
    }

    // One unplugged or busy HID cooler (KrakenV2/V3 throw from Update) must not
    // fail the walk for every other device or the routes that triggered it.
    private void TryUpdate(IHardware hw, bool onWalk = true)
    {
        // A Kraken the hub drives is not polled here. Everything that reads its entries
        // takes the hub's values instead, because LHM's stay at their last reading.
        if (IsHubDriven(hw))
        {
            return;
        }
        try
        {
            var item = hw.Identifier.ToString();
            var isDimm = LhmComponentIdentifiers.IsDimmModule(item);
            if (isDimm && (_walkWatch.SpdQuiesced || _dimmBackoff.ShouldSkip))
            {
                _walkWatch.SetItem(null);
                return;
            }
            // The walk's item marker and slow-walk report belong to the walk thread; the off-walk workers have neither.
            if (onWalk)
            {
                _walkWatch.SetItem(item);
                // Re-check after SetItem so a concurrent PauseSpd + WaitUntilOutsideSmbusItem cannot miss this DIMM read.
                if (isDimm && _walkWatch.SpdQuiesced)
                {
                    _walkWatch.SetItem(null);
                    return;
                }
            }
            var itemStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                // The PSU driver's command and reply pair must not interleave with a fan write.
                if (hw.HardwareType == HardwareType.Psu)
                {
                    lock (Nexus.Service.Peripherals.Corsair.Psu.CorsairPsuBus.Gate)
                    {
                        hw.Update();
                    }
                }
                else if (isDimm)
                {
                    using (SmbusHolderTracker.Shared.Enter($"lhm-dimm:{item}"))
                    {
                        hw.Update();
                    }
                }
                else
                {
                    hw.Update();
                }
                // On the walk only, under the update lock: the repair must not run beside another walk.
                if (onWalk && hw is ISuperIoRecovery { SupportsDeadRecovery: true } superIo)
                {
                    SuperIoDeadChipWatch.Shared.Observe(new LhmSuperIoChip(item, superIo));
                }
            }
            finally
            {
                var ms = (long)System.Diagnostics.Stopwatch.GetElapsedTime(itemStart).TotalMilliseconds;
                if (onWalk)
                {
                    _slowWalk.Record(item, ms);
                }
                if (_slowItems.Record(item, hw.Name, ms) is { } slowLine)
                {
                    ServiceLog.Warn(slowLine);
                }
                if (isDimm)
                {
                    var timedOut = hw is LibreHardwareMonitor.Hardware.Memory.ISpdDimmStatus spdStatus && spdStatus.LastReadTimedOut;
                    _dimmBackoff.RecordStick(ms, timedOut);
                }
            }
        }
        catch (Exception ex)
        {
            var key = hw.Identifier.ToString();
            var now = Environment.TickCount64;
            lock (_updateErrorLoggedAt)
            {
                if (_updateErrorLoggedAt.TryGetValue(key, out var last) && now - last < UpdateErrorLogIntervalMs)
                    return;

                _updateErrorLoggedAt[key] = now;
            }
            ServiceLog.Warn($"[lhm] update failed for {hw.Name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private sealed class LhmSuperIoChip(string id, ISuperIoRecovery chip) : ISuperIoChip
    {
        public string Id => id;

        public int ConsecutiveDeadSweeps => chip.ConsecutiveDeadSweeps;

        public bool ControlsNeedReplay => chip.ControlsNeedReplay;

        public bool TryReinitialize(out string detail) => chip.TryReinitialize(out detail);

        public bool ReapplyControls() => chip.ReapplyControls();
    }

    /// <summary>The PSU temperature sensors, leaving out a reading from a stalled walk and one the curve sources would also drop.</summary>
    public IReadOnlyList<Nexus.Service.Cooling.PsuTemperature> PsuTemperatures()
    {
        var result = new List<Nexus.Service.Cooling.PsuTemperature>();
        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType != HardwareType.Psu)
            {
                continue;
            }
            foreach (var sensor in hw.Sensors)
            {
                if (sensor.SensorType == SensorType.Temperature
                    && LhmWalkWatch.Shared.Read(sensor.Value) is { } v
                    && Nexus.Service.Cooling.TemperatureSourceFilter.IsPlausible(v))
                {
                    result.Add(new Nexus.Service.Cooling.PsuTemperature(sensor.Name, v));
                }
            }
        }
        return result;
    }

    /// <summary>False when the user turned off live drive activity: drive reads then happen only for SMART and explicit requests.</summary>
    public bool LiveDriveActivity => _config.Load().Monitoring.LiveDriveActivity;

    /// <summary>Called by a SMART reader before it reads drive values; walks first when drive reads had stopped.</summary>
    public void BeforeSmartRead()
    {
        // A reader never waits on another reader, and waits only a fresh-limit for a running walk (walks are short now that drives run
        // elsewhere). A walk stuck longer gets the cached readings, and the reader window reopens so the next reader asks again.
        // Never taken while holding _updateLock.
        LhmWalkWatch.TryRunNow(_readerLock, () =>
        {
            var wasClosed = SmartLiveConsumers.NoteRead();
            if (!wasClosed || !_openTask.IsCompletedSuccessfully) return false;
            var demand = SmartPollDemand.Capture(_gates, _config.Load(), SmartLiveConsumers.Subscribed(_hub));
            if (SmartPollDemand.ReaderMustWalk(wasClosed, demand, StorageIdentifiers()) && !UpdateCore(SensorRefresh.Force, LhmWalkWatch.FreshLimit))
            {
                SmartLiveConsumers.Forget();
                return false;
            }
            return true;
        });
    }

    /// <summary>A forced walk for an explicit health refresh; opens the reader window so every drive reads, serialized with the other SMART readers.</summary>
    public void WalkForSmartRefresh()
    {
        lock (_readerLock)
        {
            SmartLiveConsumers.NoteRead();
            _explicitStorageRefresh = true;
            try
            {
                Update(SensorRefresh.Force);
            }
            finally
            {
                _explicitStorageRefresh = false;
            }
        }
    }

    // Drives the walk enumerates; read outside _updateLock, like the rest of the demand inputs.
    private List<string> StorageIdentifiers()
    {
        var ids = new List<string>();
        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Storage) ids.Add(hw.Identifier.ToString());
        }
        return ids;
    }

    private uint SmartCyclesFor(IHardware hw, MonitoringSettings monitoring, SmartPollDemand demand, bool force)
    {
        var identifier = hw.Identifier.ToString();
        return SmartPollDemand.Cycles(
            demand.IsNeededFor(identifier),
            _smartSeeded,
            identifier,
            () => monitoring.SmartPollPerDrive
                ? monitoring.SmartPollSeconds.TryGetValue(identifier, out var configured)
                    ? configured
                    : SmartPollPolicy.DefaultSecondsFor(IsRotational(hw))
                : monitoring.SmartPollDefaultSeconds,
            force);
    }

    /// <summary>Cached: the seek-penalty query opens the physical drive, so it runs once per drive.</summary>
    public bool? IsRotational(IHardware hw)
    {
        var identifier = hw.Identifier.ToString();
        lock (_rotationalLock)
        {
            if (_rotational.TryGetValue(identifier, out var cached)) return cached;
            bool? value = null;
            if (hw is StorageDevice drive && drive.Storage?.StorageDeviceNumber is { } number)
            {
                value = DriveRotationProbe.IsRotational(number);
            }
            _rotational[identifier] = value;
            return value;
        }
    }

    public void Dispose()
    {
        _gate.Changed -= OnControlGateChanged;
        _config.OnChanged -= OnConfigChanged;
        _walkWatch.Stalled -= OnWalkStalled;
        LibreHardwareMonitor.Hardware.Memory.SmbusHealth.Recovered -= RamBusState.Shared.ReportRecovered;
        // Wait for the background open to finish before Close(): LHM's
        // Computer.Close() isn't documented thread-safe against an in-flight
        // Open(), and Dispose() is only called at service shutdown so the
        // wait is rare and not on any user-visible path.
        try { _openTask.Wait(); } catch { /* shutdown best-effort */ }
        _disposed = true;
        LibreHardwareMonitor.Hardware.Memory.SmbusAccessGuard.StopDetection(TimeSpan.Zero);
        ResetSpdPages(SpdDisposeBudget);
        // Close must not race a drive update still inside LHM; a drive that never returns only costs this bounded wait.
        _storage.Shutdown(StorageShutdownWait);
        // A stuck monitor update holds the serial lock Close waits on, so Close is skipped then too.
        var monitorsIdle = _powerMonitors.Shutdown(StorageShutdownWait);
        if (!monitorsIdle)
        {
            ServiceLog.Warn("[lhm] power monitor update still running at shutdown; skipping Computer.Close so shutdown completes");
        }
        // Close can block on the driver a wedged walk is stuck in, and a service that never stops stays down.
        else if (!LhmWalkWatch.TryRunWhenIdle(_updateLock, CloseWalkWait, _computer.Close))
        {
            ServiceLog.Warn("[resume] LHM walk still running at shutdown; skipping Computer.Close so shutdown completes");
        }
    }
}


/// <summary>Holds the process timer resolution at 1ms for the duration of the
/// scope. LibreHardwareMonitor's CPU update sleeps 1ms per core; at the default
/// 15.6ms tick those sleeps dominate the whole sensor walk.</summary>
internal static partial class WindowsTimerResolution
{
    [System.Runtime.InteropServices.LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint period);

    [System.Runtime.InteropServices.LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint period);

    private const uint PeriodMs = 1;
    private const uint TimerrNoError = 0;

    internal static Scope Elevate() => new(TimeBeginPeriod(PeriodMs) == TimerrNoError);

    internal readonly struct Scope : IDisposable
    {
        private readonly bool _held;
        internal Scope(bool held) => _held = held;
        public void Dispose()
        {
            if (_held) TimeEndPeriod(PeriodMs);
        }
    }
}
