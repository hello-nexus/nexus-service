using System;
using System.Security.Cryptography;
using Nexus.Service.Assist.Directory;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Conservative monotonic clock anchor established on offer creation (Spec Section 5.3).
/// Anchored to mono_req_start (never mono_req_end) so network delay only shortens local validity
/// and can never extend a lease past 180 seconds from issuance.
/// </summary>
public sealed class AssistServerClockAnchor
{
    public const long MaxOfferRttSeconds = 15;
    public const long ConservativeDriftMarginSeconds = 2;

    public long MonoReqStartSeconds { get; }
    public long MonoReqEndSeconds { get; }
    public long ServerTimeUnixSeconds { get; }

    private AssistServerClockAnchor(long monoReqStartSeconds, long monoReqEndSeconds, long serverTimeUnixSeconds)
    {
        MonoReqStartSeconds = monoReqStartSeconds;
        MonoReqEndSeconds = monoReqEndSeconds;
        ServerTimeUnixSeconds = serverTimeUnixSeconds;
    }

    public static bool TryCreate(
        long monoReqStartSeconds,
        long monoReqEndSeconds,
        long serverTimeUnixSeconds,
        out AssistServerClockAnchor? anchor,
        out string? error)
    {
        anchor = null;
        if (monoReqEndSeconds < monoReqStartSeconds)
        {
            error = "Monotonic clock moved backwards during offer request.";
            return false;
        }
        if (serverTimeUnixSeconds <= 0)
        {
            error = "Invalid server_time returned by nexus-api.";
            return false;
        }

        var rtt = monoReqEndSeconds - monoReqStartSeconds;
        if (rtt > MaxOfferRttSeconds)
        {
            error = $"Offer creation RTT ({rtt}s) exceeds maximum allowed ({MaxOfferRttSeconds}s).";
            return false;
        }

        anchor = new AssistServerClockAnchor(monoReqStartSeconds, monoReqEndSeconds, serverTimeUnixSeconds);
        error = null;
        return true;
    }

    /// <summary>
    /// Computes conservative upper bound on current server time (Spec Section 5.3):
    /// estimated_server_now = server_time + (monotonic_now_sec - mono_req_start) + 2
    /// </summary>
    public long EstimateServerNow(long monotonicNowSeconds)
    {
        var elapsed = Math.Max(0L, checked(monotonicNowSeconds - MonoReqStartSeconds));
        return checked(ServerTimeUnixSeconds + elapsed + ConservativeDriftMarginSeconds);
    }
}

public sealed record LeaseValidationResult(
    bool IsValid,
    bool IsDuplicateIdentical,
    long LeaseDeadlineMonoSeconds,
    long LocalMaxSessionMonoSeconds,
    long InitialMaxSessionExpUnixSeconds,
    long SessionStartExpBaseUnixSeconds,
    string? Error,
    bool ConfirmedPendingExtension = false)
{
    public static LeaseValidationResult Fail(string error) =>
        new(false, false, 0, 0, 0, 0, error);
}

/// <summary>
/// Implements Spec Section 5.3 lease validation, conservative monotonic deadline computation,
/// immutable deadlines, and ceiling continuity on nexus-service (PC).
/// </summary>
public static class AssistLeaseValidator
{
    public const long MaxLeaseDurationSeconds = 180;
    public const long MaxIatFutureSkewSeconds = 30;
    public const long GlobalHardCapSeconds = 7200;

    public static LeaseValidationResult ValidateFirstLease(
        LeasePayload lease,
        string expectedSessionId,
        string expectedBrandId,
        string expectedRepId,
        string expectedDeviceKeyFp,
        string expectedConsoleKeyFp,
        string expectedRidRest,
        string expectedRidLive,
        BrandSessionPolicy brandPolicy,
        AssistServerClockAnchor clockAnchor,
        long monotonicNowSeconds)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(brandPolicy);
        ArgumentNullException.ThrowIfNull(clockAnchor);

        if (lease.Sequence != 1)
            return LeaseValidationResult.Fail($"Initial lease must have seq == 1 (got {lease.Sequence}).");

        if (!MatchesTuple(lease, expectedSessionId, expectedBrandId, expectedRepId, expectedDeviceKeyFp, expectedConsoleKeyFp, expectedRidRest, expectedRidLive, out var tupleErr))
            return LeaseValidationResult.Fail(tupleErr!);

        var estimatedNow = clockAnchor.EstimateServerNow(monotonicNowSeconds);
        var brandDefaultSec = (long)brandPolicy.DefaultDurationSeconds;

