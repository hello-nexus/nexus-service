using System.Collections.Generic;
using System.Linq;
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

    private static XboxBatterySnapshotPayload Snapshot(params (string Id, int Percent)[] pads)
    {
        var payload = new XboxBatterySnapshotPayload();
        foreach (var (id, percent) in pads)
        {
            payload.Controllers.Add(new XboxBatteryEntry { Id = id, Name = XboxBatteryMapping.DefaultName, Percent = percent });
        }
        return payload;
    }

    private static Dictionary<string, string> Names(PeripheralBatteryStore store)
        => store.Components().ToDictionary(c => c.Id, c => c.Name);

    [Fact]
    public void One_controller_keeps_its_plain_name()
    {
        var store = new PeripheralBatteryStore();
        new XboxBatteryIngest(store, () => true, BatteryTestLog.Create(out _)).Apply(Snapshot(("aaaa0001", 77)));
        Assert.Equal("Xbox Wireless Controller", Assert.Single(store.Components()).Name);
    }

    [Fact]
    public void Two_controllers_of_one_name_are_numbered_and_keep_their_numbers_when_one_leaves_and_returns()
    {
        var store = new PeripheralBatteryStore();
        var ingest = new XboxBatteryIngest(store, () => true, BatteryTestLog.Create(out _));
        ingest.Apply(Snapshot(("aaaa0001", 77)));
        ingest.Apply(Snapshot(("aaaa0001", 77), ("bbbb0002", 23)));
        var a = PeripheralBatteryStore.IdPrefix + "xbox-aaaa0001";
        var b = PeripheralBatteryStore.IdPrefix + "xbox-bbbb0002";
        Assert.Equal("Xbox Wireless Controller 1", Names(store)[a]);
        Assert.Equal("Xbox Wireless Controller 2", Names(store)[b]);

        // A leaves: it stays listed as off, so both keep their numbers.
        ingest.Apply(Snapshot(("bbbb0002", 23)));
        Assert.Equal(("Xbox Wireless Controller 1", "Xbox Wireless Controller 2"), (Names(store)[a], Names(store)[b]));

        ingest.Apply(Snapshot(("bbbb0002", 23), ("aaaa0001", 76)));
        Assert.Equal(("Xbox Wireless Controller 1", "Xbox Wireless Controller 2"), (Names(store)[a], Names(store)[b]));
    }

    [Fact]
    public void Two_controllers_arriving_together_are_numbered_in_the_first_snapshot()
    {
        var store = new PeripheralBatteryStore();
        new XboxBatteryIngest(store, () => true, BatteryTestLog.Create(out _)).Apply(Snapshot(("aaaa0001", 77), ("bbbb0002", 23)));
        Assert.Equal(new[] { "Xbox Wireless Controller 1", "Xbox Wireless Controller 2" }, store.Components().Select(c => c.Name).OrderBy(n => n));
    }
}
