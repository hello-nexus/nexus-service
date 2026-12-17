using System;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Audit;

public static class AuditEventTypes
{
    public const string OfferCreated = "offer_created";
    public const string HandshakeFailed = "handshake_failed";
    public const string HandshakeComplete = "handshake_complete";
    public const string IdentityDecision = "identity_decision";
    public const string RouteRequest = "route_request";
    public const string Download = "download";
    public const string WriteGrantRequested = "write_grant_requested";
    public const string WriteGrantDecision = "write_grant_decision";
    public const string WriteGrantRevoked = "write_grant_revoked";
    public const string Resumption = "resumption";
    public const string LeaseUpdate = "lease_update";
    public const string SessionExtended = "session_extended";
    public const string SessionAbrupted = "session_abrupted";
    public const string SessionEnd = "session_end";

    private static readonly HashSet<string> ValidTypes = new(StringComparer.Ordinal)
    {
        OfferCreated,
        HandshakeFailed,
        HandshakeComplete,
        IdentityDecision,
        RouteRequest,
        Download,
        WriteGrantRequested,
        WriteGrantDecision,
        WriteGrantRevoked,
        Resumption,
        LeaseUpdate,
        SessionExtended,
        SessionAbrupted,
        SessionEnd,
    };

    public static bool IsValid(string? eventType) =>
        !string.IsNullOrEmpty(eventType) && ValidTypes.Contains(eventType);

    /// <summary>Milestones that carry their own signed checkpoint. A successful change is covered by a later one instead (see <see cref="IsSuccessfulChange"/>).</summary>
    public static bool RequiresCheckpoint(string eventType) =>
        eventType is IdentityDecision
            or WriteGrantDecision
            or WriteGrantRevoked
            or Download
            or SessionExtended
            or SessionAbrupted
            or SessionEnd;

    /// <summary>A rep request that changed something. Its entry must be covered by a checkpoint at its own sequence or later.</summary>
    public static bool IsSuccessfulChange(string eventType, string routeClass, ushort resultCode) =>
        eventType == RouteRequest
        && string.Equals(routeClass, AuditRouteClasses.Change, StringComparison.Ordinal)
        && resultCode is >= 200 and < 300;

    public static bool IsTerminal(string eventType) =>
        eventType is SessionEnd or SessionAbrupted;
}

public static class AuditRouteClasses
{
    public const string None = "";
    public const string View = "view";
    public const string Change = "change";
    public const string Never = "never";

    public static bool IsValid(string? routeClass) =>
        routeClass is None or View or Change or Never;
}

/// <summary>
/// Input payload for appending a local audit entry. Callers must ensure
/// <paramref name="RedactedSummary"/> is already redacted and contains no secrets or PII.
/// </summary>
public sealed record AuditEntryInput(
    string EventType,
    ulong TimestampMonoMs,
    ulong TimestampUtcMs,
    string SessionId = "",
    byte[]? TranscriptHash = null,
    string RouteTemplate = "",
    string RouteClass = AuditRouteClasses.None,
    uint GrantEpoch = 0,
    ulong ChangeSeq = 0,
    ushort ResultCode = 0,
    string RedactedSummary = "");

