using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
#if WINDOWS
using System.Diagnostics;
using System.Threading.Tasks;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;
using LibreHardwareMonitor.Hardware;
#endif

namespace Nexus.Service.Diagnostics.Storage;

// Wire DTOs for GET /diagnostics/smart. Plain records, no JSON attributes -
// the integrator registers these in AppJsonContext (camelCase policy, null
// properties omitted on write).

public sealed record SmartSnapshot
{
    public bool Supported { get; init; }
    public IReadOnlyList<SmartDriveInfo> Drives { get; init; } = Array.Empty<SmartDriveInfo>();
}

public sealed record SmartDriveInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Serial { get; init; } = "";
    /// <summary>nvme | sata | usb | raid | other</summary>
    public string Bus { get; init; } = "other";
    public ulong? SizeBytes { get; init; }
    public double? TemperatureC { get; init; }
    public ulong? PowerOnHours { get; init; }
    public ulong? PowerCycles { get; init; }
    public int? HealthPercent { get; init; }
    /// <summary>good | caution | warning | bad | unknown</summary>
    public string Status { get; init; } = "unknown";
    public IReadOnlyList<string> StatusReasons { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SmartAttributeWire> Attributes { get; init; } = Array.Empty<SmartAttributeWire>();
    public SmartNvmeWire? Nvme { get; init; }
    /// <summary>Id of the Storage Space entry this physical drive is a pool member of; null for a standalone drive.</summary>
    public string? MemberOf { get; init; }

    /// <summary>Full classification (severity/summary/detail) behind StatusReasons's
    /// codes. Not part of the GET /diagnostics/smart wire shape - only the health
    /// aggregator (GET /diagnostics/health) reads this.</summary>
    [JsonIgnore]
    public IReadOnlyList<SmartReason> DetailedReasons { get; init; } = Array.Empty<SmartReason>();
}

public sealed record SmartAttributeWire
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public int Current { get; init; }
    public int Worst { get; init; }
    public int Threshold { get; init; }
    public ulong Raw { get; init; }
    public bool Flagged { get; init; }
}

public sealed record SmartNvmeWire
{
    public int CriticalWarning { get; init; }
    public int AvailableSpare { get; init; }
    public int SpareThreshold { get; init; }
    public int PercentageUsed { get; init; }
    public ulong MediaErrors { get; init; }
    public ulong ErrorLogEntries { get; init; }
    public ulong UnsafeShutdowns { get; init; }
    public ulong DataUnitsReadBytes { get; init; }
    public ulong DataUnitsWrittenBytes { get; init; }
}

/// <summary>What SystemMetricsSource consumes from a SMART health source -
/// narrow enough to substitute a stub in tests instead of constructing the
/// real LhmComputer-backed monitor.</summary>
public interface ISmartHealthSource
{
    SmartSnapshot Snapshot();
    void ForceRefresh();
}

