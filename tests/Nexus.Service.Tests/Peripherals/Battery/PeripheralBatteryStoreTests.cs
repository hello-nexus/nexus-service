using System;
using System.Linq;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Sensors;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

// Reads or sets the process-wide UI language, so it never runs beside another test that does.
[Collection("ServiceTextGlobal")]
public class PeripheralBatteryStoreTests
{
    private const string Corsair = PeripheralBatteryStore.SourceCorsair;

    private static HardwareSensor Sensor(HardwareComponent c, string suffix) => c.Sensors.Single(s => s.Id.EndsWith(suffix, StringComparison.Ordinal));

    [Fact]
    public void Ids_are_prefixed_and_built_from_the_key_only()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "corsair-1b1c-0a3e", "Corsair Virtuoso SE", percent: 61f, charging: false);

        var component = Assert.Single(store.Components());

        Assert.Equal("battery/peripheral/corsair-1b1c-0a3e", component.Id);
        Assert.Equal("battery/peripheral/corsair-1b1c-0a3e/level", Sensor(component, "/level").Id);
        Assert.Equal("Level", Sensor(component, "/level").Type);
        Assert.Equal("%", Sensor(component, "/level").Units);
        Assert.Equal("battery/peripheral/corsair-1b1c-0a3e/charging", Sensor(component, "/charging").Id);
        Assert.All(component.Sensors, s => Assert.Equal(component.Id, s.Parent.Id));
    }

    [Fact]
    public void Sensor_names_are_descriptive_and_never_repeat_the_type()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Mouse", percent: 61f, charging: false);

        var component = Assert.Single(store.Components());

        Assert.Equal("Charge Level", Sensor(component, "/level").Name);
        Assert.Equal("Charge State", Sensor(component, "/charging").Name);
        Assert.All(component.Sensors, s => Assert.NotEqual(s.Type, s.Name));
    }

    [Fact]
    public void Ids_do_not_change_across_updates()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 61f);
        var first = store.Components().Single().Id;

        store.Update(Corsair, "k", "Name", percent: 50f);

        Assert.Equal(first, store.Components().Single().Id);
    }

    [Fact]
    public void A_device_with_no_level_yet_has_no_level_sensor_not_a_zero()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", charging: true);

        var component = store.Components().Single();

        Assert.DoesNotContain(component.Sensors, s => s.Id.EndsWith("/level", StringComparison.Ordinal));
    }

    [Fact]
    public void An_update_without_a_value_keeps_the_last_one()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 61f, charging: false);

        store.Update(Corsair, "k", "Name", charging: true);

        var component = store.Components().Single();
        Assert.Equal(61f, Sensor(component, "/level").Value);
        Assert.Equal(1f, Sensor(component, "/charging").Value);
    }

    [Fact]
    public void Asleep_keeps_the_value_and_marks_the_readings_stale()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 61f, charging: false);

        store.MarkState("k", PeripheralBatteryState.Asleep);

        var component = store.Components().Single();
        Assert.Equal(61f, Sensor(component, "/level").Value);
        Assert.True(Sensor(component, "/level").Stale);
        Assert.True(Sensor(component, "/charging").Stale);
        Assert.Equal("Asleep", Sensor(component, "/status").Formatted);
        Assert.False(Sensor(component, "/status").Stale);
    }

    [Fact]
    public void A_fresh_reading_clears_stale()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 61f);
        store.MarkState("k", PeripheralBatteryState.Off);

        store.Update(Corsair, "k", "Name", percent: 60f);

        Assert.False(Sensor(store.Components().Single(), "/level").Stale);
    }

    [Fact]
    public void Marking_an_unknown_device_creates_nothing()
    {
        var store = new PeripheralBatteryStore();

        store.MarkState("nope", PeripheralBatteryState.Asleep);

        Assert.Empty(store.Components());
    }

    [Fact]
    public void Remove_and_RemoveSource_drop_devices()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "a", "A", percent: 1f);
        store.Update(PeripheralBatteryStore.SourceLogitech, "b", "B", percent: 2f);
        store.Update(PeripheralBatteryStore.SourceLogitech, "c", "C", percent: 3f);

        store.RemoveSource(PeripheralBatteryStore.SourceLogitech);
        Assert.Equal(new[] { "battery/peripheral/a" }, store.Components().Select(c => c.Id).ToArray());

        store.Remove("a");
        Assert.Empty(store.Components());
    }

    [Fact]
    public void Components_are_a_snapshot_later_updates_do_not_change()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 61f);
        var snapshot = store.Components();

        store.Update(Corsair, "k", "Name", percent: 10f);

        Assert.Equal(61f, Sensor(snapshot.Single(), "/level").Value);
    }

    [Fact]
    public void Level_formats_a_whole_percent_without_a_decimal()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "a", "A", percent: 99f);
        store.Update(Corsair, "b", "B", percent: 61.5f);

        var components = store.Components();

        Assert.Equal("99%", Sensor(components.Single(c => c.Name == "A"), "/level").Formatted);
        Assert.Equal("62%", Sensor(components.Single(c => c.Name == "B"), "/level").Formatted);
    }

    [Fact]
    public void The_provider_extras_carry_the_peripheral_batteries()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "corsair-1b1c-0a3e", "Corsair Virtuoso SE", percent: 61f);
        var provider = new LinuxSensorProvider(peripheralBatteries: store);

        var extras = provider.GetSensorExtras();

        Assert.Contains(extras.Batteries, b => b.Id == "battery/peripheral/corsair-1b1c-0a3e");
    }

    [Fact]
    public void Without_a_store_the_extras_are_unchanged()
    {
        var provider = new LinuxSensorProvider();

        Assert.DoesNotContain(provider.GetSensorExtras().Batteries, b => b.Id.StartsWith(PeripheralBatteryStore.IdPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void A_charging_level_carries_the_charging_word_and_flag_and_unplugging_restores_the_percent()
    {
        var store = new PeripheralBatteryStore();
        store.Update(Corsair, "k", "Name", percent: 1f, charging: true);

        var level = Sensor(Assert.Single(store.Components()), "/level");
        Assert.True(level.Charging);
        Assert.Equal("Charging", level.Formatted);
        Assert.Equal(1f, level.Value);

        store.Update(Corsair, "k", "Name", percent: 99f, charging: false);
        level = Sensor(Assert.Single(store.Components()), "/level");
        Assert.Null(level.Charging);
        Assert.Equal("99%", level.Formatted);
    }
}

public class XboxBatteryIngestTests
{
    private static XboxBatteryIngest Create(PeripheralBatteryStore store, Func<bool>? enabled = null) =>
        new(store, enabled ?? (() => true), BatteryTestLog.Create(out _));

    private static XboxBatterySnapshotPayload Snapshot(params (string Id, int Percent, bool Charging)[] controllers)
    {
        var payload = new XboxBatterySnapshotPayload();
        foreach (var (id, percent, charging) in controllers)
        {
            payload.Controllers.Add(new XboxBatteryEntry { Id = id, Name = "Xbox Wireless Controller", Percent = percent, Charging = charging });
        }
        return payload;
    }

    [Theory]
    [InlineData(40, 100, 40)]
    [InlineData(1, 3, 33)]
    [InlineData(100, 100, 100)]
    [InlineData(150, 100, 100)]
    public void Percent_is_remaining_over_full_charge(int remaining, int full, int expected)
    {
        Assert.Equal(expected, XboxBatteryMapping.Percent(remaining, full));
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData(50, null)]
    [InlineData(50, 0)]
    [InlineData(-1, 100)]
    [InlineData(0, 100)]
    [InlineData(0, 0)]
    public void A_report_without_usable_capacities_is_not_a_reading(int? remaining, int? full)
    {
        Assert.Null(XboxBatteryMapping.Percent(remaining, full));
    }

    [Fact]
    public void Controllers_get_stable_prefixed_ids()
    {
        var store = new PeripheralBatteryStore();

        Create(store).Apply(Snapshot(("a1b2c3d4", 40, true)));

        var component = Assert.Single(store.Components());
        Assert.Equal("battery/peripheral/xbox-a1b2c3d4", component.Id);
        Assert.Equal(40f, component.Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Value);
    }

    [Fact]
    public void A_controller_missing_from_the_next_snapshot_is_marked_off_with_its_last_level()
    {
        var store = new PeripheralBatteryStore();
        var ingest = Create(store);
        ingest.Apply(Snapshot(("a", 40, false), ("b", 70, false)));

        ingest.Apply(Snapshot(("a", 39, false)));

        var components = store.Components();
        var b = components.Single(c => c.Id.EndsWith("xbox-b", StringComparison.Ordinal));
        Assert.True(b.Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Stale);
        Assert.Equal(70f, b.Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Value);
        Assert.False(components.Single(c => c.Id.EndsWith("xbox-a", StringComparison.Ordinal)).Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Stale);
    }

    [Fact]
    public void Clear_drops_every_controller()
    {
        var store = new PeripheralBatteryStore();
        var ingest = Create(store);
        ingest.Apply(Snapshot(("a", 40, false)));

        ingest.Clear();

        Assert.Empty(store.Components());
    }

    [Fact]
    public void With_the_kill_switch_off_a_snapshot_publishes_nothing_and_clears()
    {
        var store = new PeripheralBatteryStore();
        var on = true;
        var ingest = Create(store, () => on);
        ingest.Apply(Snapshot(("a", 40, false)));

        on = false;
        ingest.Apply(Snapshot(("a", 41, false)));

        Assert.Empty(store.Components());
    }

    [Fact]
    public void An_out_of_range_percent_is_dropped()
    {
        var store = new PeripheralBatteryStore();

        Create(store).Apply(Snapshot(("a", 101, false), ("b", -1, false), ("c", 0, false)));

        Assert.Empty(store.Components());
    }
}
