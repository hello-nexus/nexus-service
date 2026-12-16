using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Common.ExternalTools;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Store;

/// <summary>
/// Installs a versioned <c>.nexus-app</c> from the asset CDN into the user apps
/// root. The artifact is a zip whose root is the app directory, so it extracts
/// straight into <c>apps/&lt;id&gt;</c>.
/// </summary>
/// <remarks>
/// The caller supplies an id, a version and the expected hash from the store
/// catalog; the URL is composed here, so a page can never aim the download at
/// another host. The hash is the trust pin - an artifact that does not match is
/// deleted, never installed - and the extracted manifest has to agree with what
/// was asked for, or a mislabeled artifact would install under the wrong id.
/// </remarks>
public sealed class StoreInstaller
{
    private readonly HttpClient _http;
    private readonly AppRegistry _registry;
    private readonly Func<string?> _userRoot;
    private readonly string _publicKey;
    private readonly Nexus.Service.Telemetry.ITelemetry? _telemetry;
    private readonly StoreProvenanceStore? _provenance;

    // One install per app at a time: two installs of one app share its staging paths and swap.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>Default asset host. NEXUS_STORE_ASSETS points it elsewhere for local testing.</summary>
    public const string DefaultAssetsBase = "https://assets.hellonexus.com";

    public StoreInstaller(HttpClient http, AppRegistry registry, Nexus.Service.Telemetry.ITelemetry? telemetry = null, StoreProvenanceStore? provenance = null)
        : this(http, registry, DefaultUserRoot, telemetry: telemetry, provenance: provenance)
    {
    }

    /// <summary>Test seam: supplies the user apps root and the store signing key.</summary>
    public StoreInstaller(HttpClient http, AppRegistry registry, Func<string?> userRoot, string publicKeySpki = StoreSignature.PublicKeySpki, Nexus.Service.Telemetry.ITelemetry? telemetry = null, StoreProvenanceStore? provenance = null)
    {
        _telemetry = telemetry;
        _http = http;
        _registry = registry;
        _userRoot = userRoot;
        _publicKey = publicKeySpki;
        _provenance = provenance;
    }

    public static string AssetsBase()
    {
        var configured = Environment.GetEnvironmentVariable("NEXUS_STORE_ASSETS");
        return string.IsNullOrWhiteSpace(configured) ? DefaultAssetsBase : configured.TrimEnd('/');
    }

    public static string ArtifactUrl(string appId, string version) =>
        $"{AssetsBase()}/apps/{appId}/{version}.nexus-app";

