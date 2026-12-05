using System.Threading;

namespace Nexus.Service.Panel;

/// <summary>Counts writes to the saved desktop dashboard layout, bumped under the settings lock; a save names the revision it was based on so a placement made since is not overwritten by it.</summary>
public sealed class DashboardLayoutRevision
{
    private long _value;

    public long Current => Interlocked.Read(ref _value);

    public long Bump() => Interlocked.Increment(ref _value);
}
