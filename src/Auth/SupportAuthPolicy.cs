using System;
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
}

/// <summary>
/// Authorization policy for the support-session auth lane.
/// Enforces fail-closed default deny, state x capability checks, RequireAdmin / LocalhostOnly
/// blocks with the exact two-route diagnostics export exception (decision 7), and per-session
/// download caps (R4).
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
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(sessionState);

        var state = sessionState.State;
        if (state is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted))
            return SupportAuthDecision.DenySessionInactive;

        if (string.IsNullOrEmpty(sessionState.ActiveSessionId)
            || !string.Equals(sessionState.ActiveSessionId, principal.SessionId, StringComparison.Ordinal))
        {
            return SupportAuthDecision.DenySessionInactive;
        }

        var endpoint = ctx.GetEndpoint();
        if (endpoint is null)
            return SupportAuthDecision.DenyUnclassified;

        var capabilities = endpoint.Metadata.GetOrderedMetadata<SupportCapabilityAccess>();
        if (capabilities.Count != 1)
            return SupportAuthDecision.DenyUnclassified;

        if (endpoint.Metadata.GetMetadata<RequireAdminAccess>() is not null)
            return SupportAuthDecision.DenyAdminOrLocalhost;

        var isDiagnosticsExport = TryGetDiagnosticsExportKind(ctx, out var downloadKind);
        if (endpoint.Metadata.GetMetadata<LocalhostOnlyAccess>() is not null && !isDiagnosticsExport)
            return SupportAuthDecision.DenyAdminOrLocalhost;

        var capability = capabilities[0].Capability;
        switch (capability)
        {
            case SupportCapability.View:
                break;
            case SupportCapability.Change:
                if (state != SupportSessionState.ActiveWriteGranted)
                    return SupportAuthDecision.DenyWriteGrantRequired;
                break;
            default:
                return SupportAuthDecision.DenyCapabilityNever;
        }

        if (isDiagnosticsExport && !sessionState.TryConsumeDownloadQuota(principal.SessionId, downloadKind))
            return SupportAuthDecision.DenyDownloadCapExceeded;

        return SupportAuthDecision.Allow;
    }

    private static string NormalizePath(string? raw)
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
