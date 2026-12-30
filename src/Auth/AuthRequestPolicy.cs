using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nexus.Service.Auth;

public static class AuthRequestPolicy
{
    /// <summary>
    /// True when the request arrived on the loopback interface (127.0.0.1 / ::1).
    /// A null remote address (a synthetic in-process request with no socket) is
    /// treated as NOT loopback so the shell and desktop-token gates fail closed.
    /// </summary>
    public static bool IsLoopbackRemote(HttpContext ctx)
    {
        var addr = ctx.Connection.RemoteIpAddress;
        return addr is not null && IPAddress.IsLoopback(addr);
    }

    /// <summary>
    /// Whether the SPA shell (index.html) may be served to this caller. The
    /// desktop dashboard is loopback-only; the phone-panel (<c>/panel</c>) and
    /// pairing deep-link (<c>/r</c>) surfaces are the only SPA entry points a
    /// LAN or relay client may load. Any other navigation off the loopback
    /// interface is 404'd before the shell is served, so the dashboard UI is
    /// never reachable from another machine.
    /// </summary>
    public static bool IsShellReachable(HttpContext ctx)
    {
        if (IsLoopbackRemote(ctx))
            return true;
        var path = ctx.Request.Path;
        return path.StartsWithSegments("/panel", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/r", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the request targets the root dashboard shell document
    /// (<c>index.html</c>) in any slash-spelling. Kestrel normalizes dot-segments
    /// but NOT repeated slashes, and the Windows static-file provider treats
    /// <c>\</c> as a separator (which Kestrel also leaves alone); UseDefaultFiles/
    /// UseStaticFiles serve the root index.html for <c>/</c>, <c>//</c>,
    /// <c>///index.html</c>, <c>/\index.html</c>, etc. Fold backslashes, collapse
    /// repeated slashes and strip a trailing slash before matching so no spelling
    /// serves the shell off the loopback interface. Backslash-plus-parent-segment
    /// spellings (<c>/\a\..\index.html</c>) are caught by
    /// <see cref="BlocksOffLoopbackStatic"/>, which rejects any off-loopback path
    /// carrying a backslash outright.
    /// </summary>
    public static bool TargetsRootShellDocument(PathString path)
    {
        var p = (path.Value ?? string.Empty).Replace('\\', '/');
        while (p.Contains("//"))
            p = p.Replace("//", "/");
        if (p.Length > 1 && p[^1] == '/')
            p = p[..^1];
        return p.Length == 0
            || p == "/"
            || p.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a caller must be refused static serving of the dashboard shell.
    /// Loopback callers are never blocked. Off-loopback, block a path that
    /// targets the root shell document, OR one containing a backslash: Windows'
    /// static-file provider treats <c>\</c> as a separator and Kestrel does not
    /// normalize it, so a backslash can smuggle an unresolved parent segment
    /// (<c>/\a\..\index.html</c>) onto the root shell. No legitimate LAN URL path
    /// carries a backslash, so rejecting it outright closes that class.
    /// </summary>
    public static bool BlocksOffLoopbackStatic(HttpContext ctx)
    {
        if (IsLoopbackRemote(ctx))
            return false;
        var raw = ctx.Request.Path.Value ?? string.Empty;
        return raw.Contains('\\') || TargetsRootShellDocument(ctx.Request.Path);
    }

    /// <summary>
    /// True when the Host header names this machine directly: an IP literal,
    /// <c>localhost</c>, or the machine name. A DNS name that happens to resolve
    /// to loopback (a browser page whose domain was rebound to 127.0.0.1) fails
    /// this, which is what lets <c>/pair</c> and the desktop-token lane require
    /// it on top of the loopback remote-address check. Every legitimate local
    /// client (the desktop shell, the hosted web app, the kiosks, the overlay)
    /// addresses the service as localhost or 127.0.0.1.
    /// </summary>
    public static bool IsLocalHostHeader(HttpContext ctx)
    {
        var host = ctx.Request.Host;
        if (!host.HasValue)
            return false;
        var name = host.Host;
        if (name.Length == 0)
            return false;
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;
        var literal = name.Length > 2 && name[0] == '[' && name[^1] == ']' ? name[1..^1] : name;
        return IPAddress.TryParse(literal, out _);
    }

    /// <summary>
    /// Host header allowlist for every HTTP/HTTPS request (DNS-rebinding defense).
    /// Accepts <c>localhost</c>, this machine's name, any IPv4/IPv6 literal
    /// (covering loopback, LAN IPs, and Android's <c>PanelLoopbackProxy</c>
    /// forwarding <c>Host: 127.0.0.1:9400</c> over TLS to <c>:9443</c>), and
    /// single-label mDNS <c>*.local</c> hostnames (RFC 6762 link-local only).
    /// Rejects internet DNS domains that could be rebound to loopback or LAN.
    /// </summary>
    public static bool IsAllowedHostHeader(HttpContext ctx)
    {
        if (IsLocalHostHeader(ctx))
            return true;

        var host = ctx.Request.Host;
        if (!host.HasValue)
            return false;

        var name = host.Host;
        if (name.Length == 0)
            return false;

        // Single-label mDNS name: "<label>.local" (optional trailing dot).
        var trimmed = name.EndsWith('.') ? name[..^1] : name;
        if (!trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return false;

        var label = trimmed[..^".local".Length];
        if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            return false;

        foreach (var ch in label)
        {
            var ok = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '-';
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>
    /// <see cref="IsAllowedHostHeader"/>, plus DNS names (router domains, Tailscale MagicDNS, FQDNs)
    /// that <see cref="HostNameOwnership"/> confirms name this machine on the address the request arrived on.
    /// </summary>
    public static async ValueTask<bool> IsAllowedHostHeaderAsync(HttpContext ctx)
    {
        if (IsAllowedHostHeader(ctx))
            return true;
        var name = (ctx.Request.Host.HasValue ? ctx.Request.Host.Host : "").TrimEnd('.');
        if (name.Length == 0 || name.Length > 253 || name.StartsWith('['))
            return false;
        return await HostNameOwnership.NamesThisMachineAsync(name, ctx.Connection.LocalIpAddress);
    }

    /// <summary>
    /// WebSocket Origin check: no Origin (native clients), a listed service origin, or the request's own
    /// origin when its Host passes <see cref="IsAllowedHostHeaderAsync"/>.
    /// </summary>
    public static async ValueTask<bool> IsAllowedWebSocketOriginAsync(HttpContext ctx, IReadOnlySet<string> listedOrigins)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length == 0 || listedOrigins.Contains(origin))
            return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var page) || !ctx.Request.Host.HasValue)
            return false;
        var host = ctx.Request.Host;
        var requestPort = host.Port ?? (ctx.Request.IsHttps ? 443 : 80);
        if (!string.Equals(page.Scheme, ctx.Request.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(page.Host.TrimEnd('.'), host.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            || page.Port != requestPort)
        {
            return false;
        }
        return await IsAllowedHostHeaderAsync(ctx);
    }

    public static bool IsSpaShellFallbackAllowed(HttpContext ctx)
    {
        if (!IsGet(ctx.Request.Method))
            return false;

        // MapFallbackToFile registers a RouteEndpoint at Order int.MaxValue.
        // Anything else - a real route at Order 0, or a branched-pipeline
        // endpoint (app.Map for /ws and /lighting/output) that isn't a
        // RouteEndpoint at all - is treated as a "real" matched endpoint
        // and must still authenticate.
        if (ctx.GetEndpoint() is { } endpoint &&
            (endpoint is not RouteEndpoint route || route.Order != int.MaxValue))
        {
            return false;
        }

        var accept = ctx.Request.Headers.Accept.ToString();
        if (!accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            return false;

        var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        // Android WebView (and modern Chromium-based kiosks) send
        // `Sec-Fetch-Site: cross-site` for top-level navigations to a
        // new origin even when the user originated the request - there
        // is no prior origin to compare against. Accepting that value
        // is safe for the SPA-shell GET path: it only serves index.html,
        // not API data; the SPA then has to authenticate via /pair
        // (which is loopback-only) before any sensitive call. CSRF on
        // state-changing endpoints is enforced separately by
        // `RejectsInsecureCsrf`.
        return fetchSite.Length == 0 ||
               string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ExtractBearerToken(HttpContext ctx)
    {
        var authHeader = ctx.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var tok = authHeader["Bearer ".Length..].Trim();
            return string.IsNullOrEmpty(tok) ? null : tok;
        }
        return null;
    }

    public static bool HasQueryToken(HttpContext ctx)
        => !string.IsNullOrWhiteSpace(ctx.Request.Query["token"].ToString());

    /// <summary>
    /// True when the matched endpoint explicitly opted into <c>?token=</c> auth
    /// (binary/media/asset GETs loaded by <c>&lt;img&gt;</c>/<c>&lt;video&gt;</c>/CSS)
    /// or is a branched WebSocket upgrade (<c>/ws</c>, <c>/lighting/output</c>).
    /// JSON API routes and state-changing methods never qualify.
    /// </summary>
    public static bool IsQueryTokenAllowed(HttpContext ctx)
    {
        var method = ctx.Request.Method;
        if (!IsGet(method) && !string.Equals(method, HttpMethods.Head, StringComparison.OrdinalIgnoreCase))
            return false;

        if (ctx.GetEndpoint()?.Metadata.GetMetadata<AllowQueryTokenAccess>() is not null)
            return true;

        var path = ctx.Request.Path.Value ?? string.Empty;
        return PathEquals(path, "/ws") || PathEquals(path, "/lighting/output");
    }

    /// <summary>
    /// Defense-in-depth <c>Sec-Fetch-Dest</c> check for <c>GET /pair</c>.
    /// Allows native/non-browser callers (absent header), <c>fetch()</c>/<c>XHR</c>
    /// (<c>empty</c>), and top-level navigations (<c>document</c>). Rejects module
    /// imports (<c>json</c>, <c>script</c>, <c>worker</c>, <c>style</c>, etc.).
    /// </summary>
    public static bool IsAllowedPairFetchDest(HttpContext ctx)
    {
        var dest = ctx.Request.Headers["Sec-Fetch-Dest"].ToString();
        return dest.Length == 0
            || string.Equals(dest, "empty", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dest, "document", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Defense-in-depth <c>Sec-Fetch-Dest</c> check for <c>?token=</c>-bearing GET/HEAD
    /// requests. Blocks module-import destinations (<c>json</c>, <c>script</c>,
    /// <c>worker</c>, <c>style</c>, etc.) on every route, allows <c>websocket</c> only on
    /// a WebSocket upgrade, and allows media element loads (<c>image</c>, <c>video</c>,
    /// <c>audio</c>) only on routes marked <see cref="AllowQueryTokenAccess"/>.
    /// </summary>
    public static bool IsAllowedQueryTokenFetchDest(HttpContext ctx)
    {
        var dest = ctx.Request.Headers["Sec-Fetch-Dest"].ToString();
        if (dest.Length == 0
            || string.Equals(dest, "empty", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dest, "document", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // WebKit (Safari, the macOS app window) sends "websocket" on every upgrade; Chromium sends none.
        if (string.Equals(dest, "websocket", StringComparison.OrdinalIgnoreCase))
            return ctx.WebSockets.IsWebSocketRequest;

        if (ctx.GetEndpoint()?.Metadata.GetMetadata<AllowQueryTokenAccess>() is not null)
        {
            return string.Equals(dest, "image", StringComparison.OrdinalIgnoreCase)
                || string.Equals(dest, "video", StringComparison.OrdinalIgnoreCase)
                || string.Equals(dest, "audio", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Extracts the request's auth token: <c>Authorization: Bearer</c> on any route,
    /// falling back to <c>?token=</c> only on routes that explicitly allow query tokens
    /// (<see cref="IsQueryTokenAllowed"/>).
    /// </summary>
    public static string? ExtractRequestToken(HttpContext ctx)
    {
        var bearer = ExtractBearerToken(ctx);
        if (!string.IsNullOrEmpty(bearer))
            return bearer;

        if (!IsQueryTokenAllowed(ctx))
            return null;

        var queryToken = ctx.Request.Query["token"].ToString();
        return string.IsNullOrWhiteSpace(queryToken) ? null : queryToken;
    }

    public static bool IsPanelSessionAllowed(HttpContext ctx)
    {
        // Routes opt in at registration via .AllowPanel(). The marker rides on
        // endpoint metadata so adding a new panel-reachable route is a chained
        // call at the registration site, not a central whitelist edit.
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<AllowPanelAccess>() is not null)
            return true;

        // Pipeline-branched endpoints (app.Map for /ws, /lighting/output) don't
        // carry endpoint metadata, so they stay path-matched here. Anything
        // else routed through MapGet/MapPost should use .AllowPanel().
        var method = ctx.Request.Method;
        if (!IsGet(method))
            return false;

        var path = ctx.Request.Path.Value ?? string.Empty;
        return PathEquals(path, "/ws") || PathEquals(path, "/lighting/output");
    }

    /// <summary>
    /// CSRF guard for the plain-HTTP browser-pairing fallback. Random web
    /// pages on the same LAN can issue fetch() calls to
    /// <c>http://&lt;lan-ip&gt;:9400/...</c> and ride the user's
    /// browser-managed phone-session cookie, so on state-changing methods
    /// over HTTP we require the request to either come from the panel page
    /// itself (<c>Sec-Fetch-Site: same-origin</c>) or carry an explicit
    /// <c>Origin</c> matching the LAN service URL. HTTPS traffic and safe
    /// methods are unaffected.
    /// </summary>
    public static bool RejectsInsecureCsrf(HttpContext ctx)
    {
        if (ctx.Request.IsHttps)
            return false;

        var method = ctx.Request.Method;
        if (IsGet(method) ||
            string.Equals(method, HttpMethods.Head, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(method, HttpMethods.Options, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        if (string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
            return false;

        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) &&
            string.Equals(origin, ExpectedHttpOrigin(ctx), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static string ExpectedHttpOrigin(HttpContext ctx)
    {
        var host = ctx.Request.Host.HasValue ? ctx.Request.Host.Value : "";
        return $"http://{host}";
    }

    private static bool PathEquals(string path, string candidate)
        => string.Equals(path, candidate, StringComparison.OrdinalIgnoreCase);

    private static bool IsGet(string method)
        => string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase);
}
