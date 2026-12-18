using System;
using System.Buffers;
using System.Collections.Generic;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Canonical K_dev signature preimage builders and sign/verify helpers for
/// session activation, device-initiated end, offer registration, and relay host PoP
/// (Spec Sections 5.1, 5.3, 6.2, 6.3).
/// </summary>
public static class DeviceSignatureContracts
{
    public const int ChallengeLength = 32;
    public const int RelayNonceLength = 16;
    public const int FingerprintLength = 32;

    private static readonly HashSet<string> AllowedDeviceEndReasons = new(StringComparer.Ordinal)
    {
        "customer_end",
        "rep_end",
        "identity_declined",
        "identity_timeout",
        "idle_timeout",
        "offer_burned",
        "local_error",
    };

    public static bool IsValidDeviceEndReason(string? endReason) =>
        !string.IsNullOrEmpty(endReason) && AllowedDeviceEndReasons.Contains(endReason);

    /// <summary>
    /// Builds the exact session activation signature preimage (Spec Section 5.1):
    /// ascii("nexus-assist-session-activate-v3")
    /// || lv16(ascii("POST"))
    /// || lv16(utf8("/assist/sessions/" + session_id + "/activate"))
    /// || lv16(utf8(session_id))
    /// || device_key_fp (32 bytes)
    /// || activate_challenge (32 bytes)
    /// </summary>
    public static byte[] BuildSessionActivateMessage(
        string sessionId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> activateChallenge)
    {
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
            throw new ArgumentException("sessionId must be a canonical lowercase UUID.", nameof(sessionId));
        AssistWireEncoding.ValidateLength(deviceKeyFp, FingerprintLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(activateChallenge, ChallengeLength, nameof(activateChallenge));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.SessionActivate, nameof(AssistDomainSeparators.SessionActivate));
        var method = AssistWireEncoding.EncodeAsciiNoNul("POST", "method");
        var path = AssistWireEncoding.EncodeUtf8NoNul($"/assist/sessions/{sessionId}/activate", nameof(sessionId));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));

        var writer = new ArrayBufferWriter<byte>(domain.Length + path.Length + sessionBytes.Length + 80);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteLv16(writer, method);
        AssistWireEncoding.WriteLv16(writer, path);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteRaw(writer, activateChallenge);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignSessionActivate(
        IDeviceIdentityKey deviceKey,
        string sessionId,
        ReadOnlySpan<byte> activateChallenge)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildSessionActivateMessage(sessionId, deviceKey.Fingerprint.Span, activateChallenge);
        return deviceKey.SignData(message);
    }

    /// <summary>
    /// Builds the exact device-initiated session end signature preimage (Spec Section 5.1):
    /// ascii("nexus-assist-device-end-v3")
    /// || lv16(ascii("POST"))
    /// || lv16(utf8("/assist/sessions/" + session_id + "/end/device"))
    /// || lv16(utf8(session_id))
    /// || device_key_fp (32 bytes)
    /// || lv16(utf8(end_reason))
    /// || end_challenge (32 bytes)
    /// </summary>
    public static byte[] BuildDeviceEndMessage(
        string sessionId,
        ReadOnlySpan<byte> deviceKeyFp,
        string endReason,
        ReadOnlySpan<byte> endChallenge)
    {
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
            throw new ArgumentException("sessionId must be a canonical lowercase UUID.", nameof(sessionId));
        if (!IsValidDeviceEndReason(endReason))
            throw new ArgumentException($"Unsupported device end_reason '{endReason}'.", nameof(endReason));
        AssistWireEncoding.ValidateLength(deviceKeyFp, FingerprintLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(endChallenge, ChallengeLength, nameof(endChallenge));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.DeviceEnd, nameof(AssistDomainSeparators.DeviceEnd));
        var method = AssistWireEncoding.EncodeAsciiNoNul("POST", "method");
        var path = AssistWireEncoding.EncodeUtf8NoNul($"/assist/sessions/{sessionId}/end/device", nameof(sessionId));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        var reasonBytes = AssistWireEncoding.EncodeUtf8NoNul(endReason, nameof(endReason));

        var writer = new ArrayBufferWriter<byte>(domain.Length + path.Length + sessionBytes.Length + reasonBytes.Length + 84);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteLv16(writer, method);
        AssistWireEncoding.WriteLv16(writer, path);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteLv16(writer, reasonBytes);
        AssistWireEncoding.WriteRaw(writer, endChallenge);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignDeviceEnd(
        IDeviceIdentityKey deviceKey,
        string sessionId,
        string endReason,
        ReadOnlySpan<byte> endChallenge)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildDeviceEndMessage(sessionId, deviceKey.Fingerprint.Span, endReason, endChallenge);
        return deviceKey.SignData(message);
    }

    /// <summary>
    /// Builds the exact offer registration signature preimage (Spec Section 6.3):
    /// ascii("nexus-assist-offer-v3")
    /// || challenge (32 bytes)
    /// || lv16(utf8(brand_id))
    /// || lv16(utf8(app_id))
    /// || lv16(utf8(smbios_manufacturer))
    /// || lv16(utf8(smbios_model))
    /// || lv16(utf8(service_version))
    /// || lv16(utf8(web_commit))
    /// || device_key_fp (32 bytes)
    /// </summary>
    public static byte[] BuildOfferRegistrationMessage(
        ReadOnlySpan<byte> challenge,
        string brandId,
        string appId,
        string smbiosManufacturer,
        string smbiosModel,
        string serviceVersion,
        string webCommit,
        ReadOnlySpan<byte> deviceKeyFp)
    {
        AssistWireEncoding.ValidateLength(challenge, ChallengeLength, nameof(challenge));
        AssistWireEncoding.ValidateLength(deviceKeyFp, FingerprintLength, nameof(deviceKeyFp));
        if (string.IsNullOrEmpty(brandId))
            throw new ArgumentException("brandId must not be empty.", nameof(brandId));
        if (string.IsNullOrEmpty(appId))
            throw new ArgumentException("appId must not be empty.", nameof(appId));
        if (string.IsNullOrEmpty(serviceVersion))
            throw new ArgumentException("serviceVersion must not be empty.", nameof(serviceVersion));
        if (!StrictJsonReader.IsLowercaseHex(webCommit, 40))
            throw new ArgumentException("webCommit must be a 40-character lowercase hex SHA-1 commit.", nameof(webCommit));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.OfferRegistration, nameof(AssistDomainSeparators.OfferRegistration));
        var brandBytes = AssistWireEncoding.EncodeUtf8NoNul(brandId, nameof(brandId));
        var appBytes = AssistWireEncoding.EncodeUtf8NoNul(appId, nameof(appId));
        var mfgBytes = AssistWireEncoding.EncodeUtf8NoNul(smbiosManufacturer ?? string.Empty, nameof(smbiosManufacturer));
        var modelBytes = AssistWireEncoding.EncodeUtf8NoNul(smbiosModel ?? string.Empty, nameof(smbiosModel));
        var verBytes = AssistWireEncoding.EncodeUtf8NoNul(serviceVersion, nameof(serviceVersion));
        var commitBytes = AssistWireEncoding.EncodeUtf8NoNul(webCommit, nameof(webCommit));

        var writer = new ArrayBufferWriter<byte>(256);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteRaw(writer, challenge);
        AssistWireEncoding.WriteLv16(writer, brandBytes);
        AssistWireEncoding.WriteLv16(writer, appBytes);
        AssistWireEncoding.WriteLv16(writer, mfgBytes);
        AssistWireEncoding.WriteLv16(writer, modelBytes);
        AssistWireEncoding.WriteLv16(writer, verBytes);
        AssistWireEncoding.WriteLv16(writer, commitBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignOfferRegistration(
        IDeviceIdentityKey deviceKey,
        ReadOnlySpan<byte> challenge,
        string brandId,
        string appId,
        string smbiosManufacturer,
        string smbiosModel,
        string serviceVersion,
        string webCommit)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildOfferRegistrationMessage(
            challenge,
            brandId,
            appId,
            smbiosManufacturer,
            smbiosModel,
            serviceVersion,
            webCommit,
            deviceKey.Fingerprint.Span);
        return deviceKey.SignData(message);
    }

    /// <summary>
    /// Builds the exact relay active-session host PoP preimage (Spec Section 5.3):
    /// ascii("nexus-assist-relay-host-v3") || lv16(utf8(session_id)) || lv16(utf8(rid)) || relay_nonce (16 bytes)
    /// </summary>
    public static byte[] BuildRelayHostPopMessage(
        string sessionId,
        string rid,
        ReadOnlySpan<byte> relayNonce)
    {
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
            throw new ArgumentException("sessionId must be a canonical lowercase UUID.", nameof(sessionId));
        if (string.IsNullOrEmpty(rid))
            throw new ArgumentException("rid must not be empty.", nameof(rid));
        AssistWireEncoding.ValidateLength(relayNonce, RelayNonceLength, nameof(relayNonce));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.RelayHostPop, nameof(AssistDomainSeparators.RelayHostPop));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        var ridBytes = AssistWireEncoding.EncodeUtf8NoNul(rid, nameof(rid));

        var writer = new ArrayBufferWriter<byte>(domain.Length + sessionBytes.Length + ridBytes.Length + 32);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteLv16(writer, ridBytes);
        AssistWireEncoding.WriteRaw(writer, relayNonce);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignRelayHostPop(
        IDeviceIdentityKey deviceKey,
        string sessionId,
        string rid,
        ReadOnlySpan<byte> relayNonce)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildRelayHostPopMessage(sessionId, rid, relayNonce);
        return deviceKey.SignData(message);
    }

    /// <summary>
    /// Builds the K_dev-signed offer cancellation preimage (Spec Section 2.2, nexus-api assist-crypto.ts):
    /// ascii("nexus-assist-offer-cancel-v3")
    /// || lv16(ascii("DELETE"))
    /// || lv16(utf8("/assist/offers/" + session_id))
    /// || lv16(utf8(session_id))
    /// || device_key_fp (32 bytes)
    /// || challenge (32 bytes)
    /// </summary>
    public static byte[] BuildOfferCancelMessage(
        string sessionId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> challenge)
    {
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
            throw new ArgumentException("sessionId must be a canonical lowercase UUID.", nameof(sessionId));
        AssistWireEncoding.ValidateLength(deviceKeyFp, FingerprintLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(challenge, ChallengeLength, nameof(challenge));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.OfferCancel, nameof(AssistDomainSeparators.OfferCancel));
        var method = AssistWireEncoding.EncodeAsciiNoNul("DELETE", "method");
        var path = AssistWireEncoding.EncodeUtf8NoNul($"/assist/offers/{sessionId}", nameof(sessionId));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));

        var writer = new ArrayBufferWriter<byte>(domain.Length + path.Length + sessionBytes.Length + 80);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteLv16(writer, method);
        AssistWireEncoding.WriteLv16(writer, path);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteRaw(writer, challenge);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignOfferCancel(
        IDeviceIdentityKey deviceKey,
        string sessionId,
        ReadOnlySpan<byte> challenge)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildOfferCancelMessage(sessionId, deviceKey.Fingerprint.Span, challenge);
        return deviceKey.SignData(message);
    }

    /// <summary>
    /// Builds the K_dev-signed offer burn preimage (Spec Section 2.2, nexus-api assist-crypto.ts):
    /// ascii("nexus-assist-offer-burn-v3")
    /// || lv16(ascii("POST"))
    /// || lv16(utf8("/assist/offers/" + session_id + "/burn"))
    /// || lv16(utf8(session_id))
    /// || device_key_fp (32 bytes)
    /// || challenge (32 bytes)
    /// </summary>
    public static byte[] BuildOfferBurnMessage(
        string sessionId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> challenge)
    {
        if (!StrictJsonReader.IsCanonicalUuid(sessionId))
            throw new ArgumentException("sessionId must be a canonical lowercase UUID.", nameof(sessionId));
        AssistWireEncoding.ValidateLength(deviceKeyFp, FingerprintLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(challenge, ChallengeLength, nameof(challenge));

        var domain = AssistWireEncoding.EncodeAsciiNoNul(AssistDomainSeparators.OfferBurn, nameof(AssistDomainSeparators.OfferBurn));
        var method = AssistWireEncoding.EncodeAsciiNoNul("POST", "method");
        var path = AssistWireEncoding.EncodeUtf8NoNul($"/assist/offers/{sessionId}/burn", nameof(sessionId));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));

        var writer = new ArrayBufferWriter<byte>(domain.Length + path.Length + sessionBytes.Length + 80);
        AssistWireEncoding.WriteRaw(writer, domain);
        AssistWireEncoding.WriteLv16(writer, method);
        AssistWireEncoding.WriteLv16(writer, path);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteRaw(writer, challenge);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] SignOfferBurn(
        IDeviceIdentityKey deviceKey,
        string sessionId,
        ReadOnlySpan<byte> challenge)
    {
        ArgumentNullException.ThrowIfNull(deviceKey);
        var message = BuildOfferBurnMessage(sessionId, deviceKey.Fingerprint.Span, challenge);
        return deviceKey.SignData(message);
    }
}
