using System;
using System.Threading;

namespace Nexus.Service.Auth;

/// <summary>
/// Marks the async flow of one rep-marked write, so the settings store can refuse what the rep may not save whatever
/// route it came through. The mark ends with the request: work a request leaves running is not limited by it.
/// </summary>
public static class RepWriteScope
{
    private sealed class Mark
    {
        public volatile bool Active = true;
    }

    private static readonly AsyncLocal<Mark?> Current = new();

    public static bool IsActive => Current.Value is { Active: true };

    /// <summary>Call from the method that awaits the rest of the request, so the mark flows into it.</summary>
    public static IDisposable Begin()
    {
        var mark = new Mark();
        var previous = Current.Value;
        Current.Value = mark;
        return new Restore(() =>
        {
            mark.Active = false;
            Current.Value = previous;
        });
    }

    /// <summary>Lifts the mark for settings the customer saved earlier, such as one of their own profiles being loaded. Synchronous use only.</summary>
    public static IDisposable AllowCustomerData()
    {
        var previous = Current.Value;
        Current.Value = null;
        return new Restore(() => Current.Value = previous);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// <summary>A rep-marked write would have stored something that acts outside Nexus; the store kept its previous document.</summary>
public sealed class RepWriteRefusedException() : Exception("A rep may not save an action that acts outside Nexus.");
