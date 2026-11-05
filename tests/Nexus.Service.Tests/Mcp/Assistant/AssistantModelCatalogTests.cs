using System.Collections.Generic;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Models.Sensors;
using Xunit;

namespace Nexus.Service.Tests.Mcp.Assistant;

public sealed class AssistantModelCatalogTests
{
    [Fact]
    public void Catalog_has_exactly_three_entries_with_unique_ids()
    {
        Assert.Equal(3, AssistantModelCatalog.Models.Count);
        var ids = new HashSet<string>();
        foreach (var m in AssistantModelCatalog.Models)
        {
            Assert.True(ids.Add(m.Id));
            Assert.True(m.RequiredGpuMemoryGb > 0);
            Assert.True(m.DownloadBytes > 0);
        }
        Assert.Contains(AssistantModelCatalog.DefaultModel, ids);
    }

    [Theory]
    [InlineData(null, "", "")]
    [InlineData(7.0, "", "")]
    [InlineData(8.0, "qwen3.5:9b", "qwen3.5:9b")]
    [InlineData(12.0, "gemma4:12b-it-qat", "gemma4:12b-it-qat,qwen3.5:9b")]
    [InlineData(16.0, "gemma4:12b-it-qat", "gemma4:12b-it-qat,qwen3.5:9b")]
    [InlineData(24.0, "gemma4:26b-a4b-it-qat", "gemma4:12b-it-qat,qwen3.5:9b,gemma4:26b-a4b-it-qat")]
    [InlineData(96.0, "gemma4:26b-a4b-it-qat", "gemma4:12b-it-qat,qwen3.5:9b,gemma4:26b-a4b-it-qat")]
    public void Fit_and_recommendation_follow_gpu_memory(double? gpuGb, string recommended, string fitting)
    {
        var fits = new List<string>();
        foreach (var m in AssistantModelCatalog.Models)
        {
            var fit = AssistantModelCatalog.FitsGpu(m, gpuGb);
            Assert.Equal(gpuGb is null, fit is null);
            if (fit == true)
            {
                fits.Add(m.Id);
            }
        }

        Assert.Equal(fitting, string.Join(",", fits));
        Assert.Equal(recommended.Length == 0 ? null : recommended, AssistantModelCatalog.RecommendedId(gpuGb));
    }
}

public sealed class SensorGpuMemoryProbeTests
{
    private static GpuReadout Gpu(bool integrated, params HardwareSensor[] sensors) =>
        new() { Integrated = integrated, Sensors = new List<HardwareSensor>(sensors) };

    private static HardwareSensor Mem(string name, float value, string units, string type = "SmallData") =>
        new() { Name = name, Value = value, Units = units, Type = type };

    [Fact]
    public void Largest_discrete_gpu_wins_across_vendor_sensor_shapes()
    {
        var gpus = new List<GpuReadout>
        {
            Gpu(false, Mem("GPU Memory Total", 16384f, "MB")),
            Gpu(false, Mem("GPU Memory", 24f, "GB")),
            Gpu(true, Mem("GPU Memory Total", 65536f, "MB")),
            Gpu(false, Mem("D3D Shared Memory Total", 65536f, "MB")),
            Gpu(false, Mem("GPU Memory Used", 9999f, "MB")),
        };

        Assert.Equal(24.0, SensorGpuMemoryProbe.FromGpus(gpus));
    }

    [Fact]
    public void No_dedicated_memory_sensor_is_unknown()
    {
        Assert.Null(SensorGpuMemoryProbe.FromGpus(new List<GpuReadout>()));
        Assert.Null(SensorGpuMemoryProbe.FromGpus(new List<GpuReadout> { Gpu(false, Mem("GPU Core", 50f, "%", "Load")) }));
    }

    [Fact]
    public void Apple_unified_memory_is_three_quarters_of_physical_ram()
    {
        Assert.Equal(48.0, SensorGpuMemoryProbe.FromAppleUnifiedMemory(64L * 1024 * 1024 * 1024));
        Assert.Null(SensorGpuMemoryProbe.FromAppleUnifiedMemory(0));
    }

    [Fact]
    public void Integrated_gpu_with_large_dedicated_carve_out_is_counted()
    {
        var gpus = new List<GpuReadout>
        {
            Gpu(true,
                Mem("GPU Memory Total", 98304f, "MB"),
                Mem("D3D Dedicated Memory Total", 98128f, "MB")),
        };

        var (gb, integrated) = SensorGpuMemoryProbe.Evaluate(gpus);
        Assert.Equal(98128 / 1024.0, gb);
        Assert.True(integrated);
    }

    [Fact]
    public void Integrated_gpu_with_small_dedicated_and_shared_memory_is_skipped()
    {
        var gpus = new List<GpuReadout>
        {
            Gpu(true,
                Mem("D3D Dedicated Memory Total", 512f, "MB"),
                Mem("D3D Shared Memory Total", 32768f, "MB")),
        };

        var (gb, integrated) = SensorGpuMemoryProbe.Evaluate(gpus);
        Assert.Null(gb);
        Assert.False(integrated);
    }

    [Fact]
    public void Larger_discrete_gpu_beats_integrated_carve_out()
    {
        var gpus = new List<GpuReadout>
        {
            Gpu(true, Mem("D3D Dedicated Memory Total", 16384f, "MB")),
            Gpu(false, Mem("GPU Memory Total", 24576f, "MB")),
        };

        var (gb, integrated) = SensorGpuMemoryProbe.Evaluate(gpus);
        Assert.Equal(24.0, gb);
        Assert.False(integrated);
    }
}
