namespace Nexus.Service.Lighting.Rgb;

/// <summary>How the daemon answered a graceful-exit request.</summary>
public enum GracefulExitRequest
{
    /// <summary>Nothing reached the daemon (no connection); there is nothing to wait for.</summary>
    NotSent,

    /// <summary>The daemon has no such request (an older build); stop it at once.</summary>
    Unsupported,

    /// <summary>The daemon finished its pending device writes and is exiting.</summary>
    Drained,

    /// <summary>The daemon gave up draining and is exiting anyway, or the connection dropped before its answer; its exit is still coming.</summary>
    Exiting,
}
