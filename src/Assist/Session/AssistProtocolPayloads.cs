using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Verified Rep Credential payload (Spec Section 3.4, domain_sep = "nexus-assist-rep-cred-v3").
/// </summary>
public sealed record RepCredentialPayload(
    int Version,
    string SessionId,
    string BrandId,
    string BrandName,
    string RepId,
    string RepDisplayName,
    string DeviceKeyFp,
    string ConsoleKeyFp,
    string WebCommit,
    string AuthMethod,
    long AuthTimeUnixSeconds,
    long IssuedAtUnixSeconds,
    long ExpiresAtUnixSeconds,
    string SigningKid,
    byte[] EnvelopeSha256)
{
    public string SanitizedRepDisplayName => StrictJsonReader.SanitizeDisplayText(RepDisplayName, 64);
}

/// <summary>
/// Verified Lease payload (Spec Section 5.2, domain_sep = "nexus-assist-lease-v3").
/// </summary>
public sealed record LeasePayload(
    int Version,
    string SessionId,
    string BrandId,
    string RepId,
    string DeviceKeyFp,
    string ConsoleKeyFp,
    string RidRest,
    string RidLive,
    ulong Sequence,
    long IssuedAtUnixSeconds,
    long ExpiresAtUnixSeconds,
    ulong MaxBytes,
    long MaxSessionExpUnixSeconds,
    string SigningKid,
    byte[] EnvelopeBytes,
    byte[] EnvelopeSha256);

/// <summary>
/// Verified Host Rendezvous Ticket payload (Spec Section 5.2, domain_sep = "nexus-assist-host-ticket-v3").
/// </summary>
public sealed record HostTicketPayload(
    int Version,
    string SessionId,
    string BrandId,
    string DeviceKeyFp,
    string RidRest,
    string RidLive,
    long IssuedAtUnixSeconds,
    long ExpiresAtUnixSeconds,
    string SigningKid,
    byte[] EnvelopeBytes);

/// <summary>
/// Verified Revocation Notice payload (Spec Section 5.4, domain_sep = "nexus-assist-revoke-v3").
/// </summary>
public sealed record RevocationNoticePayload(
    int Version,
    string SessionId,
    string Reason,
    long IssuedAtUnixSeconds,
    string SigningKid);

/// <summary>
/// Strict AOT-safe envelope verifiers and RFC 8259 JSON payload parsers for
/// Rep Credential, Lease, Host Ticket, and Revocation Notice (Spec Sections 3.3, 3.4, 5.2, 5.4).
/// Always verifies exact envelope bounds and ECDSA signature against active non-revoked K_api keys
/// BEFORE parsing JSON payload bytes.
/// </summary>
public static class AssistProtocolPayloadParser
{
    public const int ProtocolVersion = 3;
    public const string RequiredAuthMethod = "webauthn_passkey";
    public const long MaxAuthTimeSkewSeconds = 60;
    public const long MaxIssuedAtFutureSkewSeconds = 30;
    public const long MaxLeaseLifetimeSeconds = 180;
    public const long MaxHostTicketLifetimeSeconds = 600;

