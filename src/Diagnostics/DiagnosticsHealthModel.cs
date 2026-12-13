using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Diagnostics.Cooling;
using Nexus.Service.Diagnostics.EventLog;
using Nexus.Service.Diagnostics.Gpu;
using Nexus.Service.Diagnostics.Memory;
using Nexus.Service.Diagnostics.Storage;
using Nexus.Service.Diagnostics.SystemInfo;
using Nexus.Service.Diagnostics.Temperature;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Diagnostics;

/// <summary>Wire status values shared by the overall health value and every component's status.</summary>
public static class HealthStatuses
{
    public const string Ok = "ok";
    public const string Watch = "watch";
    public const string Act = "act";
    public const string Unknown = "unknown";
}

public sealed record DiagnosticsHealthResponse
{
    public DateTime GeneratedAt { get; init; }
    public bool Supported { get; init; }
    public string Overall { get; init; } = HealthStatuses.Unknown;
    public IReadOnlyList<HealthComponent> Components { get; init; } = Array.Empty<HealthComponent>();
    /// <summary>False when the Diagnostics feature pillar is off. BuildHealth is never called in that case, so every other field stays at its default.</summary>
    public bool Enabled { get; init; } = true;
}

public sealed record HealthComponent
{
    /// <summary>kind:stableKey, e.g. "storage:S6Z1NX0T123456".</summary>
    public string Id { get; init; } = "";
    /// <summary>storage | memory | gpu | cooling | system.</summary>
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public string Status { get; init; } = HealthStatuses.Unknown;
    public IReadOnlyList<HealthComponentReason> Reasons { get; init; } = Array.Empty<HealthComponentReason>();
}

/// <summary>
/// One reason a component is not healthy. Detail is human/debug text and stays
/// as is (support bundle). Params, when present, carries the same key=value
/// facts Detail embeds, machine-readable so the UI can compose a localized
/// sentence: keys are exactly the keys Detail uses, values are invariant-culture
/// strings (numbers with '.', booleans "true"/"false", temperatures in Celsius,
/// timestamps as unix milliseconds).
/// </summary>
public sealed record HealthComponentReason(
    string Code, string Severity, string Summary, string Detail, Dictionary<string, string>? Params = null);

/// <summary>Invariant-culture formatting shared by every reason that fills HealthComponentReason.Params.</summary>
internal static class ReasonParams
{
    public static string Num(double value, string? format = null) =>
        value.ToString(format, System.Globalization.CultureInfo.InvariantCulture);

    public static string Bool(bool value) => value ? "true" : "false";

    public static long Ms(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}

/// <summary>
/// Aggregates every diagnostics module into the GET /diagnostics/health payload.
/// <see cref="Compute"/> is a pure function of plain snapshot DTOs so it is
/// testable on any platform without the Windows-only monitor classes;
/// <see cref="BuildHealth"/> is the DI-facing instance wrapper that gathers
/// those snapshots and caches the result for 30s (the health page and the
/// alert service both poll through this).
/// </summary>
public sealed class DiagnosticsHealthModel
{
    internal const string ThermalGuardComponentId = "cooling:thermal-guard";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EventWindow = TimeSpan.FromDays(30);

    private readonly ISmartHealthSource _smart;
    private readonly CoolingStallDetector _cooling;
    private readonly GpuHealthMonitor _gpu;
    private readonly EventLogMonitor _events;
    private readonly MemoryDiagnosticOrchestrator _memDiag;
    private readonly PnpProblemScanner _pnp;
    private readonly HostHealthProbe _host;
    private readonly ISensorProvider _sensors;
    private readonly IConfigStore _store;
    private readonly Alerts.SensorAlertEngine? _alerts;

