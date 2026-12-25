using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Sensors;

namespace Nexus.Service.Sensors;

/// <summary>
/// Cross-platform read interface for system sensor data. Implementations are
/// expected to be cheap and synchronous - controllers call these on every
/// HTTP request. Heavy work (LibreHardwareMonitor, top, etc.) should run in a
/// background sampling loop and serve cached values from these methods.
///
/// All methods return empty collections / placeholder strings rather than null
/// or throw - the SPA should always get well-formed JSON.
/// </summary>
public interface ISensorProvider
{
    string GetCpuModel();
    IReadOnlyList<HardwareSensor> GetCpuSensors();
    (bool Healthy, float DistanceToTJMax) GetCpuHealth();

    /// <summary>The temperature limit the CPU itself reports (Intel Tjmax, hwmon crit/max), or null when the platform exposes none.</summary>
    float? GetCpuTjMaxC() => null;

    /// <summary>The CPU model without forcing a hardware refresh where the provider can avoid one (the Windows provider reads what is already loaded); other platforms return the regular, cheap read.</summary>
    string GetCpuModelCached() => GetCpuModel();

    /// <summary>Total CPU load from already sampled sensors where the provider has such a read (the Windows provider does, without a refresh); other platforms fall back to the regular CPU sensor read. Null when unknown.</summary>
    float? GetCpuTotalLoadCached() => System.Linq.Enumerable.FirstOrDefault(
        GetCpuSensors(), s => s.Type == "Load" && s.Name.Equals("CPU Total", System.StringComparison.OrdinalIgnoreCase))?.Value;

    IReadOnlyList<string> GetGpuModels();
    IReadOnlyList<HardwareSensor> GetGpuSensors();

    /// <summary>
    /// One entry per physical GPU, each carrying only its own sensors plus a
    /// vendor + integrated/discrete classification. <see cref="GetGpuModels"/>
    /// and <see cref="GetGpuSensors"/> are flat views over this. The monitoring
    /// stream emits one component per entry so the client can target a specific
    /// GPU instead of whichever the platform enumerates first.
    /// </summary>
    IReadOnlyList<GpuReadout> GetGpus();

    /// <summary>Current NvAPI_EnumPhysicalGPUs index of the NVIDIA GPU with id <paramref name="gpuId"/>; null where unknown or gone.</summary>
    int? GetNvidiaAdapterIndex(string gpuId) => null;

    /// <summary>
    /// PCI subsystem ids of each discrete GPU, matched to <see cref="GetGpuModels"/> by name. Empty where the platform
    /// exposes none (Apple Silicon, a Linux service that cannot read sysfs) and for integrated adapters, whose
    /// subsystem is the motherboard's, not a card's.
    /// </summary>
    IReadOnlyList<GpuBoard> GetGpuBoards() => System.Array.Empty<GpuBoard>();

    /// <summary>Each GPU model paired with its board maker where one could be read; a provider that already holds both reads overrides this to read once.</summary>
    IReadOnlyList<GpuCard> GetGpuCards() => Nexus.Service.Sensors.GpuBoardPartners.Resolve(GetGpuModels(), GetGpuBoards());

    IReadOnlyList<HardwareSensor> GetMemorySensors();
    string GetMemoryTotalFormatted();
    /// <summary>
    /// Brand + part number of the installed RAM (e.g., "Corsair CMK16GX4M2B3000C15").
    /// Used by the benchmark / system-builder fuzzy matcher to locate the exact DIMM
    /// in the parts catalog. Returns "" when the platform can't resolve it.
    /// </summary>
    string GetRamBrandModel();

    /// <summary>
    /// Logical-volume components (DriveInfo Used/Free/Usage) keyed by drive
    /// letter/mount, plus one "smart/"-prefixed component per LHM
    /// physical-drive SMART node when <paramref name="includeSmart"/> is true.
    /// Pass false to skip building the SMART rows entirely (e.g. the Tryx
    /// overlay, which only ever resolves the logical-volume subset).
    /// </summary>
    IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true);

    /// <summary>Called before a poll-style read of SMART sensors, so the first read after drive reads stopped is not stale. A provider without gated SMART reads has nothing to do.</summary>
    void BeforeSmartRead() { }

    /// <summary>Which SMART drives spin platters, keyed by LHM identifier. A drive whose media cannot be determined is absent.</summary>
    IReadOnlyDictionary<string, bool> GetRotationalDrives() => new Dictionary<string, bool>();
    IReadOnlyList<string> GetStoragePartitions();
    IReadOnlyList<StorageDriveInfo> GetStorageInfo();
    /// <summary>
    /// Brand + model of the primary storage drive (e.g., "Samsung SSD 970 EVO 1TB").
    /// Same matcher-oriented use as GetRamBrandModel. Returns "" when no drive is
    /// identifiable (unusual - only Linux without lshw / nvme tools).
    /// </summary>
    string GetStorageBrandModel();

    IReadOnlyList<HardwareSensor> GetMotherboardSensors();

    /// <summary>Motherboard sensors from the shared, floor-limited refresh only, for pollers that must not force the extra Super I/O update <see cref="GetMotherboardSensors"/> does. A provider with no such update returns the same list.</summary>
    IReadOnlyList<HardwareSensor> GetMotherboardSensorsCached() => GetMotherboardSensors();
    string GetMotherboardModel();

    /// <summary>
    /// Hardware families the Monitoring Detailed tab surfaces but no other
    /// page consumes. Implementations should walk all hardware sources they
    /// have access to (LHM exposes Battery / Network / Cooler / Psu / Storage
    /// / EmbeddedController types beyond CPU/GPU/Memory/Motherboard) and
    /// return populated lists. Platforms that can't read a given family
    /// return an empty list for it.
    /// </summary>
    SensorExtras GetSensorExtras();

    /// <summary>
    /// Rises when hardware, or a sensor on it, shows up that was not there before; cheap enough to ask every second and never reads a device.
    /// A provider that cannot tell returns 0, so a caller must not rely on it alone.
    /// </summary>
    long GetHardwareRevision() => 0;

    string GetOsVersion();
    void SetPollingRate(int pollingRate);

    /// <summary>
    /// Completes when the underlying hardware enumeration is finished and
    /// follow-up reads (CPU / motherboard / GPU model names, sensor lists) are
    /// expected to return populated data. Implementations whose hardware
    /// inspection is synchronous (shell-based Mac/Linux providers) return a
    /// completed task; the Windows LHM provider returns its background-open
    /// task. Callers that need a guaranteed-populated snapshot should await
    /// this before invoking the Get* methods.
    /// </summary>
    Task ReadyAsync(CancellationToken ct = default);
}