    /// <summary>
    /// Semver, tight enough to sit in a URL path segment: digits, dots, and an
    /// optional prerelease of ASCII word characters.
    /// </summary>
    public static bool IsValidVersion(string? version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > 64) return false;
        var dashSeen = false;
        var digits = 0;
        var dots = 0;
        foreach (var c in version)
        {
            if (c >= '0' && c <= '9') { digits++; continue; }
            if (c == '.') { if (!dashSeen) dots++; continue; }
            if (c == '-') { dashSeen = true; continue; }
            if (dashSeen && (char.IsAsciiLetterOrDigit(c) || c == '.')) continue;
            return false;
        }
        return digits > 0 && dots == 2 && version[0] != '.' && version[^1] != '.';
    }

    public Task<StoreInstallResponse> InstallAsync(StoreInstallRequest req, CancellationToken ct, string reason = Nexus.Service.Telemetry.AppLifecycleTelemetry.ReasonUser) =>
        GatedAsync(req, replaceOnly: false, reason, ct);

    /// <summary>Installs over an app already on disk, and refuses (not_installed) once it is gone, so an uninstall that lands mid-download stays uninstalled.</summary>
    public Task<StoreInstallResponse> UpdateAsync(StoreInstallRequest req, CancellationToken ct) =>
        GatedAsync(req, replaceOnly: true, Nexus.Service.Telemetry.AppLifecycleTelemetry.ReasonAuto, ct);

    /// <summary>Runs <paramref name="action"/> under the app's install gate, so it never overlaps a staging swap.</summary>
    public async Task<T> WithAppGateAsync<T>(string appId, Func<T> action, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        { return action(); }
        finally
        { gate.Release(); }
    }

    private async Task<StoreInstallResponse> GatedAsync(StoreInstallRequest req, bool replaceOnly, string reason, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(req.AppId ?? "", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        { return await InstallCoreAsync(req, replaceOnly, reason, ct).ConfigureAwait(false); }
        finally
        { gate.Release(); }
    }

    private async Task<StoreInstallResponse> InstallCoreAsync(StoreInstallRequest req, bool replaceOnly, string reason, CancellationToken ct)
    {
        var appId = req.AppId ?? "";
        var version = req.Version ?? "";
        var fail = (string reason) => new StoreInstallResponse { AppId = appId, Version = version, Ok = false, Reason = reason };

        if (!AppIds.IsValid(appId)) return fail("invalid_app_id");
        if (!IsValidVersion(version)) return fail("invalid_version");
        if (string.IsNullOrWhiteSpace(req.Sha256)) return fail("missing_hash");
        if (!StoreSignature.Verify(appId, version, req.Sha256!, req.Signature, _publicKey)) return fail("signature_invalid");

        var userRoot = _userRoot();
        if (string.IsNullOrEmpty(userRoot)) return fail("no_user_apps_dir");

        // Stage beside the destination so the final swap is a rename on the same
        // volume, and a failed install never leaves a half-written app behind.
        var staging = Path.Combine(userRoot, $".{appId}.{version}.staging");
        var archive = staging + ".nexus-app";
        string? installedOver = null;
        try
        {
            if (!AppInstallPaths.SecureUserRoots())
                return fail("apps_dir_untrusted");
            Directory.CreateDirectory(userRoot);
            CleanUp(staging, archive);

            try
            {
                await VerifiedDownload.DownloadAsync(_http, ArtifactUrl(appId, version), archive, req.Sha256!, req.Size, ct)
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                return fail("hash_mismatch");
            }
            catch (HttpRequestException)
            {
                return fail("artifact_unavailable");
            }

            Directory.CreateDirectory(staging);
            try
            {
                // Refuses entries that escape the destination, so a hostile
                // archive cannot write outside the staging dir.
                ZipFile.ExtractToDirectory(archive, staging, overwriteFiles: true);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return fail("bad_archive");
            }

            if (!ManifestAgrees(staging, appId, version, out var declaredSupportAssist)) return fail("manifest_mismatch");
            string? manifestSha256 = null;
            if (_provenance is not null && declaredSupportAssist)
            {
                try
                {
                    manifestSha256 = StoreProvenanceStore.ComputeFileSha256Hex(Path.Combine(staging, "manifest.json"));
                }
                catch (Exception ex)
                {
                    Nexus.Service.Platform.ServiceLog.Warn($"[store] failed to hash manifest for assist provenance ({appId}@{version}): {ex.GetType().Name}: {ex.Message}");
                }
            }

            var dest = Path.Combine(userRoot, appId);
            if (replaceOnly && !Directory.Exists(dest)) return fail("not_installed");
            var previous = Directory.Exists(dest) ? Nexus.Service.Telemetry.AppLifecycleTelemetry.ReadVersion(dest) ?? "unknown" : null;
            // Moved aside, not deleted: a file the service is streaming from the app
            // (Windows) fails the rename and leaves the installed copy whole, where a
            // recursive delete would stop halfway.
            var aside = Path.Combine(userRoot, $".{appId}.replaced");
            DeleteDir(aside);
            if (Directory.Exists(dest)) Directory.Move(dest, aside);
            try
            { Directory.Move(staging, dest); }
            catch
            {
                try
                { if (Directory.Exists(aside) && !Directory.Exists(dest)) Directory.Move(aside, dest); }
                catch (Exception rollback)
                { Console.Error.WriteLine($"[store] {appId} left in {aside}: {rollback.Message}"); }
                throw;
            }
            DeleteDir(aside);
            installedOver = previous;
            // Record verified Marketplace provenance. Auto-updates (replaceOnly or ReasonAuto)
            // never auto-approve a newly added support.assist capability (approve-on-update flow).
            // Provenance I/O failures must never alter the outcome of a normal install/update;
            // they fail closed for assist eligibility only.
            if (_provenance is not null)
            {
                try
                {
                    if (declaredSupportAssist && manifestSha256 is not null)
                    {
                        _provenance.RecordMarketplaceInstall(
                            appId: appId,
                            version: version,
                            archiveSha256: req.Sha256!,
                            signature: req.Signature!,
                            manifestSha256: manifestSha256,
                            declaredSupportAssist: true,
                            explicitUserInstallApproval: false,
                            isDeveloperMode: false);
                    }
                    else
                    {
                        // Non-assist app (or manifest hash failed): remove any prior record if an
                        // update dropped support.assist; otherwise performs zero disk I/O.
                        _provenance.RecordMarketplaceInstall(
                            appId: appId,
                            version: version,
                            archiveSha256: req.Sha256!,
                            signature: req.Signature!,
                            manifestSha256: manifestSha256 ?? string.Empty,
                            declaredSupportAssist: false,
                            explicitUserInstallApproval: false,
                            isDeveloperMode: false);
                    }
                }
                catch (Exception ex)
                {
                    Nexus.Service.Platform.ServiceLog.Warn($"[store] provenance update failed for {appId}@{version} (assist fail-closed): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[store] install {appId}@{version} failed: {ex.GetType().Name}: {ex.Message}");
            return fail("install_failed");
        }
        finally
        {
            CleanUp(staging, archive);
        }

        _registry.Refresh();
        if (installedOver is null)
            Nexus.Service.Telemetry.AppLifecycleTelemetry.Installed(_telemetry, appId, version, reason);
        else if (installedOver != version)
            Nexus.Service.Telemetry.AppLifecycleTelemetry.Updated(_telemetry, appId, version, installedOver, reason);
        return new StoreInstallResponse { AppId = appId, Version = version, Ok = true };
    }

    /// <summary>The artifact has to describe the app that was asked for.</summary>
    private static bool ManifestAgrees(string dir, string appId, string version, out bool declaredSupportAssist)
    {
        declaredSupportAssist = false;
        var path = Path.Combine(dir, "manifest.json");
        if (!File.Exists(path)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("capabilities", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && caps.TryGetProperty("support.assist", out var sa)
                && sa.ValueKind == JsonValueKind.True)
            {
                declaredSupportAssist = true;
            }
            return root.TryGetProperty("id", out var id)
                && root.TryGetProperty("version", out var ver)
                && id.ValueKind == JsonValueKind.String
                && ver.ValueKind == JsonValueKind.String
                && string.Equals(id.GetString(), appId, StringComparison.Ordinal)
                && string.Equals(ver.GetString(), version, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void CleanUp(string staging, string archive)
    {
        DeleteDir(staging);
        try { if (File.Exists(archive)) File.Delete(archive); } catch { /* best effort */ }
    }

    private static void DeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    private static string? DefaultUserRoot()
    {
        foreach (var root in AppInstallPaths.Enumerate())
        {
            if (root.Source == AppInstallPaths.Source.User) return root.Path;
        }
        return null;
    }
}
