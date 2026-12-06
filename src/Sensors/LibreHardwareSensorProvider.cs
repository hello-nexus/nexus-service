using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Platform;
using Nexus.Service.Sensors.Astral;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;

namespace Nexus.Service.Sensors;

/// <summary>
/// Windows sensor provider backed by LibreHardwareMonitorLib. Reads CPU, GPU,
/// Memory, Storage, Motherboard sensors including temperatures, fan speeds,
/// voltages, clock speeds, and load.
///
/// Uses the shared LhmComputer singleton for hardware access so the Computer
/// instance is shared with WindowsFanControlProvider. Updates are cheap
/// (~1-5ms per cycle) because LHM caches hardware handles.
///
/// On non-Windows platforms this class should never be instantiated - the
/// factory in Program.cs gates on RuntimeInformation.IsOSPlatform.
/// </summary>
public sealed class LibreHardwareSensorProvider : ISensorProvider, IDisposable
{
    private readonly LhmComputer _lhm;
    private readonly Nexus.Service.Peripherals.Nzxt.KrakenHub? _kraken;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (float Min, float Max)> _krakenRange = new();
    private int _krakenRangeDetaches;
    private readonly AstralGpuSupplement _astral;
    private readonly AstralMonitor? _astralMonitor;
    private readonly NvmlPowerLimits _nvmlPowerLimits = new();
    private string? _ramBrandModel;
    private string? _storageBrandModel;
    private readonly HardwareArrivals _arrivals = new();
    private readonly DriveWriteHistory _driveWrites = new(DriveWriteHistory.DefaultPath());

    private readonly Nexus.Service.Peripherals.Battery.PeripheralBatteryStore? _peripheralBatteries;

    public LibreHardwareSensorProvider(LhmComputer lhm, AstralMonitor? astral = null, Nexus.Service.Peripherals.Nzxt.KrakenHub? kraken = null, Nexus.Service.Peripherals.Battery.PeripheralBatteryStore? peripheralBatteries = null)
    {
        _lhm = lhm;
        _peripheralBatteries = peripheralBatteries;
        _kraken = kraken;
        _astralMonitor = astral;
        _astral = new AstralGpuSupplement(new AstralNvApiClient(), astral);
    }

    public void Dispose() => _astral.Dispose();

    public void BeforeSmartRead() => _lhm.BeforeSmartRead();

    public Task ReadyAsync(CancellationToken ct = default) => _lhm.OpenTask.WaitAsync(ct);

    public string GetCpuModel()
    {
        _lhm.Update();
        var cpu = FindHardware(HardwareType.Cpu).FirstOrDefault();
        return cpu?.Name ?? "";
    }

    public IReadOnlyList<HardwareSensor> GetCpuSensors()
    {
        _lhm.Update();
        var result = new List<HardwareSensor>();
        foreach (var hw in FindHardware(HardwareType.Cpu))
        {
            var mapped = MapSensors(hw);
            result.AddRange(mapped);
            CpuClockAggregates.Append(hw.Identifier.ToString(), hw.Name, mapped, result);
        }
        return result;
    }

    // The cached readers below never call Update: values are whatever the sampler last read.
    public string GetCpuModelCached() =>
        _lhm.OpenTask.IsCompletedSuccessfully ? FindHardware(HardwareType.Cpu).FirstOrDefault()?.Name ?? "" : "";

    public float? GetCpuTotalLoadCached()
    {
        if (!_lhm.OpenTask.IsCompletedSuccessfully)
        {
            return null;
        }
        return FindHardware(HardwareType.Cpu)
            .SelectMany(h => h.Sensors)
            .FirstOrDefault(s => s.SensorType == SensorType.Load && s.Name.Equals("CPU Total", StringComparison.OrdinalIgnoreCase))
            ?.Value;
    }

