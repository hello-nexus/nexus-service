using System;
using System.Collections.Generic;

namespace Nexus.Service.Sensors;

/// <summary>
/// Counts arrivals: the revision rises for an id not seen before and for a new highest sensor count on a known one. Hardware that leaves and
/// returns, or a sensor that switches off and on, raises nothing, so neither can keep a caller busy.
/// </summary>
internal sealed class HardwareArrivals
{
    private readonly Dictionary<string, int> _mostSensors = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private long _revision;

    public long Revision
    {
        get { lock (_gate) return _revision; }
    }

    public void Observe(string id, int sensors)
    {
        lock (_gate)
        {
            if (_mostSensors.TryGetValue(id, out var most) && sensors <= most) return;
            _mostSensors[id] = sensors;
            _revision++;
        }
    }

    /// <summary>Hardware whose sensors are hidden for now: it counts as an arrival when it is observed again.</summary>
    public void Forget(string id)
    {
        lock (_gate) _mostSensors.Remove(id);
    }
}
