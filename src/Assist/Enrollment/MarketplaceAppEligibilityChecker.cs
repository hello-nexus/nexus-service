using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Session;
using Nexus.Service.Store;
using Nexus.Service.Widgets;

namespace Nexus.Service.Assist.Enrollment;

public sealed record AppEligibilityStatus(
    string AppId,
    bool MarketplaceVerified,
    bool DeclaresSupportAssist,
    bool Approved,
    bool? DirectoryListed,
    bool? PcEligible,
    string? BrandId,
    string? BrandName);

/// <summary>
/// Production <see cref="IAppEligibilityChecker"/> per PLAN.md Section 7.2 and Spec Section 6.3 step 1.
/// Requires all of:
/// 1. App is installed in the user Marketplace root (never bundled or side-loaded).
/// 2. Not a symlink/reparse point and not a Developer-mode copy.
/// 3. Valid Marketplace <see cref="StoreSignature"/> over (appId, version, archiveSha256).
/// 4. On-disk manifest.json SHA-256 matches the verified Marketplace extraction digest.
/// 5. Signed manifest declares <c>capabilities["support.assist"] == true</c>.
/// 6. User explicitly approved <c>support.assist</c> for this app (approve-on-update flow).
/// 7. Active, unexpired K_dir-signed brand directory lists <paramref name="appId"/> as an entry point.
/// </summary>
public sealed class MarketplaceAppEligibilityChecker : IAppEligibilityChecker
{
    private readonly AppRegistry _registry;
    private readonly StoreProvenanceStore _provenance;
    private readonly IBrandDirectoryService _directoryService;
    private readonly IAssistClock _clock;
    private readonly string _storePublicKeySpki;

