using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nexus.Service.QSeries;

/// <summary>
/// Spacing for hub port cycles shared by the offline and absent-from-adb recovery
/// paths. A cycle that "succeeds" (the panel is back on adb seconds later) while the
/// fault keeps recurring is not cured by cycling, and every cycle re-enumerates MTP,
/// which makes Windows open an Explorer window. The first cycle stays immediate.
/// Times are a monotonic clock reading supplied by the caller.
/// </summary>
internal sealed class QSeriesCycleBackoff
{
    internal static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(8),
        TimeSpan.FromMinutes(16),
        TimeSpan.FromMinutes(30),
    ];

    /// <summary>Continuous time online after which the backoff is forgotten.</summary>
    internal static readonly TimeSpan HealthyReset = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, int> _cycles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _lastCycle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _onlineSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _loggedAtCycle = new(StringComparer.Ordinal);

    /// <summary>Minimum gap before the next cycle, given cycles since the last healthy period.</summary>
    internal static TimeSpan DelayAfter(int cyclesSinceHealthy) =>
        cyclesSinceHealthy <= 0
            ? TimeSpan.Zero
            : Delays[Math.Min(cyclesSinceHealthy, Delays.Length) - 1];

    internal int CyclesSinceHealthy(string serial) => _cycles.GetValueOrDefault(serial);

    /// <summary>Time left before another cycle is allowed; zero when none is owed.</summary>
    internal TimeSpan Remaining(string serial, TimeSpan now)
    {
        if (!_cycles.TryGetValue(serial, out var n) || !_lastCycle.TryGetValue(serial, out var last))
        {
            return TimeSpan.Zero;
        }
        var left = DelayAfter(n) - (now - last);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>True the first time a given suppressed cycle count is reported, so the log carries one line per step.</summary>
    internal bool ShouldLogSuppression(string serial)
    {
        var n = CyclesSinceHealthy(serial);
        if (_loggedAtCycle.GetValueOrDefault(serial) == n) return false;
        _loggedAtCycle[serial] = n;
        return true;
    }

    /// <summary>Records a cycle. A forced (user Repair) cycle restarts the count at one.</summary>
    internal int RecordCycle(string serial, TimeSpan now, bool forced)
    {
        var n = forced ? 1 : _cycles.GetValueOrDefault(serial) + 1;
        _cycles[serial] = n;
        _lastCycle[serial] = now;
        return n;
    }

    /// <summary>Notes the serial online; returns true when this clears a standing backoff.</summary>
    internal bool NoteOnline(string serial, TimeSpan now)
    {
        if (!_onlineSince.TryGetValue(serial, out var since))
        {
            _onlineSince[serial] = now;
            return false;
        }
        if (now - since < HealthyReset) return false;
        _lastCycle.Remove(serial);
        _loggedAtCycle.Remove(serial);
        return _cycles.Remove(serial);
    }

    /// <summary>The serial is offline, invisible or gone: its online streak is over.</summary>
    internal void NoteNotOnline(string serial) => _onlineSince.Remove(serial);

}

/// <summary>
/// Tells a panel-initiated USB function switch from a physical reseat. The panel's own
/// Android side rebinds its gadget (serial stays, PID changes, e.g. the adb composite to
/// the RNDIS one) and the adb transport id changes afterwards, which looks like a reseat
/// but rebuilds USB-FFS by itself. A reseat of the unit's hub also drops the cooler on the
/// same hub, so any cooler event near the switch disqualifies it.
/// </summary>
internal sealed class QSeriesUsbSwitchTracker
{
    internal static readonly QSeriesUsbSwitchTracker Shared = new();

    internal const int PanelVendorId = 0x0E8D;
    internal const int CoolerVendorId = 0x3402;

    /// <summary>Longest gap between a removal and the arrival that completes a PID switch.</summary>
    internal static readonly TimeSpan PairWindow = TimeSpan.FromSeconds(5);

    /// <summary>How long after a switch a transport id change is attributed to it.</summary>
    internal static readonly TimeSpan AttributionWindow = TimeSpan.FromSeconds(60);

    /// <summary>A cooler event this close before the switch means the hub was disturbed.</summary>
    internal static readonly TimeSpan CoolerQuietLead = TimeSpan.FromSeconds(15);

    private static readonly Regex LinkPattern = new(
        @"VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})#(?<serial>[^#]*)#",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly Dictionary<string, (int Pid, DateTimeOffset At)> _lastRemoval = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int From, int To, DateTimeOffset At)> _lastSwitch = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastCoolerEvent;

    /// <summary>Feeds one PnP USB interface event (<paramref name="link"/> is its symbolic link).</summary>
    internal void Observe(bool arrival, string link, DateTimeOffset now)
    {
        var m = LinkPattern.Match(link);
        if (!m.Success) return;
        var vid = int.Parse(m.Groups["vid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var pid = int.Parse(m.Groups["pid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var serial = m.Groups["serial"].Value;

        lock (_gate)
        {
            if (vid == CoolerVendorId)
            {
                _lastCoolerEvent = now;
                return;
            }
            if (vid != PanelVendorId || serial.Length == 0) return;

            if (!arrival)
            {
                // A later removal is a new event the earlier switch does not explain.
                _lastSwitch.Remove(serial);
                _lastRemoval[serial] = (pid, now);
                return;
            }
            if (_lastRemoval.TryGetValue(serial, out var removed)
                && now - removed.At <= PairWindow
                && removed.Pid != pid)
            {
                _lastSwitch[serial] = (removed.Pid, pid, now);
            }
            else
            {
                _lastSwitch.Remove(serial);
            }
        }
    }

    /// <summary>
    /// True when <paramref name="serial"/> switched PID within <see cref="AttributionWindow"/>
    /// of <paramref name="now"/> with the cooler untouched; <paramref name="detail"/> names the switch for the log.
    /// A switch explains one transport change, so a true result consumes it.
    /// </summary>
    internal bool TryGetPanelInitiatedSwitch(string serial, DateTimeOffset now, out string detail)
    {
        detail = "";
        lock (_gate)
        {
            if (!_lastSwitch.TryGetValue(serial, out var sw)) return false;
            if (now - sw.At > AttributionWindow) return false;
            if (_lastCoolerEvent is { } cooler && cooler >= sw.At - CoolerQuietLead) return false;
            _lastSwitch.Remove(serial);
            detail = $"PID {sw.From:X4} -> {sw.To:X4} {(now - sw.At).TotalSeconds:F0}s ago with the cooler untouched";
            return true;
        }
    }
}
