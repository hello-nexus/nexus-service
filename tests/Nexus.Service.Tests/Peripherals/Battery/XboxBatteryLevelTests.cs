using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

// Reads or sets the process-wide UI language, so it never runs beside another test that does.
[Collection("ServiceTextGlobal")]
public class XboxBatteryLevelTests
{
    // 100, 700 and 1000 of 1000 are the capacities Windows reported for a pad over a dongle (HeyOkay/HaloBattery issue 596).
    [Theory]
    [InlineData(100, 1000, 0, "Critical", 20)]
    [InlineData(400, 1000, 1, "Low", 55)]
    [InlineData(700, 1000, 2, "Medium", 85)]
    [InlineData(1000, 1000, 3, "Full", 100)]
    [InlineData(50, 500, 0, "Critical", 20)]
    [InlineData(430, 1000, 1, "Low", 55)]
    [InlineData(900, 1000, 3, "Full", 100)]
    public void Scaled_report_lands_in_its_step(int remaining, int full, int level, string label, int nominal)
    {
        var percent = XboxBatteryMapping.Percent(remaining, full)!.Value;
        Assert.Equal(level, XboxBatteryMapping.Level(percent));
        Assert.Equal(label, XboxBatteryMapping.LevelLabel(level));
        Assert.Equal(nominal, XboxBatteryMapping.NominalPercent(level));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_step_is_its_own_nominal_percent_band(int level)
    {
        Assert.Equal(level, XboxBatteryMapping.Level(XboxBatteryMapping.NominalPercent(level)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void Exact_readings_have_no_label(int level)
    {
        Assert.Null(XboxBatteryMapping.LevelLabel(level));
    }

    [Fact]
    public void Default_entry_is_exact()
    {
        Assert.Equal(-1, new XboxBatteryEntry().Level);
    }

    [Fact]
    public void Coarse_entry_publishes_the_word_and_the_nominal_percent()
    {
        var store = new PeripheralBatteryStore();
        var ingest = new XboxBatteryIngest(store, () => true, BatteryTestLog.Create(out _));
        var payload = new XboxBatterySnapshotPayload();
        payload.Controllers.Add(new XboxBatteryEntry { Id = "ab12cd34", Name = "Xbox Wireless Controller", Percent = 20, Level = 0 });
        ingest.Apply(payload);

        var sensor = store.Components().Single().Sensors.Single(s => s.Name == "Charge Level");
        Assert.Equal("Critical", sensor.Formatted);
        Assert.Equal(20f, sensor.Value);
        Assert.True(sensor.Coarse);
        var reading = store.Readings().Single();
        Assert.Equal("Critical", reading.Level);
    }

    [Fact]
    public void Coarse_word_follows_the_service_language()
    {
        Nexus.Service.Localization.ServiceText.UseLanguageSource(() => "de");
        try
        {
            var store = new PeripheralBatteryStore();
            store.Update(PeripheralBatteryStore.SourceXbox, "xbox-ab", "Xbox", percent: 55f, level: "Low");
            Assert.Equal("Niedrig", store.Components().Single().Sensors.Single(s => s.Name == "Charge Level").Formatted);
        }
        finally
        {
            Nexus.Service.Localization.ServiceText.UseLanguageSource(null);
        }
    }

    [Theory]
    [InlineData(true, "en", "Xbox Level below 30% (now Low)")]
    [InlineData(true, "de", "Xbox Level unter 30% (jetzt Niedrig)")]
    [InlineData(false, "en", "Xbox Level below 30% (now 55%)")]
    public void Alert_text_names_the_step_for_a_coarse_sensor(bool coarse, string language, string expected)
    {
        var rule = new Nexus.Service.Persistence.SensorAlertRule { Low = 30, RaiseAfterSeconds = 0, Sensor = new Nexus.Service.Persistence.SensorRef { Name = "Xbox Level", Type = "Level" } };
        Assert.Equal(expected, Nexus.Service.Diagnostics.Alerts.SensorAlertText.Describe(rule, "below", 55, "%", false, "", language, coarse));
    }

    [Fact]
    public void Exact_entry_keeps_the_percent_text()
    {
        var store = new PeripheralBatteryStore();
        store.Update(PeripheralBatteryStore.SourceLogitech, "k", "Mouse", percent: 63f);
        var sensor = store.Components().Single().Sensors.Single(s => s.Name == "Charge Level");
        Assert.Equal("63%", sensor.Formatted);
        Assert.Null(sensor.Coarse);
    }

    [Fact]
    public void Tray_marks_a_coarse_row_with_a_tilde()
    {
        var rows = TrayBatterySnapshot.Build(
            new[] { new PeripheralBatteryReading("Xbox", 70f, false, PeripheralBatteryState.Connected, "Medium") },
            true).Rows;
        Assert.True(rows[0].Coarse);
        Assert.Equal("Xbox  ~70%", TrayBatterySnapshot.MenuText(rows[0]));
    }

    [Fact]
    public void Raw_report_is_logged_once_per_change()
    {
        var store = new PeripheralBatteryStore();
        var log = BatteryTestLog.Create(out var dir);
        var ingest = new XboxBatteryIngest(store, () => true, log);
        XboxBatterySnapshotPayload Snapshot(int remaining) => new()
        {
            Controllers =
            {
                new XboxBatteryEntry
                {
                    Id = "ab12cd34", Name = "Xbox Wireless Controller", Percent = 10, Level = 0,
                    RemainingMilliwattHours = remaining, FullChargeMilliwattHours = 1000, Status = "Discharging",
                    Wireless = true, VendorId = 0x045E, ProductId = 0x0B12,
                },
            },
        };
        ingest.Apply(Snapshot(100));
        ingest.Apply(Snapshot(100));
        ingest.Apply(Snapshot(700));

        var lines = System.IO.File.ReadAllLines(System.IO.Path.Combine(dir, PeripheralBatteryLog.FileName))
            .Where(l => l.Contains("raw report")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("remaining=100mWh full=1000mWh status=Discharging link=wireless vid=045E pid=0B12 level=0", lines[0]);
        Assert.Contains("remaining=700mWh", lines[1]);
    }

    [Fact]
    public void Source_and_matched_node_are_logged_and_pruned_on_removal()
    {
        var store = new PeripheralBatteryStore();
        var log = BatteryTestLog.Create(out var dir);
        var ingest = new XboxBatteryIngest(store, () => true, log);
        var entry = new XboxBatteryEntry
        {
            Id = "ab12cd34", Name = "Xbox Wireless Controller", Percent = 63, Level = -1, Source = "bluetooth-container",
            BluetoothPercent = 63, BluetoothNode = @"BTHLE\DEV_********2233\7&1",
        };
        var one = new XboxBatterySnapshotPayload { Controllers = { entry } };
        ingest.Apply(one);
        ingest.Apply(new XboxBatterySnapshotPayload());
        ingest.Apply(one);

        var lines = System.IO.File.ReadAllLines(System.IO.Path.Combine(dir, PeripheralBatteryLog.FileName))
            .Where(l => l.Contains("raw report")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("source=bluetooth-container", lines[0]);
        Assert.Contains("bluetoothBattery=63", lines[0]);
        Assert.Contains(@"bluetoothNode=BTHLE\DEV_********2233\7&1", lines[0]);
        Assert.Equal("63%", store.Components().Single().Sensors.Single(s => s.Name == "Charge Level").Formatted);
    }
}
