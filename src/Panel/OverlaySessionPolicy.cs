namespace Nexus.Service.Panel;

public enum OverlaySessionAction
{
    /// <summary>Leave the host alone.</summary>
    Keep,
    /// <summary>No host of ours is running; spawn one in the console session.</summary>
    Start,
    /// <summary>The host is in a session that is no longer the console; kill it, then spawn in the console session.</summary>
    Restart,
}

/// <summary>
/// Pure session decision for the kiosk host, kept apart from the Win32 plumbing
/// so it is testable. A console session id below zero means nobody is attached.
/// </summary>
public static class OverlaySessionPolicy
{
    public static bool IsInConsole(int? hostSessionId, int consoleSessionId)
        => hostSessionId is { } host && consoleSessionId >= 0 && host == consoleSessionId;

    public static OverlaySessionAction Decide(int? hostSessionId, int consoleSessionId)
    {
        if (consoleSessionId < 0) return OverlaySessionAction.Keep;
        if (hostSessionId is null) return OverlaySessionAction.Start;
        return hostSessionId == consoleSessionId ? OverlaySessionAction.Keep : OverlaySessionAction.Restart;
    }

    /// <summary>
    /// Whether a tracked host should be killed for the console having moved. Only a different user
    /// owning the console counts: a console at the logon screen (no user) or a host whose session
    /// belongs to the user now at the console, as with one user reaching their own session over
    /// remote desktop, keeps its host.
    /// </summary>
    public static bool ShouldReap(int? hostSessionId, int consoleSessionId, string? hostUser, string? consoleUser)
        => Decide(hostSessionId, consoleSessionId) == OverlaySessionAction.Restart
            && !string.IsNullOrEmpty(consoleUser)
            && !string.Equals(hostUser, consoleUser, System.StringComparison.OrdinalIgnoreCase);
}
