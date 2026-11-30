using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;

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

    /// <summary>Ends the online streak of every serial that is not in <paramref name="present"/>.</summary>
    internal void PruneOnlineExcept(ISet<string> present)
    {
        foreach (var key in _onlineSince.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _onlineSince.Remove(key);
        }
    }

    /// <summary>How long a serial must stay off both adb and USB before its backoff is forgotten.</summary>
    internal static readonly TimeSpan GoneConfirm = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, TimeSpan> _goneSince = new(StringComparer.Ordinal);

    /// <summary>
    /// Reports the serial absent from adb and USB. True once that has held for
    /// <see cref="GoneConfirm"/> outside the service's own cycle window, where a slow
    /// re-enumeration of our own reset looks the same.
    /// </summary>
    internal bool NoteGone(string serial, TimeSpan now, bool inOwnCycleWindow)
    {
        if (inOwnCycleWindow)
        {
            _goneSince.Remove(serial);
            return false;
        }
        if (!_goneSince.TryGetValue(serial, out var since))
        {
            _goneSince[serial] = now;
            return false;
        }
        return now - since >= GoneConfirm;
    }

    /// <summary>The serial is visible on adb or USB again.</summary>
    internal void NoteNotGone(string serial) => _goneSince.Remove(serial);

    /// <summary>Serials with a standing backoff.</summary>
    internal IReadOnlyCollection<string> TrackedSerials => _cycles.Keys.ToList();

    /// <summary>Forgets the serial's backoff: the unit was physically reseated or left the bus.</summary>
    internal void Clear(string serial)
    {
        _cycles.Remove(serial);
        _lastCycle.Remove(serial);
        _loggedAtCycle.Remove(serial);
        _goneSince.Remove(serial);
    }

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
    internal const int CoolerVendorId = QSeriesCoolerProtocol.VendorId;

    /// <summary>Longest gap between a removal and the arrival that completes a PID switch.</summary>
    internal static readonly TimeSpan PairWindow = TimeSpan.FromSeconds(5);

    /// <summary>How long after a switch a transport id change is attributed to it.</summary>
    internal static readonly TimeSpan AttributionWindow = TimeSpan.FromSeconds(60);

    /// <summary>A cooler event this close before the switch means the hub was disturbed.</summary>
    internal static readonly TimeSpan CoolerQuietLead = TimeSpan.FromSeconds(15);

    private static readonly Regex LinkPattern = new(
        @"VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})#(?<serial>[^#]*)#",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Longest gap between a removal and a same-PID arrival still read as one reseat; covers
    /// <see cref="QSeriesCycleBackoff.GoneConfirm"/> plus a poll so a slow unplug clears the backoff.</summary>
    internal static readonly TimeSpan ReseatPairWindow = TimeSpan.FromSeconds(60);

    /// <summary>Events this soon after the service's own port cycle are its own doing, not a reseat.</summary>
    internal static readonly TimeSpan OwnCycleWindow = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private DateTimeOffset? _lastOwnCycle;
    private DateTimeOffset? _hubBounceAt;
    private readonly Dictionary<string, DateTimeOffset> _reseatAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _reseatConsumed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Pid, DateTimeOffset At, bool Own)> _lastRemoval = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int From, int To, DateTimeOffset At)> _lastSwitch = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastCoolerEvent;
    private (int Pid, DateTimeOffset At, bool Own)? _coolerRemoval;

    /// <summary>A reseat or hub bounce older than this is no evidence about the current fault.</summary>
    internal static readonly TimeSpan ReseatMaxAge = TimeSpan.FromMinutes(10);

    private static bool IsQSeriesCoolerPid(int pid) => pid == QSeriesCoolerProtocol.Q60ProductId || pid == QSeriesCoolerProtocol.Q80ProductId;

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
                if (!IsQSeriesCoolerPid(pid)) return;
                if (!arrival)
                {
                    _coolerRemoval = (pid, now, IsOwn(now));
                }
                else if (_coolerRemoval is { } gone
                    && gone.Pid == pid
                    && !gone.Own
                    && !IsOwn(now)
                    && now - gone.At <= ReseatPairWindow)
                {
                    _hubBounceAt = now;
                    _coolerRemoval = null;
                }
                return;
            }
            if (vid != PanelVendorId || serial.Length == 0) return;

            if (!arrival)
            {
                // A later removal is a new event the earlier switch does not explain.
                _lastSwitch.Remove(serial);
                _lastRemoval[serial] = (pid, now, IsOwn(now));
                return;
            }
            var hadRemoval = _lastRemoval.TryGetValue(serial, out var removed);
            if (hadRemoval
                && now - removed.At <= PairWindow
                && removed.Pid != pid)
            {
                _lastSwitch[serial] = (removed.Pid, pid, now);
            }
            else
            {
                _lastSwitch.Remove(serial);
                if (hadRemoval && removed.Pid == pid && now - removed.At <= ReseatPairWindow && !removed.Own && !IsOwn(now))
                {
                    _reseatAt[serial] = now;
                }
            }
        }
    }

    /// <summary>The service cycled a port itself; the removals and arrivals it causes are not a reseat.</summary>
    internal void NoteOwnCycle(DateTimeOffset now)
    {
        lock (_gate) { _lastOwnCycle = now; }
    }

    internal bool InOwnCycleWindow(DateTimeOffset now)
    {
        lock (_gate) { return IsOwn(now); }
    }

    private bool IsOwn(DateTimeOffset now) => _lastOwnCycle is { } own && now - own <= OwnCycleWindow;

    /// <summary>
    /// True once per physical reseat of <paramref name="serial"/>: a removal then same-PID arrival, or a
    /// removal then arrival of the Q-series cooler on the same hub, none of it within
    /// <see cref="OwnCycleWindow"/> of the service's own cycle, newer than <paramref name="notBefore"/>
    /// (the serial's last recorded cycle) and no older than <see cref="ReseatMaxAge"/>.
    /// </summary>
    internal bool TakeReseat(string serial, DateTimeOffset notBefore, DateTimeOffset now)
    {
        lock (_gate)
        {
            _reseatAt.TryGetValue(serial, out var own);
            // The cooler event carries no link to a panel, so a hub bounce counts for this
            // panel only when its own removal fell in the same window.
            var bounceAt = _hubBounceAt is { } bounce
                && _lastRemoval.TryGetValue(serial, out var removed)
                && !removed.Own
                && (bounce - removed.At).Duration() <= ReseatPairWindow
                    ? bounce
                    : default;
            var latest = bounceAt > own ? bounceAt : own;
            if (latest == default || latest <= notBefore || now - latest > ReseatMaxAge) return false;
            if (_reseatConsumed.TryGetValue(serial, out var done) && done >= latest) return false;
            _reseatConsumed[serial] = latest;
            return true;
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
