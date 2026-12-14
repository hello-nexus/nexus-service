using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

/// <summary>
/// High-impact capabilities on a paired phone session that start disabled on
/// newly paired devices and must be explicitly enabled per device from the PC.
/// Legacy sessions persisted before these flags existed keep them enabled so
/// upgrades require no re-pairing or user action.
/// </summary>
public enum PhoneSessionPermission
{
    Power,
    ScreenCapture,
}

/// <summary>
/// Endpoint metadata marking a <c>.AllowPanel()</c> route as requiring a
/// specific per-device phone session permission. Desktop, kiosk, and Q-series
/// callers do not use phone sessions and are unaffected.
/// </summary>
public sealed class RequirePhonePermission
{
    public RequirePhonePermission(PhoneSessionPermission permission)
    {
        Permission = permission;
    }

    public PhoneSessionPermission Permission { get; }
}

public static class RequirePhonePermissionExtensions
{
    public static TBuilder RequirePhonePermission<TBuilder>(
        this TBuilder builder,
        PhoneSessionPermission permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new RequirePhonePermission(permission));
}
