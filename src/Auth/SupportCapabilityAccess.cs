using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

public enum SupportCapability
{
    Never,
    View,
    Change,
}

/// <summary>
/// Endpoint metadata marker classifying a route for Remote Assist support sessions.
/// Unmarked routes are treated as <see cref="SupportCapability.Never"/> by the support auth lane.
/// Attach per-endpoint only; never call on a MapGroup.
/// </summary>
public sealed class SupportCapabilityAccess
{
    public static readonly SupportCapabilityAccess Never = new(SupportCapability.Never);
    public static readonly SupportCapabilityAccess View = new(SupportCapability.View);
    public static readonly SupportCapabilityAccess Change = new(SupportCapability.Change);

    public SupportCapability Capability { get; }

    private SupportCapabilityAccess(SupportCapability capability)
    {
        Capability = capability;
    }
}

public static class SupportCapabilityEndpointExtensions
{
    public static TBuilder SupportView<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(SupportCapabilityAccess.View);
        return builder;
    }

    public static TBuilder SupportChange<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(SupportCapabilityAccess.Change);
        return builder;
    }

    public static TBuilder SupportNever<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(SupportCapabilityAccess.Never);
        return builder;
    }
}
