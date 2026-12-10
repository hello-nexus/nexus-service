using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>One tray row. A null <see cref="Percent"/> means no trustworthy reading (never shown as zero).</summary>
public sealed class TrayBatteryRow
{
    public string Name { get; set; } = "";
    public int? Percent { get; set; }
    public bool Charging { get; set; }

    /// <summary>True when <see cref="Percent"/> is the nominal value of a coarse step, shown with a tilde.</summary>
    public bool Coarse { get; set; }

    /// <summary>Asleep, off or unavailable, shown as a word in place of a reading; null while connected.</summary>
    public PeripheralBatteryState? Away { get; set; }
}

/// <summary>Service-to-helper push (batteries.snapshot) feeding the Windows tray tooltip and Batteries submenu.</summary>
public sealed class TrayBatteriesPayload
{
    public List<TrayBatteryRow> Rows { get; set; } = new();

    /// <summary>True when both carry the same rows in the same order.</summary>
    public bool SameAs(TrayBatteriesPayload? other)
    {
        if (other is null || other.Rows.Count != Rows.Count)
        {
            return false;
        }
        for (var i = 0; i < Rows.Count; i++)
        {
            var a = Rows[i];
            var b = other.Rows[i];
            if (a.Name != b.Name || a.Percent != b.Percent || a.Charging != b.Charging || a.Coarse != b.Coarse || a.Away != b.Away)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Single-flight latest-value sender for the tray battery payload. Signals can arrive from several reader threads;
/// one send runs at a time and the payload is rebuilt before each, so the last send to complete always carries the
/// current state. A payload equal to the last one sent is skipped unless the signal forces it (a helper connecting).
/// </summary>
public sealed class TrayBatteryPublisher
{
    private readonly Func<TrayBatteriesPayload> _build;
    private readonly Func<TrayBatteriesPayload, Task> _send;
    private readonly object _gate = new();
    private bool _sending;
    private bool _again;
    private bool _force;
    private TrayBatteriesPayload? _last;

    public TrayBatteryPublisher(Func<TrayBatteriesPayload> build, Func<TrayBatteriesPayload, Task> send)
    {
        _build = build;
        _send = send;
    }

    public void Signal(bool force = false)
    {
        lock (_gate)
        {
            _force |= force;
            if (_sending)
            {
                _again = true;
                return;
            }
            _sending = true;
        }
        _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (true)
        {
            // Cleared before the build, so a signal that lands during it schedules another pass.
            bool force;
            lock (_gate)
            {
                _again = false;
                force = _force;
                _force = false;
            }
            TrayBatteriesPayload? toSend = null;
            try
            {
                var payload = _build();
                bool differs;
                lock (_gate)
                {
                    differs = !payload.SameAs(_last);
                }
                if (force || differs)
                {
                    toSend = payload;
                }
            }
            catch (Exception)
            {
                // A build failure skips this pass; the next signal retries.
            }
            if (toSend is not null)
            {
                var sent = false;
                try
                {
                    await _send(toSend).ConfigureAwait(false);
                    sent = true;
                }
                catch (Exception)
                {
                    // Best-effort; the unchanged last-sent payload lets the next signal retry.
                }
                lock (_gate)
                {
                    if (sent)
                    {
                        _last = toSend;
                    }
                    else
                    {
                        _force |= force;
                    }
                }
            }
            lock (_gate)
            {
                if (!_again)
                {
                    _sending = false;
                    return;
                }
            }
        }
    }
}

/// <summary>Builds and formats the tray battery text: device names, numbers and the localized charging word.</summary>
public static class TrayBatterySnapshot
{
    public const string Type = "batteries.snapshot";

    /// <summary>Longest tooltip the Win32 NOTIFYICONDATA.szTip buffer takes, leaving room for its terminator.</summary>
    public const int MaxTipLength = 127;

    private const string TipTitle = "Nexus";

    /// <summary>
    /// Rows for the helper. Empty when the kill switch is off. A device that is asleep, off or unavailable keeps its
    /// row but carries no percent, so the tray never shows a stale or zero value. A charging device carries no percent either.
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
            var connected = r.State == PeripheralBatteryState.Connected;
            // The percent may not reflect the cell while charging, so the row shows the charging word instead.
            var charging = connected && r.Charging == true;
            var live = connected && !charging && r.Percent is > 0f;
            payload.Rows.Add(new TrayBatteryRow
            {
                Name = r.Name,
                Percent = live ? (int)Math.Clamp(MathF.Round(r.Percent!.Value), 1f, 100f) : null,
                Charging = charging,
                Coarse = live && r.Level is not null,
                Away = connected ? null : r.State,
            });
        }
        return payload;
    }

    /// <summary>Submenu item text: name and percent, or name and the state or charging word, or just the name when there is none.</summary>
    public static string MenuText(TrayBatteryRow row) =>
        row.Away is { } away
            ? $"{row.Name}  {PeripheralBatteryStore.StateText(away)}"
            : row.Charging
                ? $"{row.Name}  {PeripheralBatteryStore.ChargingText()}"
                : row.Percent is { } p
                    ? $"{row.Name}  {(row.Coarse ? "~" : "")}{p.ToString(CultureInfo.InvariantCulture)}%"
                    : row.Name;

    /// <summary>
    /// Tooltip: the title, then a line per connected device with a percent or charging, then a line per device that is
    /// not connected. Whole lines are dropped, never cut mid-row, once the Win32 limit would be passed.
    /// </summary>
    public static string Tooltip(IReadOnlyList<TrayBatteryRow> rows)
    {
        var sb = new StringBuilder(TipTitle);
        // Connected rows first, so a list of sleeping devices never pushes a live reading past the limit.
        foreach (var row in rows.Where(r => r.Away is null).Concat(rows.Where(r => r.Away is not null)))
        {
            if (row.Percent is null && !row.Charging && row.Away is null)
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
