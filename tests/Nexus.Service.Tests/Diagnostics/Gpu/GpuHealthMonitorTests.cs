using Nexus.Service.Diagnostics.Gpu;
using Nexus.Service.Models.Sensors;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics.Gpu;

/// <summary>
/// GpuHealthMonitor now self-gates on Windows OR Linux (NVML is unavailable
/// on macOS, where this suite runs) - covers the "library/platform
/// unsupported" degrade path, which is the only part reachable without real
/// NVIDIA hardware. The Linux-specific "libnvidia-ml.so.1 present but load
/// fails" path can only be verified on a real Linux box.
/// </summary>
public class GpuHealthMonitorTests
{
    [NonWindowsFact]
    public void Snapshot_on_a_platform_without_nvml_never_throws_and_reports_unsupported()
    {
        var monitor = new GpuHealthMonitor();

        var snapshot = monitor.Snapshot();

        Assert.False(snapshot.Supported);
        Assert.Empty(snapshot.Gpus);
    }

    [Fact]
    public void MapReasonsToActiveKeys_maps_known_bits_and_folds_unknown_bits_into_other()
    {
        Assert.Empty(NvmlInterop.MapReasonsToActiveKeys(0));
        Assert.Equal(new[] { "swPower" }, NvmlInterop.MapReasonsToActiveKeys(NvmlInterop.ReasonSwPowerCap));
        Assert.Contains("other", NvmlInterop.MapReasonsToActiveKeys(0x100));
    }

    [Fact]
    public void IsNvidiaGpu_PrefersAuthoritativeVendor_WithIdAndNameFallbacks()
    {
        Assert.True(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "/gpu-nvidia/0", Name = "ASUS ROG Astral", Vendor = "nvidia" }));
        Assert.False(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "/gpu-amd/0", Name = "AMD Radeon RX 7900 XTX", Vendor = "amd" }));
        Assert.False(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "/gpu-intel/0", Name = "Intel Arc A770", Vendor = "intel" }));
        Assert.False(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "gpu/0", Name = "Apple M3 Max", Vendor = "apple" }));

        // Blank vendor falls back to LHM node id or model name.
        Assert.True(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "/gpu-nvidia/0", Name = "Custom Card", Vendor = "" }));
        Assert.True(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "gpu/0", Name = "NVIDIA GeForce RTX 4080", Vendor = "" }));
        Assert.False(GpuHealthMonitor.IsNvidiaGpu(new GpuReadout { Id = "gpu/0", Name = "AMD Radeon RX 6800", Vendor = "" }));
    }

    [Fact]
    public void HasNvidiaGpu_DetectsNvidiaInMixedList_AndRejectsAmdOrIntelOnly()
    {
        var amdOnly = new[] { new GpuReadout { Id = "/gpu-amd/0", Name = "AMD Radeon RX 7900 XTX", Vendor = "amd" } };
        var intelOnly = new[] { new GpuReadout { Id = "/gpu-intel/0", Name = "Intel UHD Graphics 770", Vendor = "intel", Integrated = true } };
        var mixed = new[]
        {
            new GpuReadout { Id = "/gpu-amd/0", Name = "AMD Radeon(TM) Graphics", Vendor = "amd", Integrated = true },
            new GpuReadout { Id = "/gpu-nvidia/0", Name = "NVIDIA GeForce RTX 4080", Vendor = "nvidia" },
        };

        Assert.False(GpuHealthMonitor.HasNvidiaGpu(amdOnly));
        Assert.False(GpuHealthMonitor.HasNvidiaGpu(intelOnly));
        Assert.True(GpuHealthMonitor.HasNvidiaGpu(mixed));
    }

    [Fact]
    public void ShouldProbeNvml_ProbesOnEmptyOrNvidiaList_SkipsOnlyNonEmptyNonNvidiaList()
    {
        var empty = System.Array.Empty<GpuReadout>();
        var amdOnly = new[] { new GpuReadout { Id = "/gpu-amd/0", Name = "AMD Radeon RX 7900 XTX", Vendor = "amd" } };
        var intelOnly = new[] { new GpuReadout { Id = "/gpu-intel/0", Name = "Intel Arc A770", Vendor = "intel" } };
        var nvidiaOnly = new[] { new GpuReadout { Id = "/gpu-nvidia/0", Name = "NVIDIA GeForce RTX 4080", Vendor = "nvidia" } };
        var mixed = new[]
        {
            new GpuReadout { Id = "/gpu-amd/0", Name = "AMD Radeon(TM) Graphics", Vendor = "amd", Integrated = true },
            new GpuReadout { Id = "/gpu-nvidia/0", Name = "NVIDIA GeForce RTX 4080", Vendor = "nvidia" },
        };

        // Empty list (e.g. DisableGpuMonitoring=true or pre-open LHM) must not skip NVML.
        Assert.True(GpuHealthMonitor.ShouldProbeNvml(empty));
        Assert.True(GpuHealthMonitor.ShouldProbeNvml(nvidiaOnly));
        Assert.True(GpuHealthMonitor.ShouldProbeNvml(mixed));
        Assert.False(GpuHealthMonitor.ShouldProbeNvml(amdOnly));
        Assert.False(GpuHealthMonitor.ShouldProbeNvml(intelOnly));
    }
}
