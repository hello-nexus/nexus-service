using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

/// <summary>
/// Endpoint metadata marker. GET/HEAD routes annotated with
/// <see cref="AllowQueryTokenAccess"/> may authenticate via a <c>?token=</c>
/// query parameter in addition to <c>Authorization: Bearer</c>.
///
/// Reserved strictly for non-JSON binary/media/asset routes loaded by HTML
/// elements (<c>&lt;img&gt;</c>, <c>&lt;video&gt;</c>, CSS <c>url()</c>) that
/// cannot attach custom headers. JSON routes and mutations must never carry
/// this marker so an attacker cannot read authenticated JSON via
/// <c>import("...?token=...", { with: { type: "json" } })</c> or leak tokens
/// through URLs.
///
/// Attach per-endpoint only; never on a <c>MapGroup(...)</c>.
/// </summary>
public sealed class AllowQueryTokenAccess
{
    public static readonly AllowQueryTokenAccess Instance = new();

    private AllowQueryTokenAccess() { }
}

public static class QueryTokenEndpointExtensions
{
    public static TBuilder AllowQueryToken<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(AllowQueryTokenAccess.Instance);
        return builder;
    }
}