    private readonly object _gate = new();
    private DiagnosticsHealthResponse? _cached;
    private DateTime _cachedAtUtc = DateTime.MinValue;
    // The ignore list the cached result was computed with, so an Ignore /
    // Include click bypasses the 30s cache on the next call. Compared per
    // call rather than hooked on IConfigStore.OnChanged: that fires for every
    // unrelated preference write (and not at all for Reload), while only this
    // list changes the answer.
    private IReadOnlyList<string> _cachedIgnored = Array.Empty<string>();
    private IReadOnlyList<string> _cachedUncontrolled = Array.Empty<string>();
    private bool _cachedCoolingOn = true;

    public DiagnosticsHealthModel(
        ISmartHealthSource smart,
        CoolingStallDetector cooling,
        GpuHealthMonitor gpu,
        EventLogMonitor events,
        MemoryDiagnosticOrchestrator memDiag,
        PnpProblemScanner pnp,
        ISensorProvider sensors,
        IConfigStore store,
        Alerts.SensorAlertEngine? alerts = null,
        HostHealthProbe? host = null)
    {
        _alerts = alerts;
        _host = host ?? new HostHealthProbe();
        _smart = smart;
        _cooling = cooling;
        _gpu = gpu;
        _events = events;
        _memDiag = memDiag;
        _pnp = pnp;
        _sensors = sensors;
        _store = store;
    }

    /// <summary>The health without any dev-tools simulation: what the alert poll, the support bundle, the PDF report and the MCP health tool read.</summary>
    internal DiagnosticsHealthResponse BuildRealHealth(bool forceRefresh = false) => BuildHealthCore(forceRefresh);

#if DEV_TOOLS
    /// <summary>forceRefresh bypasses this model's own cache; module caches are unaffected.</summary>
    public DiagnosticsHealthResponse BuildHealth(bool forceRefresh = false) =>
        ApplySimulation(BuildHealthCore(forceRefresh), Nexus.Service.Dev.DevSimEvents.Current, _store.Load().Diagnostics);

    /// <summary>Simulated components pass the same domain toggles and ignore list as real ones.</summary>
    internal static List<HealthComponent> FilterSimulated(IEnumerable<HealthComponent> components, DiagnosticsSettings diagnostics)
    {
        var ignored = new HashSet<string>(diagnostics.IgnoredComponents ?? new List<string>(), StringComparer.Ordinal);
        var domains = diagnostics.Components;
        return components.Where(c => !ignored.Contains(c.Id) && c.Kind switch
        {
            "memory" => true,
            "system" => domains.System,
            _ => true,
        }).ToList();
    }

    // Dev tools: merges the active simulated health components into a copy; the cached real result is untouched.
    internal static DiagnosticsHealthResponse ApplySimulation(
        DiagnosticsHealthResponse real, Nexus.Service.Dev.DevSimEvents? sim, DiagnosticsSettings diagnostics)
    {
        if (sim is null)
        {
            return real;
        }
        var simulated = sim.HealthComponents().ToList();
        if (sim.SimulatedTrip() is { } trip)
        {
            AddThermalGuardComponent(simulated, trip, DateTime.UtcNow);
        }
        var extra = FilterSimulated(simulated, diagnostics);
        if (extra.Count == 0)
        {
            return real;
        }
        var components = real.Components.ToList();
        foreach (var add in extra)
        {
            var existing = components.FindIndex(c => c.Id == add.Id);
            if (existing < 0)
            {
                components.Add(add);
                continue;
            }
            var merged = components[existing];
            var reasons = merged.Reasons.Concat(add.Reasons).ToList();
            components[existing] = merged with
            {
                Reasons = reasons,
                Status = WorstStatus(new[] { merged.Status, add.Status }),
            };
        }
        return real with { Components = components, Overall = WorstStatus(components.Select(c => c.Status)) };
    }
#else
    /// <summary>forceRefresh bypasses this model's own cache; module caches are unaffected.</summary>
    public DiagnosticsHealthResponse BuildHealth(bool forceRefresh = false) => BuildHealthCore(forceRefresh);
#endif