    public static bool TryVerifyAndParseRepCredential(
        ReadOnlySpan<byte> envelopeBytes,
        IBrandDirectoryService directoryService,
        long trustedNowUnixSeconds,
        out RepCredentialPayload? credential,
        out string? error)
    {
        credential = null;
        ArgumentNullException.ThrowIfNull(directoryService);

        var envResult = directoryService.VerifyApiEnvelope(
            envelopeBytes,
            AssistDomainSeparators.RepCredential,
            AssistKeyPurposes.RepCred,
            trustedNowUnixSeconds);
        if (!envResult.IsValid || envResult.Envelope is not { } verified)
        {
            error = envResult.Error ?? "Rep credential envelope verification failed.";
            return false;
        }

        var payloadSpan = verified.Payload.Span;
        if (!StrictJsonReader.ValidateStructure(payloadSpan, out error))
            return false;

        var reader = new Utf8JsonReader(payloadSpan, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Rep credential payload must be a JSON object.";
            return false;
        }

        int? v = null;
        string? sessionId = null;
        string? brandId = null;
        string? brandName = null;
        string? repId = null;
        string? repDisplayName = null;
        string? deviceKeyFp = null;
        string? consoleKeyFp = null;
        string? webCommit = null;
        string? authMethod = null;
        long? authTime = null;
        long? iat = null;
        long? exp = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in rep credential payload.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading rep credential property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "v":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var parsedV))
                    {
                        error = "rep_credential.v must be a safe integer.";
                        return false;
                    }
                    v = parsedV;
                    break;
                case "session_id":
                    if (!TryReadNonEmptyString(ref reader, out sessionId))
                    {
                        error = "rep_credential.session_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "brand_id":
                    if (!TryReadNonEmptyString(ref reader, out brandId))
                    {
                        error = "rep_credential.brand_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "brand_name":
                    if (!TryReadNonEmptyString(ref reader, out brandName))
                    {
                        error = "rep_credential.brand_name must be a non-empty string.";
                        return false;
                    }
                    break;
                case "rep_id":
                    if (!TryReadNonEmptyString(ref reader, out repId))
                    {
                        error = "rep_credential.rep_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "rep_display_name":
                    if (!TryReadNonEmptyString(ref reader, out repDisplayName))
                    {
                        error = "rep_credential.rep_display_name must be a non-empty string.";
                        return false;
                    }
                    break;
                case "device_key_fp":
                    if (!TryReadNonEmptyString(ref reader, out deviceKeyFp))
                    {
                        error = "rep_credential.device_key_fp must be a string.";
                        return false;
                    }
                    break;
                case "console_key_fp":
                    if (!TryReadNonEmptyString(ref reader, out consoleKeyFp))
                    {
                        error = "rep_credential.console_key_fp must be a string.";
                        return false;
                    }
                    break;
                case "web_commit":
                    if (!TryReadNonEmptyString(ref reader, out webCommit))
                    {
                        error = "rep_credential.web_commit must be a string.";
                        return false;
                    }
                    break;
                case "auth_method":
                    if (!TryReadNonEmptyString(ref reader, out authMethod))
                    {
                        error = "rep_credential.auth_method must be a string.";
                        return false;
                    }
                    break;
                case "auth_time":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedAuthTime))
                    {
                        error = "rep_credential.auth_time must be a safe integer.";
                        return false;
                    }
                    authTime = parsedAuthTime;
                    break;
                case "iat":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedIat))
                    {
                        error = "rep_credential.iat must be a safe integer.";
                        return false;
                    }
                    iat = parsedIat;
                    break;
                case "exp":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedExp))
                    {
                        error = "rep_credential.exp must be a safe integer.";
                        return false;
                    }
                    exp = parsedExp;
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (v != ProtocolVersion)
        {
            error = "rep_credential.v must equal 3.";
            return false;
        }
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
        {
            error = "rep_credential.session_id must be a canonical lowercase UUID.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(brandId) || brandId.Length > 64)
        {
            error = "rep_credential.brand_id is invalid.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(brandName) || brandName.Length > 64)
        {
            error = "rep_credential.brand_name must be 1..64 characters.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(repId) || repId.Length > 128)
        {
            error = "rep_credential.rep_id is invalid.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(repDisplayName) || repDisplayName.Length > 64 ||
            string.IsNullOrWhiteSpace(StrictJsonReader.SanitizeDisplayText(repDisplayName, 64)))
        {
            error = "rep_credential.rep_display_name must be 1..64 printable characters.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(deviceKeyFp, 64))
        {
            error = "rep_credential.device_key_fp must be 64 lowercase hex chars.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(consoleKeyFp, 64))
        {
            error = "rep_credential.console_key_fp must be 64 lowercase hex chars.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(webCommit, 40))
        {
            error = "rep_credential.web_commit must be 40 lowercase hex chars.";
            return false;
        }
        if (!string.Equals(authMethod, RequiredAuthMethod, StringComparison.Ordinal))
        {
            error = "rep_credential.auth_method must equal 'webauthn_passkey'.";
            return false;
        }
        if (authTime is null || iat is null || exp is null)
        {
            error = "rep_credential timestamps (auth_time, iat, exp) are required.";
            return false;
        }

        try
        {
            var authDelta = checked(iat.Value - authTime.Value);
            if (authDelta < 0 || authDelta > MaxAuthTimeSkewSeconds)
            {
                error = "rep_credential auth_time must satisfy 0 <= iat - auth_time <= 60.";
                return false;
            }
            var lifetime = checked(exp.Value - iat.Value);
            if (lifetime <= 0 || lifetime > MaxLeaseLifetimeSeconds)
            {
                error = "rep_credential must satisfy 0 < exp - iat <= 180.";
                return false;
            }
            var maxIat = checked(trustedNowUnixSeconds + MaxIssuedAtFutureSkewSeconds);
            if (iat.Value > maxIat)
            {
                error = "rep_credential.iat exceeds estimated_server_now + 30.";
                return false;
            }
            if (exp.Value <= trustedNowUnixSeconds)
            {
                error = "rep_credential is expired.";
                return false;
            }
        }
        catch (OverflowException)
        {
            error = "rep_credential timestamp arithmetic overflow.";
            return false;
        }

        credential = new RepCredentialPayload(
            Version: v.Value,
            SessionId: sessionId!,
            BrandId: brandId!,
            BrandName: brandName!,
            RepId: repId!,
            RepDisplayName: repDisplayName!,
            DeviceKeyFp: deviceKeyFp!,
            ConsoleKeyFp: consoleKeyFp!,
            WebCommit: webCommit!,
            AuthMethod: authMethod!,
            AuthTimeUnixSeconds: authTime.Value,
            IssuedAtUnixSeconds: iat.Value,
            ExpiresAtUnixSeconds: exp.Value,
            SigningKid: verified.Kid,
            EnvelopeSha256: SHA256.HashData(envelopeBytes));
        error = null;
        return true;
    }

    public static bool TryVerifyAndParseLease(
        ReadOnlySpan<byte> envelopeBytes,
        IBrandDirectoryService directoryService,
        long trustedNowUnixSeconds,
        out LeasePayload? lease,
        out string? error)
    {
        lease = null;
        ArgumentNullException.ThrowIfNull(directoryService);

        var envResult = directoryService.VerifyApiEnvelope(
            envelopeBytes,
            AssistDomainSeparators.Lease,
            AssistKeyPurposes.Lease,
            trustedNowUnixSeconds);
        if (!envResult.IsValid || envResult.Envelope is not { } verified)
        {
            error = envResult.Error ?? "Lease envelope verification failed.";
            return false;
        }

        var payloadSpan = verified.Payload.Span;
        if (!StrictJsonReader.ValidateStructure(payloadSpan, out error))
            return false;

        var reader = new Utf8JsonReader(payloadSpan, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Lease payload must be a JSON object.";
            return false;
        }

        int? v = null;
        string? sessionId = null;
        string? brandId = null;
        string? repId = null;
        string? deviceKeyFp = null;
        string? consoleKeyFp = null;
        string? ridRest = null;
        string? ridLive = null;
        ulong? seq = null;
        long? iat = null;
        long? exp = null;
        ulong? maxBytes = null;
        long? maxSessionExp = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in lease payload.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading lease property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "v":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var parsedV))
                    {
                        error = "lease.v must be a safe integer.";
                        return false;
                    }
                    v = parsedV;
                    break;
                case "session_id":
                    if (!TryReadNonEmptyString(ref reader, out sessionId))
                    {
                        error = "lease.session_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "brand_id":
                    if (!TryReadNonEmptyString(ref reader, out brandId))
                    {
                        error = "lease.brand_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "rep_id":
                    if (!TryReadNonEmptyString(ref reader, out repId))
                    {
                        error = "lease.rep_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "device_key_fp":
                    if (!TryReadNonEmptyString(ref reader, out deviceKeyFp))
                    {
                        error = "lease.device_key_fp must be a string.";
                        return false;
                    }
                    break;
                case "console_key_fp":
                    if (!TryReadNonEmptyString(ref reader, out consoleKeyFp))
                    {
                        error = "lease.console_key_fp must be a string.";
                        return false;
                    }
                    break;
                case "rid_rest":
                    if (!TryReadNonEmptyString(ref reader, out ridRest))
                    {
                        error = "lease.rid_rest must be a non-empty string.";
                        return false;
                    }
                    break;
                case "rid_live":
                    if (!TryReadNonEmptyString(ref reader, out ridLive))
                    {
                        error = "lease.rid_live must be a non-empty string.";
                        return false;
                    }
                    break;
                case "seq":
                    if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var parsedSeq))
                    {
                        error = "lease.seq must be a safe unsigned integer.";
                        return false;
                    }
                    seq = parsedSeq;
                    break;
                case "iat":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedIat))
                    {
                        error = "lease.iat must be a safe integer.";
                        return false;
                    }
                    iat = parsedIat;
                    break;
                case "exp":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedExp))
                    {
                        error = "lease.exp must be a safe integer.";
                        return false;
                    }
                    exp = parsedExp;
                    break;
                case "max_bytes":
                    if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var parsedMaxBytes))
                    {
                        error = "lease.max_bytes must be a safe unsigned integer.";
                        return false;
                    }
                    maxBytes = parsedMaxBytes;
                    break;
                case "max_session_exp":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedMaxSessionExp))
                    {
                        error = "lease.max_session_exp must be a safe integer.";
                        return false;
                    }
                    maxSessionExp = parsedMaxSessionExp;
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (v != ProtocolVersion)
        {
            error = "lease.v must equal 3.";
            return false;
        }
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
        {
            error = "lease.session_id must be a canonical lowercase UUID.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(brandId) || brandId.Length > 64)
        {
            error = "lease.brand_id is invalid.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(repId) || repId.Length > 128)
        {
            error = "lease.rep_id is invalid.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(deviceKeyFp, 64))
        {
            error = "lease.device_key_fp must be 64 lowercase hex chars.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(consoleKeyFp, 64))
        {
            error = "lease.console_key_fp must be 64 lowercase hex chars.";
            return false;
        }
        if (!IsValidRid(ridRest) || !IsValidRid(ridLive) || string.Equals(ridRest, ridLive, StringComparison.Ordinal))
        {
            error = "lease.rid_rest and lease.rid_live must be distinct valid base64url rendezvous ids.";
            return false;
        }
        if (seq is null || seq.Value < 1)
        {
            error = "lease.seq must be >= 1.";
            return false;
        }
        if (maxBytes is null || maxBytes.Value == 0)
        {
            error = "lease.max_bytes must be > 0.";
            return false;
        }
        if (iat is null || exp is null || maxSessionExp is null)
        {
            error = "lease timestamps (iat, exp, max_session_exp) are required.";
            return false;
        }

        lease = new LeasePayload(
            Version: v.Value,
            SessionId: sessionId!,
            BrandId: brandId!,
            RepId: repId!,
            DeviceKeyFp: deviceKeyFp!,
            ConsoleKeyFp: consoleKeyFp!,
            RidRest: ridRest!,
            RidLive: ridLive!,
            Sequence: seq.Value,
            IssuedAtUnixSeconds: iat.Value,
            ExpiresAtUnixSeconds: exp.Value,
            MaxBytes: maxBytes.Value,
            MaxSessionExpUnixSeconds: maxSessionExp.Value,
            SigningKid: verified.Kid,
            EnvelopeBytes: envelopeBytes.ToArray(),
            EnvelopeSha256: SHA256.HashData(envelopeBytes));
        error = null;
        return true;
    }

    public static bool TryVerifyAndParseHostTicket(
        ReadOnlySpan<byte> envelopeBytes,
        IBrandDirectoryService directoryService,
        long trustedNowUnixSeconds,
        out HostTicketPayload? ticket,
        out string? error)
    {
        ticket = null;
        ArgumentNullException.ThrowIfNull(directoryService);

        var envResult = directoryService.VerifyApiEnvelope(
            envelopeBytes,
            AssistDomainSeparators.HostTicket,
            AssistKeyPurposes.HostTicket,
            trustedNowUnixSeconds);
        if (!envResult.IsValid || envResult.Envelope is not { } verified)
        {
            error = envResult.Error ?? "Host ticket envelope verification failed.";
            return false;
        }

        var payloadSpan = verified.Payload.Span;
        if (!StrictJsonReader.ValidateStructure(payloadSpan, out error))
            return false;

        var reader = new Utf8JsonReader(payloadSpan, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Host ticket payload must be a JSON object.";
            return false;
        }

        int? v = null;
        string? sessionId = null;
        string? brandId = null;
        string? deviceKeyFp = null;
        string? ridRest = null;
        string? ridLive = null;
        long? iat = null;
        long? exp = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in host ticket payload.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading host ticket property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "v":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var parsedV))
                    {
                        error = "host_ticket.v must be a safe integer.";
                        return false;
                    }
                    v = parsedV;
                    break;
                case "session_id":
                    if (!TryReadNonEmptyString(ref reader, out sessionId))
                    {
                        error = "host_ticket.session_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "brand_id":
                    if (!TryReadNonEmptyString(ref reader, out brandId))
                    {
                        error = "host_ticket.brand_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "device_key_fp":
                    if (!TryReadNonEmptyString(ref reader, out deviceKeyFp))
                    {
                        error = "host_ticket.device_key_fp must be a string.";
                        return false;
                    }
                    break;
                case "rid_rest":
                    if (!TryReadNonEmptyString(ref reader, out ridRest))
                    {
                        error = "host_ticket.rid_rest must be a non-empty string.";
                        return false;
                    }
                    break;
                case "rid_live":
                    if (!TryReadNonEmptyString(ref reader, out ridLive))
                    {
                        error = "host_ticket.rid_live must be a non-empty string.";
                        return false;
                    }
                    break;
                case "iat":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedIat))
                    {
                        error = "host_ticket.iat must be a safe integer.";
                        return false;
                    }
                    iat = parsedIat;
                    break;
                case "exp":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedExp))
                    {
                        error = "host_ticket.exp must be a safe integer.";
                        return false;
                    }
                    exp = parsedExp;
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (v != ProtocolVersion)
        {
            error = "host_ticket.v must equal 3.";
            return false;
        }
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
        {
            error = "host_ticket.session_id must be a canonical lowercase UUID.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(brandId) || brandId.Length > 64)
        {
            error = "host_ticket.brand_id is invalid.";
            return false;
        }
        if (!StrictJsonReader.IsLowercaseHex(deviceKeyFp, 64))
        {
            error = "host_ticket.device_key_fp must be 64 lowercase hex chars.";
            return false;
        }
        if (!IsValidRid(ridRest) || !IsValidRid(ridLive) || string.Equals(ridRest, ridLive, StringComparison.Ordinal))
        {
            error = "host_ticket.rid_rest and host_ticket.rid_live must be distinct valid rendezvous ids.";
            return false;
        }
        if (iat is null || exp is null)
        {
            error = "host_ticket timestamps (iat, exp) are required.";
            return false;
        }

        try
        {
            var lifetime = checked(exp.Value - iat.Value);
            if (lifetime <= 0 || lifetime > MaxHostTicketLifetimeSeconds)
            {
                error = "host_ticket lifetime must satisfy 0 < exp - iat <= 600.";
                return false;
            }
            if (iat.Value > checked(trustedNowUnixSeconds + MaxIssuedAtFutureSkewSeconds))
            {
                error = "host_ticket iat is too far in the future.";
                return false;
            }
            if (exp.Value <= trustedNowUnixSeconds)
            {
                error = "host_ticket is expired.";
                return false;
            }
        }
        catch (OverflowException)
        {
            error = "host_ticket timestamp arithmetic overflow.";
            return false;
        }

        ticket = new HostTicketPayload(
            Version: v.Value,
            SessionId: sessionId!,
            BrandId: brandId!,
            DeviceKeyFp: deviceKeyFp!,
            RidRest: ridRest!,
            RidLive: ridLive!,
            IssuedAtUnixSeconds: iat.Value,
            ExpiresAtUnixSeconds: exp.Value,
            SigningKid: verified.Kid,
            EnvelopeBytes: envelopeBytes.ToArray());
        error = null;
        return true;
    }

    public static bool TryVerifyAndParseRevocationNotice(
        ReadOnlySpan<byte> envelopeBytes,
        IBrandDirectoryService directoryService,
        long trustedNowUnixSeconds,
        out RevocationNoticePayload? notice,
        out string? error)
    {
        notice = null;
        ArgumentNullException.ThrowIfNull(directoryService);

        var envResult = directoryService.VerifyApiEnvelope(
            envelopeBytes,
            AssistDomainSeparators.Revoke,
            AssistKeyPurposes.Revoke,
            trustedNowUnixSeconds);
        if (!envResult.IsValid || envResult.Envelope is not { } verified)
        {
            error = envResult.Error ?? "Revocation notice envelope verification failed.";
            return false;
        }

        var payloadSpan = verified.Payload.Span;
        if (!StrictJsonReader.ValidateStructure(payloadSpan, out error))
            return false;

        var reader = new Utf8JsonReader(payloadSpan, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Revocation notice payload must be a JSON object.";
            return false;
        }

        int? v = null;
        string? sessionId = null;
        string? reason = null;
        long? iat = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in revocation notice payload.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading revocation notice property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "v":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var parsedV))
                    {
                        error = "revoke.v must be a safe integer.";
                        return false;
                    }
                    v = parsedV;
                    break;
                case "session_id":
                    if (!TryReadNonEmptyString(ref reader, out sessionId))
                    {
                        error = "revoke.session_id must be a non-empty string.";
                        return false;
                    }
                    break;
                case "reason":
                    if (!TryReadNonEmptyString(ref reader, out reason))
                    {
                        error = "revoke.reason must be a non-empty string.";
                        return false;
                    }
                    break;
                case "iat":
                    if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedIat))
                    {
                        error = "revoke.iat must be a safe integer.";
                        return false;
                    }
                    iat = parsedIat;
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (v != ProtocolVersion)
        {
            error = "revoke.v must equal 3.";
            return false;
        }
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
        {
            error = "revoke.session_id must be a canonical lowercase UUID.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 128)
        {
            error = "revoke.reason is invalid.";
            return false;
        }
        if (iat is null)
        {
            error = "revoke.iat is required.";
            return false;
        }

        notice = new RevocationNoticePayload(
            Version: v.Value,
            SessionId: sessionId!,
            Reason: reason!,
            IssuedAtUnixSeconds: iat.Value,
            SigningKid: verified.Kid);
        error = null;
        return true;
    }

    public static bool VerifyP256Signature(
        ReadOnlySpan<byte> canonicalSpkiDer,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> ieeeP1363Signature)
    {
        if (!PinnedKeyEntry.IsValidCanonicalP256Spki(canonicalSpkiDer) ||
            ieeeP1363Signature.Length != SignedEnvelope.SignatureLength)
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(canonicalSpkiDer, out var read);
            if (read != canonicalSpkiDer.Length)
                return false;

            return ecdsa.VerifyData(
                message,
                ieeeP1363Signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool IsValidRid(string? rid)
    {
        if (string.IsNullOrEmpty(rid) || rid.Length < 16 || rid.Length > 64)
            return false;

        for (var i = 0; i < rid.Length; i++)
        {
            var c = rid[i];
            var ok = (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '-'
                || c == '_';
            if (!ok)
                return false;
        }
        return true;
    }

    private static bool TryReadNonEmptyString(ref Utf8JsonReader reader, out string? value)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            value = null;
            return false;
        }
        value = reader.GetString();
        return !string.IsNullOrEmpty(value);
    }
}
