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

    /// <summary>True when the GPU behind <see cref="LargestGpuMemoryGb"/> is an integrated one
    /// with a BIOS carve-out. The Ollama runtime drops integrated GPUs unless told otherwise.</summary>
    bool LargestGpuIsIntegrated() => false;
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

    private readonly ISensorProvider _sensors;
    private readonly object _gate = new();
    private DateTime _cachedAt = DateTime.MinValue;
    private double? _cached;
    private bool _cachedIntegrated;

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

    private void Refresh()
    {
        if (DateTime.UtcNow - _cachedAt < (_cached is null ? UnknownCacheTtl : CacheTtl))
        {
            return;
        }
        (_cached, _cachedIntegrated) = Read();
        _cachedAt = DateTime.UtcNow;
    }

    private (double? Gb, bool Integrated) Read()
    {
        try
        {
#if MACOS
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                return (FromAppleUnifiedMemory(Platform.Mac.MachStats.GetPhysicalMemory()), false);
            }
#endif
            return Evaluate(_sensors.GetGpus());
        }
        catch
        {
            return (null, false);
        }
    }

    internal static double? FromAppleUnifiedMemory(long physicalBytes) =>
        physicalBytes > 0 ? physicalBytes / (1024.0 * 1024.0 * 1024.0) * AppleUnifiedMemoryShare : null;

    internal static double? FromGpus(IReadOnlyList<GpuReadout> gpus) => Evaluate(gpus).Gb;

    internal static (double? Gb, bool Integrated) Evaluate(IReadOnlyList<GpuReadout> gpus)
    {
        double? best = null;
        var bestIntegrated = false;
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
            }
        }
        return (best, bestIntegrated);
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
