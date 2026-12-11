using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class AmdGpuGenerationTests
{
    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_7550&SUBSYS_00000000&REV_C0", true)]
    [InlineData(@"PCI\VEN_1002&DEV_731F&SUBSYS_1", true)]
    [InlineData(@"pci\ven_1002&dev_73ff", true)]
    [InlineData(@"PCI\VEN_1002&DEV_7310&SUBSYS_1", true)]
    [InlineData(@"PCI\VEN_1002&DEV_7300&SUBSYS_1", false)]
    [InlineData(@"PCI\VEN_1002&DEV_67DF&SUBSYS_1", false)]
    [InlineData(@"PCI\VEN_1002&DEV_687F&SUBSYS_1", false)]
    [InlineData(@"PCI\VEN_1002&DEV_66AF&SUBSYS_1", false)]
    [InlineData(@"PCI\VEN_10DE&DEV_7550", false)]
    [InlineData(@"PCI\VEN_1002&DEV_75", false)]
    [InlineData(@"PCI\VEN_1002&DEV_ZZZZ", false)]
    [InlineData(@"PCI\VEN_1002", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsRdna(string? pnp, bool expected) => Assert.Equal(expected, AmdGpuGeneration.IsRdna(pnp));
}
