using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;

namespace Nexus.Service.Store;

/// <summary>
/// Read-only passthrough to the cloud store catalog.
/// </summary>
/// <remarks>
/// The catalog is proxied so its media can be. The CSP the service serves the
/// dashboard under allows the catalog fetch itself (<c>connect-src</c> lists
/// api.hellonexus.com) but not the imagery: <c>img-src</c> has no entry for
/// assets.hellonexus.com, so a screenshot loaded straight from the bucket is
/// blocked. Passing the listing through here is what makes rewriting those URLs
/// onto a same-origin route possible, and a panel with no route off the LAN
/// reaches the catalog for free.
///
/// Only the client's own facts are forwarded (its version, whether the surface
/// has a pointer), so the catalog can answer with versions this machine can
/// actually install.
/// </remarks>
public enum StoreProbeOutcome { Known, Absent, Unavailable }

public readonly record struct StoreProbe(StoreProbeOutcome Outcome, StoreCatalogVersion? Latest);

public sealed class StoreCatalogProxy
{
    private readonly HttpClient _http;

    public const string DefaultCloudApi = "https://api.hellonexus.com";

    public StoreCatalogProxy(HttpClient http) => _http = http;

    public static string CloudApiBase()
    {
        var configured = Environment.GetEnvironmentVariable("NEXUS_CLOUD_API");
        return string.IsNullOrWhiteSpace(configured) ? DefaultCloudApi : configured.TrimEnd('/');
    }

    /// <summary>Storefront listing. Returns null when the catalog is unreachable.</summary>
    public async Task<string?> ListAsync(string? nexusVersion, bool? touch, string? locale, CancellationToken ct) =>
        RewriteMedia(await GetAsync($"/store/apps{Query(nexusVersion, touch, locale)}", ct));

    /// <summary>One app's store page. Returns null when unreachable or unknown.</summary>
    public async Task<string?> DetailAsync(string appId, string? nexusVersion, bool? touch, string? locale, CancellationToken ct)
    {
        if (!AppIds.IsValid(appId)) return null;
        return RewriteMedia(await GetAsync($"/store/apps/{appId}{Query(nexusVersion, touch, locale)}", ct));
    }

