using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>One tray row. A null <see cref="Percent"/> means no trustworthy reading (never shown as zero).</summary>
public sealed class TrayBatteryRow
{
    public string Name { get; set; } = "";
    public int? Percent { get; set; }
    public bool Charging { get; set; }
}

/// <summary>Service-to-helper push (batteries.snapshot) feeding the Windows tray tooltip and Batteries submenu.</summary>
public sealed class TrayBatteriesPayload
{
    public List<TrayBatteryRow> Rows { get; set; } = new();
}

/// <summary>Builds and formats the tray battery text. English-free: device names, numbers and a charging mark.</summary>
public static class TrayBatterySnapshot
{
    public const string Type = "batteries.snapshot";

    /// <summary>Win32 NOTIFYICONDATA.szTip holds 128 UTF-16 units including the terminator.</summary>
    public const int MaxTipLength = 127;

    private const string TipTitle = "Nexus";

    /// <summary>
    /// Rows for the helper. Empty when the kill switch is off. A device that is asleep, off or unavailable keeps its
    /// row but carries no percent, so the tray never shows a stale or zero value.
    /// </summary>
    public static TrayBatteriesPayload Build(IReadOnlyList<PeripheralBatteryReading> readings, bool enabled)
    {
        var payload = new TrayBatteriesPayload();
        if (!enabled)
        {
            return payload;
        }
        foreach (var r in readings)
        {
            var live = r.State == PeripheralBatteryState.Connected && r.Percent is > 0f;
            payload.Rows.Add(new TrayBatteryRow
            {
                Name = r.Name,
                Percent = live ? (int)Math.Clamp(MathF.Round(r.Percent!.Value), 1f, 100f) : null,
                Charging = live && r.Charging == true,
            });
        }
        return payload;
    }

    /// <summary>Submenu item text: "Name 61%", "Name 61% +", or just the name when there is no percent.</summary>
    public static string MenuText(TrayBatteryRow row) =>
        row.Percent is { } p
            ? $"{row.Name}  {p.ToString(CultureInfo.InvariantCulture)}%{(row.Charging ? " +" : "")}"
            : row.Name;

    /// <summary>
    /// Tooltip: the title, then one line per device with a percent. Whole lines are dropped, never cut mid-row, once
    /// the Win32 limit would be passed. With no live rows it is the title alone.
    /// </summary>
    public static string Tooltip(IReadOnlyList<TrayBatteryRow> rows)
    {
        var sb = new StringBuilder(TipTitle);
        foreach (var row in rows)
        {
            if (row.Percent is null)
            {
                continue;
            }
            var line = "\n" + MenuText(row);
            if (sb.Length + line.Length > MaxTipLength)
            {
                continue;
            }
            sb.Append(line);
        }
        return sb.ToString();
    }
}