public sealed record AuditEntry(
    ulong EventSeq,
    string LocalSessionId,
    string SessionId,
    byte[]? TranscriptHash,
    ulong TimestampMonoMs,
    ulong TimestampUtcMs,
    string EventType,
    string RouteTemplate,
    string RouteClass,
    uint GrantEpoch,
    ulong ChangeSeq,
    ushort ResultCode,
    string RedactedSummary,
    byte[] PrevHash,
    byte[] EntryHash)
{
    public const int HashLength = 32;

    public static readonly byte[] GenesisPrevHash = new byte[HashLength];

    public string PrevHashHex => Convert.ToHexStringLower(PrevHash);
    public string EntryHashHex => Convert.ToHexStringLower(EntryHash);
    public string? TranscriptHashHex => TranscriptHash is null ? null : Convert.ToHexStringLower(TranscriptHash);

    /// <summary>
    /// Computes the exact reproducible entry preimage defined in Spec Section 7.5.
    /// </summary>
    public static byte[] BuildCanonicalPreimage(
        ulong eventSeq,
        string localSessionId,
        string sessionId,
        ReadOnlySpan<byte> transcriptHash,
        bool hasTranscriptHash,
        ulong timestampMonoMs,
        ulong timestampUtcMs,
        string eventType,
        string routeTemplate,
        string routeClass,
        uint grantEpoch,
        ulong changeSeq,
        ushort resultCode,
        string redactedSummary,
        ReadOnlySpan<byte> prevHash)
    {
        if (string.IsNullOrEmpty(localSessionId))
            throw new ArgumentException("localSessionId must not be empty.", nameof(localSessionId));
        if (!AuditEventTypes.IsValid(eventType))
            throw new ArgumentException($"Unsupported audit event_type '{eventType}'.", nameof(eventType));
        if (!AuditRouteClasses.IsValid(routeClass))
            throw new ArgumentException($"Unsupported audit route_class '{routeClass}'.", nameof(routeClass));
        if (hasTranscriptHash)
            AssistWireEncoding.ValidateLength(transcriptHash, HashLength, nameof(transcriptHash));
        AssistWireEncoding.ValidateLength(prevHash, HashLength, nameof(prevHash));

        var domainBytes = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.AuditEntry, nameof(AssistDomainSeparators.AuditEntry));
        var localSessionBytes = AssistWireEncoding.EncodeUtf8NoNul(localSessionId, nameof(localSessionId));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId ?? string.Empty, nameof(sessionId));
        var eventTypeBytes = AssistWireEncoding.EncodeUtf8NoNul(eventType, nameof(eventType));
        var routeTemplateBytes = AssistWireEncoding.EncodeUtf8NoNul(routeTemplate ?? string.Empty, nameof(routeTemplate));
        var routeClassBytes = AssistWireEncoding.EncodeUtf8NoNul(routeClass ?? string.Empty, nameof(routeClass));
        var summaryBytes = AssistWireEncoding.EncodeUtf8NoNul(redactedSummary ?? string.Empty, nameof(redactedSummary));

        var writer = new ArrayBufferWriter<byte>(256 + summaryBytes.Length);
        AssistWireEncoding.WriteRaw(writer, domainBytes);
        AssistWireEncoding.WriteU64Be(writer, eventSeq);
        AssistWireEncoding.WriteLv16(writer, localSessionBytes);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        if (hasTranscriptHash)
        {
            AssistWireEncoding.WriteU8(writer, 0x01);
            AssistWireEncoding.WriteRaw(writer, transcriptHash);
        }
        else
        {
            AssistWireEncoding.WriteU8(writer, 0x00);
        }
        AssistWireEncoding.WriteU64Be(writer, timestampMonoMs);
        AssistWireEncoding.WriteU64Be(writer, timestampUtcMs);
        AssistWireEncoding.WriteLv16(writer, eventTypeBytes);
        AssistWireEncoding.WriteLv16(writer, routeTemplateBytes);
        AssistWireEncoding.WriteLv16(writer, routeClassBytes);
        AssistWireEncoding.WriteU32Be(writer, grantEpoch);
        AssistWireEncoding.WriteU64Be(writer, changeSeq);
        AssistWireEncoding.WriteU16Be(writer, resultCode);
        AssistWireEncoding.WriteLv16(writer, summaryBytes);
        AssistWireEncoding.WriteRaw(writer, prevHash);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] ComputeHash(
        ulong eventSeq,
        string localSessionId,
        string sessionId,
        byte[]? transcriptHash,
        ulong timestampMonoMs,
        ulong timestampUtcMs,
        string eventType,
        string routeTemplate,
        string routeClass,
        uint grantEpoch,
        ulong changeSeq,
        ushort resultCode,
        string redactedSummary,
        ReadOnlySpan<byte> prevHash)
    {
        var preimage = BuildCanonicalPreimage(
            eventSeq,
            localSessionId,
            sessionId,
            transcriptHash is null ? ReadOnlySpan<byte>.Empty : transcriptHash,
            transcriptHash is not null,
            timestampMonoMs,
            timestampUtcMs,
            eventType,
            routeTemplate,
            routeClass,
            grantEpoch,
            changeSeq,
            resultCode,
            redactedSummary,
            prevHash);
        return SHA256.HashData(preimage);
    }

    public byte[] RecomputeHash() =>
        ComputeHash(
            EventSeq,
            LocalSessionId,
            SessionId,
            TranscriptHash,
            TimestampMonoMs,
            TimestampUtcMs,
            EventType,
            RouteTemplate,
            RouteClass,
            GrantEpoch,
            ChangeSeq,
            ResultCode,
            RedactedSummary,
            PrevHash);
}

public sealed record AuditSignedCheckpoint(
    ulong EventSeq,
    string EventType,
    string ChainHeadHex,
    byte[] EnvelopeBytes);

public sealed record AuditSessionReceipt(
    string LocalSessionId,
    string SessionId,
    string DeviceKeyFingerprintHex,
    byte[] DeviceKeySpkiDer,
    bool IsClosed,
    IReadOnlyList<AuditEntry> Entries,
    IReadOnlyList<AuditSignedCheckpoint> Checkpoints)
{
    public string ChainHeadHex => Entries.Count > 0 ? Entries[^1].EntryHashHex : string.Empty;
    public AuditSignedCheckpoint? FinalCheckpoint => Checkpoints.Count > 0 ? Checkpoints[^1] : null;
}

public enum AuditVerificationFailure
{
    None = 0,
    EmptyChain,
    InvalidJson,
    InvalidSchema,
    SequenceMismatch,
    LocalSessionIdMismatch,
    SessionIdMismatch,
    TranscriptHashMismatch,
    NonMonotonicTimestamp,
    InvalidGenesisPrevHash,
    BrokenHashLink,
    EntryHashMismatch,
    InvalidCheckpointSignature,
    InvalidCheckpointPayload,
    CheckpointMismatch,
    MissingRequiredCheckpoint,
    MissingFinalCheckpoint,
    MissingTerminalEvent,
    DeviceKeyMismatch,
}

public readonly record struct AuditVerificationResult(
    bool IsValid,
    AuditVerificationFailure Failure,
    ulong? FailedEventSeq,
    string? Error)
{
    public static AuditVerificationResult Ok() =>
        new(true, AuditVerificationFailure.None, null, null);

    public static AuditVerificationResult Fail(AuditVerificationFailure failure, string error, ulong? failedEventSeq = null) =>
        new(false, failure, failedEventSeq, error);
}
