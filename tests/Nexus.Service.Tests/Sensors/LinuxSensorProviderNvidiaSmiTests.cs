using System.Linq;
using Nexus.Service.Sensors;

namespace Nexus.Service.Tests.Sensors;

public class LinuxSensorProviderNvidiaSmiTests
{
    [Fact]
    public void IdleGpu_KeepsLoadSensorsAtZero()
    {
        var csv = "NVIDIA GeForce RTX 4070, 38, [N/A], 0, 0, 512, 12282, 11770, 12.5, 200.0, 30, 210, 405, 210, P8, 0\n";

        var gpu = Assert.Single(LinuxSensorProvider.ParseNvidiaSmiCsv(csv));

        var byId = gpu.Sensors.ToDictionary(s => s.Id);
        Assert.Equal("GPU Core", byId["gpu/0/load"].Name);
        Assert.Equal(0f, byId["gpu/0/load"].Value);
        Assert.Equal("GPU Memory Util", byId["gpu/0/memory-util"].Name);
        Assert.Equal(0f, byId["gpu/0/memory-util"].Value);
    }

    [Theory]
    [InlineData("[N/A]")]
    [InlineData("[Not Supported]")]
    [InlineData("")]
    public void UnreportedUtilization_OmitsLoadSensors(string field)
    {
        var csv = $"NVIDIA GeForce RTX 4070, 38, [N/A], {field}, {field}, 512, 12282, 11770, 12.5, 200.0, 30, 210, 405, 210, P8, 0\n";

        var gpu = Assert.Single(LinuxSensorProvider.ParseNvidiaSmiCsv(csv));

        var ids = gpu.Sensors.Select(s => s.Id).ToHashSet();
        Assert.DoesNotContain("gpu/0/load", ids);
        Assert.DoesNotContain("gpu/0/memory-util", ids);
        Assert.Contains("gpu/0/temp", ids);
    }
}
