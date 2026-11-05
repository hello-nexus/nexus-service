using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sensors;

namespace Nexus.Service.Mcp.Assistant;

/// <summary>Reports the memory a local model can use on this machine, for the assistant's fit check.</summary>
public interface IGpuMemoryProbe
{
    /// <summary>Largest single GPU's dedicated memory in GB; 75% of physical RAM on Apple Silicon
    /// (unified memory); null when unknown.</summary>
    double? LargestGpuMemoryGb();

    /// <summary>True when the GPU behind <see cref="LargestGpuMemoryGb"/> is an integrated one
    /// with a BIOS carve-out. The Ollama runtime drops integrated GPUs unless told otherwise.</summary>
    bool LargestGpuIsIntegrated() => false;

    /// <summary>Total memory in use, all processes, on the GPU behind <see cref="LargestGpuMemoryGb"/>;
    /// null when unknown. Read live (cached for seconds), unlike the total.</summary>
    double? LargestGpuMemoryUsedGb() => null;
}

/// <summary>
/// Reads the GPU inventory the sensor providers already build, so each vendor path is
/// reused: NVIDIA, AMD and Intel on Windows via the hardware monitor's dedicated-memory
/// total, AMD and NVIDIA on Linux via sysfs and nvidia-smi, Intel Macs via system_profiler.
/// An integrated GPU counts only when its dedicated memory is a real BIOS carve-out
/// (large-memory APUs); shared-only memory is skipped.
/// </summary>
public sealed class SensorGpuMemoryProbe : IGpuMemoryProbe
{
    internal const double AppleUnifiedMemoryShare = 0.75;
    internal const double IntegratedMinDedicatedGb = 8.0;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    // Short, so a startup read taken before the sensor providers list any GPU is retried soon.
    private static readonly TimeSpan UnknownCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UsedCacheTtl = TimeSpan.FromSeconds(3);
    internal const string UsedSensorName = "GPU Memory Used";
    internal const string IntegratedUsedSensorName = "D3D Dedicated Memory Used";

    private readonly ISensorProvider _sensors;
    private readonly object _gate = new();
    private DateTime _cachedAt = DateTime.MinValue;
    private double? _cached;
    private bool _cachedIntegrated;
    private GpuReadout? _cachedGpu;
    private DateTime _usedAt = DateTime.MinValue;
    private double? _used;

    public SensorGpuMemoryProbe(ISensorProvider sensors)
    {
        _sensors = sensors;
    }

    public double? LargestGpuMemoryGb()
    {
        lock (_gate)
        {
            Refresh();
            return _cached;
        }
    }

    public bool LargestGpuIsIntegrated()
    {
        lock (_gate)
        {
            Refresh();
            return _cachedIntegrated;
        }
    }

    public double? LargestGpuMemoryUsedGb()
    {
        lock (_gate)
        {
            Refresh();
            if (_cachedGpu is null)
            {
                return null;
            }
            if (DateTime.UtcNow - _usedAt < UsedCacheTtl)
            {
                return _used;
            }
            _used = ReadUsed(_cachedGpu);
            _usedAt = DateTime.UtcNow;
            return _used;
        }
    }

    private double? ReadUsed(GpuReadout chosen)
    {
        try
        {
            // The cached readout is a snapshot; match the live one by id so the value is current.
            var live = _sensors.GetGpus().FirstOrDefault(g => g.Id == chosen.Id && g.Name == chosen.Name);
            return live is null ? null : UsedGb(live);
        }
        catch
        {
            return null;
        }
    }

    internal static double? UsedGb(GpuReadout gpu)
    {
        var name = gpu.Integrated ? IntegratedUsedSensorName : UsedSensorName;
        foreach (var sensor in gpu.Sensors)
        {
            if (sensor.Type is not ("SmallData" or "Data") || !string.Equals(sensor.Name, name, StringComparison.OrdinalIgnoreCase) || sensor.Value < 0f)
            {
                continue;
            }
            return sensor.Units switch
            {
                "MB" or "MiB" => sensor.Value / 1024.0,
                "GB" or "GiB" => sensor.Value,
                _ => null,
            };
        }
        return null;
    }

    private void Refresh()
    {
        if (DateTime.UtcNow - _cachedAt < (_cached is null ? UnknownCacheTtl : CacheTtl))
        {
            return;
        }
        (_cached, _cachedIntegrated, _cachedGpu) = Read();
        _usedAt = DateTime.MinValue;
        _cachedAt = DateTime.UtcNow;
    }

    private (double? Gb, bool Integrated, GpuReadout? Gpu) Read()
    {
        try
        {
#if MACOS
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                return (FromAppleUnifiedMemory(Platform.Mac.MachStats.GetPhysicalMemory()), false, null);
            }
#endif
            return Pick(_sensors.GetGpus());
        }
        catch
        {
            return (null, false, null);
        }
    }

    internal static double? FromAppleUnifiedMemory(long physicalBytes) =>
        physicalBytes > 0 ? physicalBytes / (1024.0 * 1024.0 * 1024.0) * AppleUnifiedMemoryShare : null;

    internal static double? FromGpus(IReadOnlyList<GpuReadout> gpus) => Evaluate(gpus).Gb;

    internal static (double? Gb, bool Integrated) Evaluate(IReadOnlyList<GpuReadout> gpus)
    {
        var (gb, integrated, _) = Pick(gpus);
        return (gb, integrated);
    }

    private static (double? Gb, bool Integrated, GpuReadout? Gpu) Pick(IReadOnlyList<GpuReadout> gpus)
    {
        double? best = null;
        var bestIntegrated = false;
        GpuReadout? bestGpu = null;
        foreach (var gpu in gpus)
        {
            var gb = gpu.Integrated ? IntegratedDedicatedGb(gpu) : LargestDedicatedGb(gpu, dedicatedNamedOnly: false);
            if (gb is null || (gpu.Integrated && gb < IntegratedMinDedicatedGb))
            {
                continue;
            }
            if (best is null || gb > best)
            {
                best = gb;
                bestIntegrated = gpu.Integrated;
                bestGpu = gpu;
            }
        }
        return (best, bestIntegrated, bestGpu);
    }

    // Prefers the explicit dedicated total: the generic total can include shared memory on an APU.
    private static double? IntegratedDedicatedGb(GpuReadout gpu) =>
        LargestDedicatedGb(gpu, dedicatedNamedOnly: true) ?? LargestDedicatedGb(gpu, dedicatedNamedOnly: false);

    private static double? LargestDedicatedGb(GpuReadout gpu, bool dedicatedNamedOnly)
    {
        double? best = null;
        foreach (var sensor in gpu.Sensors)
        {
            if (!IsDedicatedTotal(sensor) || sensor.Value <= 0f)
            {
                continue;
            }
            if (dedicatedNamedOnly && !sensor.Name.Contains("Dedicated", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var gb = sensor.Units switch
            {
                "MB" => sensor.Value / 1024.0,
                "GB" => sensor.Value,
                _ => 0.0,
            };
            if (gb > 0 && (best is null || gb > best))
            {
                best = gb;
            }
        }
        return best;
    }

    private static bool IsDedicatedTotal(HardwareSensor s)
    {
        if (s.Type is not ("SmallData" or "Data"))
        {
            return false;
        }
        if (s.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (s.Name is "GPU Memory" or "VRAM")
        {
            return true;
        }
        return s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)
            && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase);
    }
}
