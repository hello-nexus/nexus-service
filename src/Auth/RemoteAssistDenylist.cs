using System;

namespace Nexus.Service.Auth;

/// <summary>
/// What a rep may not write while a session is active: everything outside Nexus (files, processes, shell, input,
/// capture, power, firmware, addresses the caller chooses) plus auth, pairing, account, billing, update, service control,
/// side-loading, imported settings and assist routes. A few reads that reach outside Nexus are refused as well.
/// </summary>
public static class RemoteAssistDenylist
{
    /// <summary>Header the customer's page adds to requests issued while it replays rep input.</summary>
    public const string ActorHeader = "X-Nexus-Assist-Actor";

    public const string ActorRep = "rep";

    private const int MaxDecodePasses = 3;

    // Matched against the route template, case-insensitively, with a leading slash.
    private static readonly string[] DeniedRoutePrefixes =
    {
        // Pairing, accounts, auth and the assist control plane (the rep's own sync routes are exempted below).
        "/assist", "/pair", "/panel/phone", "/panel/streams", "/cloud", "/session", "/rtc", "/secure-tunnel",
        "/telemetry", "/openapi", "/mcp", "/subscription", "/billing",

        // Side-loading apps; Marketplace installs (/apps-api/store/install) stay allowed.
        "/apps-api/install",

        // SPA fallbacks.
        "/{", "/system/{", "/store/{",

        // Files, desktop and clipboard.
        "/gallery/pick", "/gallery/sources", "/system/pick-path", "/system/open-path", "/panel/desktop-wallpaper",
        "/transfer",

        // Processes, launch, shell and input.
        "/diagnostics/open-logs", "/diagnostics/events/open-viewer", "/diagnostics/events/clear", "/diagnostics/devices/open-manager", "/sentry",
        "/monitoring/process-kill", "/monitoring/process-open-location", "/conflicts/kill", "/shortcuts/launch",
        "/system/launch-uri", "/system/open-url", "/system/open-settings", "/system/open-task-manager",
        "/system/input", "/panel/deck/dispatch", "/deck/nexus-action", "/deck/recent-apps/activate", "/streamdeck/dev",

        // Apps and accounts Nexus does not manage: smart home, streaming, chat, media players, other apps' autostart and OS settings.
        "/home-assistant/entity", "/api/obs/recording", "/api/obs/streaming", "/api/obs/scene", "/api/discord", "/api/media",

        // Connections to an address or account the caller names.
        "/home-assistant/config", "/api/obs/config", "/api/obs/connect", "/api/calendar/calendars", "/api/calendar/probe",
        "/smart-lights/pair", "/devices/openrgb/manual-devices/e131",

        // Publishing, editing and deleting under the customer's Nexus account.
        "/lighting/effect-market", "/devices/lighting-devices/{id}/mappings/publish",

        // Settings and files from outside Nexus, which can carry any of the actions above.
        "/profiles/import", "/devices/openrgb/manual-devices/import", "/streamdeck/elgato",

        // Panel hardware and factory resets.
        "/panel/devices/{id}/factory-reset", "/panel/devices/{id}/reset-hardware",

        "/system/audio/play", "/system/soundpad", "/clipboard/history/{id}/copy", "/clipboard/text",
        "/keeb/macro", "/keeb/layer/{layer}/key",
        "/displays/touch-mapping", "/conflicts/autostart", "/conflicts/dynamic-lighting",

        // Screen and webcam capture.
        "/system/screen-capture", "/lighting/screen/preview", "/webcam",

        // Power, radios, service control, updates, drivers and local tooling.
        "/system/power", "/astral/shutdown", "/diagnostics/memory", "/system/radios", "/service", "/update", "/migration", "/pawnio", "/start", "/ai", "/dev",

        // Firmware flashing and recovery.
        "/devices/firmware",
    };

    // Writes under a denied prefix a rep may make: ending the session is harmless whoever asks.
    private static readonly string[] AllowedRoutes = { "/assist/session/end" };

    // Any route whose last segment hands off to the OS.
    private static readonly string[] DeniedRouteSuffixes = { "/launch", "/open" };

    // Routes that run a stored deck action by their slot path.
    private static readonly string[] DeniedRouteSegments = { "/test-press/" };

    // Reads a rep may not make: the service would fetch an address the caller names, return what other apps hold, show the webcam or a pairing code.
    private static readonly string[] DeniedReadPrefixes =
    {
        "/deck/site-icon", "/clipboard/history", "/streamdeck/elgato", "/webcam", "/panel/phone/pair-qr",
    };

    public static bool IsRouteDenied(string? template)
    {
        if (string.IsNullOrEmpty(template))
            return true;
        var t = Normalize(template);
        foreach (var allowed in AllowedRoutes)
        {
            if (string.Equals(t, allowed, StringComparison.OrdinalIgnoreCase))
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
        foreach (var segment in DeniedRouteSegments)
        {
            if (t.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsReadDenied(string? template, string? rawPath)
    {
        var path = NormalizePath(rawPath);
        foreach (var prefix in DeniedReadPrefixes)
        {
            if (MatchesSegmentPrefix(path, prefix) || (!string.IsNullOrEmpty(template) && MatchesSegmentPrefix(Normalize(template), prefix)))
                return true;
        }
        return false;
    }

    /// <summary>Matches a concrete request path after <see cref="NormalizePath"/>, so encoded, dotted or doubled segments cannot slip past the template match.</summary>
    public static bool IsPathDenied(string? rawPath)
    {
        var normalized = NormalizePath(rawPath);
        return normalized.Length == 0 || IsRouteDenied(normalized);
    }

    /// <summary>Percent-decodes until stable, folds backslashes, collapses repeated slashes, resolves dot segments and drops a trailing slash.</summary>
    public static string NormalizePath(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        var p = raw;
        for (var i = 0; i < MaxDecodePasses && p.Contains('%'); i++)
        {
            string decoded;
            try { decoded = Uri.UnescapeDataString(p); }
            catch (UriFormatException) { break; }
            if (decoded == p)
                break;
            p = decoded;
        }
        var segments = new System.Collections.Generic.List<string>();
        foreach (var segment in p.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            var trimmed = segment.TrimEnd(' ', '.');
            if (trimmed.Length > 0)
                segments.Add(trimmed);
        }
        return "/" + string.Join('/', segments);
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
