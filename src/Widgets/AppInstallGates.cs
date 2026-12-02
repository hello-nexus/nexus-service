using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Nexus.Service.Widgets;

/// <summary>One gate per app id, shared by every writer of the app folders: store install and update, bundled copy, uninstall and the source migration move.</summary>
public static class AppInstallGates
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    public static readonly TimeSpan SyncWait = TimeSpan.FromSeconds(30);

    public static SemaphoreSlim For(string appId) => Gates.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));

    /// <summary>Runs <paramref name="action"/> under the gate, or returns false when another writer held it past <see cref="SyncWait"/>.</summary>
    public static bool TryRun(string appId, Action action)
    {
        var gate = For(appId);
        if (!gate.Wait(SyncWait)) return false;
        try
        { action(); }
        finally
        { gate.Release(); }
        return true;
    }
}
