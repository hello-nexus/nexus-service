using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

/// <summary>
/// Endpoint metadata marker for machine-level administrative routes
/// (service stop/restart/factory-reset, startup mode, updates/channel switch,
/// driver repair). Requires an OS-verified administrator caller in addition
/// to the loopback desktop token.
/// </summary>
public sealed class RequireAdminAccess
{
    public static readonly RequireAdminAccess Instance = new();
    private RequireAdminAccess() { }
}

public static class RequireAdminEndpointExtensions
{
    /// <summary>
    /// Restrict the endpoint to OS-verified administrator callers. Attach
    /// per-endpoint at the registration site alongside <c>.LocalhostOnly()</c>.
    /// </summary>
    public static TBuilder RequireAdmin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(RequireAdminAccess.Instance);
        return builder;
    }
}