    /// <summary>The cached module health plus the live sensor alert components. The alerts sit outside the module cache so a raise or acknowledge shows on the next read.</summary>
    private DiagnosticsHealthResponse BuildHealthCore(bool forceRefresh)
    {
        var health = BuildCachedHealth(forceRefresh);
        if (_alerts is null)
        {
            return health;
        }
        var ignored = _store.Load().Diagnostics.IgnoredComponents ?? new List<string>();
        var extra = _alerts.HealthComponents().Where(c => !ignored.Contains(c.Id, StringComparer.Ordinal)).ToList();
        if (extra.Count == 0)
        {
            return health;
        }
        var components = health.Components.Concat(extra).ToList();
        return health with
        {
            Supported = true,
            Components = components,
            Overall = WorstStatus(components.Select(c => c.Status)),
        };
    }

    private DiagnosticsHealthResponse BuildCachedHealth(bool forceRefresh)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            // Single settings snapshot for this whole computation - thresholds
            // and the episode recency window both derive from it.
            var settingsNow = _store.Load();
            var diagnostics = settingsNow.Diagnostics;
            // An explicit JSON null in settings.json survives the initializer.
            var ignoredNow = diagnostics.IgnoredComponents ?? new List<string>();
            // A fan taken off Nexus Control stops being monitored, so it keys the cache like an ignore entry does.
            var uncontrolledNow = settingsNow.Cooling.UncontrolledFanChannels;
            // The feeder only honors the flag while Cooling is on, so the gate flipping keys the cache too.
            var coolingOnNow = Nexus.Service.Lifecycle.FeatureGates.CoolingOf(settingsNow);
            if (!forceRefresh && _cached is not null && now - _cachedAtUtc < CacheTtl
                && _cachedIgnored.SequenceEqual(ignoredNow, StringComparer.Ordinal)
                && _cachedUncontrolled.SequenceEqual(uncontrolledNow, StringComparer.Ordinal)
                && _cachedCoolingOn == coolingOnNow)
            {
                return _cached;
            }
            var knownGpus = _sensors.GetGpus();
            var gpuSnapshot = GpuHealthMonitor.ShouldProbeNvml(knownGpus)
                ? _gpu.Snapshot()
                : GpuHealthSnapshot.Unsupported;
            var result = Compute(
                smart: _smart.Snapshot(),
                cooling: _cooling.Snapshot(),
                gpu: gpuSnapshot,
                counts30d: _events.CountsSince(EventWindow),
                lastMemoryTest: _memDiag.LastResult(),
                pnp: _pnp.Snapshot(),
                host: _host.Snapshot(),
                knownGpus: knownGpus,
                windowsSupported: OperatingSystem.IsWindows(),
                generatedAtUtc: now,
                diagnostics: diagnostics,
                thermalTrip: _store.Load().Cooling.LastThermalTrip);

