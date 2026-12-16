using System;

namespace Nexus.Service.Auth;

/// <summary>
/// The whole Remote Assist route and topic policy beyond the customer's Allow: everything outside Nexus
/// (files, processes, shell, input, capture, power, firmware) plus auth, pairing, account and assist routes.
/// </summary>
public static class RemoteAssistDenylist
{
    // Matched against the route template, case-insensitively, with a leading slash.
    private static readonly string[] DeniedRoutePrefixes =
    {
        // Pairing, accounts, auth and the assist control plane (the rep's own sync routes are exempted below).
        "/assist", "/pair", "/panel/phone", "/panel/streams", "/cloud", "/session", "/rtc", "/secure-tunnel",
        "/telemetry", "/openapi", "/mcp",

        // SPA fallbacks.
        "/{", "/system/{", "/store/{",

        // Files, desktop and clipboard.
        "/gallery/pick", "/gallery/sources", "/system/pick-path", "/system/open-path", "/panel/desktop-wallpaper",
        "/transfer",

        // Processes, launch, shell and input.
        "/monitoring/process-kill", "/monitoring/process-open-location", "/conflicts/kill", "/shortcuts/launch",
        "/system/launch-uri", "/system/open-url", "/system/open-settings", "/system/open-task-manager",
        "/system/input", "/panel/deck/dispatch", "/deck/nexus-action", "/deck/recent-apps/activate",

        // Screen and webcam capture.
        "/system/screen-capture", "/lighting/screen/preview", "/webcam",

        // Power, radios, service control, updates, drivers and local tooling.
        "/system/power", "/astral/shutdown", "/diagnostics/memory", "/system/radios", "/service", "/update", "/migration", "/pawnio", "/start", "/ai", "/dev",

        // Firmware flashing and recovery.
        "/devices/firmware",
    };

    // Any route whose last segment hands off to the OS.
    private static readonly string[] DeniedRouteSuffixes = { "/launch", "/open" };

    private static readonly string[] AllowedUnderDeniedPrefixes = { "/assist/support/" };

    private static readonly string[] DeniedTopicPrefixes =
    {
        "panel/phone", "pair", "cloud", "account", "assist", "transfer", "desktopWallpaper", "aiAssistant", "update",
    };

    // The only LocalhostOnly routes a support session may reach.
    private static readonly string[] LocalhostOnlyExemptRoutes =
    {
        "/diagnostics/support-bundle/download", "/diagnostics/report.pdf",
    };

    public static bool IsRouteDenied(string? template)
    {
        if (string.IsNullOrEmpty(template))
            return true;
        var t = Normalize(template);
        foreach (var allowed in AllowedUnderDeniedPrefixes)
        {
            if (t.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        foreach (var prefix in DeniedRoutePrefixes)
        {
            if (MatchesSegmentPrefix(t, prefix))
                return true;
        }
        foreach (var suffix in DeniedRouteSuffixes)
        {
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsLocalhostOnlyExempt(string? template)
    {
        if (string.IsNullOrEmpty(template))
            return false;
        var t = Normalize(template);
        foreach (var route in LocalhostOnlyExemptRoutes)
        {
            if (string.Equals(t, route, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsTopicDenied(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return true;
        foreach (var prefix in DeniedTopicPrefixes)
        {
            if (topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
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

    private static string Normalize(string template) => template[0] == '/' ? template : "/" + template;

    private static bool MatchesSegmentPrefix(string t, string prefix)
    {
        if (!t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (prefix[^1] == '{')
            return true;
        return t.Length == prefix.Length || t[prefix.Length] is '/' or '{';
    }
}
