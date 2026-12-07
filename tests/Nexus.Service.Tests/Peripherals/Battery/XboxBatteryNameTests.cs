using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class XboxBatteryNameTests
{
    [Theory]
    [InlineData(0x045E, 0x0B12, "Controlador de jogo compatível com HID", "Xbox Wireless Controller")]
    [InlineData(0x045E, 0x0B13, "HID-compliant game controller", "Xbox Wireless Controller")]
    [InlineData(0x045E, 0x0B22, "HID-compliant game controller", "Xbox Elite Wireless Controller")]
    [InlineData(0x045E, 0x02E3, null, "Xbox Elite Wireless Controller")]
    [InlineData(0x045E, 0x0B0A, "", "Xbox Adaptive Controller")]
    [InlineData(0x054C, 0x0CE6, "Controlador de jogo compatível com HID", "Game controller")]
    [InlineData(0x054C, 0x0CE6, "  ", "Game controller")]
    [InlineData(0x054C, 0x0CE6, "Wireless Controller", "Wireless Controller")]
    public void Display_name_prefers_model_then_non_generic_name(int vendor, int product, string? windowsName, string expected)
    {
        Assert.Equal(expected, XboxBatteryMapping.DisplayName(vendor, product, windowsName));
    }

    [Fact]
    public void Store_key_does_not_depend_on_name()
    {
        Assert.Equal("xbox-ab12cd34", XboxBatteryMapping.StoreKey("ab12cd34"));
    }
}
