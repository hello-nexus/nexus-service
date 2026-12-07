using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class TrayBatterySnapshotTests
{
    private static PeripheralBatteryReading Reading(string name, float? percent, bool? charging = null, PeripheralBatteryState state = PeripheralBatteryState.Connected) =>
        new(name, percent, charging, state);

    [Fact]
    public void Kill_switch_off_builds_no_rows()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", 99f) }, enabled: false).Rows;

        Assert.Empty(rows);
    }

    [Fact]
    public void No_batteries_gives_title_only_tooltip()
    {
        var rows = TrayBatterySnapshot.Build(new List<PeripheralBatteryReading>(), enabled: true).Rows;

        Assert.Empty(rows);
        Assert.Equal("Nexus", TrayBatterySnapshot.Tooltip(rows));
    }

    [Theory]
    [InlineData(61f, false, "Virtuoso SE  61%")]
    [InlineData(40f, true, "Virtuoso SE  40% +")]
    [InlineData(60.6f, null, "Virtuoso SE  61%")]
    public void Menu_text_shows_percent_and_charging_mark(float percent, bool? charging, string expected)
    {
        var row = Assert.Single(TrayBatterySnapshot.Build(new[] { Reading("Virtuoso SE", percent, charging) }, enabled: true).Rows);

        Assert.Equal(expected, TrayBatterySnapshot.MenuText(row));
    }

    [Theory]
    [InlineData(PeripheralBatteryState.Asleep)]
    [InlineData(PeripheralBatteryState.Off)]
    [InlineData(PeripheralBatteryState.Unavailable)]
    public void Stale_device_keeps_its_menu_row_without_a_percent_and_leaves_the_tooltip(PeripheralBatteryState state)
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", 80f, charging: true, state: state) }, enabled: true).Rows;

        var row = Assert.Single(rows);
        Assert.Null(row.Percent);
        Assert.False(row.Charging);
        Assert.Equal("G915", TrayBatterySnapshot.MenuText(row));
        Assert.Equal("Nexus", TrayBatterySnapshot.Tooltip(rows));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-3f)]
    public void A_zero_reading_is_never_shown(float percent)
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", percent) }, enabled: true).Rows;

        Assert.Null(Assert.Single(rows).Percent);
        Assert.DoesNotContain("0%", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void A_device_with_no_reading_yet_has_no_percent()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", null) }, enabled: true).Rows;

        Assert.Null(Assert.Single(rows).Percent);
    }

    [Fact]
    public void Tooltip_lists_live_devices_one_per_line()
    {
        var rows = TrayBatterySnapshot.Build(new[]
        {
            Reading("Virtuoso SE", 61f),
            Reading("G915", 99f),
            Reading("Xbox Ctrl", 40f, charging: true),
        }, enabled: true).Rows;

        Assert.Equal("Nexus\nVirtuoso SE  61%\nG915  99%\nXbox Ctrl  40% +", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Tooltip_never_passes_the_win32_limit_and_drops_whole_lines()
    {
        var readings = Enumerable.Range(0, 20).Select(i => Reading($"Device number {i}", 50f + i)).ToList();
        var rows = TrayBatterySnapshot.Build(readings, enabled: true).Rows;

        var tip = TrayBatterySnapshot.Tooltip(rows);

        Assert.True(tip.Length <= TrayBatterySnapshot.MaxTipLength);
        Assert.StartsWith("Nexus\nDevice number 0  50%", tip);
        Assert.All(tip.Split('\n').Skip(1), line => Assert.EndsWith("%", line));
    }

    [Fact]
    public void An_oversize_name_is_skipped_and_a_later_short_one_still_fits()
    {
        var rows = TrayBatterySnapshot.Build(new[]
        {
            Reading(new string('x', 200), 50f),
            Reading("G915", 99f),
        }, enabled: true).Rows;

        Assert.Equal("Nexus\nG915  99%", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Store_raises_Changed_only_when_a_reading_actually_changes()
    {
        var store = new PeripheralBatteryStore();
        var raised = 0;
        store.Changed += () => raised++;

        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 61f);
        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 61f);
        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 60f);
        store.MarkState("k", PeripheralBatteryState.Asleep);
        store.RemoveSource(PeripheralBatteryStore.SourceCorsair);

        Assert.Equal(4, raised);
    }
}
