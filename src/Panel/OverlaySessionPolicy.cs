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
}