            _cached = result;
            _cachedAtUtc = now;
            _cachedIgnored = ignoredNow.ToList();
            _cachedUncontrolled = uncontrolledNow.ToList();
            _cachedCoolingOn = coolingOnNow;
            return result;
        }
    }

    /// <summary>
    /// Pure aggregation. Storage (SMART), GPU, and cooling are evaluated on
    /// every platform - each self-guards on its own snapshot's Supported flag,
    /// so on Linux/macOS they contribute only when the underlying source
    /// (smartctl, NVML, IFanControlProvider) produced real data. Memory and
    /// system/pnp are Windows diagnostics (Windows Memory Diagnostic,
    /// Win32_PnPEntity) and stay behind <paramref name="windowsSupported"/>;
    /// elsewhere <paramref name="host"/> supplies their tiles.
    ///
    /// Every component reflects current state only: SMART classification,
    /// active GPU throttle, last memory test result, live pnp problems, and
    /// cooling stall detection. 30-day event history (TDRs, driver errors,
    /// bugchecks, dirty shutdowns, WHEA) never feeds a status here - it stays
    /// on GET /diagnostics/system and /diagnostics/gpu and the PDF report's
    /// stability grid, both informational-only. <paramref name="counts30d"/>
    /// is accepted so the "history never affects status" invariant is testable
    /// by construction; nothing in this method reads it.
    /// </summary>
    public static DiagnosticsHealthResponse Compute(
        SmartSnapshot smart,
        CoolingStallSnapshot cooling,
        GpuHealthSnapshot gpu,
        IReadOnlyDictionary<string, int> counts30d,
        MemoryTestResult? lastMemoryTest,
        PnpProblemSnapshot pnp,
        IReadOnlyList<GpuReadout> knownGpus,
        bool windowsSupported,
        DateTime generatedAtUtc,
        DiagnosticsSettings? diagnostics = null,
        ThermalGuardTripRecord? thermalTrip = null,
        HostHealthSnapshot? host = null)
    {
        var diag = diagnostics ?? new DiagnosticsSettings();
        var ignored = new HashSet<string>(diag.IgnoredComponents ?? new List<string>(), StringComparer.Ordinal);
        var components = new List<HealthComponent>();

        // Storage surfaces off Windows too: AddStorageComponents returns early
        // on !smart.Supported, so it contributes only where a real source
        // produced data (LHM on Windows, smartctl on Linux).
        AddStorageComponents(components, smart);
        // GPU off Windows only when a live health source (NVML) reported, so
        // an NVIDIA placeholder on Linux without NVML does not flip Supported
        // true with no real signal.
        if (windowsSupported || gpu.Supported)
        {
            AddGpuComponents(components, gpu, knownGpus);
        }
        // The Windows memory test and pnp scan exist only on Windows and their
        // Add* helpers do not self-guard, so they stay Windows-only.
        if (windowsSupported)
        {
            AddMemoryComponent(components, lastMemoryTest);
            if (diag.Components.System)
            {
                AddSystemComponent(components, pnp);
            }
        }
        // Off Windows the host snapshot stands in for the Windows-only sources.
        if (!windowsSupported && host is not null)
        {
            AddHostMemoryComponent(components, host);
            if (diag.Components.System)
            {
                AddHostSystemComponent(components, host);
            }
        }
        AddCoolingComponents(components, cooling);
        AddThermalGuardComponent(components, thermalTrip, generatedAtUtc);

        // Windows always reports the grid (its per-domain scanners exist even
        // when a domain is empty). Elsewhere the host Memory and System tiles
        // keep it populated; without a host snapshot it is meaningful only
        // when a working sub-domain (SMART, GPU, cooling) produced a component.
        // Counted before the ignore filter: ignoring every device is still a
        // working grid.
        var supported = windowsSupported || components.Count > 0;

        // User-ignored devices drop out here, after every module has run, so
        // Overall, the alert service, the widget and the report grid all see
        // the same filtered list.
        components.RemoveAll(c => ignored.Contains(c.Id));

        return new DiagnosticsHealthResponse
        {
            GeneratedAt = generatedAtUtc,
            Supported = supported,
            Overall = WorstStatus(components.Select(c => c.Status)),
            Components = components,
        };
    }

    private static void AddStorageComponents(List<HealthComponent> components, SmartSnapshot smart)
    {
        if (!smart.Supported)
        {
            return;
        }

        // A Storage Space whose member disks are listed is assessed through
        // those members, so the space itself adds no component of its own.
        var spacesWithMembers = StorageSpaceLayout.SpacesWithMembers(smart.Drives);

        foreach (var drive in smart.Drives)
        {
            if (spacesWithMembers.Contains(drive.Id))
            {
                continue;
            }

            var reasons = drive.DetailedReasons
                .Select(r => new HealthComponentReason(r.Code, MapReasonSeverity(r.Severity), r.Summary, r.Detail, r.Params))
                .ToList();
            var status = MapDriveStatus(drive.Status);
            // A drive that reports no SMART (USB bridge, RAID-hidden) explains
            // itself the same way the GPU placeholder does, so an unmeasured
            // component is never silently folded into a healthy tile.
            if (status == HealthStatuses.Unknown && reasons.Count == 0)
            {
                var label = string.IsNullOrWhiteSpace(drive.Name) ? "this drive" : drive.Name;
                reasons.Add(new HealthComponentReason("storage.noSmartSource", HealthStatuses.Unknown,
                    $"SMART data cannot be read for {label}",
                    "The drive does not expose SMART data, which USB enclosures and drives behind a RAID controller commonly do not, so its health cannot be assessed."));
            }
            components.Add(new HealthComponent
            {
                Id = drive.Id,
                Kind = "storage",
                Name = drive.Name,
                Status = status,
                Reasons = reasons,
            });
        }
    }

    private static string MapDriveStatus(string status) => status switch
    {
        "good" => HealthStatuses.Ok,
        "caution" => HealthStatuses.Watch,
        "warning" => HealthStatuses.Act,
        "bad" => HealthStatuses.Act,
        _ => HealthStatuses.Unknown,
    };

    private static string MapReasonSeverity(ReasonSeverity severity) =>
        severity == ReasonSeverity.Act ? HealthStatuses.Act : HealthStatuses.Watch;

    /// <summary>Per-device fan and pump stalls, plus the aggregate "cooling" component. Heat is reported by the built-in sensor alerts, so the aggregate carries no reasons.</summary>
    private static void AddCoolingComponents(List<HealthComponent> components, CoolingStallSnapshot cooling)
    {
        if (cooling.Devices.Count == 0)
        {
            return;
        }

        foreach (var device in cooling.Devices)
        {
            if (device.Status == CoolingStallStatuses.Blocked)
            {
                var guard = cooling.AdlxGuard;
                var detailParts = new List<string>
                {
                    $"controlBlocked={device.ControlBlocked ?? "amd-driver-unavailable"}",
                };
                var blockParams = new Dictionary<string, string>
                {
                    ["controlBlocked"] = device.ControlBlocked ?? "amd-driver-unavailable",
                };
                if (device.SinceUtc is { } blockedSince)
                {
                    detailParts.Add($"since={blockedSince:O}");
                    blockParams["since"] = ReasonParams.Ms(blockedSince).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                if (guard is not null)
                {
                    detailParts.Add($"latch={guard.Latch}");
                    detailParts.Add($"strikes={guard.Strikes}");
                    blockParams["latch"] = guard.Latch;
                    blockParams["strikes"] = ReasonParams.Num(guard.Strikes);
                    if (!string.IsNullOrEmpty(guard.LastOperation))
                    {
                        detailParts.Add($"lastOp={guard.LastOperation}");
                        blockParams["lastOp"] = guard.LastOperation;
                    }
                    if (guard.LhmGpuPollInFlight is bool gpuPollInFlight)
                    {
                        detailParts.Add($"gpuPollInFlight={(gpuPollInFlight ? "true" : "false")}");
                        blockParams["gpuPollInFlight"] = gpuPollInFlight ? "true" : "false";
                    }
                    if (guard.LastOperationAgeMs is long lastOpAgeMs)
                    {
                        var ageText = Nexus.Service.Cooling.AdlxBreadcrumb.FormatAge(lastOpAgeMs);
                        detailParts.Add($"lastOpAge={ageText}");
                        blockParams["lastOpAge"] = ageText;
                    }
                    if (!string.IsNullOrEmpty(guard.DriverKey))
                    {
                        detailParts.Add($"driverKey={guard.DriverKey}");
                    }
                }
                components.Add(new HealthComponent
                {
                    Id = $"cooling:{device.Id}",
                    Kind = "cooling",
                    Name = device.Name,
                    Status = HealthStatuses.Watch,
                    Reasons = new List<HealthComponentReason>
                    {
                        new("cooling.fanControlUnavailable", HealthStatuses.Watch,
                            $"{device.Name} control is unavailable",
                            string.Join(" ", detailParts),
                            blockParams),
                    },
                });
                continue;
            }

            if (device.Status != CoolingStallStatuses.Stalled && device.Status != CoolingStallStatuses.Suspect)
            {
                continue;
            }

            var isPump = string.Equals(device.Type, "pump", StringComparison.OrdinalIgnoreCase);
            var code = isPump ? "cooling.pumpStall" : "cooling.fanStall";
            var severity = device.Status == CoolingStallStatuses.Stalled ? HealthStatuses.Act : HealthStatuses.Watch;
            var summary = device.Status == CoolingStallStatuses.Stalled
                ? $"{device.Name} reports 0 RPM while driven"
                : $"{device.Name} reports 0 RPM at low duty";
            var detail = $"rpm={Fmt(device.Rpm)} targetDuty={Fmt(device.TargetDutyPercent)}% since={device.SinceUtc:O}";
            var stallParams = new Dictionary<string, string>
            {
                ["rpm"] = Fmt(device.Rpm),
                ["targetDuty"] = Fmt(device.TargetDutyPercent),
            };
            if (device.SinceUtc is { } since)
            {
                stallParams["since"] = ReasonParams.Ms(since).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            components.Add(new HealthComponent
            {
                Id = $"cooling:{device.Id}",
                Kind = "cooling",
                Name = device.Name,
                Status = severity,
                Reasons = new List<HealthComponentReason> { new(code, severity, summary, detail, stallParams) },
            });
        }

        components.Add(new HealthComponent
        {
            Id = "cooling",
            Kind = "cooling",
            Name = $"Cooling ({cooling.Devices.Count})",
            Status = HealthStatuses.Ok,
            Reasons = Array.Empty<HealthComponentReason>(),
        });
    }

    /// <summary>Act while the guard is tripped or escalated, watch for a day after it ends.</summary>
    private static void AddThermalGuardComponent(List<HealthComponent> components, ThermalGuardTripRecord? trip, DateTime generatedAtUtc)
    {
        // An acknowledged trip is dealt with: no component, so the tile goes green.
        if (trip is null || trip.AcknowledgedAtUtcMs is not null)
        {
            return;
        }
        var active = trip.EndedAtUtcMs is null;
        var reference = DateTimeOffset.FromUnixTimeMilliseconds(trip.EndedAtUtcMs ?? trip.AtUtcMs).UtcDateTime;
        if (!active && generatedAtUtc - reference > TimeSpan.FromHours(24))
        {
            return;
        }
        var cause = trip.Reason == "cooling-loss" ? "fans were not cooling the CPU" : "CPU reached its temperature limit";
        var severity = active ? HealthStatuses.Act : HealthStatuses.Watch;
        var summary = $"Thermal guard tripped, peak {trip.PeakC:0} C";
        components.Add(new HealthComponent
        {
            Id = ThermalGuardComponentId,
            Kind = "cooling",
            Name = "CPU thermal guard",
            Status = severity,
            Reasons = new List<HealthComponentReason>
            {
                new("cooling.thermalGuardTrip", severity, summary,
                    $"cause={cause} active={active} reason={trip.Reason} peakC={trip.PeakC:0.0} escalated={trip.Escalated} at={trip.AtUtcMs}",
                    new Dictionary<string, string>
                    {
                        ["cause"] = cause,
                        ["active"] = ReasonParams.Bool(active),
                        ["reason"] = trip.Reason,
                        ["peakC"] = ReasonParams.Num(trip.PeakC, "0.0"),
                        ["escalated"] = ReasonParams.Bool(trip.Escalated),
                        ["at"] = trip.AtUtcMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }),
            },
        });
    }

    private static string Fmt(double? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";

    private static void AddGpuComponents(
        List<HealthComponent> components,
        GpuHealthSnapshot gpu,
        IReadOnlyList<GpuReadout> knownGpus)
    {
        if (gpu.Supported)
        {
            for (var i = 0; i < gpu.Gpus.Count; i++)
            {
                var info = gpu.Gpus[i];
                var reasons = BuildGpuReasons(info.Throttle);
                components.Add(new HealthComponent
                {
                    Id = $"gpu:{i}",
                    Kind = "gpu",
                    Name = info.Name,
                    Status = WorstReasonStatus(reasons, HealthStatuses.Ok),
                    Reasons = reasons,
                });
            }
            return;
        }

        // Placeholder only when an NVIDIA GPU is present but NVML is unavailable;
        // non-NVIDIA GPUs have no NVML throttle check and emit no component.
        var nvidiaGpu = knownGpus.FirstOrDefault(GpuHealthMonitor.IsNvidiaGpu);
        if (nvidiaGpu is null)
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(nvidiaGpu.Name) ? "GPU" : nvidiaGpu.Name;
        components.Add(new HealthComponent
        {
            Id = "gpu:0",
            Kind = "gpu",
            Name = name,
            Status = HealthStatuses.Unknown,
            Reasons = new List<HealthComponentReason>
            {
                new("gpu.noHealthSource", HealthStatuses.Unknown,
                    $"Throttle state cannot be read for {name}",
                    "Live GPU health readings come from NVML, the library NVIDIA drivers install. It is not available on this system, so this GPU reports no health signal either way."),
            },
        });
    }

    private static List<HealthComponentReason> BuildGpuReasons(GpuThrottleInfo throttle)
    {
        var reasons = new List<HealthComponentReason>();

        if (throttle.Active.Contains("hwThermal") || throttle.Active.Contains("hwPowerBrake"))
        {
            reasons.Add(new HealthComponentReason("gpu.thermalThrottle", HealthStatuses.Watch,
                "GPU is hardware throttling",
                "The GPU reports an active hardware thermal or power-brake throttle, both driven by the board directly rather than software policy."));
        }

        return reasons;
    }

    private static void AddMemoryComponent(List<HealthComponent> components, MemoryTestResult? lastMemoryTest)
    {
        var reasons = new List<HealthComponentReason>();

        if (lastMemoryTest is { Result: MemoryTestResult.Failed })
        {
            reasons.Add(new HealthComponentReason("memory.testFailed", HealthStatuses.Act,
                "The last Windows Memory Diagnostic run reported errors",
                lastMemoryTest.Detail ?? "Microsoft-Windows-MemoryDiagnostics-Results logged a failed run."));
        }

        components.Add(new HealthComponent
        {
            Id = "memory",
            Kind = "memory",
            Name = "Memory",
            Status = WorstReasonStatus(reasons, HealthStatuses.Ok),
            Reasons = reasons,
        });
    }

    private static void AddSystemComponent(List<HealthComponent> components, PnpProblemSnapshot pnp)
    {
        var reasons = new List<HealthComponentReason>();

        if (pnp.Devices.Count >= 1)
        {
            reasons.Add(new HealthComponentReason("system.pnpProblems", HealthStatuses.Watch,
                $"{pnp.Devices.Count} device(s) reporting a Device Manager problem",
                "Windows Device Manager reports a fault on at least one device. Devices you disabled yourself are not counted.",
                new Dictionary<string, string> { ["count"] = ReasonParams.Num(pnp.Devices.Count) }));
        }

        components.Add(new HealthComponent
        {
            Id = "system",
            Kind = "system",
            Name = "System",
            Status = WorstReasonStatus(reasons, HealthStatuses.Ok),
            Reasons = reasons,
        });
    }

    private static void AddHostMemoryComponent(List<HealthComponent> components, HostHealthSnapshot host)
    {
        var reasons = new List<HealthComponentReason>();

        if (host.Supported && host.HardwareCorruptedKb > 0)
        {
            reasons.Add(new HealthComponentReason("memory.hardwareCorrupted", HealthStatuses.Act,
                "The kernel has retired memory pages as corrupted",
                $"/proc/meminfo reports HardwareCorrupted={host.HardwareCorruptedKb} kB.",
                new Dictionary<string, string> { ["kb"] = ReasonParams.Num(host.HardwareCorruptedKb) }));
        }
        if (host.Supported && (host.EdacUncorrected > 0 || host.EdacCorrected > 0))
        {
            var uncorrected = host.EdacUncorrected > 0;
            reasons.Add(new HealthComponentReason("memory.edacErrors",
                uncorrected ? HealthStatuses.Act : HealthStatuses.Watch,
                uncorrected
                    ? "The memory controller has logged uncorrectable errors"
                    : "The memory controller has corrected errors",
                $"EDAC reports corrected={host.EdacCorrected} uncorrected={host.EdacUncorrected} memory errors.",
                new Dictionary<string, string>
                {
                    ["corrected"] = ReasonParams.Num(host.EdacCorrected),
                    ["uncorrected"] = ReasonParams.Num(host.EdacUncorrected),
                }));
        }
        if (reasons.Count == 0)
        {
            // No memory self-test or error counter exists on consumer non-ECC
            // RAM here, so "healthy" is not something this tile can claim.
            reasons.Add(new HealthComponentReason("memory.noHealthSource", HealthStatuses.Unknown,
                "Memory health cannot be read on this system",
                "This system exposes no memory error counters (they need ECC memory), so memory reports no health signal either way."));
        }

        components.Add(new HealthComponent
        {
            Id = "memory",
            Kind = "memory",
            Name = "Memory",
            Status = reasons.Any(r => r.Severity != HealthStatuses.Unknown)
                ? WorstReasonStatus(reasons, HealthStatuses.Ok)
                : HealthStatuses.Unknown,
            Reasons = reasons,
        });
    }

    private static void AddHostSystemComponent(List<HealthComponent> components, HostHealthSnapshot host)
    {
        var reasons = new List<HealthComponentReason>();
        var status = HealthStatuses.Unknown;

        if (!host.Supported || host.FailedUnits is null)
        {
            reasons.Add(new HealthComponentReason("system.noHealthSource", HealthStatuses.Unknown,
                "System health cannot be read on this system",
                "Windows reports device faults through Device Manager. This system has no readable equivalent, so System reports no health signal either way."));
        }
        else
        {
            status = HealthStatuses.Ok;
            if (host.FailedUnits.Count > 0)
            {
                const int MaxListed = 5;
                var listed = host.FailedUnits.Take(MaxListed).ToList();
                var names = string.Join(", ", listed);
                var detailNames = host.FailedUnits.Count > MaxListed
                    ? $"{names} and {host.FailedUnits.Count - MaxListed} more"
                    : names;
                reasons.Add(new HealthComponentReason("system.failedUnits", HealthStatuses.Watch,
                    host.FailedUnits.Count == 1 ? "1 system service failed" : $"{host.FailedUnits.Count} system services failed",
                    $"systemd reports failed system units: {detailNames}.",
                    new Dictionary<string, string>
                    {
                        ["count"] = ReasonParams.Num(host.FailedUnits.Count),
                        ["units"] = names,
                    }));
                status = HealthStatuses.Watch;
            }
        }

        components.Add(new HealthComponent
        {
            Id = "system",
            Kind = "system",
            Name = "System",
            Status = status,
            Reasons = reasons,
        });
    }

    private static string WorstReasonStatus(IReadOnlyList<HealthComponentReason> reasons, string baseline)
    {
        if (reasons.Any(r => r.Severity == HealthStatuses.Act))
        {
            return HealthStatuses.Act;
        }
        if (reasons.Any(r => r.Severity == HealthStatuses.Watch))
        {
            return HealthStatuses.Watch;
        }
        return baseline;
    }

    /// <summary>Worst status across components; "unknown" is the absence of a
    /// signal, so it carries only when no component produced a real one.</summary>
    private static string WorstStatus(IEnumerable<string> statuses)
    {
        var list = statuses.ToList();
        if (list.Contains(HealthStatuses.Act))
        {
            return HealthStatuses.Act;
        }
        if (list.Contains(HealthStatuses.Watch))
        {
            return HealthStatuses.Watch;
        }
        if (list.Count == 0 || list.Contains(HealthStatuses.Ok))
        {
            return HealthStatuses.Ok;
        }
        return HealthStatuses.Unknown;
    }
}
