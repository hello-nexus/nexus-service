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
/// Native identity approval prompt payload (Spec Section 7.4).
/// BrandName MUST be directory-owned (from K_dir), never taken from untrusted inputs.
/// </summary>
public sealed record NativeIdentityPromptRequest(
    string ApprovalId,
    string SessionId,
    string BrandName,
    string RepDisplayName,
    string RepId,
    int TimeoutSeconds);

/// <summary>
/// Native session extension approval prompt payload (Spec Sections 5.2, 7.3, 7.4).
/// BrandName MUST be directory-owned (from K_dir), never taken from untrusted inputs.
/// </summary>
public sealed record NativeExtensionPromptRequest(
    string ApprovalId,
    string SessionId,
    string BrandName,
    string RepDisplayName,
    string RepId,
    int ExtensionMinutes,
    long NewMaxSessionExpUnixSeconds,
    int TimeoutSeconds);

/// <summary>
/// Interface to the native Windows helper/tray approval service (Spec Section 7.4).
/// Real Windows named-pipe integration lands in a later track; this track defines the interface
/// and tests against a fake.
/// </summary>
public interface INativeApprovalService
{
    void ShowIdentityPrompt(NativeIdentityPromptRequest request);
    void CancelPrompt(string approvalId, string reason);
    bool ShowExtensionPrompt(NativeExtensionPromptRequest request) => false;
}

public sealed class FailClosedNativeApprovalService : INativeApprovalService
{
    public static readonly FailClosedNativeApprovalService Instance = new();
    public void ShowIdentityPrompt(NativeIdentityPromptRequest request) { }
    public void CancelPrompt(string approvalId, string reason) { }
    public bool ShowExtensionPrompt(NativeExtensionPromptRequest request) => false;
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
    bool IsAppEligible(string appId, out string? failureReason);

    /// <summary>
    /// Performs local app eligibility checks (Marketplace provenance, signature, manifest, user approval)
    /// without requiring a remote brand directory fetch first.
    /// </summary>
    bool IsLocallyEligible(string appId, out string? failureReason) => IsAppEligible(appId, out failureReason);
}

public sealed class FailClosedAppEligibilityChecker : IAppEligibilityChecker
{
    public static readonly FailClosedAppEligibilityChecker Instance = new();
    public bool IsAppEligible(string appId, out string? failureReason)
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
    public static StartOfferResult Ok(SupportCodeDisplayData code, string localSessionId) =>
        new(true, code, localSessionId, null);

    public static StartOfferResult Fail(string reason) =>
        new(false, null, null, reason);
}

public sealed record ExtendSessionResult(
    bool Succeeded,
    long NewMaxSessionExpUnixSeconds,
    long RemainingSessionSeconds,
    string? FailureReason)
{
    public static ExtendSessionResult Ok(long newMaxSessionExpUnixSeconds, long remainingSessionSeconds) =>
        new(true, newMaxSessionExpUnixSeconds, remainingSessionSeconds, null);

    public static ExtendSessionResult Fail(string reason) =>
        new(false, 0, 0, reason);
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
/// Customer-visible diagnostics export status for the live session indicator (PLAN Section 4.8).
/// Carries metadata only (kind, export_id, total_bytes, sha256_digest, timestamps), never content.
/// </summary>
public sealed record AssistExportActivitySnapshot(
    string ExportId,
    string Kind,
    string Status,
    long TotalBytes,
    string Sha256Digest,
    ulong StartedAtUtcMs,
    ulong? CompletedAtUtcMs);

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
    bool ExtensionPending = false,
    AssistExportActivitySnapshot? ActiveExport = null,
    IReadOnlyList<AssistExportActivitySnapshot>? CompletedExports = null);
