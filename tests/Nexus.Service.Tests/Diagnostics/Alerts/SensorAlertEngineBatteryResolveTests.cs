using Nexus.Service.Diagnostics.Alerts;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics.Alerts;

public class SensorAlertEngineBatteryResolveTests
{
    private static HardwareSensor Level(string id, string parent, float value) => new()
    {
        Id = id,
        Name = "Level",
        Type = "Level",
        Value = value,
        Units = "%",
        Parent = new SensorParent { Id = id, Name = parent },
    };

    private static SensorRef Rule(string id, string parent) => new() { Id = id, Name = "Level", Type = "Level", ParentName = parent };

    [Fact]
    public void A_missing_peripheral_battery_stays_unresolved_and_never_heals_onto_another_device()
    {
        var other = Level(PeripheralBatteryStore.IdPrefix + "logitech-b/level", "G915", 90f);

        var sample = SensorAlertEngine.Resolve(new[] { other }, Rule(PeripheralBatteryStore.IdPrefix + "corsair-a/level", "Virtuoso"), out var healed);

        Assert.False(sample.Valid);
        Assert.Null(healed);
    }

    [Fact]
    public void A_present_peripheral_battery_resolves_by_id()
    {
        var mine = Level(PeripheralBatteryStore.IdPrefix + "corsair-a/level", "Virtuoso", 61f);
        var other = Level(PeripheralBatteryStore.IdPrefix + "logitech-b/level", "G915", 90f);

        var sample = SensorAlertEngine.Resolve(new[] { other, mine }, Rule(mine.Id, "Virtuoso"), out var healed);

        Assert.True(sample.Valid);
        Assert.Equal(61f, sample.Value);
        Assert.Null(healed);
    }

    [Fact]
    public void Non_peripheral_sensors_still_heal_by_name()
    {
        var moved = Level("battery/ups/level", "UPS", 70f);

        var sample = SensorAlertEngine.Resolve(new[] { moved }, Rule("battery/old-id/level", "UPS"), out var healed);

        Assert.True(sample.Valid);
        Assert.Equal("battery/ups/level", healed);
    }

    [Fact]
    public void A_non_peripheral_rule_never_heals_onto_a_peripheral_battery()
    {
        var peripheral = Level(PeripheralBatteryStore.IdPrefix + "logitech-b/level", "UPS", 90f);

        var sample = SensorAlertEngine.Resolve(new[] { peripheral }, Rule("battery/ups/level", "UPS"), out var healed);

        Assert.False(sample.Valid);
        Assert.Null(healed);
    }
}
