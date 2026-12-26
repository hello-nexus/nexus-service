using System;
using System.Collections.Generic;

namespace Nexus.Service.Cooling;

/// <summary>Channels whose last duty write did not reach the device, kept until the curve engine takes them to write again.</summary>
internal sealed class UnsentWrites
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    public void Add(string channelId)
    {
        lock (_ids) _ids.Add(channelId);
    }

    public IReadOnlyCollection<string> Take()
    {
        lock (_ids)
        {
            if (_ids.Count == 0) return Array.Empty<string>();
            var taken = new List<string>(_ids);
            _ids.Clear();
            return taken;
        }
    }
}
