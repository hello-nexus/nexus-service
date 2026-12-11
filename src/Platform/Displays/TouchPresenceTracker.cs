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
/// Live touch state of each reportable catalog touch panel: "ok" while its
/// digitizer is enumerated, "missing" once the digitizer has been absent for
/// <see cref="MissingAfter"/> while the panel display stays attached. No
/// state (null) while the panel display is not attached, the helper is gone,
/// or absence cannot be judged. Detection only: it reads snapshots and never
/// touches the device. Times are monotonic readings that count suspended time.
/// </summary>
public sealed class TouchPresenceTracker
{
    public const string Ok = "ok";
    public const string Missing = "missing";

    /// <summary>A drop must persist this long before it is reported; a resume re-enumeration recovers well inside it.</summary>
    public static readonly TimeSpan MissingAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Longest silence between observations of a pending absence. Rechecks are
    /// armed within <see cref="MissingAfter"/>, so a longer gap means the host
    /// slept or stalled and the absence window starts over.
    /// </summary>
    public static readonly TimeSpan MaxObserveGap = TimeSpan.FromSeconds(45);

    private sealed class Entry
    {
        public TimeSpan? AbsentSince;
        public TimeSpan LastObserved;
        public string? State;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byFamily = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportable;

    /// <summary>reportableFamilies: the catalog families a device handler surfaces the state for; others are not tracked.</summary>
    public TouchPresenceTracker(IEnumerable<string>? reportableFamilies = null)
    {
        _reportable = new HashSet<string>(reportableFamilies ?? new[] { "y70" }, StringComparer.Ordinal);
    }

    /// <summary>"ok" or "missing" for a catalog family, null when its panel display is not attached or not yet judged.</summary>
    public string? StateFor(string family)
    {
        lock (_gate) return _byFamily.TryGetValue(family, out var entry) ? entry.State : null;
    }

    /// <summary>True when the last observation saw a reportable touch panel display attached.</summary>
    public bool HasAttachedPanel()
    {
        lock (_gate) return _byFamily.Count > 0;
    }

    /// <summary>Drops every pending absence (resume, helper reconnect): a fresh full window must elapse. Reported states stay.</summary>
    public void ResetPending()
    {
        lock (_gate)
        {
            foreach (var entry in _byFamily.Values) entry.AbsentSince = null;
        }
    }

    /// <summary>Forgets everything (helper gone, so nothing can be judged). Returns the families that had a reported state.</summary>
    public IReadOnlyList<string> Clear()
    {
        lock (_gate)
        {
            var changed = new List<string>();
            foreach (var (family, entry) in _byFamily)
            {
                if (entry.State is not null) changed.Add(family);
            }
            _byFamily.Clear();
            return changed;
        }
    }

    /// <summary>
    /// Folds one snapshot, read at <paramref name="now"/>, in. Returns the
    /// families whose reported state changed, and how long until a pending
    /// absence would turn "missing" (null when nothing is pending). A null
    /// snapshot with no helper connected clears the state; a null snapshot
    /// while a helper is connected is a failed query and changes nothing.
    /// </summary>
    public (IReadOnlyList<string> Changed, TimeSpan? RecheckAfter) Observe(TouchMapSnapshot? snapshot, TimeSpan now, bool helperConnected)
    {
        if (snapshot is null) return (helperConnected ? Array.Empty<string>() : Clear(), null);
        var presence = TouchMappingDecision.PanelDigitizerPresence(snapshot);
        var changed = new List<string>();
        TimeSpan? recheck = null;
        lock (_gate)
        {
            foreach (var family in new List<string>(_byFamily.Keys))
            {
                if (presence.ContainsKey(family)) continue;
                if (_byFamily[family].State is not null) changed.Add(family);
                _byFamily.Remove(family);
            }
            foreach (var (family, present) in presence)
            {
                if (!_reportable.Contains(family)) continue;
                if (!_byFamily.TryGetValue(family, out var entry)) entry = _byFamily[family] = new Entry();
                var before = entry.State;
                var gapped = now - entry.LastObserved > MaxObserveGap;
                entry.LastObserved = now;
                if (present is null)
                {
                    // Cannot judge: keep the reported state, never accrue absence.
                    entry.AbsentSince = null;
                }
                else if (present == true)
                {
                    entry.AbsentSince = null;
                    entry.State = Ok;
                }
                else
                {
                    if (entry.AbsentSince is null || gapped) entry.AbsentSince = now;
                    var remaining = MissingAfter - (now - entry.AbsentSince.Value);
                    if (remaining <= TimeSpan.Zero)
                    {
                        entry.State = Missing;
                    }
                    else
                    {
                        entry.State ??= Ok;
                        if (recheck is null || remaining < recheck) recheck = remaining;
                    }
                }
                if (before != entry.State) changed.Add(family);
            }
        }
        return (changed, recheck);
    }
}

/// <summary>
/// Retry schedule for a failed snapshot query: only while a reportable panel
/// is tracked or no snapshot has succeeded since the helper connected, backing
/// off, then stopping until the next trigger. Thread safe: triggers reset it
/// from event threads while a pass advances it, and a pass that began before
/// a reset cannot spend the restarted schedule (epoch).
/// </summary>
public sealed class TouchPresenceRetry
{
    private static readonly TimeSpan[] Steps =
    {
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2),
    };

    private readonly object _gate = new();
    private int _attempt;
    private int _epoch;
    private bool _succeeded;

    /// <summary>Identifies the schedule a pass runs under; capture it before the pass starts.</summary>
    public int Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    /// <summary>A fresh trigger restarts the schedule. A helper connect also forgets any earlier success.</summary>
    public void Reset(bool helperConnected = false)
    {
        lock (_gate)
        {
            _attempt = 0;
            _epoch++;
            if (helperConnected) _succeeded = false;
        }
    }

    public void MarkSuccess()
    {
        lock (_gate)
        {
            _attempt = 0;
            _succeeded = true;
        }
    }

    /// <summary>
    /// Records a failed pass begun under <paramref name="epoch"/>. Delay is the
    /// wait before the next retry, null when none is wanted (a stale pass, no
    /// panel tracked after a success, or the steps are spent). First is true
    /// for the first failure of the schedule, so it is logged once.
    /// </summary>
    public (TimeSpan? Delay, bool First) Failed(int epoch, bool panelTracked)
    {
        lock (_gate)
        {
            if (epoch != _epoch) return (null, false);
            var first = _attempt == 0;
            if ((!panelTracked && _succeeded) || _attempt >= Steps.Length) return (null, first);
            return (Steps[_attempt++], first);
        }
    }
}
