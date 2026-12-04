using Nexus.Service.Models.Sensors;
using Nexus.Service.Sensors;
using Xunit;

namespace Nexus.Service.Tests;

public class SummarySensorsPrimaryGpuTests
{
    private static GpuReadout Gpu(string name, bool integrated) => new() { Name = name, Integrated = integrated };

    [Fact]
    public void Picks_the_discrete_card_even_when_the_integrated_adapter_is_listed_first()
    {
        var gpus = new[] { Gpu("AMD Radeon(TM) Graphics", true), Gpu("NVIDIA GeForce RTX 4080", false) };

        Assert.Equal("NVIDIA GeForce RTX 4080", SummarySensors.PrimaryGpu(gpus)?.Name);
    }

    [Fact]
    public void Picks_the_first_discrete_card_of_several()
    {
        var gpus = new[] { Gpu("iGPU", true), Gpu("Card A", false), Gpu("Card B", false) };

        Assert.Equal("Card A", SummarySensors.PrimaryGpu(gpus)?.Name);
    }

    [Fact]
    public void Falls_back_to_the_integrated_adapter_when_it_is_the_only_one()
    {
        Assert.Equal("iGPU", SummarySensors.PrimaryGpu(new[] { Gpu("iGPU", true) })?.Name);
    }

    [Fact]
    public void Is_null_without_adapters()
    {
        Assert.Null(SummarySensors.PrimaryGpu(Array.Empty<GpuReadout>()));
    }
}
