using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Widgets;

/// <summary>
/// One gate per app id around every swap of an app folder: store install and update, bundled copy, uninstall and the
/// source migration move. Held only for the swap itself, never across a download.
/// </summary>
public static class AppInstallGates
{
    private sealed class Gate
    {
        public readonly SemaphoreSlim Sem = new(1, 1);
        public int Waiting;
    }

    private static readonly ConcurrentDictionary<string, Gate> Gates = new(StringComparer.Ordinal);

    public static readonly TimeSpan SyncWait = TimeSpan.FromSeconds(30);

    private static Gate For(string appId) => Gates.GetOrAdd(appId, _ => new Gate());

    /// <summary>Callers currently queued behind the gate of <paramref name="appId"/>.</summary>
    internal static int Waiting(string appId) => Volatile.Read(ref For(appId).Waiting);

    /// <summary>Holds the gate for the caller until the returned lease is disposed; for tests that need the gate occupied.</summary>
    internal static async Task<IDisposable> HoldAsync(string appId)
    {
        var gate = For(appId);
        await gate.Sem.WaitAsync().ConfigureAwait(false);
        return new Lease(gate.Sem);
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _sem;
        public Lease(SemaphoreSlim sem) => _sem = sem;
        public void Dispose() => Interlocked.Exchange(ref _sem, null)?.Release();
    }

    public static async Task<T> RunAsync<T>(string appId, Func<T> action, CancellationToken ct)
    {
        var gate = For(appId);
        Interlocked.Increment(ref gate.Waiting);
        try
        { await gate.Sem.WaitAsync(ct).ConfigureAwait(false); }
        finally
        { Interlocked.Decrement(ref gate.Waiting); }
        try
        { return action(); }
        finally
        { gate.Sem.Release(); }
    }

    /// <summary>Runs <paramref name="action"/> under the gate, or returns false when another writer held it past <see cref="SyncWait"/>.</summary>
    public static bool TryRun(string appId, Action action)
    {
        var gate = For(appId);
        Interlocked.Increment(ref gate.Waiting);
        bool entered;
        try
        { entered = gate.Sem.Wait(SyncWait); }
        finally
        { Interlocked.Decrement(ref gate.Waiting); }
        if (!entered) return false;
        try
        { action(); }
        finally
        { gate.Sem.Release(); }
        return true;
    }
}
