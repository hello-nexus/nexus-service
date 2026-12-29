#if DEV_TOOLS
using System;
using System.Collections.Concurrent;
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
    public const string EnvApiUrl = "NEXUS_ASSIST_DEV_API_URL";
    public const string EnvWebCommit = "NEXUS_ASSIST_DEV_WEB_COMMIT";
    public const string EnvRelayCred = "NEXUS_ASSIST_DEV_RELAY_CRED";
    public const string EnvSmbiosManufacturer = "NEXUS_ASSIST_DEV_SMBIOS_MANUFACTURER";
    public const string EnvSmbiosModel = "NEXUS_ASSIST_DEV_SMBIOS_MODEL";
    public const string EnvEligibleAppId = "NEXUS_ASSIST_DEV_ELIGIBLE_APP_ID";

    public string ApiBaseUrl { get; }
    public string WebCommit { get; }
    public string? RelayBuildCredentialOverride { get; }
    public string? SmbiosManufacturerOverride { get; }
    public string? SmbiosModelOverride { get; }
    public string? EligibleAppIdOverride { get; }

    public AssistDevHarness(
        string apiBaseUrl,
        string webCommit,
        string? relayBuildCredentialOverride,
        string? smbiosManufacturerOverride,
        string? smbiosModelOverride,
        string? eligibleAppIdOverride)
    {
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
        var apiUrl = Environment.GetEnvironmentVariable(EnvApiUrl) ?? "https://api.hellonexus.com";
        var webCommit = Environment.GetEnvironmentVariable(EnvWebCommit) ?? "0000000000000000000000000000000000000000";
        var relayCred = Environment.GetEnvironmentVariable(EnvRelayCred);
        var smbiosMfg = Environment.GetEnvironmentVariable(EnvSmbiosManufacturer);
        var smbiosModel = Environment.GetEnvironmentVariable(EnvSmbiosModel);
        var eligibleApp = Environment.GetEnvironmentVariable(EnvEligibleAppId);

        return new AssistDevHarness(
            apiUrl,
            webCommit,
            relayCred,
            smbiosMfg,
            smbiosModel,
            eligibleApp);
    }
}

/// <summary>
/// Dev-only wrapper over <see cref="MarketplaceAppEligibilityChecker"/> that optionally allows
/// a single configured <c>NEXUS_ASSIST_DEV_ELIGIBLE_APP_ID</c> for local integration testing.
/// </summary>
public sealed class DevAppEligibilityChecker : IAppEligibilityChecker
{
    private readonly MarketplaceAppEligibilityChecker _inner;
    private readonly string? _devEligibleAppId;

    public DevAppEligibilityChecker(
        MarketplaceAppEligibilityChecker inner,
        string? devEligibleAppId)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _devEligibleAppId = string.IsNullOrWhiteSpace(devEligibleAppId) ? null : devEligibleAppId.Trim();
    }

    private readonly ConcurrentDictionary<string, bool> _devAppApprovedBy = new(StringComparer.OrdinalIgnoreCase);

    public bool IsDevApp(string appId) =>
        _devEligibleAppId is not null && string.Equals(appId, _devEligibleAppId, StringComparison.Ordinal);

    /// <summary>In-memory approval for the dev app, which has no Marketplace provenance record to hold it. Returns the previous value.</summary>
    public bool SetDevAppApproved(string userId, bool approved) =>
        approved ? !_devAppApprovedBy.TryAdd(userId, true) : _devAppApprovedBy.TryRemove(userId, out _);

    public AppEligibilityStatus GetAppEligibilityStatus(string appId, string userId)
    {
        var status = _inner.GetAppEligibilityStatus(appId, userId);
        return IsDevApp(appId)
            ? status with { MarketplaceVerified = true, Approved = status.DeclaresSupportAssist && _devAppApprovedBy.ContainsKey(userId) }
            : status;
    }

    public bool IsAppEligible(string appId, string userId, out string? failureReason)
    {
        if (IsDevApp(appId))
        {
            failureReason = _devAppApprovedBy.ContainsKey(userId) ? null : $"App '{appId}' support.assist capability has not been approved by the user.";
            return failureReason is null;
        }

        return _inner.IsAppEligible(appId, userId, out failureReason);
    }
}
#endif
