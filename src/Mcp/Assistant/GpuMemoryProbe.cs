using System;
using System.Collections.Generic;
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
}

/// <summary>
/// Reads the GPU inventory the sensor providers already build, so each vendor path is
/// reused: NVIDIA, AMD and Intel on Windows via the hardware monitor's dedicated-memory
/// total, AMD and NVIDIA on Linux via sysfs and nvidia-smi, Intel Macs via system_profiler.
/// Integrated GPUs are skipped: their carve-out is not what a model can use.
/// </summary>
public sealed class SensorGpuMemoryProbe : IGpuMemoryProbe
{
    internal const double AppleUnifiedMemoryShare = 0.75;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly ISensorProvider _sensors;
    private readonly object _gate = new();
    private DateTime _cachedAt = DateTime.MinValue;
    private double? _cached;

    public SensorGpuMemoryProbe(ISensorProvider sensors)
    {
        _sensors = sensors;
    }

    public double? LargestGpuMemoryGb()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _cachedAt < CacheTtl)
            {
                return _cached;
            }
            _cached = Read();
            // An unknown reading is retried on the next call instead of cached for the full TTL.
            _cachedAt = _cached is null ? DateTime.MinValue : DateTime.UtcNow;
            return _cached;
        }
    }

    private double? Read()
    {
        try
        {
            if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                return FromAppleUnifiedMemory(Platform.Mac.MachStats.GetPhysicalMemory());
            }
            return FromGpus(_sensors.GetGpus());
        }
        catch
        {
            return null;
        }
    }

    internal static double? FromAppleUnifiedMemory(long physicalBytes) =>
        physicalBytes > 0 ? physicalBytes / (1024.0 * 1024.0 * 1024.0) * AppleUnifiedMemoryShare : null;

    internal static double? FromGpus(IReadOnlyList<GpuReadout> gpus)
    {
        double? best = null;
        foreach (var gpu in gpus)
        {
            if (gpu.Integrated)
            {
                continue;
            }
            foreach (var sensor in gpu.Sensors)
            {
                if (!IsDedicatedTotal(sensor) || sensor.Value <= 0f)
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
