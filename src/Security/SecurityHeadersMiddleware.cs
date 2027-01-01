using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Security;

// Per-response cache-control and CSP headers for the SPA shell and HTML payloads, and revalidate-always for the pairing and liveness answers.
internal static class SecurityHeadersMiddleware
{
    private static readonly HashSet<string> NoCacheShellPaths =
        new(StringComparer.OrdinalIgnoreCase) { "/", "/index.html", "/sw.js", "/manifest.webmanifest", "/panel-phone.webmanifest", "/sandbox.html" };

    // Isolated opaque-origin CSP for /sandbox.html (hosts SDK widget and Canvas
    // renderer workers). Enforces an opaque origin even if navigated to directly,
    // blocks all network origins (no 'self', http:, https:, ws:), and limits scripts to the
    // inline bootstrapper plus blob: modules. The worker boots from data:, since Chromium makes
    // a blob:null worker a non-secure context (no crypto.subtle).
    internal const string SandboxContentSecurityPolicy =
        "sandbox allow-scripts; " +
        "default-src 'none'; " +
        "script-src 'unsafe-inline' blob: 'wasm-unsafe-eval'; " +
        "worker-src blob: data:; " +
        "connect-src blob: data:;";

    // Always revalidated, never no-store: a no-store answer cannot overwrite an entry an old build left in the Q60 host's OkHttp cache.
    private static readonly HashSet<string> RevalidateApiPaths =
        new(StringComparer.OrdinalIgnoreCase) { "/pair", "/ping", "/ready" };

    // CSP: applied to HTML responses (the panel SPA + any /panel/* shell).
    // Module workers inherit their creator document's CSP, so a policy here
    // also gates `import()` calls inside Tier 2 widget workers - blocking
    // `import("https://attacker.com/payload.js")` while still allowing
    // same-origin sibling imports under /apps-api/code/...
    //
    // 'unsafe-inline' on script-src/style-src is required for the SPA's
    // bootstrap script + React inline styles. It doesn't widen the
    // worker-import attack surface - `import()` resolution checks
    // host-source matches against the URL's origin, not against inline.
    //
    // Image whitelist covers Steam (avatars/game icons/game headers from
    // Valve CDNs) + Discord (avatars/guild icons/banners) + usercontent.
    // hellonexus.com (user-uploaded Nexus account avatars, R2-backed). All
    // are CDN-hosted URLs returned by the upstream APIs with no service-side
    // proxy, so the browser fetches them directly.
    //
    // frame-ancestors 'self' (not 'none') so PanelEmbedFrame.tsx can iframe
    // /panel?simulator=1 for the Y70/panel device popup. Same-origin only.
    //
    // connect-src must list the cloud API origin (api.hellonexus.com): the SPA
    // fetches the benchmark leaderboard + System Builder catalog directly from
    // it (VITE_API_URL in build:service), cross-origin from the service-served
    // http://localhost:9400 shell, so 'self' does not cover it. It also
    // mirrors the img-src CDN hosts, blob:, and the font endpoints: the panel
    // screenshot exporter (PanelEmbedFrame capture) re-reads every rendered
    // image and @font-face binary through fetch() to inline them, so any
    // source img-src/font-src can display must also be connectable or the
    // export degrades. blob: additionally covers three.js's GLTFLoader (the 3D
    // lighting scene, and app Canvas renderer workers, which inherit this
    // policy), which loads a GLB's embedded textures by fetch()ing blob: object
    // URLs (ImageBitmapLoader) - without it the models render untextured.
    private const string ContentSecurityPolicy =
        "default-src 'self'; " +
        // wasm-unsafe-eval: a Canvas renderer's meshopt decoder (compressed GLB)
        // instantiates its WASM module from inline bytes.
        "script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; " +
        "worker-src 'self' blob:; " +
        "child-src 'self' blob:; " +
        // frame-src: otherwise child-src governs frames and the SDK YouTube
        // primitive (nexus-web src/sandbox/ui/LayerStage.tsx) is refused.
        // Path-scoped to the embed player.
        // build.hellonexus.com: the Build app iframes the portal; its frame-ancestors must list the dashboard origins.
        "frame-src 'self' blob: https://www.youtube.com/embed/ https://www.youtube-nocookie.com/embed/ https://build.hellonexus.com; " +
        "style-src 'self' 'unsafe-inline'; " +
        "font-src 'self' data:; " +
        "img-src 'self' data: blob: " +
        "https://*.steamstatic.com https://media.steampowered.com " +
        "https://cdn.discordapp.com https://media.discordapp.net " +
        "https://usercontent.hellonexus.com; " +
        "media-src 'self' data: blob:; " +
        "connect-src 'self' ws: wss: blob: https://api.hellonexus.com " +
        "https://*.steamstatic.com https://media.steampowered.com " +
        "https://cdn.discordapp.com https://media.discordapp.net " +
        "https://usercontent.hellonexus.com; " +
        "frame-ancestors 'self'; " +
        "base-uri 'self'; " +
        "object-src 'none'";

    internal static string NormalizeHeaderPath(string? raw)
    {
        var p = (raw ?? string.Empty).Replace('\\', '/');
        while (p.Contains("//", StringComparison.Ordinal))
            p = p.Replace("//", "/", StringComparison.Ordinal);
        if (p.Length > 1 && p[^1] == '/')
            p = p[..^1];
        return p;
    }

    public static IApplicationBuilder UseNexusSecurityHeaders(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            ctx.Response.OnStarting(() =>
            {
                var path = NormalizeHeaderPath(ctx.Request.Path.Value);
                // Panel-background assets are immutable (content-addressed by id);
                // they carry their own long-lived Cache-Control from the route so
                // the WebView caches them after one fetch (the Q60 streams over USB-FFS).
                // Route shape: /panel/devices/<deviceId>/background-media/<assetId>/{file,thumbnail}
                var isCacheableBgAsset = path.Contains("/background-media/", StringComparison.OrdinalIgnoreCase)
                    && (path.EndsWith("/file", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith("/thumbnail", StringComparison.OrdinalIgnoreCase));
                var noCacheShell = !isCacheableBgAsset
                    && (NoCacheShellPaths.Contains(path)
                        || path.StartsWith("/panel", StringComparison.OrdinalIgnoreCase));

                if (noCacheShell)
                {
                    ctx.Response.Headers.CacheControl = "no-store, no-cache, max-age=0, must-revalidate";
                    ctx.Response.Headers.Pragma = "no-cache";
                    ctx.Response.Headers.Expires = "0";
                }

                if (!noCacheShell && RevalidateApiPaths.Contains(path.Length > 1 ? path.TrimEnd('/') : path))
                {
                    ctx.Response.Headers.CacheControl = "private, no-cache";
                }

                var contentType = ctx.Response.ContentType ?? string.Empty;
                var isHtml = contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
                var isSandboxHost = path.Equals("/sandbox.html", StringComparison.OrdinalIgnoreCase);
                if (isSandboxHost)
                {
                    ctx.Response.Headers["Content-Security-Policy"] = SandboxContentSecurityPolicy;
                    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                }
                else if (isHtml || noCacheShell)
                {
                    ctx.Response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
                    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                }

                return Task.CompletedTask;
            });
            await next();
        });
}