    public MarketplaceAppEligibilityChecker(
        AppRegistry registry,
        StoreProvenanceStore provenance,
        IBrandDirectoryService directoryService,
        IAssistClock? clock = null,
        string storePublicKeySpki = StoreSignature.PublicKeySpki)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
        _directoryService = directoryService ?? throw new ArgumentNullException(nameof(directoryService));
        _clock = clock ?? SystemAssistClock.Instance;
        _storePublicKeySpki = storePublicKeySpki ?? throw new ArgumentNullException(nameof(storePublicKeySpki));
    }

    public bool IsAppEligible(string appId, out string? failureReason)
    {
        if (!IsLocallyApprovedMarketplaceApp(appId, out failureReason))
            return false;

        if (!_directoryService.TryFindActiveBrandForApp(appId, _clock.UtcNowUnixSeconds, out var brand, out var dirFailure)
            || brand is null)
        {
            failureReason = $"App '{appId}' is not listed as an active entry point in the signed brand directory ({dirFailure}).";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <summary>
    /// Returns true if at least one installed app passes all local Marketplace + StoreSignature +
    /// approved support.assist checks (used to gate brand directory polling so users without an
    /// approved support.assist app generate zero network traffic).
    /// </summary>
    public bool HasAnyInstalledSupportAssistApp()
    {
        foreach (var entry in _registry.All())
        {
            if (IsLocallyApprovedMarketplaceApp(entry.Id, out _))
                return true;
        }
        return false;
    }

    public bool IsLocallyEligible(string appId, out string? failureReason)
        => IsLocallyApprovedMarketplaceApp(appId, out failureReason);

    internal bool IsLocallyApprovedMarketplaceApp(string appId, out string? failureReason)
    {
        if (!VerifyLocalMarketplaceIntegrity(appId, out var prov, out failureReason) || prov is null)
            return false;

        if (!prov.SupportAssistApproved)
        {
            failureReason = $"App '{appId}' support.assist capability has not been approved by the user.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <summary>
    /// Returns a read-only local eligibility snapshot for <paramref name="appId"/> without performing
    /// any network fetch (reads only local registry, provenance, cached directory, and SMBIOS).
    /// </summary>
    public AppEligibilityStatus GetAppEligibilityStatus(string appId, ISmbiosProofChecker smbiosProofChecker)
    {
        ArgumentNullException.ThrowIfNull(smbiosProofChecker);

        bool declaresSupportAssist = false;
        if (AppIds.IsValid(appId) && _registry.TryGet(appId, out var entry))
        {
            declaresSupportAssist = entry.Manifest.Capabilities.SupportAssist;
        }

        bool marketplaceVerified = VerifyLocalMarketplaceCore(appId, requireSupportAssist: false, out _, out var prov, out _);
        bool approved = marketplaceVerified && declaresSupportAssist && prov is not null && prov.SupportAssistApproved;

        bool? directoryListed = null;
        bool? pcEligible = null;
        string? brandId = null;
        string? brandName = null;

        // Only inspect an already-loaded local directory (never trigger a network fetch).
        var nowUnix = _clock.UtcNowUnixSeconds;
        if (_directoryService.TryGetActiveDirectory(nowUnix, out var activeDir, out _) && activeDir is not null)
        {
            if (_directoryService.TryFindActiveBrandForApp(appId, nowUnix, out var brand, out _) && brand is not null)
            {
                directoryListed = true;
                brandId = brand.BrandId;
                brandName = brand.SanitizedDisplayName;
                pcEligible = smbiosProofChecker.Check(brand).IsMatched;
            }
            else
            {
                directoryListed = false;
            }
        }

        return new AppEligibilityStatus(
            AppId: appId,
            MarketplaceVerified: marketplaceVerified,
            DeclaresSupportAssist: declaresSupportAssist,
            Approved: approved,
            DirectoryListed: directoryListed,
            PcEligible: pcEligible,
            BrandId: brandId,
            BrandName: brandName);
    }

    /// <summary>
    /// Verifies all local Marketplace integrity checks (installed in user root, not symlink/reparse point,
    /// non-dev provenance, version match, valid StoreSignature, on-disk manifest.json SHA-256 matches provenance,
    /// and manifest declares support.assist) without requiring prior user approval.
    /// </summary>
    public bool VerifyLocalMarketplaceIntegrity(string appId, out string? failureReason)
        => VerifyLocalMarketplaceIntegrity(appId, out _, out failureReason);

    private bool VerifyLocalMarketplaceIntegrity(string appId, out StoreInstallProvenance? provenanceRecord, out string? failureReason)
        => VerifyLocalMarketplaceCore(appId, requireSupportAssist: true, out _, out provenanceRecord, out failureReason);

    private bool VerifyLocalMarketplaceCore(
        string appId,
        bool requireSupportAssist,
        out AppEntry? registryEntry,
        out StoreInstallProvenance? provenanceRecord,
        out string? failureReason)
    {
        registryEntry = null;
        provenanceRecord = null;
        if (!AppIds.IsValid(appId))
        {
            failureReason = "Invalid app id.";
            return false;
        }

        if (!_registry.TryGet(appId, out var entry))
        {
            failureReason = $"App '{appId}' is not installed.";
            return false;
        }

        if (entry.Source != AppInstallPaths.Source.User)
        {
            failureReason = $"App '{appId}' is not a Marketplace install (bundled or side-loaded copies do not qualify).";
            return false;
        }

        if (IsReparsePointOrSymlink(entry.RootPath))
        {
            failureReason = $"App '{appId}' directory is a symlink or reparse point (Developer mode copies do not qualify).";
            return false;
        }

        var manifestPath = Path.Combine(entry.RootPath, "manifest.json");
        if (!File.Exists(manifestPath) || IsReparsePointOrSymlink(manifestPath))
        {
            failureReason = $"App '{appId}' manifest is missing or a symlink.";
            return false;
        }

        if (requireSupportAssist && !entry.Manifest.Capabilities.SupportAssist)
        {
            failureReason = $"App '{appId}' manifest does not declare the support.assist capability.";
            return false;
        }

        if (!_provenance.TryGet(appId, out var prov) || prov is null)
        {
            failureReason = $"App '{appId}' has no Marketplace store signature provenance (side-loaded copies do not qualify).";
            return false;
        }

        if (prov.IsDeveloperMode)
        {
            failureReason = $"App '{appId}' is a Developer mode copy and does not qualify for Remote Assist.";
            return false;
        }

        if (!string.Equals(prov.Version, entry.Manifest.Version, StringComparison.Ordinal))
        {
            failureReason = $"App '{appId}' installed version '{entry.Manifest.Version}' does not match signed Marketplace version '{prov.Version}'.";
            return false;
        }

        if (!StoreSignature.Verify(appId, prov.Version, prov.ArchiveSha256, prov.Signature, _storePublicKeySpki))
        {
            failureReason = $"App '{appId}' failed Marketplace StoreSignature verification.";
            return false;
        }

        string diskManifestHash;
        try
        {
            diskManifestHash = StoreProvenanceStore.ComputeFileSha256Hex(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failureReason = $"App '{appId}' manifest could not be read for integrity verification.";
            return false;
        }

        if (string.IsNullOrEmpty(prov.ManifestSha256)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(diskManifestHash),
                Encoding.ASCII.GetBytes(prov.ManifestSha256.ToLowerInvariant())))
        {
            failureReason = $"App '{appId}' manifest digest does not match the signed Marketplace install.";
            return false;
        }

        registryEntry = entry;
        provenanceRecord = prov;
        failureReason = null;
        return true;
    }

    private static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }
}
