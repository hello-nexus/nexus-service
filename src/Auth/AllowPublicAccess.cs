using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

/// <summary>
/// Endpoint metadata marker. Routes annotated with <see cref="AllowPublicAccess"/>
/// are reachable without a desktop Bearer token or phone session cookie (e.g.
/// health/pairing handshakes, sealed LAN tunnel, or handler-validated code
/// sessions). Static files under wwwroot are served by UseStaticFiles before
/// auth; routed endpoints that must be public opt in explicitly here instead of
/// relying on path lists or file-extension suffixes.
/// </summary>
public sealed class AllowPublicAccess
{
    public static readonly AllowPublicAccess Any = new(requireLoopbackOrHttps: false);
    public static readonly AllowPublicAccess LoopbackOrHttps = new(requireLoopbackOrHttps: true);

    /// <summary>
    /// When true, anonymous access is only granted over loopback or HTTPS
    /// (e.g. <c>GET /panel/phone/pair-broadcast</c>). Plain HTTP from the LAN
    /// still requires authentication.
    /// </summary>
    public bool RequireLoopbackOrHttps { get; }

    private AllowPublicAccess(bool requireLoopbackOrHttps)
    {
        RequireLoopbackOrHttps = requireLoopbackOrHttps;
    }
}

public static class AllowPublicEndpointExtensions
{
    public static TBuilder AllowPublic<TBuilder>(this TBuilder builder, bool requireLoopbackOrHttps = false)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(requireLoopbackOrHttps ? AllowPublicAccess.LoopbackOrHttps : AllowPublicAccess.Any);
        return builder;
    }
}