    /// <summary>
    /// Asks the store's explicit existence route whether it knows an app id. Absent needs that route's own
    /// <c>{"appId":..,"exists":false}</c> plus a healthy control read; any other answer, including an API that
    /// has no such route yet, is Unavailable.
    /// </summary>
    public async Task<StoreProbe> ProbeAsync(string appId, CancellationToken ct)
    {
        if (!AppIds.IsValid(appId)) return new StoreProbe(StoreProbeOutcome.Unavailable, null);
        try
        {
            using var res = await _http.GetAsync(CloudApiBase() + $"/store/apps/{appId}/exists", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return new StoreProbe(StoreProbeOutcome.Unavailable, null);
            var exists = ParseExists(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false), appId);
            if (exists is null) return new StoreProbe(StoreProbeOutcome.Unavailable, null);

            if (exists.Value)
            {
                // The latest signed record is optional: an app the store knows is Known without it.
                StoreCatalogVersion? latest = null;
                try
                {
                    var detail = await GetAsync($"/store/apps/{appId}{Query(null, null)}", ct).ConfigureAwait(false);
                    latest = detail is null ? null : JsonSerializer.Deserialize(detail, AppJsonContext.Default.StoreCatalogApp)?.Latest;
                }
                catch (JsonException)
                {
                    latest = null;
                }
                return new StoreProbe(StoreProbeOutcome.Known, latest);
            }

            var control = await GetAsync("/store/revoked", ct).ConfigureAwait(false);
            var healthy = control is not null && JsonSerializer.Deserialize(control, AppJsonContext.Default.StoreRevokedResponse) is not null;
            return new StoreProbe(healthy ? StoreProbeOutcome.Absent : StoreProbeOutcome.Unavailable, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new StoreProbe(StoreProbeOutcome.Unavailable, null);
        }
    }

    /// <summary>The route's answer for this id, or null when the body is not exactly that answer.</summary>
    internal static bool? ParseExists(string body, string appId)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("appId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != appId) return null;
            if (!root.TryGetProperty("exists", out var exists) || exists.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            return exists.GetBoolean();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Versions the store has pulled. Returns null when unreachable.</summary>
    public Task<string?> RevokedAsync(CancellationToken ct) => GetAsync("/store/revoked", ct);

    /// <summary>
    /// Points the catalog's absolute media URLs at this service's own proxy. The
    /// dashboard's img-src is 'self', so a cross-origin asset host would render
    /// as a broken image; proxying keeps the cloud contract absolute (a web
    /// storefront wants that) while the in-app client stays same-origin.
    /// </summary>
    public static string? RewriteMedia(string? json)
    {
        if (string.IsNullOrEmpty(json)) return json;
        return json.Replace($"{AssetsBase()}/apps/", "/apps-api/store/media/", StringComparison.Ordinal);
    }

    /// <summary>Assets host the media proxy is allowed to fetch from.</summary>
    public static string AssetsBase()
    {
        var configured = Environment.GetEnvironmentVariable("NEXUS_STORE_ASSETS");
        return string.IsNullOrWhiteSpace(configured) ? StoreInstaller.DefaultAssetsBase : configured.TrimEnd('/');
    }

    /// <summary>Store media is screenshots and icons; anything else the bucket
    /// hands back is refused rather than relayed onto the dashboard origin.</summary>
    private static readonly HashSet<string> MediaContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif", "image/x-icon", "image/svg+xml",
    };

    public const int MaxMediaBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Streams one media object. The path is confined to the assets host's
    /// apps/ prefix, so this can never be turned into a general fetch proxy;
    /// the reply is confined to image types under <see cref="MaxMediaBytes"/>,
    /// so it can never render as a page on the dashboard origin either.
    /// </summary>
    public async Task<(byte[] bytes, string contentType)?> MediaAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("..", StringComparison.Ordinal)) return null;
        try
        {
            using var res = await _http.GetAsync($"{AssetsBase()}/apps/{path}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (!MediaContentTypes.Contains(type)) return null;
            if (res.Content.Headers.ContentLength is > MaxMediaBytes) return null;
            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxMediaBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return (buffer.ToArray(), type.ToLowerInvariant());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[store] media {path} failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Artifact location and hash for a version, which is what the installer
    /// verifies against. A caller never gets to supply those itself.
    /// </summary>
    public Task<string?> DownloadInfoAsync(string appId, string? version, string? nexusVersion, CancellationToken ct)
    {
        if (!AppIds.IsValid(appId)) return Task.FromResult<string?>(null);
        var q = $"?nexusVersion={Uri.EscapeDataString(ClientVersion(nexusVersion))}";
        if (!string.IsNullOrEmpty(version)) q += $"&version={Uri.EscapeDataString(version)}";
        return GetAsync($"/store/apps/{appId}/download{q}", ct);
    }

    /// <summary>Version the catalog checks release minimums against; the dashboard sends none, and an empty one passes every minimum.</summary>
    internal static string ClientVersion(string? requested) => ClientVersion(requested, BuildInfo.Version);

    /// <summary>A local or dev-tools build reports no version: its number is a placeholder, not a release, so the catalog is sent none.</summary>
    internal static string ClientVersion(string? requested, string buildVersion)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return requested;
        var own = buildVersion.TrimStart('v', 'V');
        return own.Contains("-dev", StringComparison.OrdinalIgnoreCase) ? "" : own;
    }

    /// <summary>The catalog query; the dashboard's language travels as a BCP 47 tag so listing copy comes back in it.</summary>
    internal static string Query(string? nexusVersion, bool? touch, string? locale = null)
    {
        var q = $"?nexusVersion={Uri.EscapeDataString(ClientVersion(nexusVersion))}";
        if (touch.HasValue) q += $"&touch={(touch.Value ? "true" : "false")}";
        if (IsLocaleTag(locale)) q += $"&locale={locale}";
        return q;
    }

    /// <summary>A language, optionally a region or script: letters and digits only, so it needs no escaping.</summary>
    internal static bool IsLocaleTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > 12) return false;
        var parts = tag.Split('-');
        if (parts.Length > 2 || parts[0].Length is < 2 or > 3 || !parts[0].All(char.IsAsciiLetterLower)) return false;
        return parts.Length == 1 || (parts[1].Length is >= 2 and <= 8 && parts[1].All(char.IsAsciiLetterOrDigit));
    }

    private async Task<string?> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            using var res = await _http.GetAsync(CloudApiBase() + path, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[store] catalog {path} failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
