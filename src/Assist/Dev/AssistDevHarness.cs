#if DEV_TOOLS
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Session;

namespace Nexus.Service.Assist.Dev;

/// <summary>
/// Development-only harness for running the real Nexus Assist host on macOS or lab machines
/// for integration testing. Compiled ONLY when DEV_TOOLS is defined and completely absent from
/// distribution builds.
/// </summary>
public sealed class AssistDevHarness
{
    public const string EnvDirKeysJson = "NEXUS_ASSIST_DEV_DIR_KEYS_JSON";
    public const string EnvDirKeyId = "NEXUS_ASSIST_DEV_DIR_KEY_ID";
    public const string EnvDirKeySpki = "NEXUS_ASSIST_DEV_DIR_KEY_SPKI";
    public const string EnvDirUrl = "NEXUS_ASSIST_DEV_DIR_URL";
    public const string EnvDirMinVersion = "NEXUS_ASSIST_DEV_DIR_MIN_VERSION";
    public const string EnvApiUrl = "NEXUS_ASSIST_DEV_API_URL";
    public const string EnvWebCommit = "NEXUS_ASSIST_DEV_WEB_COMMIT";
    public const string EnvRelayCred = "NEXUS_ASSIST_DEV_RELAY_CRED";
    public const string EnvSmbiosManufacturer = "NEXUS_ASSIST_DEV_SMBIOS_MANUFACTURER";
    public const string EnvSmbiosModel = "NEXUS_ASSIST_DEV_SMBIOS_MODEL";
    public const string EnvEligibleAppId = "NEXUS_ASSIST_DEV_ELIGIBLE_APP_ID";

    public PinnedKeySet DirectoryRootKeys { get; }
    public string? DirectoryUrl { get; }
    public ulong PinnedMinVersion { get; }
    public string ApiBaseUrl { get; }
    public string WebCommit { get; }
    public string? RelayBuildCredentialOverride { get; }
    public string? SmbiosManufacturerOverride { get; }
    public string? SmbiosModelOverride { get; }
    public string? EligibleAppIdOverride { get; }

    public AssistDevHarness(
        PinnedKeySet directoryRootKeys,
        string? directoryUrl,
        ulong pinnedMinVersion,
        string apiBaseUrl,
        string webCommit,
        string? relayBuildCredentialOverride,
        string? smbiosManufacturerOverride,
        string? smbiosModelOverride,
        string? eligibleAppIdOverride)
    {
        DirectoryRootKeys = directoryRootKeys ?? PinnedKeySet.Empty;
        DirectoryUrl = directoryUrl;
        PinnedMinVersion = pinnedMinVersion == 0 ? 1 : pinnedMinVersion;
        ApiBaseUrl = string.IsNullOrWhiteSpace(apiBaseUrl) ? "https://api.hellonexus.com" : apiBaseUrl.TrimEnd('/');
        WebCommit = StrictJsonReader.IsLowercaseHex(webCommit, 40)
            ? webCommit
            : "0000000000000000000000000000000000000000";
        RelayBuildCredentialOverride = string.IsNullOrWhiteSpace(relayBuildCredentialOverride) ? null : relayBuildCredentialOverride.Trim();
        SmbiosManufacturerOverride = string.IsNullOrWhiteSpace(smbiosManufacturerOverride) ? null : smbiosManufacturerOverride.Trim();
        SmbiosModelOverride = string.IsNullOrWhiteSpace(smbiosModelOverride) ? null : smbiosModelOverride.Trim();
        EligibleAppIdOverride = string.IsNullOrWhiteSpace(eligibleAppIdOverride) ? null : eligibleAppIdOverride.Trim();
    }

    public static AssistDevHarness LoadFromEnvironment()
    {
        var keys = LoadDevDirectoryKeys(
            Environment.GetEnvironmentVariable(EnvDirKeysJson),
            Environment.GetEnvironmentVariable(EnvDirKeyId),
            Environment.GetEnvironmentVariable(EnvDirKeySpki));

        ulong minVersion = 1;
        var minVerRaw = Environment.GetEnvironmentVariable(EnvDirMinVersion);
        if (!string.IsNullOrWhiteSpace(minVerRaw) && ulong.TryParse(minVerRaw.Trim(), out var parsedMin) && parsedMin >= 1)
            minVersion = parsedMin;

        var dirUrl = Environment.GetEnvironmentVariable(EnvDirUrl);
        var apiUrl = Environment.GetEnvironmentVariable(EnvApiUrl) ?? "https://api.hellonexus.com";
        var webCommit = Environment.GetEnvironmentVariable(EnvWebCommit) ?? "0000000000000000000000000000000000000000";
        var relayCred = Environment.GetEnvironmentVariable(EnvRelayCred);
        var smbiosMfg = Environment.GetEnvironmentVariable(EnvSmbiosManufacturer);
        var smbiosModel = Environment.GetEnvironmentVariable(EnvSmbiosModel);
        var eligibleApp = Environment.GetEnvironmentVariable(EnvEligibleAppId);

        return new AssistDevHarness(
            keys,
            string.IsNullOrWhiteSpace(dirUrl) ? null : dirUrl.Trim(),
            minVersion,
            apiUrl,
            webCommit,
            relayCred,
            smbiosMfg,
            smbiosModel,
            eligibleApp);
    }

