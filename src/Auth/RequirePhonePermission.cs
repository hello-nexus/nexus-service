using Microsoft.AspNetCore.Builder;

namespace Nexus.Service.Auth;

/// <summary>
/// High-impact capabilities on a paired phone session that default to enabled
/// (<c>true</c>) for both newly paired and legacy sessions, and can be revoked
/// per device from the PC via <c>POST /panel/phone/sessions/{id}/permissions</c>.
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
