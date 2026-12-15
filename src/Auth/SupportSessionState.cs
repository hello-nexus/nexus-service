using System;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Relay;

namespace Nexus.Service.Auth;

/// <summary>
/// Support session lifecycle states from handshake-lease-spec section 7.1.
/// Only <see cref="ActiveViewOnly"/> and <see cref="ActiveWriteGranted"/> grant access.
/// </summary>
public enum SupportSessionState
{
    Off,
    OfferOpen,
    AwaitingIdentityApproval,
    ActiveViewOnly,
    ActiveWriteGranted,
    Ended,
}

public enum SupportDownloadKind
{
    SupportBundle,
    DiagnosticsReport,
}

public interface ISupportSessionState
{
    const int MaxBundlesPerSession = 2;
    const int MaxReportsPerSession = 2;

    SupportSessionState State { get; }

    string? ActiveSessionId { get; }

    /// <summary>
    /// Atomically checks and consumes one unit of the per-session diagnostics download quota
    /// (at most 2 support bundles and 2 PDF reports per session, decision 7 / R4).
    /// </summary>
    bool TryConsumeDownloadQuota(string sessionId, SupportDownloadKind kind);
}

/// <summary>
/// Default fail-closed stub registered until the support session manager lands.
/// </summary>
public sealed class InactiveSupportSessionState : ISupportSessionState
{
    public static readonly InactiveSupportSessionState Instance = new();

    public SupportSessionState State => SupportSessionState.Off;
    public string? ActiveSessionId => null;

    public bool TryConsumeDownloadQuota(string sessionId, SupportDownloadKind kind) => false;
}

public sealed record SupportSessionPrincipal(
    string SessionId,
    string BrandId,
    string RepId);

/// <summary>
/// Server-side per-request principal binding for requests arriving over a support session.
/// Uses a private reference-identity sentinel so network callers cannot forge a support principal.
/// </summary>
public static class SupportSessionContext
{
    public const string PrincipalItem = "Nexus.SupportSessionPrincipal";
    public const string DispatchMarkerItem = "Nexus.SupportSessionDispatch";

    internal static readonly object TrustedDispatchMarker = new();

    public static void AttachPrincipal(HttpContext ctx, SupportSessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(principal);
        if (string.IsNullOrWhiteSpace(principal.SessionId))
            throw new ArgumentException("SessionId is required.", nameof(principal));

        // Strip desktop and phone session markers so a request never holds dual principals.
        ctx.Items.Remove(PathAuthMiddleware.DesktopCallerItem);
        ctx.Items.Remove(PathAuthMiddleware.DesktopCallerIdentityItem);
        ctx.Items.Remove(PathAuthMiddleware.PhoneSessionIdItem);
        ctx.Items.Remove(RelayHttpDispatcher.TrustedRelayDispatchKey);

        ctx.Items[DispatchMarkerItem] = TrustedDispatchMarker;
        ctx.Items[PrincipalItem] = principal;
    }

    public static bool TryGetPrincipal(HttpContext ctx, out SupportSessionPrincipal? principal)
    {
        principal = null;
        if (!ctx.Items.TryGetValue(DispatchMarkerItem, out var marker)
            || !ReferenceEquals(marker, TrustedDispatchMarker))
        {
            return false;
        }
        if (ctx.Items.TryGetValue(PrincipalItem, out var raw)
            && raw is SupportSessionPrincipal p
            && !string.IsNullOrWhiteSpace(p.SessionId))
        {
            principal = p;
            return true;
        }
        return false;
    }
}