    internal static PinnedKeySet LoadDevDirectoryKeys(string? keysJson, string? singleKid, string? singleSpki)
    {
        var entries = new List<PinnedKeyEntry>();
        var purposes = new[] { AssistKeyPurposes.BrandDirectory };

        if (!string.IsNullOrWhiteSpace(keysJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(keysJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String
                            && PinnedKeyEntry.TryDecodeSpkiBase64(prop.Value.GetString(), out var spki))
                        {
                            entries.Add(new PinnedKeyEntry(prop.Name, spki, 0, long.MaxValue, purposes));
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Fail closed on malformed dev key JSON.
                return PinnedKeySet.Empty;
            }
        }
        else if (!string.IsNullOrWhiteSpace(singleKid) && PinnedKeyEntry.TryDecodeSpkiBase64(singleSpki, out var spki))
        {
            entries.Add(new PinnedKeyEntry(singleKid.Trim(), spki, 0, long.MaxValue, purposes));
        }

        return entries.Count > 0 ? new PinnedKeySet(entries) : PinnedKeySet.Empty;
    }
}

/// <summary>
/// Dev-only <see cref="INativeApprovalService"/> that captures the current pending identity
/// approval prompt so the dev identity-decision route on the desktop caller can approve or decline it
/// during macOS integration tests.
/// </summary>
public sealed class DevNativeApprovalService : INativeApprovalService
{
    private readonly object _gate = new();
    private NativeIdentityPromptRequest? _pending;
    private NativeExtensionPromptRequest? _pendingExtension;

    public NativeIdentityPromptRequest? PendingPrompt
    {
        get { lock (_gate) return _pending; }
    }

    public NativeExtensionPromptRequest? PendingExtensionPrompt
    {
        get { lock (_gate) return _pendingExtension; }
    }

    public void ShowIdentityPrompt(NativeIdentityPromptRequest request)
    {
        lock (_gate)
        {
            _pending = request;
        }
    }

    public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
    {
        lock (_gate)
        {
            _pendingExtension = request;
            return true;
        }
    }

    public void CancelPrompt(string approvalId, string reason) => ClearPending(approvalId);

    internal void ClearPending(string approvalId)
    {
        lock (_gate)
        {
            if (_pending is not null && string.Equals(_pending.ApprovalId, approvalId, StringComparison.Ordinal))
            {
                _pending = null;
            }
            if (_pendingExtension is not null && string.Equals(_pendingExtension.ApprovalId, approvalId, StringComparison.Ordinal))
            {
                _pendingExtension = null;
            }
        }
    }
}

/// <summary>
/// Dev-only wrapper over <see cref="MarketplaceAppEligibilityChecker"/> that optionally allows
/// a single configured <c>NEXUS_ASSIST_DEV_ELIGIBLE_APP_ID</c> (still requiring that app id to be
/// listed in the K_dir-signed brand directory) for macOS integration testing.
/// </summary>
public sealed class DevAppEligibilityChecker : IAppEligibilityChecker
{
    private readonly MarketplaceAppEligibilityChecker _inner;
    private readonly IBrandDirectoryService _directoryService;
    private readonly IAssistClock _clock;
    private readonly string? _devEligibleAppId;

    public DevAppEligibilityChecker(
        MarketplaceAppEligibilityChecker inner,
        IBrandDirectoryService directoryService,
        IAssistClock clock,
        string? devEligibleAppId)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _directoryService = directoryService ?? throw new ArgumentNullException(nameof(directoryService));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _devEligibleAppId = string.IsNullOrWhiteSpace(devEligibleAppId) ? null : devEligibleAppId.Trim();
    }

    private int _devAppApproved;

    private bool DevAppApproved => Volatile.Read(ref _devAppApproved) == 1;

    public bool IsDevApp(string appId) =>
        _devEligibleAppId is not null && string.Equals(appId, _devEligibleAppId, StringComparison.Ordinal);

    /// <summary>In-memory approval for the dev app, which has no Marketplace provenance record to hold it. Returns the previous value.</summary>
    public bool SetDevAppApproved(bool approved) => Interlocked.Exchange(ref _devAppApproved, approved ? 1 : 0) == 1;

    public AppEligibilityStatus GetAppEligibilityStatus(string appId, ISmbiosProofChecker smbiosProofChecker)
    {
        var status = _inner.GetAppEligibilityStatus(appId, smbiosProofChecker);
        return IsDevApp(appId)
            ? status with { MarketplaceVerified = true, Approved = status.DeclaresSupportAssist && DevAppApproved }
            : status;
    }

    public bool HasAnyEligibleOrDevApp() =>
        !string.IsNullOrEmpty(_devEligibleAppId) || _inner.HasAnyInstalledSupportAssistApp();

    public bool IsLocallyEligible(string appId, out string? failureReason)
    {
        if (IsDevApp(appId))
        {
            failureReason = DevAppApproved ? null : $"App '{appId}' support.assist capability has not been approved by the user.";
            return failureReason is null;
        }

        return _inner.IsLocallyEligible(appId, out failureReason);
    }

    public bool IsAppEligible(string appId, out string? failureReason)
    {
        if (IsDevApp(appId))
        {
            if (!IsLocallyEligible(appId, out failureReason))
                return false;
            if (!_directoryService.TryFindActiveBrandForApp(appId, _clock.UtcNowUnixSeconds, out var brand, out var dirFailure)
                || brand is null)
            {
                failureReason = $"Dev app '{appId}' is not listed as an active entry point in the signed brand directory ({dirFailure}).";
                return false;
            }
            failureReason = null;
            return true;
        }

        return _inner.IsAppEligible(appId, out failureReason);
    }
}
#endif
