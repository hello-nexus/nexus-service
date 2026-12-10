using System;
using System.Collections.Generic;
using Nexus.Service.Models.Displays;

namespace Nexus.Service.Platform.Displays;

/// <summary>
/// Raised by the PnP notification callbacks on any USB or HID interface
/// arrival or removal, so the touch presence check re-runs when a digitizer
/// drops off the bus instead of waiting for a display change or resume.
/// </summary>
public static class TouchPresenceSignal
{
    public static event Action? Changed;

    public static void Raise()
    {
        try { Changed?.Invoke(); }
        catch { /* a PnP callback must never throw */ }
    }
}

/// <summary>
/// Live touch state of each catalog touch panel: "ok" while its digitizer is
/// enumerated, "missing" once the digitizer has been absent for
/// <see cref="MissingAfter"/> while the panel display stays attached. A panel
/// whose display is not attached has no state (null). Detection only: it
/// reads snapshots and never touches the device.
/// </summary>
public sealed class TouchPresenceTracker
{
    public const string Ok = "ok";
    public const string Missing = "missing";

    /// <summary>A drop must persist this long before it is reported; a resume re-enumeration recovers well inside it.</summary>
    public static readonly TimeSpan MissingAfter = TimeSpan.FromSeconds(30);

    private sealed class Entry
    {
        public DateTime? AbsentSinceUtc;
        public string State = Ok;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byFamily = new(StringComparer.Ordinal);

    /// <summary>"ok" or "missing" for a catalog family, null when its panel display is not attached or not yet observed.</summary>
    public string? StateFor(string family)
    {
        lock (_gate) return _byFamily.TryGetValue(family, out var entry) ? entry.State : null;
    }

    /// <summary>True when the last observation saw a catalog touch panel display attached.</summary>
    public bool HasAttachedPanel()
    {
        lock (_gate) return _byFamily.Count > 0;
    }

    /// <summary>
    /// Folds one snapshot in. Returns the families whose reported state
    /// changed, and how long until a pending absence would turn "missing"
    /// (null when nothing is pending). A null snapshot (no helper) changes nothing.
    /// </summary>
    public (IReadOnlyList<string> Changed, TimeSpan? RecheckAfter) Observe(TouchMapSnapshot? snapshot, DateTime nowUtc)
    {
        if (snapshot is null) return (Array.Empty<string>(), null);
        var presence = TouchMappingDecision.PanelDigitizerPresence(snapshot);
        var changed = new List<string>();
        TimeSpan? recheck = null;
        lock (_gate)
        {
            foreach (var family in new List<string>(_byFamily.Keys))
            {
                if (presence.ContainsKey(family)) continue;
                _byFamily.Remove(family);
                changed.Add(family);
            }
            foreach (var (family, present) in presence)
            {
                var isNew = !_byFamily.TryGetValue(family, out var entry);
                entry ??= _byFamily[family] = new Entry();
                var before = isNew ? null : entry.State;
                if (present)
                {
                    entry.AbsentSinceUtc = null;
                    entry.State = Ok;
                }
                else
                {
                    entry.AbsentSinceUtc ??= nowUtc;
                    var remaining = MissingAfter - (nowUtc - entry.AbsentSinceUtc.Value);
                    if (remaining <= TimeSpan.Zero)
                    {
                        entry.State = Missing;
                    }
                    else
                    {
                        entry.State = Ok;
                        if (recheck is null || remaining < recheck) recheck = remaining;
                    }
                }
                if (before != entry.State) changed.Add(family);
            }
        }
        return (changed, recheck);
    }
}
