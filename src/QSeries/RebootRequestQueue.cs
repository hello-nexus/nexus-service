using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Platform;

namespace Nexus.Service.QSeries;

/// <summary>
/// Reboots queued for the watcher's tick thread. The user Restart panel request names no panel and any panel
/// takes it; a post-install request names the installed panel. They are kept apart so one never replaces the
/// other, and a request stays queued until its own panel's pass or its window ends. A panel taking its own
/// post-install request also clears a pending any-panel request, since one reboot satisfies both. Stamped rather than a
/// bare flag: a factory reset drops the panel off adb, so an unconsumed request would otherwise latch and
/// reboot the panel unprompted whenever it next attaches.
/// </summary>
internal sealed class RebootRequestQueue
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private (DateTimeOffset At, string Reason)? _anyPanel;
    private readonly Dictionary<string, (DateTimeOffset At, string Reason)> _byPanel = new(StringComparer.Ordinal);

    public void Add(string? serial, string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (serial is null) _anyPanel = (now, reason);
            else _byPanel[serial] = (now, reason);
        }
    }

    /// <summary>Takes the request for <paramref name="deviceSerial"/> (a panel-specific one first), dropping expired ones.</summary>
    public bool TryTake(string deviceSerial, DateTimeOffset now, Func<string, string, bool> sameTransport, out string reason)
    {
        reason = "";
        lock (_gate)
        {
            if (_anyPanel is { } any && Expired(any.At, now))
            {
                ServiceLog.Info($"[qseries-port-watcher] discarding a reboot request queued {(now - any.At).TotalSeconds:F0}s ago");
                _anyPanel = null;
            }
            foreach (var key in _byPanel.Where(kv => Expired(kv.Value.At, now)).Select(kv => kv.Key).ToList())
            {
                ServiceLog.Info($"[qseries-port-watcher] discarding a reboot request for a panel queued {(now - _byPanel[key].At).TotalSeconds:F0}s ago");
                _byPanel.Remove(key);
            }
            var match = _byPanel.Keys.FirstOrDefault(k => sameTransport(k, deviceSerial));
            if (match is not null)
            {
                reason = _byPanel[match].Reason;
                _byPanel.Remove(match);
                // One reboot satisfies a pending user restart too; leaving it would reboot the panel again on reattach.
                _anyPanel = null;
                return true;
            }
            if (_anyPanel is { } pending)
            {
                reason = pending.Reason;
                _anyPanel = null;
                return true;
            }
            return false;
        }
    }

    private static bool Expired(DateTimeOffset at, DateTimeOffset now) => now - at > Window;
}
