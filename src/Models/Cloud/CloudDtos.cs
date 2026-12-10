using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Models.Profiles;

namespace Nexus.Service.Models.Cloud;

// Wire shapes for api.hellonexus.com (CloudApiClient) and the local /cloud/...
// routes (CloudRoutes). Field names are camelCase on the wire via
// AppJsonContext's naming policy, matching the nexus-api contract.

public sealed class CloudAvatarDto
{
    public string Large { get; set; } = "";
    public string Small { get; set; } = "";
}

public sealed class CloudAccountDto
{
    public string Id { get; set; } = "";
    public string Email { get; set; } = "";
    public bool EmailVerified { get; set; }
    public string Username { get; set; } = "";
    public bool IsPrivate { get; set; }
    public CloudAvatarDto? Avatar { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class CloudAuthSession
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public CloudAccountDto? Account { get; set; }
}

public sealed class CloudRegisterRequest
{
    public string Email { get; set; } = "";
    public string Password { get; set; } = "";
    public string Username { get; set; } = "";
}

public sealed class CloudResendVerificationRequest
{
    public string Email { get; set; } = "";
}

public sealed class CloudLoginRequest
{
    public string Identifier { get; set; } = "";
    public string Password { get; set; } = "";
    public string? DeviceName { get; set; }
    public string? InstallId { get; set; }
}

public sealed class CloudRefreshRequest
{
    public string RefreshToken { get; set; } = "";
}

public sealed class CloudLogoutRequest
{
    public string RefreshToken { get; set; } = "";
}

public sealed class CloudRecoveryStartRequest
{
    public string Email { get; set; } = "";
    public string GrantId { get; set; } = "";
    public string DeviceSecret { get; set; } = "";
}

public sealed class CloudRecoveryStartResponse
{
    public bool Ok { get; set; }
}

public sealed class CloudRecoveryPollRequest
{
    public string GrantId { get; set; } = "";
    public string DeviceSecret { get; set; } = "";

    /// <summary>The code the emailed link's page showed on another device; a match approves the grant in the same call.</summary>
    public string? Code { get; set; }
}

public sealed class CloudRecoveryCompleteRequest
{
    public string Token { get; set; } = "";
    public string GrantId { get; set; } = "";
    public string DeviceSecret { get; set; } = "";
}

/// <summary>Either {status:"pending"|"expired"} or a one-time session grant - all fields optional since the server sends only the relevant subset.</summary>
public sealed class CloudRecoveryPollResponse
{
    public string? Status { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public CloudAccountDto? Account { get; set; }
}

public sealed class CloudChangePasswordRequest
{
    public string? CurrentPassword { get; set; }
    public string NewPassword { get; set; } = "";
}

public sealed class CloudChangeUsernameRequest
{
    public string Username { get; set; } = "";
}

public sealed class CloudSetPrivateRequest
{
    public bool IsPrivate { get; set; }
}

public sealed class CloudDeleteAccountRequest
{
    public string? CurrentPassword { get; set; }
}

public sealed class CloudDevicePutRequest
{
    public string Hostname { get; set; } = "";
    public Dictionary<string, string> Specs { get; set; } = new();
    public string AppVersion { get; set; } = "";
    public string Os { get; set; } = "";
}

/// <summary>One row of GET /account/devices - the machine names behind the installIds on profile rows.</summary>
public sealed class CloudDeviceDto
{
    public string InstallId { get; set; } = "";
    public string Hostname { get; set; } = "";
    public Dictionary<string, string> Specs { get; set; } = new();
    public string? AppVersion { get; set; }
    public string? Os { get; set; }
    public bool Manual { get; set; }
    public string LastSeenAt { get; set; } = "";

    /// <summary>Catalog part id of this machine's case, or null when none is picked. Absent from an older api.</summary>
    public string? CaseId { get; set; }
}

/// <summary>Body of PUT /account/devices/{installId}/case. A null id clears the pick, so it is always written.</summary>
public sealed class CloudDeviceCasePutRequest
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? CaseId { get; set; }
}

public sealed class CloudProfileSummaryDto
{
    /// <summary>The machine that owns this profile. The list endpoint returns every machine's rows; a sync pass keeps only its own.</summary>
    public string InstallId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Revision { get; set; }
    public long SizeBytes { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string UpdatedByInstallId { get; set; } = "";

    /// <summary>Apps that have backed-up data under this profile, sorted. Absent from an older api.</summary>
    public List<string> AppIds { get; set; } = new();
}

public sealed class CloudProfileDto
{
    public string InstallId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Revision { get; set; }
    public long SizeBytes { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string UpdatedByInstallId { get; set; } = "";
    public ProfileExport? Payload { get; set; }

    /// <summary>The profile's backed-up app data, <c>{ appId: { key: data } }</c>; empty when none.</summary>
    public Dictionary<string, Dictionary<string, JsonElement>>? AppData { get; set; }
}

public sealed class CloudPutProfileRequest
{
    public string Name { get; set; } = "";
    public int BaseRevision { get; set; }
    public ProfileExport? Payload { get; set; }

    /// <summary>Always sent by this client; present replaces the profile's cloud app data (even empty), absent leaves it untouched.</summary>
    public Dictionary<string, Dictionary<string, JsonElement>>? AppData { get; set; }
}

/// <summary>200 -> Revision set; 409 -> the CurrentRevision/UpdatedAt/UpdatedByInstallId/Name conflict fields are set instead. Both live on one type since AOT source-gen deserialization can't pick a shape dynamically.</summary>
public sealed class CloudPutProfileResult
{
    public int? Revision { get; set; }
    public int? CurrentRevision { get; set; }
    public string? UpdatedAt { get; set; }
    public string? UpdatedByInstallId { get; set; }
    public string? Name { get; set; }
}

/// <summary>nexus-api's POST /account/avatar returns {large, small} top-level, not nested under an "avatar" key.</summary>
public sealed class CloudAvatarUploadResponse
{
    public string Large { get; set; } = "";
    public string Small { get; set; } = "";
}

/// <summary>The part of nexus-api's GET /billing/me the service itself reads; the route relays the full body untouched.</summary>
public sealed class CloudBillingMe
{
    /// <summary>False while billing is switched off for this caller: its features then grant nothing.</summary>
    public bool Enabled { get; set; }
    public List<string> Features { get; set; } = new();
    public CloudWingmanAllowance? WingmanCloud { get; set; }
}

/// <summary>Wingman Cloud allowance as nexus-api reports it, in /billing/me and in the AI stream's trailing nexus.usage event.</summary>
public sealed class CloudWingmanAllowance
{
    public int UsedPercent { get; set; }
    public string? ResetsAt { get; set; }
    public bool Exhausted { get; set; }
}

/// <summary>Error body of nexus-api's AI route: the usual code and message, plus when a used-up allowance resets or how many seconds a limit asks to wait.</summary>
public sealed class CloudAiErrorBody
{
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? ResetsAt { get; set; }
    public double? RetryAfterSec { get; set; }

    /// <summary>Set when the refusal is the per-account limit on requests in flight, not the request rate.</summary>
    public double? ConcurrencyRetryAfterSec { get; set; }
}

/// <summary>Error body shape assumed for non-2xx cloud responses: a stable machine code (e.g. "email_unverified", "invalid_credentials") plus a human message. RetryAt (ISO timestamp) is set for cooldown errors like username_cooldown.</summary>
public sealed class CloudErrorBody
{
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? RetryAt { get; set; }

    /// <summary>Set only on email_unverified after a correct password, so a username sign-in can offer a resend.</summary>
    public string? Email { get; set; }
}
