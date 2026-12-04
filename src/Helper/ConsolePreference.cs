namespace Nexus.Service.Helper;

/// <summary>Helper selection rule for keystroke injection: the console session's helper when there is one, else any helper.</summary>
public static class ConsolePreference
{
    public static T? Pick<T>(T? console, System.Func<T?> any) where T : class => console ?? any();

    /// <summary>The console session's entry, else the first entry (an RDP-only user has no console helper).</summary>
    public static T? PickForConsole<T>(System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<int, T>> bySession, int consoleSessionId) where T : class
    {
        T? first = null;
        foreach (var kv in bySession)
        {
            if (kv.Key == consoleSessionId) return kv.Value;
            first ??= kv.Value;
        }
        return first;
    }

    /// <summary>The session <see cref="PickForConsole"/> would pick: the console's when it has a helper, else the first; null when none.</summary>
    public static int? PickSessionForConsole(System.Collections.Generic.IEnumerable<int> sessions, int consoleSessionId)
    {
        int? first = null;
        foreach (var s in sessions)
        {
            if (s == consoleSessionId) return s;
            first ??= s;
        }
        return first;
    }

    /// <summary>Whether an inbound message from <paramref name="senderSession"/> is the routed helper's, so per-user state is taken from one helper only.</summary>
    public static bool AcceptsFrom(System.Collections.Generic.IEnumerable<int> sessions, int consoleSessionId, int senderSession)
        => PickSessionForConsole(sessions, consoleSessionId) == senderSession;

    /// <summary>
    /// True when the routed helper moved from one session to another. A helper lost, first seen, or
    /// replaced within its own session (a pipe reconnect) is not a handoff: nothing is cleared for those.
    /// </summary>
    public static bool IsHandoff(int? previousSession, int? currentSession)
        => previousSession is { } p && currentSession is { } c && p != c;
}
