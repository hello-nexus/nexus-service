using System;
using System.Threading;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Auth;

public enum SupportAuthDecision
{
    Allow,
    DenySessionInactive,
    DenyUnclassified,
    DenyAdminOrLocalhost,
    DenyCapabilityNever,
    DenyWriteGrantRequired,
    DenyDownloadCapExceeded,
    DenyExportInProgress,
}

/// <summary>
/// Authorization policy for the support-session auth lane.
/// Enforces fail-closed default deny, state x capability checks, RequireAdmin / LocalhostOnly
/// blocks with the exact two-route diagnostics export exception (decision 7), and per-session
/// download caps (R4) in a single atomic check against <see cref="ISupportSessionState"/>.
/// </summary>
public static class SupportAuthPolicy
{
    public const string SupportBundlePath = "/diagnostics/support-bundle/download";
    public const string DiagnosticsReportPath = "/diagnostics/report.pdf";

    public static bool TryGetDiagnosticsExportKind(HttpContext ctx, out SupportDownloadKind kind)
    {
        kind = default;
        if (!HttpMethods.IsGet(ctx.Request.Method))
            return false;

        var path = NormalizePath(ctx.Request.Path.Value);
        if (string.Equals(path, SupportBundlePath, StringComparison.OrdinalIgnoreCase))
        {
            kind = SupportDownloadKind.SupportBundle;
            return true;
        }
        if (string.Equals(path, DiagnosticsReportPath, StringComparison.OrdinalIgnoreCase))
        {
            kind = SupportDownloadKind.DiagnosticsReport;
            return true;
        }
        return false;
    }

    public static SupportAuthDecision Evaluate(
        HttpContext ctx,
        SupportSessionPrincipal principal,
        ISupportSessionState sessionState)
        => EvaluateWithDetails(ctx, principal, sessionState).Decision;

    public static SupportAuthorizationResult EvaluateWithDetails(
        HttpContext ctx,
        SupportSessionPrincipal principal,
        ISupportSessionState sessionState)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(sessionState);

        var endpoint = ctx.GetEndpoint();
        SupportAuthDecision? metadataDenial = null;
        SupportCapability capability = SupportCapability.Never;
        SupportDownloadKind? downloadKind = null;

        if (endpoint is null)
        {
            metadataDenial = SupportAuthDecision.DenyUnclassified;
        }
        else
        {
            var capabilities = endpoint.Metadata.GetOrderedMetadata<SupportCapabilityAccess>();
            if (capabilities.Count != 1)
            {
                metadataDenial = SupportAuthDecision.DenyUnclassified;
            }
            else if (endpoint.Metadata.GetMetadata<RequireAdminAccess>() is not null)
            {
                metadataDenial = SupportAuthDecision.DenyAdminOrLocalhost;
            }
            else
            {
                var isDiagnosticsExport = TryGetDiagnosticsExportKind(ctx, out var kind);
                if (endpoint.Metadata.GetMetadata<LocalhostOnlyAccess>() is not null && !isDiagnosticsExport)
                {
                    metadataDenial = SupportAuthDecision.DenyAdminOrLocalhost;
                }
                else
                {
                    capability = capabilities[0].Capability;
                    var template = (endpoint as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText;
                    if (capability == SupportCapability.Never && HttpMethods.IsGet(ctx.Request.Method) && !IsReadDenied(template))
                        capability = SupportCapability.View;
                    else if (capability == SupportCapability.Never && !HttpMethods.IsGet(ctx.Request.Method) && !IsWriteDenied(template))
                        capability = SupportCapability.Change;
                    if (isDiagnosticsExport)
                        downloadKind = kind;
                }
            }
        }

        if (metadataDenial is { } denial)
        {
            var snapshot = sessionState.GetSnapshot();
            if (snapshot.State is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted)
                || string.IsNullOrEmpty(snapshot.ActiveSessionId)
                || !string.Equals(snapshot.ActiveSessionId, principal.SessionId, StringComparison.Ordinal))
            {
                return new(SupportAuthDecision.DenySessionInactive, 0, CancellationToken.None);
            }
            return new(denial, 0, CancellationToken.None);
        }

        uint? requiredEpoch = principal.GrantEpoch > 0 ? principal.GrantEpoch : null;
        var effectiveDownloadKind = SupportSessionContext.IsChunkedExportManaged(ctx) ? null : downloadKind;
        return sessionState.TryAuthorize(principal.SessionId, capability, effectiveDownloadKind, requiredEpoch);
    }

    // Reads stay closed for pairing, accounts, cloud, other apps' storage, the desktop and SPA fallbacks.
    private static readonly string[] ReadDeniedPrefixes =
    {
        "/pair", "/panel/phone", "/panel/streams/", "/panel/desktop-wallpaper", "/cloud/", "/session/",
        "/sentry", "/openapi", "/assist/", "/telemetry", "/apps-api/data/", "/apps-api/code/",
        "/api/steam/config", "/api/obs/config", "/home-assistant/config", "/{", "/system/{", "/store/{",
    };

    // Writes stay closed for everything reads close, plus updates, migration, service control and tunnels.
    private static readonly string[] WriteDeniedPrefixes =
    {
        "/ai/", "/update", "/migration", "/service", "/secure-tunnel", "/transfer", "/webcam", "/rtc",
        "/pawnio", "/home-assistant/config", "/start",
    };

    internal static bool IsWriteDenied(string? template)
    {
        if (IsReadDenied(template))
            return true;
        var t = template![0] == '/' ? template : "/" + template;
        foreach (var prefix in WriteDeniedPrefixes)
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsReadDenied(string? template)
    {
        if (string.IsNullOrEmpty(template))
            return true;
        var t = template[0] == '/' ? template : "/" + template;
        foreach (var prefix in ReadDeniedPrefixes)
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string NormalizePath(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        var p = raw.Replace('\\', '/');
        while (p.Contains("//", StringComparison.Ordinal))
            p = p.Replace("//", "/", StringComparison.Ordinal);
        if (p.Length > 1 && p[^1] == '/')
            p = p[..^1];
        return p;
    }
}
