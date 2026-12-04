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
}
