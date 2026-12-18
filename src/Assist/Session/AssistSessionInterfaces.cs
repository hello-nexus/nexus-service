using System;
using System.Collections.Generic;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Protocol lifecycle states for the Nexus Assist PC session coordinator (Spec Section 7.1).
/// </summary>
public enum AssistProtocolState
{
    Off = 0,
    OfferOpen = 1,
    AwaitingIdentityApproval = 2,
    ActiveConnected = 3,
    FrozenForResumption = 4,
    Ended = 5,
}

/// <summary>
/// Code display data provided to the host-owned support UI element (Spec Section 2.1).
/// The secret 6 digits are surfaced ONLY through this local UI sink and never sent to cloud/relay.
/// </summary>
public sealed record SupportCodeDisplayData(
    string SessionId,
    string BrandId,
    string BrandName,
    string Locator4,
    string DisplayCode,
    long OfferExpiresAtMonoSeconds,
    int OfferTtlSeconds);

/// <summary>
/// Host UI sink interface for presenting support code data and coarse lifecycle updates.
/// </summary>
public interface ISupportHostUiSink
{
    void OnOfferCodeShown(SupportCodeDisplayData code);
    void OnOfferBurned(string sessionId, string message);
    void OnSessionStateChanged(AssistProtocolState state, string? sessionId);
    void OnSessionEnded(string? sessionId, string reason);
}

public sealed class NullSupportHostUiSink : ISupportHostUiSink
{
    public static readonly NullSupportHostUiSink Instance = new();
    public void OnOfferCodeShown(SupportCodeDisplayData code) { }
    public void OnOfferBurned(string sessionId, string message) { }
    public void OnSessionStateChanged(AssistProtocolState state, string? sessionId) { }
    public void OnSessionEnded(string? sessionId, string reason) { }
}

/// <summary>
/// Identity approval prompt payload (Spec Section 7.4).
/// BrandName comes from nexus-api, never from the app or the rep.
/// </summary>
public sealed record IdentityPromptRequest(
    string ApprovalId,
    string SessionId,
    string BrandName,
    string RepDisplayName,
    string RepId,
    int TimeoutSeconds);

/// <summary>
/// Session extension approval prompt payload (Spec Sections 5.2, 7.3, 7.4).
/// BrandName comes from nexus-api, never from the app or the rep.
/// </summary>
public sealed record ExtensionPromptRequest(
    string ApprovalId,
    string SessionId,
    string BrandName,
    string RepDisplayName,
    string RepId,
    int ExtensionMinutes,
    long NewMaxSessionExpUnixSeconds,
    int TimeoutSeconds);

/// <summary>
/// Shows the customer's Allow or Deny prompt (Spec Section 7.4). The in-app dashboard prompt is the only
/// implementation; tests substitute a recording fake.
/// </summary>
public interface IApprovalService
{
    void ShowIdentityPrompt(IdentityPromptRequest request);
    void CancelPrompt(string approvalId, string reason);
    bool ShowExtensionPrompt(ExtensionPromptRequest request) => false;
}

/// <summary>
/// OS and app environment triggers that MUST immediately end an active support offer or session
/// (Spec Section 7.3).
/// </summary>
public enum SessionEnvironmentEvent
{
    Lock = 1,
    UserSwitch = 2,
    Logoff = 3,
    Sleep = 4,
    AppCapabilityRevoked = 5,
    AppRemoved = 6,
    ServiceStopping = 7,
    ServiceUpdating = 8,
}

/// <summary>
/// OS/environment lifecycle hook (lock, user switch, logoff, sleep, app capability withdrawal).
/// Real Windows WTS/power hooks land in a later Windows track; tests inject a fake monitor.
/// </summary>
public interface ISessionEnvironmentMonitor
{
    event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered;
}

public sealed class NullSessionEnvironmentMonitor : ISessionEnvironmentMonitor
{
    public static readonly NullSessionEnvironmentMonitor Instance = new();
    public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered
    {
        add { }
        remove { }
    }
}

/// <summary>
/// Verifies calling app Marketplace StoreSignature and user-approved support.assist capability
/// before allowing offer creation (Spec Section 6.3 step 1).
/// </summary>
public interface IAppEligibilityChecker
{
    /// <param name="userId">The OS user (SID or uid) whose approval counts.</param>
    bool IsAppEligible(string appId, string userId, out string? failureReason);
}

public sealed class FailClosedAppEligibilityChecker : IAppEligibilityChecker
{
    public static readonly FailClosedAppEligibilityChecker Instance = new();
    public bool IsAppEligible(string appId, string userId, out string? failureReason)
    {
        failureReason = "App eligibility verification is not configured (fail closed).";
        return false;
    }
}

public sealed record AssistCoordinatorOptions(
    string ServiceVersion,
    string WebCommit,
    string RelayBuildCredential,
    int ReconnectBackoffBaseMs = 250);

public sealed record StartOfferResult(
    bool Succeeded,
    SupportCodeDisplayData? Code,
    string? LocalSessionId,
    string? FailureReason)
{
    /// <summary>nexus-api did not answer or is not set up for Remote Assist.</summary>
    public const string ServiceUnavailable = "assist_unavailable";

    /// <summary>nexus-api still holds an older code of this PC (409) or refuses more codes for now (429).</summary>
    public const string TryLater = "assist_try_later";

    /// <summary>nexus-api has no Remote Assist brand for the app (404).</summary>
    public const string NotOffered = "assist_not_offered";

    public static StartOfferResult Ok(SupportCodeDisplayData code, string localSessionId) =>
        new(true, code, localSessionId, null);

    public static StartOfferResult Fail(string reason) =>
        new(false, null, null, reason);
}

public sealed record ExtendSessionResult(
    bool Succeeded,
    long NewMaxSessionExpUnixSeconds,
    long RemainingSessionSeconds,
    string? FailureReason,
    bool Declined = false)
{
    public static ExtendSessionResult Ok(long newMaxSessionExpUnixSeconds, long remainingSessionSeconds) =>
        new(true, newMaxSessionExpUnixSeconds, remainingSessionSeconds, null);

    public static ExtendSessionResult Fail(string reason) =>
        new(false, 0, 0, reason);

    public static ExtendSessionResult CustomerDeclined() =>
        new(false, 0, 0, "Customer declined session extension.", Declined: true);
}

public sealed record RequestExtensionResult(
    bool Succeeded,
    bool Pending,
    bool IsForbidden,
    string? FailureReason)
{
    public static RequestExtensionResult PendingApproval() =>
        new(true, true, false, null);

    public static RequestExtensionResult Forbidden(string reason) =>
        new(false, false, true, reason);

    public static RequestExtensionResult Fail(string reason) =>
        new(false, false, false, reason);
}

/// <summary>
/// Read-only status snapshot returned to the host-owned ui-support-assist element on the desktop caller.
/// DisplayCode is populated only during OfferOpen; RepDisplayName and RepId are populated only after
/// customer identity approval (ActiveConnected / FrozenForResumption).
/// </summary>
public sealed record AssistHostStatusSnapshot(
    AssistProtocolState State,
    string? LocalSessionId,
    string? SessionId,
    string? BrandId,
    string? BrandName,
    string? DisplayCode,
    long OfferRemainingSeconds,
    string? RepDisplayName,
    string? RepId,
    long ElapsedSeconds,
    long RemainingSessionSeconds,
    string Mode,
    bool CanExtend,
    bool Extended,
    bool ExtensionPending = false);