#if WINDOWS
/// <summary>
/// Polls LhmComputer's storage hardware for SMART/NVMe health, lazily, at
/// most once per RefreshInterval. Never throws out of Snapshot(); a drive
/// that fails to read is skipped and warned about once (not once per poll).
/// </summary>
public sealed class SmartHealthMonitor : ISmartHealthSource
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    // Floor below which ForceRefresh() is a no-op, so a stuck client retry
    // loop cannot make this re-poll LhmComputer continuously.
    private static readonly TimeSpan ForceRefreshFloor = TimeSpan.FromSeconds(5);

    // One shared deadline for every drive's read, so a stuck drive costs this refresh the bound once, not once per drive.
    private static readonly TimeSpan DriveReadBudget = TimeSpan.FromSeconds(3);
    // A drive shown as not responding may only be slow, so such a snapshot is re-read soon rather than after the full interval.
    private static readonly TimeSpan NotRespondingRefreshInterval = TimeSpan.FromSeconds(30);
    private TimeSpan _refreshInterval = RefreshInterval;
    private readonly LhmComputer _lhm;
    // Guarded by _lock, like Refresh.
    private readonly Dictionary<object, SmartDriveInfo> _lastDriveByHardware = new(ReferenceEqualityComparer.Instance);
    private readonly object _lock = new();
    private readonly Stopwatch _sinceRefresh = Stopwatch.StartNew();
    private readonly HashSet<string> _warnedDrives = new();
    private SmartSnapshot _cached = new() { Supported = true, Drives = Array.Empty<SmartDriveInfo>() };
    private bool _hasSnapshot;
    // Storage WMI's first query after boot starts its provider, which can take seconds.
    private static readonly TimeSpan SpacesQueryBudget = TimeSpan.FromSeconds(10);
    // Both guarded by _lock.
    private readonly Dictionary<uint, SpaceMember> _spaceMembers = new();
    private Task<List<StorageSpaceMembers>>? _spacesQuery;

    public SmartHealthMonitor(LhmComputer lhm)
    {
        _lhm = lhm;
    }

    public SmartSnapshot Snapshot()
    {
        lock (_lock)
        {
            if (!_hasSnapshot || _sinceRefresh.Elapsed >= _refreshInterval)
                Refresh(explicitRefresh: false);
            return _cached;
        }
    }

    public void ForceRefresh()
    {
        lock (_lock)
        {
            if (_hasSnapshot && _sinceRefresh.Elapsed < ForceRefreshFloor)
            {
                return;
            }
            Refresh(explicitRefresh: true);
        }
    }

    // Caller holds _lock. Mirrors LhmComputer.Update's early-out: while the
    // background Computer.Open() is still running, Hardware is empty, so
    // returning here (instead of falling through to the finally) keeps
    // _hasSnapshot false and leaves the refresh clock unstarted - the next
    // Snapshot() call retries immediately rather than pinning an empty
    // Supported=true list for the full 10-minute cache window.
    private void Refresh(bool explicitRefresh)
    {
        if (!_lhm.OpenTask.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            // Only an explicit refresh opens the reader window; the staleness path reads just the drives something needs.
            if (explicitRefresh) _lhm.WalkForSmartRefresh();
            else _lhm.Update(SensorRefresh.Force);
            var drives = new List<SmartDriveInfo>();
            var reads = new List<DriveRead>();
            foreach (var hw in _lhm.Instance.Hardware)
            {
                if (hw.HardwareType != HardwareType.Storage) continue;
                if (hw is not LibreHardwareMonitor.Hardware.Storage.StorageDevice lhmDrive) continue;

                var hardwareId = hw.Identifier.ToString() ?? "";
                // The read runs on the drive's own worker, behind its updates, so it cannot see a half-refreshed drive.
                var read = new DriveRead(hw, hardwareId, lhmDrive);
                read.Job = _lhm.RequestStorageRead(hw, () =>
                {
                    try
                    {
                        if (lhmDrive.Storage is { } dit)
                        {
                            read.Info = BuildDrive(dit, hardwareId);
                        }
                    }
                    catch (Exception ex)
                    {
                        read.Error = ex;
                    }
                });
                reads.Add(read);
            }

            var anyNotResponding = false;
            var deadline = Stopwatch.StartNew();
            var diskNumbers = new List<uint?>();
            var anySpace = false;
            foreach (var read in reads)
            {
                // Identity only, so safe while the drive's worker is busy.
                var number = read.Drive.Storage?.StorageDeviceNumber;
                anySpace |= read.Drive.Storage?.BusType == DiskInfoToolkit.Devices.StorageBusType.Spaces;
                var finished = read.Job is { } job && job.Wait(Remaining(deadline));
                if (finished)
                {
                    if (read.Error is { } error)
                    {
                        if (WarnOnce(read.HardwareId))
                            ServiceLog.Warn($"[smart] failed reading drive {read.HardwareId}: {error.Message}");
                    }
                    else if (read.Info is { } info)
                    {
                        _lastDriveByHardware[read.Hardware] = info;
                        drives.Add(info);
                        diskNumbers.Add(number);
                    }
                    continue;
                }

                // Stuck drive: its last full entry, else what it is called, so the failing drive is listed instead of missing.
                if (WarnOnce("stuck:" + read.HardwareId))
                {
                    ServiceLog.Warn($"[smart] drive {read.HardwareId} not responding; keeping its last known state");
                }
                anyNotResponding = true;
                drives.Add(_lastDriveByHardware.TryGetValue(read.Hardware, out var previous) ? SmartNotResponding.Annotate(previous) : NotRespondingPlaceholder(read));
                diskNumbers.Add(number);
            }
            if (anySpace)
            {
                anyNotResponding |= AddStorageSpaceMembers(drives, diskNumbers);
            }
            else
            {
                ForgetSpaceMembers(_ => true);
            }
            // Forget drives that left the machine.
            var present = new HashSet<object>(reads.Select(r => r.Hardware), ReferenceEqualityComparer.Instance);
            foreach (var gone in _lastDriveByHardware.Keys.Where(k => !present.Contains(k)).ToList())
            {
                _lastDriveByHardware.Remove(gone);
            }
            _refreshInterval = anyNotResponding ? NotRespondingRefreshInterval : RefreshInterval;
            _cached = new SmartSnapshot { Supported = true, Drives = drives };
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[smart] refresh failed: {ex.Message}");
            // Keep the previous cached snapshot rather than clobbering it with empty data.
        }
        finally
        {
            _sinceRefresh.Restart();
            _hasSnapshot = true;
        }
    }

    private static TimeSpan Remaining(Stopwatch deadline) =>
        DriveReadBudget > deadline.Elapsed ? DriveReadBudget - deadline.Elapsed : TimeSpan.Zero;

    // Caller holds _lock. Returns whether the query or a member read did not finish in time.
    private bool AddStorageSpaceMembers(List<SmartDriveInfo> drives, List<uint?> diskNumbers)
    {
        // A query still hung from an earlier refresh is checked, not waited on again, and never started twice.
        var fresh = _spacesQuery is null;
        var query = _spacesQuery ??= Task.Run(StorageSpacesWmi.Read);
        if (!query.Wait(fresh ? SpacesQueryBudget : TimeSpan.Zero))
        {
            if (WarnOnce("spaces:slow"))
                ServiceLog.Warn("[smart] Storage Spaces query not answering; members not listed");
            return true;
        }
        _spacesQuery = null;
        if (query.Exception is { } error)
        {
            if (WarnOnce("spaces:failed"))
                ServiceLog.Warn($"[smart] Storage Spaces query failed: {error.GetBaseException().Message}");
            // A provider still starting is retried on the short interval.
            return error.GetBaseException() is TimeoutException;
        }

        var unlisted = StorageSpaceLayout.Assign(drives, diskNumbers, query.Result);
        ForgetSpaceMembers(n => unlisted.All(u => u.DiskNumber != n));
        foreach (var u in unlisted)
        {
            if (!_spaceMembers.TryGetValue(u.DiskNumber, out var member))
                _spaceMembers[u.DiskNumber] = member = new SpaceMember(u.DiskNumber);
            // A read still stuck from an earlier refresh is not started again.
            if (member.Read is null || member.Read.IsCompleted)
                member.Read = Task.Run(() => ReadSpaceMember(member));
        }

        var anyNotResponding = false;
        // Measured from the query's answer, so a slow first query does not leave the members no time to read.
        var memberDeadline = Stopwatch.StartNew();
        foreach (var u in unlisted)
        {
            var member = _spaceMembers[u.DiskNumber];
            var read = member.Read!;
            if (!read.Wait(Remaining(memberDeadline)))
            {
                if (WarnOnce("stuck:" + member.Path))
                    ServiceLog.Warn($"[smart] storage space member {member.Path} not responding; keeping its last known state");
                anyNotResponding = true;
                var stuck = member.Last is { } last ? SmartNotResponding.Annotate(last) : SmartNotResponding.Placeholder($"storage:{member.Path}", member.Path, "", "other", null);
                drives.Add(stuck with { MemberOf = u.SpaceId });
                continue;
            }
            if (read.Exception is { } failed)
            {
                if (WarnOnce(member.Path))
                    ServiceLog.Warn($"[smart] failed reading storage space member {member.Path}: {failed.GetBaseException().Message}");
                // Kept listed as unknown, so the member stays visible with an unmeasured reason.
                drives.Add(new SmartDriveInfo
                {
                    Id = member.Last?.Id ?? $"storage:{member.Path}",
                    Name = member.Last?.Name ?? member.Path,
                    Bus = "other",
                    Status = "unknown",
                    MemberOf = u.SpaceId,
                });
                continue;
            }
            member.Last = read.Result;
            drives.Add(read.Result with { MemberOf = u.SpaceId });
        }
        return anyNotResponding;
    }

    // A member whose read is still running is kept, so it is never read twice at once.
    private void ForgetSpaceMembers(Func<uint, bool> gone)
    {
        foreach (var n in _spaceMembers.Keys.Where(n => gone(n) && _spaceMembers[n].Read?.IsCompleted != false).ToList())
        {
            _spaceMembers.Remove(n);
        }
    }

    private SmartDriveInfo ReadSpaceMember(SpaceMember member)
    {
        var open = StorageSpacesWmi.TryOpen(member.Path);
        member.Device.DisplayName = member.Path;
        DiskInfoToolkit.Storage.Refresh(member.Device, refreshProbeData: true, refreshPartitions: false);
        var dit = member.Device;
        // The model name, once the probe has read one, as DiskInfoToolkit's own Storage Spaces fallback names its disks.
        if (!string.IsNullOrWhiteSpace(dit.ProductName)) dit.DisplayName = dit.ProductName;
        if (WarnOnce($"member:{member.Path}:{open}:{dit.BusType}:{dit.SupportsSmart}"))
            ServiceLog.Info($"[smart] storage space member {member.Path}: open {open}, bus {dit.BusType}, SMART {(dit.SupportsSmart ? "read" : "not read")}");
        return BuildDrive(dit, member.Path);
    }

    // A pool member Windows hides from disk enumeration, read through its own disk path with the standard probes.
    private sealed class SpaceMember(uint number)
    {
        public string Path { get; } = $@"\\.\PhysicalDrive{number}";
        public DiskInfoToolkit.Devices.StorageDevice Device { get; } = new()
        {
            DevicePath = $@"\\.\PhysicalDrive{number}",
            AlternateDevicePath = $@"\\.\PhysicalDrive{number}",
            DisplayName = $@"\\.\PhysicalDrive{number}",
            DeviceInstanceID = "",
            ParentInstanceID = "",
            StorageDeviceNumber = number,
        };
        public Task<SmartDriveInfo>? Read { get; set; }
        public SmartDriveInfo? Last { get; set; }
    }

    private sealed class DriveRead(IHardware hardware, string hardwareId, LibreHardwareMonitor.Hardware.Storage.StorageDevice drive)
    {
        public IHardware Hardware { get; } = hardware;
        public string HardwareId { get; } = hardwareId;
        public LibreHardwareMonitor.Hardware.Storage.StorageDevice Drive { get; } = drive;
        public LhmStorageUpdater.Job? Job { get; set; }
        public SmartDriveInfo? Info { get; set; }
        public Exception? Error { get; set; }
    }

    // Name, serial, bus and size do not change in a refresh, so they are safe to read while the drive's worker is stuck inside one.
    private static SmartDriveInfo NotRespondingPlaceholder(DriveRead read)
    {
        string serial = "", name = "", bus = "other";
        ulong? size = null;
        try
        {
            if (read.Drive.Storage is { } dit)
            {
                serial = dit.SerialNumber ?? "";
                name = !string.IsNullOrWhiteSpace(dit.DisplayName) ? dit.DisplayName : dit.ProductName ?? "";
                bus = MapBus(dit.BusType);
                size = dit.DiskSizeBytes;
            }
        }
        catch
        {
            // Identity unreadable too: fall back to the hardware name below.
        }
        if (name.Length == 0)
        {
            name = read.Hardware.Name;
        }
        return SmartNotResponding.Placeholder(serial.Length > 0 ? $"storage:{serial}" : $"storage:{read.HardwareId}", name, serial, bus, size);
    }

    // BuildDrive runs on several drive workers at once.
    private bool WarnOnce(string key)
    {
        lock (_warnedDrives)
        {
            return _warnedDrives.Add(key);
        }
    }

    private SmartDriveInfo BuildDrive(DiskInfoToolkit.Devices.StorageDevice dit, string hardwareId)
    {
        var serial = dit.SerialNumber ?? "";
        var id = !string.IsNullOrWhiteSpace(serial) ? $"storage:{serial}" : $"storage:{hardwareId}";
        var name = !string.IsNullOrWhiteSpace(dit.DisplayName) ? dit.DisplayName : dit.ProductName ?? "";
        var bus = MapBus(dit.BusType);

        if (!dit.SupportsSmart)
        {
            if (WarnOnce("trace:" + hardwareId))
            {
                // Some probe paths echo the drive serial into the trace; never log those lines.
                var trace = dit.ProbeTrace is { } t
                    ? string.Join(" | ", t.Where(e => e is not null && !e.Contains("serial=", StringComparison.OrdinalIgnoreCase)))
                    : "";
                ServiceLog.Info($"[smart] no SMART for {hardwareId} (bus {bus}); probes: {trace}");
            }

            return new SmartDriveInfo
            {
                Id = id,
                Name = name,
                Serial = serial,
                Bus = bus,
                SizeBytes = dit.DiskSizeBytes,
                Status = "unknown",
            };
        }

        var attributeSamples = (dit.SmartAttributes ?? new List<DiskInfoToolkit.Smart.SmartAttributeEntry>())
            .Select(a => new SmartAttributeSample(a.ID, a.Name ?? "", a.CurrentValue, a.WorstValue, a.ThresholdValue, a.RawValue))
            .ToList();

        var busKind = MapBusKind(dit.BusType);
        var nvmeLog = busKind == StorageBusKind.Nvme ? NvmeHealthLog.Parse(dit.Nvme?.SmartLogData) : null;
        var vendorHealth = MapVendorHealth(dit.HealthStatus);

        var classification = SmartClassifier.Classify(new SmartClassifierInput(
            busKind, attributeSamples, nvmeLog, vendorHealth, dit.PredictsFailure));

        var flaggedIds = classification.FlaggedAttributeIds;
        var attributesWire = attributeSamples.Select(a => new SmartAttributeWire
        {
            Id = a.Id,
            Name = a.Name,
            Current = a.Current,
            Worst = a.Worst,
            Threshold = a.Threshold,
            Raw = a.Raw,
            Flagged = flaggedIds.Contains(a.Id),
        }).ToList();

        SmartNvmeWire? nvmeWire = nvmeLog is null
            ? null
            : new SmartNvmeWire
            {
                CriticalWarning = nvmeLog.CriticalWarning,
                AvailableSpare = nvmeLog.AvailableSpare,
                SpareThreshold = nvmeLog.AvailableSpareThreshold,
                PercentageUsed = nvmeLog.PercentageUsed,
                MediaErrors = nvmeLog.MediaErrors,
                ErrorLogEntries = nvmeLog.ErrorInfoLogEntries,
                UnsafeShutdowns = nvmeLog.UnsafeShutdowns,
                DataUnitsReadBytes = nvmeLog.DataUnitsReadBytes,
                DataUnitsWrittenBytes = nvmeLog.DataUnitsWrittenBytes,
            };

        return new SmartDriveInfo
        {
            Id = id,
            Name = name,
            Serial = serial,
            Bus = bus,
            SizeBytes = dit.DiskSizeBytes,
            TemperatureC = dit.Temperature,
            PowerOnHours = dit.PowerOnHours,
            PowerCycles = dit.PowerOnCount,
            HealthPercent = dit.Health,
            Status = MapStatus(classification.Status),
            StatusReasons = classification.Reasons.Select(r => r.Code).Distinct().ToList(),
            Attributes = attributesWire,
            Nvme = nvmeWire,
            DetailedReasons = classification.Reasons,
        };
    }

    private static string MapBus(DiskInfoToolkit.Devices.StorageBusType bus) => bus switch
    {
        DiskInfoToolkit.Devices.StorageBusType.Nvme => "nvme",
        DiskInfoToolkit.Devices.StorageBusType.Sata or DiskInfoToolkit.Devices.StorageBusType.Ata => "sata",
        DiskInfoToolkit.Devices.StorageBusType.Usb => "usb",
        DiskInfoToolkit.Devices.StorageBusType.RAID => "raid",
        _ => "other",
    };

    private static StorageBusKind MapBusKind(DiskInfoToolkit.Devices.StorageBusType bus) => bus switch
    {
        DiskInfoToolkit.Devices.StorageBusType.Nvme => StorageBusKind.Nvme,
        DiskInfoToolkit.Devices.StorageBusType.Sata or DiskInfoToolkit.Devices.StorageBusType.Ata => StorageBusKind.Sata,
        DiskInfoToolkit.Devices.StorageBusType.Usb => StorageBusKind.Usb,
        DiskInfoToolkit.Devices.StorageBusType.RAID => StorageBusKind.Raid,
        _ => StorageBusKind.Other,
    };

    private static VendorHealthStatus? MapVendorHealth(DiskInfoToolkit.Smart.StorageHealthStatus? status) => status switch
    {
        DiskInfoToolkit.Smart.StorageHealthStatus.Good => VendorHealthStatus.Good,
        DiskInfoToolkit.Smart.StorageHealthStatus.Caution => VendorHealthStatus.Caution,
        DiskInfoToolkit.Smart.StorageHealthStatus.Warning => VendorHealthStatus.Warning,
        DiskInfoToolkit.Smart.StorageHealthStatus.Bad => VendorHealthStatus.Bad,
        _ => null,
    };

    private static string MapStatus(DriveStatus status) => status switch
    {
        DriveStatus.Good => "good",
        DriveStatus.Caution => "caution",
        DriveStatus.Warning => "warning",
        DriveStatus.Bad => "bad",
        _ => "unknown",
    };
}
#else
/// <summary>Non-Windows: delegates to <see cref="LinuxSmartHealthMonitor"/>
/// (smartctl-backed) at runtime on Linux; every other platform reports
/// unsupported, since there is no cross-platform SMART reader.</summary>
public sealed class SmartHealthMonitor : ISmartHealthSource
{
    private readonly LinuxSmartHealthMonitor? _linux = OperatingSystem.IsLinux() ? new LinuxSmartHealthMonitor() : null;

    public SmartSnapshot Snapshot() =>
        _linux?.Snapshot() ?? new SmartSnapshot { Supported = false, Drives = Array.Empty<SmartDriveInfo>() };

    public void ForceRefresh() => _linux?.ForceRefresh();
}
#endif