        try
        {
            var leaseLifetime = checked(lease.ExpiresAtUnixSeconds - lease.IssuedAtUnixSeconds);
            if (leaseLifetime <= 0 || leaseLifetime > MaxLeaseDurationSeconds)
                return LeaseValidationResult.Fail("Initial lease must satisfy 0 < exp - iat <= 180.");

            if (lease.ExpiresAtUnixSeconds > lease.MaxSessionExpUnixSeconds)
                return LeaseValidationResult.Fail("Initial lease exp exceeds max_session_exp.");

            var initialCeilingSpan = checked(lease.MaxSessionExpUnixSeconds - lease.IssuedAtUnixSeconds);
            if (initialCeilingSpan <= 0 || initialCeilingSpan > brandDefaultSec || initialCeilingSpan > GlobalHardCapSeconds)
                return LeaseValidationResult.Fail("Initial lease max_session_exp exceeds brand default duration.");

            if (lease.IssuedAtUnixSeconds > checked(estimatedNow + MaxIatFutureSkewSeconds))
                return LeaseValidationResult.Fail("Initial lease iat exceeds estimated_server_now + 30.");

            if (lease.ExpiresAtUnixSeconds <= estimatedNow)
                return LeaseValidationResult.Fail("Initial lease is already expired on conservative monotonic clock.");

            var remainingSession = Math.Clamp(checked(lease.MaxSessionExpUnixSeconds - estimatedNow), 0L, brandDefaultSec);
            if (remainingSession <= 0)
                return LeaseValidationResult.Fail("Initial session ceiling is already expired.");

            var localMaxSessionMono = checked(monotonicNowSeconds + remainingSession);
            var remainingLease = Math.Clamp(checked(lease.ExpiresAtUnixSeconds - estimatedNow), 0L, MaxLeaseDurationSeconds);
            if (remainingLease <= 0)
                return LeaseValidationResult.Fail("Initial lease has zero remaining monotonic validity.");

            var leaseDeadlineMono = Math.Min(checked(monotonicNowSeconds + remainingLease), localMaxSessionMono);
            return new LeaseValidationResult(
                IsValid: true,
                IsDuplicateIdentical: false,
                LeaseDeadlineMonoSeconds: leaseDeadlineMono,
                LocalMaxSessionMonoSeconds: localMaxSessionMono,
                InitialMaxSessionExpUnixSeconds: lease.MaxSessionExpUnixSeconds,
                SessionStartExpBaseUnixSeconds: lease.IssuedAtUnixSeconds,
                Error: null);
        }
        catch (OverflowException)
        {
            return LeaseValidationResult.Fail("Lease timestamp arithmetic overflow.");
        }
    }

    public static LeaseValidationResult ValidateSubsequentLease(
        LeasePayload candidate,
        LeasePayload activeLease,
        long currentLeaseDeadlineMono,
        long currentLocalMaxSessionMono,
        long initialMaxSessionExpUnixSeconds,
        long sessionStartExpBaseUnixSeconds,
        BrandSessionPolicy brandPolicy,
        AssistServerClockAnchor clockAnchor,
        long monotonicNowSeconds,
        long? pendingExtensionMaxExpUnixSeconds = null,
        long? pendingLocalMaxSessionMonoSeconds = null,
        long? confirmedExtensionMaxExpUnixSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(activeLease);
        ArgumentNullException.ThrowIfNull(brandPolicy);
        ArgumentNullException.ThrowIfNull(clockAnchor);

        // Expiry is terminal: a late renewal can NEVER revive an expired lease (Spec Section 5.3).
        if (monotonicNowSeconds >= Math.Min(currentLeaseDeadlineMono, currentLocalMaxSessionMono))
            return LeaseValidationResult.Fail("Cannot accept lease renewal after current lease or session deadline expired.");

        if (!MatchesTuple(
            candidate,
            activeLease.SessionId,
            activeLease.BrandId,
            activeLease.RepId,
            activeLease.DeviceKeyFp,
            activeLease.ConsoleKeyFp,
            activeLease.RidRest,
            activeLease.RidLive,
            out var tupleErr))
        {
            return LeaseValidationResult.Fail(tupleErr!);
        }

        if (candidate.MaxBytes != activeLease.MaxBytes)
            return LeaseValidationResult.Fail("Lease max_bytes must remain constant across renewals.");

        if (candidate.Sequence < activeLease.Sequence)
            return LeaseValidationResult.Fail($"Lease sequence rollback rejected ({candidate.Sequence} < {activeLease.Sequence}).");

        if (candidate.Sequence == activeLease.Sequence)
        {
            if (!CryptographicOperations.FixedTimeEquals(candidate.EnvelopeSha256, activeLease.EnvelopeSha256))
                return LeaseValidationResult.Fail("Equal lease sequence with conflicting envelope digest rejected.");

            // Byte-identical duplicate lease: valid, MUST NOT change lease_deadline_mono.
            return new LeaseValidationResult(
                IsValid: true,
                IsDuplicateIdentical: true,
                LeaseDeadlineMonoSeconds: currentLeaseDeadlineMono,
                LocalMaxSessionMonoSeconds: currentLocalMaxSessionMono,
                InitialMaxSessionExpUnixSeconds: initialMaxSessionExpUnixSeconds,
                SessionStartExpBaseUnixSeconds: sessionStartExpBaseUnixSeconds,
                Error: null);
        }

        var estimatedNow = clockAnchor.EstimateServerNow(monotonicNowSeconds);
        var brandMaxSec = Math.Min((long)brandPolicy.MaxDurationSeconds, GlobalHardCapSeconds);

        try
        {
            var leaseLifetime = checked(candidate.ExpiresAtUnixSeconds - candidate.IssuedAtUnixSeconds);
            if (leaseLifetime <= 0 || leaseLifetime > MaxLeaseDurationSeconds)
                return LeaseValidationResult.Fail("Renewed lease must satisfy 0 < exp - iat <= 180.");

            if (candidate.ExpiresAtUnixSeconds > candidate.MaxSessionExpUnixSeconds)
                return LeaseValidationResult.Fail("Renewed lease exp exceeds max_session_exp.");

            if (candidate.IssuedAtUnixSeconds > checked(estimatedNow + MaxIatFutureSkewSeconds))
                return LeaseValidationResult.Fail("Renewed lease iat exceeds estimated_server_now + 30.");

            if (candidate.ExpiresAtUnixSeconds <= estimatedNow)
                return LeaseValidationResult.Fail("Renewed lease is already expired on conservative monotonic clock.");

            var totalSpan = checked(candidate.MaxSessionExpUnixSeconds - sessionStartExpBaseUnixSeconds);
            if (totalSpan <= 0 || totalSpan > brandMaxSec)
                return LeaseValidationResult.Fail("Renewed lease max_session_exp exceeds whole-session brand bound.");

            var effectiveLocalMaxMono = currentLocalMaxSessionMono;
            var confirmedPending = false;
            if (candidate.MaxSessionExpUnixSeconds == activeLease.MaxSessionExpUnixSeconds)
            {
                // Unchanged ceiling.
            }
            else if (confirmedExtensionMaxExpUnixSeconds is long confirmedExp
                && candidate.MaxSessionExpUnixSeconds == confirmedExp)
            {
                // Matches already-confirmed customer-approved extension.
            }
            else if (pendingExtensionMaxExpUnixSeconds is long pendingExp
                && pendingLocalMaxSessionMonoSeconds is long pendingLocalMono
                && candidate.MaxSessionExpUnixSeconds == pendingExp)
            {
                // Spec Section 5.3: reordered K_api-signed renewal confirms staged PENDING_COMMIT atomically.
                effectiveLocalMaxMono = pendingLocalMono;
                confirmedPending = true;
            }
            else
            {
                return LeaseValidationResult.Fail("Renewed lease max_session_exp changed without locally confirmed extension.");
            }

            var remainingLease = Math.Clamp(checked(candidate.ExpiresAtUnixSeconds - estimatedNow), 0L, MaxLeaseDurationSeconds);
            if (remainingLease <= 0)
                return LeaseValidationResult.Fail("Renewed lease has zero remaining monotonic validity.");

            var newLeaseDeadlineMono = Math.Min(checked(monotonicNowSeconds + remainingLease), effectiveLocalMaxMono);
            return new LeaseValidationResult(
                IsValid: true,
                IsDuplicateIdentical: false,
                LeaseDeadlineMonoSeconds: newLeaseDeadlineMono,
                LocalMaxSessionMonoSeconds: effectiveLocalMaxMono,
                InitialMaxSessionExpUnixSeconds: initialMaxSessionExpUnixSeconds,
                SessionStartExpBaseUnixSeconds: sessionStartExpBaseUnixSeconds,
                Error: null,
                ConfirmedPendingExtension: confirmedPending);
        }
        catch (OverflowException)
        {
            return LeaseValidationResult.Fail("Renewed lease timestamp arithmetic overflow.");
        }
    }

    private static bool MatchesTuple(
        LeasePayload lease,
        string sessionId,
        string brandId,
        string repId,
        string deviceKeyFp,
        string consoleKeyFp,
        string ridRest,
        string ridLive,
        out string? error)
    {
        if (!string.Equals(lease.SessionId, sessionId, StringComparison.Ordinal))
        {
            error = "Lease session_id mismatch.";
            return false;
        }
        if (!string.Equals(lease.BrandId, brandId, StringComparison.Ordinal))
        {
            error = "Lease brand_id mismatch.";
            return false;
        }
        if (!string.Equals(lease.RepId, repId, StringComparison.Ordinal))
        {
            error = "Lease rep_id mismatch.";
            return false;
        }
        if (!string.Equals(lease.DeviceKeyFp, deviceKeyFp, StringComparison.Ordinal))
        {
            error = "Lease device_key_fp mismatch.";
            return false;
        }
        if (!string.Equals(lease.ConsoleKeyFp, consoleKeyFp, StringComparison.Ordinal))
        {
            error = "Lease console_key_fp mismatch.";
            return false;
        }
        if (!string.Equals(lease.RidRest, ridRest, StringComparison.Ordinal) ||
            !string.Equals(lease.RidLive, ridLive, StringComparison.Ordinal))
        {
            error = "Lease rid_rest or rid_live mismatch.";
            return false;
        }
        error = null;
        return true;
    }
}
