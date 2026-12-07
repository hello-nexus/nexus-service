using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class XboxBatteryNameTests
{
    // Product ids as listed in SDL src/joystick/usb_ids.h (libsdl-org/SDL, main).
    [Theory]
    [InlineData(0x0B12, "Xbox Wireless Controller")]
    [InlineData(0x0B13, "Xbox Wireless Controller")]
    [InlineData(0x02EA, "Xbox Wireless Controller")]
    [InlineData(0x02E3, "Xbox Elite Wireless Controller")]
    [InlineData(0x0B00, "Xbox Elite Wireless Controller")]
    [InlineData(0x0B05, "Xbox Elite Wireless Controller")]
    [InlineData(0x0B22, "Xbox Elite Wireless Controller")]
    [InlineData(0x0B0A, "Xbox Adaptive Controller")]
    [InlineData(0x0B0C, "Xbox Adaptive Controller")]
    [InlineData(0x0B21, "Xbox Adaptive Controller")]
    public void Display_name_comes_from_the_product_id(int product, string expected)
    {
        Assert.Equal(expected, XboxBatteryMapping.DisplayName(product));
    }

    [Fact]
    public void Store_key_does_not_depend_on_name()
    {
        Assert.Equal("xbox-ab12cd34", XboxBatteryMapping.StoreKey("ab12cd34"));
    }
}