    // LibreHardwareMonitor exposes no TjMax sensor, only each core's distance to it.
    public float? GetCpuTjMaxC()
    {
        if (!_lhm.OpenTask.IsCompletedSuccessfully)
        {
            return null;
        }
        var cpu = FindHardware(HardwareType.Cpu).FirstOrDefault();
        if (cpu is null)
        {
            return null;
        }
        var temps = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
            .Select(s => (s.Name, (double)s.Value!.Value));
        return (float?)Nexus.Service.Cooling.ThermalLimits.TjMaxFromCoreDistances(temps);
    }

    public (bool Healthy, float DistanceToTJMax) GetCpuHealth()
    {
        _lhm.Update();
        var cpu = FindHardware(HardwareType.Cpu).FirstOrDefault();
        if (cpu is null) return (true, 0f);

        var tjMax = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Name.Contains("TjMax", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Value)
            .FirstOrDefault();

        var maxTemp = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Value)
            .FirstOrDefault();

        if (tjMax.HasValue && maxTemp.HasValue)
        {
            var distance = tjMax.Value - maxTemp.Value;
            return (distance > 10, distance);
        }

        return (true, 0f);
    }

    public IReadOnlyList<string> GetGpuModels() => GetGpus().Select(g => g.Name).ToList();

    public IReadOnlyList<HardwareSensor> GetGpuSensors() => GetGpus().SelectMany(g => g.Sensors).ToList();

    private static readonly Lazy<bool> Portable = new(() => PortableChassis.IsPortable(WindowsSpecsNative.ReadChassisType()));

    public IReadOnlyList<GpuBoard> GetGpuBoards() => BoardsOfThisMachine(GetGpus());

    public IReadOnlyList<GpuCard> GetGpuCards()
    {
        var gpus = GetGpus();
        var cards = GpuBoardPartners.Resolve(gpus.Select(g => g.Name).ToList(), BoardsOfThisMachine(gpus));
        // Resolve returns one card per GPU in order; the chip ids come from the matched DXGI adapter, integrated GPUs included.
        return cards.Select((c, i) => c with { VendorId = gpus[i].PciVendorId, DeviceId = gpus[i].PciDeviceId }).ToList();
    }

    private static IReadOnlyList<GpuBoard> BoardsOfThisMachine(IReadOnlyList<GpuReadout> gpus) =>
        Portable.Value ? Array.Empty<GpuBoard>() : GpuBoardPartners.BoardsOf(gpus);

    public int? GetNvidiaAdapterIndex(string gpuId)
    {
        if (!_lhm.OpenTask.IsCompletedSuccessfully)
        {
            return null;
        }
        var hw = FindHardware(HardwareType.GpuNvidia).FirstOrDefault(h => h.Identifier.ToString() == gpuId);
        return hw is INvidiaAdapter { AdapterIndex: >= 0 } adapter ? adapter.AdapterIndex : null;
    }

    public IReadOnlyList<GpuReadout> GetGpus()
    {
        _lhm.Update();
        var result = new List<GpuReadout>();
        // DXGI adapter descriptions are never Astral/AIB-enriched, so LUID
        // matching below needs each GPU's raw LHM name alongside the
        // (possibly renamed) display name, keyed by the untouched Id.
        var rawNames = new Dictionary<string, string>();
        foreach (var hw in FindHardware(HardwareType.GpuNvidia, HardwareType.GpuAmd, HardwareType.GpuIntel))
        {
            var mapped = MapSensors(hw);
            var displayName = hw.Name;
            if (hw.HardwareType == HardwareType.GpuNvidia)
            {
                var hwIdentifier = hw.Identifier.ToString();
                var adapter = hw as INvidiaAdapter;
                Func<int> adapterIndex = () => adapter?.AdapterIndex ?? -1;
                _astral.AppendSensors(hwIdentifier, hw, adapterIndex, hw.Name, mapped);
                displayName = _astral.EnrichName(hwIdentifier, hw, adapterIndex, hw.Name);
                var powerLimit = _nvmlPowerLimits.WattsFor(hw.Name);
                if (powerLimit > 0)
                {
                    foreach (var sensor in mapped)
                    {
                        if (sensor.Type == "Power" && sensor.Name == "GPU Package") sensor.TheoreticalMaximum = powerLimit;
                    }
                }
            }
            // VRAM total comes from the GPU's "GPU Memory Total" sensor; reuse it
            // as the ceiling for "GPU Memory Used" / "Free" so the client can
            // draw a proportional gauge without juggling sibling lookups.
            float vramTotalMb = hw.Sensors
                .Where(s => s.SensorType == SensorType.Data && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                .Select(s => LhmDataSensors.BytesToMb(HeldValue(s)))
                .FirstOrDefault();
            if (vramTotalMb > 0)
            {
                foreach (var sensor in mapped)
                {
                    if (sensor.Type == "SmallData" && (sensor.Name.Contains("Used", StringComparison.OrdinalIgnoreCase)
                        || sensor.Name.Contains("Free", StringComparison.OrdinalIgnoreCase)))
                    {
                        sensor.TheoreticalMaximum = vramTotalMb;
                    }
                }
            }
            var (vendor, integrated) = ClassifyGpu(hw.HardwareType, hw.Name, vramTotalMb);
            var id = hw.Identifier.ToString();
            rawNames[id] = hw.Name;
            result.Add(new GpuReadout
            {
                Id = id,
                Name = displayName,
                Vendor = vendor,
                Integrated = integrated,
                Sensors = mapped,
            });
        }
        GpuAdapterLuids.Attach(result, rawNames);
        _astralMonitor?.AppendSimulatedGpus(result);
        return result;
    }

    // LHM's HardwareType is authoritative for vendor; NVIDIA is always discrete,
    // Intel client GPUs always integrated. AMD is the ambiguous one: a discrete
    // Radeon and an APU's integrated "Radeon Graphics" both report HardwareType
    // GpuAmd. An APU exposes only a tiny UMA carve-out as "GPU Memory Total"
    // (≈512 MB, reported in MB here despite the field name) and an "…Graphics"
    // name with no RX/Pro model, whereas a discrete card reports multiple GB and
    // a model number. Treat either signal as integrated.
    private static (string Vendor, bool Integrated) ClassifyGpu(HardwareType type, string name, float vramTotalMb) => type switch
    {
        HardwareType.GpuNvidia => ("nvidia", false),
        HardwareType.GpuIntel => ("intel", true),
        HardwareType.GpuAmd => ("amd", GpuClassifier.FromName(name).Integrated || (vramTotalMb > 0f && vramTotalMb < 1024f)),
        _ => ("", false),
    };

    public IReadOnlyList<HardwareSensor> GetMemorySensors()
    {
        _lhm.Update();
        var result = new List<HardwareSensor>();
        // Skip LHM's `/vram` (pagefile) hardware - it exposes "Memory Used"
        // and "Memory Available" with the same Type/Name as the physical `/ram`,
        // so flattening both would collide on the client's name-based find()
        // and could display pagefile metrics with a pagefile ceiling.
        foreach (var hw in FindHardware(HardwareType.Memory).Where(h => h.Identifier.ToString() == "/ram"))
        {
            var mapped = MapSensors(hw);
            // RAM ceiling = Used + Available reported by this hardware instance.
            // LHM splits physical and virtual memory into separate hardware (`/ram`
            // and `/vram`); attaching the per-instance total keeps each set's
            // sensors self-describing.
            float used = hw.Sensors
                .Where(s => s.SensorType == SensorType.Data && s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase))
                .Select(s => LhmDataSensors.BytesToGb(HeldValue(s)))
                .FirstOrDefault();
            float avail = hw.Sensors
                .Where(s => s.SensorType == SensorType.Data && s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase))
                .Select(s => LhmDataSensors.BytesToGb(HeldValue(s)))
                .FirstOrDefault();
            float total = used + avail;
            if (total > 0)
            {
                foreach (var sensor in mapped)
                {
                    if (sensor.Type == "Data") sensor.TheoreticalMaximum = total;
                    else if (sensor.Type == "Load") sensor.TheoreticalMaximum = 100f;
                }
            }
            result.AddRange(mapped);
        }
        return result;
    }

    public string GetMemoryTotalFormatted()
    {
        _lhm.Update();
        // LHM reports both physical RAM and virtual memory (pagefile) as HardwareType.Memory.
        // Physical RAM has identifier "/ram", virtual has "/vram". Pick physical.
        var mem = FindHardware(HardwareType.Memory)
            .FirstOrDefault(h => h.Identifier.ToString() == "/ram")
            ?? FindHardware(HardwareType.Memory).FirstOrDefault();
        if (mem is null) return "";

        var used = mem.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Data && s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase));
        var avail = mem.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Data && s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase));

        if (used?.Value != null && avail?.Value != null)
            return $"{LhmDataSensors.BytesToGb(used.Value.Value + avail.Value.Value):F1} GB";

        return "";
    }

    public IReadOnlyDictionary<string, bool> GetRotationalDrives()
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var hw in FindHardware(HardwareType.Storage))
        {
            if (_lhm.IsRotational(hw) is { } rotational) result[hw.Identifier.ToString()] = rotational;
        }
        return result;
    }

    public IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true)
    {
        _lhm.Update();
        var result = ReadVolumeComponents();
        AddSmartStorageComponents(result, includeSmart);
        return result;
    }

    // Free space is a volume query that wakes a sleeping drive. With live drive activity off the first
    // read is kept, so a dashboard open on the page does not repeat it every second.
    // Keyed by the logical drive letters (GetLogicalDrives is a bitmask read, no drive I/O), so plugging
    // or removing a volume refreshes it. Free space of a volume that stays mounted is frozen until
    // live activity is turned back on or the service restarts. Consumers only read the cached objects.
    private volatile VolumeSnapshot? _volumeCache;

    private sealed record VolumeSnapshot(string Letters, Dictionary<string, StorageComponent> Components);

    private Dictionary<string, StorageComponent> ReadVolumeComponents()
    {
        if (_lhm.LiveDriveActivity)
        {
            _volumeCache = null;
            return ReadVolumesNow();
        }
        var letters = string.Join('|', Environment.GetLogicalDrives());
        var cached = _volumeCache;
        if (cached is null || cached.Letters != letters)
        {
            cached = new VolumeSnapshot(letters, ReadVolumesNow());
            _volumeCache = cached;
        }
        return new Dictionary<string, StorageComponent>(cached.Components);
    }

    private static Dictionary<string, StorageComponent> ReadVolumesNow()
    {
        var result = new Dictionary<string, StorageComponent>();
        foreach (var di in System.IO.DriveInfo.GetDrives())
        {
            if (!di.IsReady || di.DriveType != System.IO.DriveType.Fixed) continue;
            if (di.TotalSize < 1L * 1024 * 1024 * 1024) continue;
            var label = di.Name.TrimEnd('\\');
            var totalGb = di.TotalSize / (1024.0 * 1024.0 * 1024.0);
            var freeGb = di.TotalFreeSpace / (1024.0 * 1024.0 * 1024.0);
            var usedGb = totalGb - freeGb;
            var usePct = totalGb > 0 ? (usedGb / totalGb) * 100.0 : 0;
            result[label] = new StorageComponent
            {
                Id = label,
                Name = di.VolumeLabel.Length > 0 ? $"{di.VolumeLabel} ({label})" : label,
                Capacity = FormatGb(totalGb),
                FreeSpace = FormatGb(freeGb),
                UsedSpace = FormatGb(usedGb),
                UsedPercentage = $"{usePct:F0}%",
                Format = di.DriveFormat,
                Sensors = new List<HardwareSensor>
                {
                    MakeSensor($"storage/{label}/used", "Used", "Data", (float)usedGb, "GB", label, theoreticalMax: (float)totalGb),
                    MakeSensor($"storage/{label}/free", "Free", "Data", (float)freeGb, "GB", label, theoreticalMax: (float)totalGb),
                    MakeSensor($"storage/{label}/usage", "Usage", "Level", (float)usePct, "%", label),
                },
            };
        }
        return result;
    }

    private void AddSmartStorageComponents(Dictionary<string, StorageComponent> result, bool includeSmart)
    {
        // LHM SMART per physical drive (composite/warning/critical temp, life,
        // activity, power-on hours, etc), additional to the DriveInfo rows above.
        // The "smart/" id keeps these out of consumers that only want the
        // logical-volume subset (LhmComponentIdentifiers.IsSmartStorageComponent).
        if (includeSmart)
        {
            var hideLive = !_lhm.LiveDriveActivity;
            foreach (var hw in FindHardware(HardwareType.Storage))
            {
                var component = BuildComponent(hw, hideLiveStorage: hideLive);
                var id = LhmComponentIdentifiers.BuildSmartStorageId(hw.Identifier.ToString());
                try
                {
                    DriveWriteHistory.Append(_driveWrites, hw.Identifier.ToString(), component.Name, component.Sensors, DateTimeOffset.UtcNow);
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[drive-writes] derived sensors skipped for {hw.Identifier}: {ex.GetType().Name}: {ex.Message}");
                }
                result[id] = new StorageComponent
                {
                    Id = id,
                    Name = component.Name,
                    Sensors = component.Sensors,
                };
            }
            _driveWrites.Flush();
        }
    }

    public IReadOnlyList<string> GetStoragePartitions()
    {
        return System.IO.DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == System.IO.DriveType.Fixed && d.TotalSize >= 1L * 1024 * 1024 * 1024)
            .Select(d => d.Name).ToList();
    }

    public IReadOnlyList<StorageDriveInfo> GetStorageInfo()
    {
        return System.IO.DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == System.IO.DriveType.Fixed && d.TotalSize >= 1L * 1024 * 1024 * 1024)
            .Select(d => new StorageDriveInfo
            {
                Name = d.VolumeLabel.Length > 0 ? $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})" : d.Name.TrimEnd('\\'),
                Partition = d.Name,
                Capacity = FormatGb(d.TotalSize / (1024.0 * 1024.0 * 1024.0)),
            }).ToList();
    }

    public IReadOnlyList<HardwareSensor> GetMotherboardSensors() => ReadMotherboardSensors(updateSubHardware: true);

    public IReadOnlyList<HardwareSensor> GetMotherboardSensorsCached() => ReadMotherboardSensors(updateSubHardware: false);

    private IReadOnlyList<HardwareSensor> ReadMotherboardSensors(bool updateSubHardware)
    {
        _lhm.Update();
        var mobo = FindHardware(HardwareType.Motherboard).FirstOrDefault();
        if (mobo is null) return Array.Empty<HardwareSensor>();

        // Motherboard has sub-hardware (IO chips) with the real sensors
        var sensors = new List<HardwareSensor>();
        sensors.AddRange(MapSensors(mobo));
        foreach (var sub in mobo.SubHardware)
        {
            if (updateSubHardware) sub.Update();
            sensors.AddRange(MapSensors(sub));
        }
        return sensors;
    }

    public string GetMotherboardModel()
    {
        _lhm.Update();
        return FindHardware(HardwareType.Motherboard).FirstOrDefault()?.Name ?? "";
    }

    public string GetRamBrandModel()
    {
        if (_ramBrandModel is not null) return _ramBrandModel;
        // Multi-DIMM rigs almost always mix kits from the same SKU, so the first
        // module is enough for catalog matching.
        var (mfg, part) = WindowsSpecsNative.ReadFirstDimm();
        _ramBrandModel = JoinBrandModel(mfg, part);
        return _ramBrandModel;
    }

    public string GetStorageBrandModel()
    {
        if (_storageBrandModel is not null) return _storageBrandModel;
        // The disk holding the OS partition: the benchmark's DiskSpd file lands
        // in the service temp dir under %SystemRoot%.
        var (vendor, product) = WindowsSpecsNative.ReadSystemDiskBrand();
        _storageBrandModel = JoinBrandModel(vendor, product);
        return _storageBrandModel;
    }

    /// <summary>
    /// Drops sentinel values like "Standard disk drives" / "Not Specified" and
    /// joins manufacturer + model into a single matcher string. Returns "" if
    /// neither yields useful content.
    /// </summary>
    private static string JoinBrandModel(string manufacturer, string model)
    {
        var mfg = CleanField(manufacturer);
        var mdl = CleanField(model);
        if (string.IsNullOrEmpty(mfg) && string.IsNullOrEmpty(mdl)) return "";
        if (string.IsNullOrEmpty(mfg)) return mdl;
        if (string.IsNullOrEmpty(mdl)) return mfg;
        // Avoid "Samsung Samsung 980 PRO" when the model already starts with
        // the manufacturer.
        if (mdl.StartsWith(mfg, StringComparison.OrdinalIgnoreCase)) return mdl;
        return $"{mfg} {mdl}";
    }

    private static string CleanField(string v)
    {
        var s = v.Trim();
        // Common sentinel placeholders PowerShell surfaces when the BIOS / SPD
        // chip didn't populate the field. Treat as unknown.
        if (s.Equals("Not Specified", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.Equals("Standard disk drives", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.Equals("(Standard disk drives)", StringComparison.OrdinalIgnoreCase)) return "";
        return s;
    }

    public SensorExtras GetSensorExtras()
    {
        _lhm.Update();

        var extras = new SensorExtras();

        foreach (var hw in _lhm.Instance.Hardware)
        {
            switch (hw.HardwareType)
            {
                case HardwareType.Battery:
                    extras.Batteries.Add(BuildComponent(hw));
                    break;
                case HardwareType.Network:
                    extras.Nics.Add(BuildComponent(hw));
                    break;
                case HardwareType.Cooler:
                {
                    var cooler = BuildComponent(hw);
                    if (_kraken is not null && _lhm.IsHubDriven(hw))
                    {
                        // Session min and max belong to one connection.
                        var detaches = _kraken.Detaches;
                        if (System.Threading.Interlocked.Exchange(ref _krakenRangeDetaches, detaches) != detaches)
                        {
                            _krakenRange.Clear();
                        }
                        KrakenLhmSensors.Apply(cooler, _kraken.Snapshot, _kraken.StatusFresh, _krakenRange);
                    }
                    extras.Coolers.Add(cooler);
                    break;
                }
                // Inline power meters (WireView Pro II) share the PSU group: same
                // per-rail voltage/current/power shape, no separate wire type.
                case HardwareType.Psu:
                case HardwareType.PowerMonitor:
                    extras.Psus.Add(BuildComponent(hw));
                    break;
                case HardwareType.Storage:
                    extras.NvmeStorage.Add(BuildComponent(hw, hideLiveStorage: !_lhm.LiveDriveActivity));
                    break;
                case HardwareType.EmbeddedController:
                    extras.EmbeddedControllers.Add(BuildComponent(hw));
                    break;
                case HardwareType.Memory:
                    if (!_lhm.DimmReadsPaused && LhmComponentIdentifiers.IsDimmModule(hw.Identifier.ToString()))
                        extras.MemoryModules.Add(BuildComponent(hw));
                    break;
            }
        }

        _peripheralBatteries?.AppendTo(extras);
        return extras;
    }

    private static HardwareComponent BuildComponent(IHardware hw, bool hideLiveStorage = false)
    {
        // Sub-hardware (e.g. SuperIO chips on motherboards) carries the actual
        // sensors for some HardwareTypes; walk one level so we surface them all.
        var sensors = MapSensors(hw, hideLiveStorage);
        foreach (var sub in hw.SubHardware)
        {
            sub.Update();
            sensors.AddRange(MapSensors(sub));
        }
        return new HardwareComponent
        {
            Id = hw.Identifier.ToString(),
            Name = string.IsNullOrWhiteSpace(hw.Name) ? hw.HardwareType.ToString() : hw.Name,
            Sensors = sensors,
        };
    }

    /// <summary>Compares what LHM lists right now, and the mounted drive letters (a bitmask read, no drive I/O); never walks or updates the hardware.</summary>
    public long GetHardwareRevision()
    {
        foreach (var hw in _lhm.Instance.Hardware)
        {
            var id = hw.Identifier.ToString();
            // Hidden from the sensor lists while paused, so it arrives again when the pause ends.
            if (_lhm.DimmReadsPaused && LhmComponentIdentifiers.IsDimmModule(id))
            {
                _arrivals.Forget(id);
                continue;
            }
            _arrivals.Observe(id, hw.Sensors.Length);
            foreach (var sub in hw.SubHardware) _arrivals.Observe(sub.Identifier.ToString(), sub.Sensors.Length);
        }
        foreach (var letter in Environment.GetLogicalDrives()) _arrivals.Observe(letter, 0);
        return _arrivals.Revision;
    }

    public string GetOsVersion() => RuntimeInformation.OSDescription;

    public void SetPollingRate(int pollingRate) { }

    // ── Helpers ──

    private IEnumerable<IHardware> FindHardware(params HardwareType[] types)
    {
        return _lhm.Instance.Hardware.Where(h => types.Contains(h.HardwareType));
    }

    private static readonly SensorHoldLast Hold = new();

    private static float HeldValue(ISensor s) => Hold.Resolve(s.Identifier.ToString(), LhmWalkWatch.Shared.Read(s.Value, s.Identifier.ToString()), Environment.TickCount64, out _);

    private static List<HardwareSensor> MapSensors(IHardware hw, bool hideLiveStorage = false)
    {
        var isStorage = hw.HardwareType == HardwareType.Storage;
        var isGpu = hw.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel;
        var isPowerMonitor = hw.HardwareType == HardwareType.PowerMonitor;
        return hw.Sensors
            .Where(s => !(hideLiveStorage && isStorage && LhmComponentIdentifiers.IsLiveStorageActivity(
                s.SensorType == SensorType.Throughput, s.SensorType == SensorType.Load, s.Name)))
            .Where(s => !isPowerMonitor || !LhmComponentIdentifiers.HidePowerMonitorSensor(
                s.SensorType == SensorType.Control, s.SensorType == SensorType.Temperature, s.Value))
            .Select(s =>
        {
            var now = Environment.TickCount64;
            var key = s.Identifier.ToString();
            var reading = LhmWalkWatch.Shared.Read(s.Value, key);
            var value = Hold.Resolve(key, reading, now, out var missed);
            var stale = !missed && (reading is not { } raw || !float.IsFinite(raw));
            if (missed && isGpu && !LhmWalkWatch.Shared.IsStale)
            {
                var hwKey = hw.Identifier.ToString();
                var count = Hold.NoteMiss(hwKey, now);
                if (count > 0)
                {
                    ServiceLog.Warn($"[lhm] GPU {hwKey} sensor {key} read null or non-finite, {count} null read(s) across its sensors since last log");
                }
            }
            var min = SensorValueSanitizer.Sanitize(s.Min ?? 0f);
            var max = SensorValueSanitizer.Sanitize(s.Max ?? 0f);
            if (s.SensorType == SensorType.Data)
            {
                var unit = LhmDataSensors.UnitFor(hw.HardwareType.ToString(), s.Name);
                value = LhmDataSensors.ToLegacyValue(value, unit);
                min = LhmDataSensors.ToLegacyValue(min, unit);
                max = LhmDataSensors.ToLegacyValue(max, unit);
                return new HardwareSensor
                {
                    Id = LhmDataSensors.ToLegacyId(s.Identifier.ToString(), unit),
                    Name = s.Name,
                    Type = LhmDataSensors.ToLegacyType(unit),
                    Value = value,
                    Min = min,
                    Max = max,
                    Units = LhmDataSensors.ToLegacyUnits(unit),
                    Formatted = LhmDataSensors.Format(value, unit),
                    FormattedMax = LhmDataSensors.Format(max, unit),
                    FormattedMin = LhmDataSensors.Format(min, unit),
                    Parent = new SensorParent { Id = hw.Identifier.ToString(), Name = hw.Name },
                    Stale = stale,
                };
            }
            return new HardwareSensor
            {
                Id = s.Identifier.ToString(),
                Name = s.Name,
                Type = MapSensorType(s.SensorType),
                Value = value,
                Min = min,
                Max = max,
                Units = MapUnits(s.SensorType),
                Formatted = FormatValue(value, s.SensorType),
                FormattedMax = FormatValue(max, s.SensorType),
                FormattedMin = FormatValue(min, s.SensorType),
                Parent = new SensorParent { Id = hw.Identifier.ToString(), Name = hw.Name },
                Stale = stale,
            };
        }).ToList();
    }

    private static string MapSensorType(SensorType type) => type switch
    {
        SensorType.Voltage => "Voltage",
        SensorType.Current => "Current",
        SensorType.Clock => "Clock",
        SensorType.Temperature => "Temperature",
        SensorType.Load => "Load",
        SensorType.Frequency => "Frequency",
        SensorType.Fan => "Fan",
        SensorType.Flow => "Flow",
        SensorType.Control => "Control",
        SensorType.Level => "Level",
        SensorType.Factor => "Factor",
        SensorType.Power => "Power",
        SensorType.Throughput => "Throughput",
        SensorType.TimeSpan => "TimeSpan",
        SensorType.Energy => "Energy",
        SensorType.Noise => "Noise",
        _ => type.ToString(),
    };

    private static string MapUnits(SensorType type) => type switch
    {
        SensorType.Voltage => "V",
        SensorType.Current => "A",
        SensorType.Clock => "MHz",
        SensorType.Temperature => "°C",
        SensorType.Load => "%",
        SensorType.Frequency => "Hz",
        SensorType.Fan => "RPM",
        SensorType.Flow => "L/h",
        SensorType.Control => "%",
        SensorType.Level => "%",
        SensorType.Power => "W",
        SensorType.Throughput => "B/s",
        SensorType.Energy => "mWh",
        SensorType.Noise => "dBA",
        SensorType.TimeSpan => "s",
        _ => "",
    };

    private static string FormatValue(float value, SensorType type) => SensorValueText.Format(value, MapSensorType(type));

    private static string FormatGb(double gb) => gb >= 1000 ? $"{gb / 1024.0:F2} TB" : $"{gb:F2} GB";

    private static HardwareSensor MakeSensor(string id, string name, string type, float value, string units, string parentName, float theoreticalMax = 0f)
    {
        var formatted = type switch
        {
            "Load" or "Level" => $"{value:F1}{units}",
            "Data" => $"{value:F2} {units}",
            _ => value > 0 ? $"{value:F0}" : "",
        };
        return new HardwareSensor
        {
            Id = id, Name = name, Type = type, Value = value, Units = units,
            Formatted = formatted,
            TheoreticalMaximum = theoreticalMax,
            Parent = new SensorParent { Id = id.Split('/')[0], Name = parentName },
        };
    }
}
