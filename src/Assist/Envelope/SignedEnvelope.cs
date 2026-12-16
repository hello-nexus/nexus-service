using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Assist.Envelope;

public enum EnvelopeVerificationFailure
{
    None = 0,
    InvalidFormat,
    InvalidKid,
    InvalidPayloadBounds,
    TrailingBytes,
    UnknownKid,
    RevokedKid,
    PurposeMismatch,
    KeyOutsideValidityWindow,
    InvalidSignature,
}

public readonly record struct VerifiedEnvelope(
    string Kid,
    ReadOnlyMemory<byte> Payload,
    ReadOnlyMemory<byte> Signature,
    byte[] PayloadSha256);

public readonly record struct EnvelopeVerificationResult(
    bool IsValid,
    EnvelopeVerificationFailure Failure,
    string? Error,
    VerifiedEnvelope? Envelope)
{
    public static EnvelopeVerificationResult Ok(VerifiedEnvelope envelope) =>
        new(true, EnvelopeVerificationFailure.None, null, envelope);

    public static EnvelopeVerificationResult Fail(EnvelopeVerificationFailure failure, string error) =>
        new(false, failure, error, null);
}

/// <summary>
/// Canonical binary signed envelope parser, signer, and verifier (Spec Section 3.3).
/// Format: lv8(ascii(kid)) || lv16(payload) || sig(64B P1363).
/// Signature input: ascii(domain_sep) || lv8(ascii(kid)) || lv16(payload).
/// Always verifies exact byte bounds and signature BEFORE any JSON parsing occurs.
/// </summary>
public static class SignedEnvelope
{
    public const int MinKidLength = 1;
    public const int MaxKidLength = 64;
    public const int MinPayloadLength = 1;
    public const int MaxPayloadLength = 65_000;
    public const int SignatureLength = 64;

    /// <summary>
    /// Builds a SignedEnvelope using a caller-provided signing delegate that returns
    /// a 64-byte IEEE P1363 ECDSA-P256-SHA256 signature over the exact sig_input bytes.
    /// </summary>
    public static byte[] Create(
        string domainSeparator,
        string kid,
        ReadOnlySpan<byte> payload,
        Func<ReadOnlyMemory<byte>, byte[]> signP1363)
    {
        ArgumentNullException.ThrowIfNull(signP1363);

        var domainBytes = AssistWireEncoding.EncodeAsciiNoNul(domainSeparator, nameof(domainSeparator));
        if (domainBytes.Length == 0)
            throw new ArgumentException("domainSeparator must not be empty.", nameof(domainSeparator));

        if (!PinnedKeyEntry.IsValidKid(kid))
            throw new ArgumentException("kid must be 1..64 NUL-free ASCII characters.", nameof(kid));

        if (payload.Length < MinPayloadLength || payload.Length > MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), $"payload must be {MinPayloadLength}..{MaxPayloadLength} bytes.");

        var kidBytes = Encoding.ASCII.GetBytes(kid);

        var sigInputWriter = new ArrayBufferWriter<byte>(domainBytes.Length + 1 + kidBytes.Length + 2 + payload.Length);
        AssistWireEncoding.WriteRaw(sigInputWriter, domainBytes);
        AssistWireEncoding.WriteLv8(sigInputWriter, kidBytes);
        AssistWireEncoding.WriteLv16(sigInputWriter, payload);

        var signature = signP1363(sigInputWriter.WrittenMemory);
        if (signature is null || signature.Length != SignatureLength)
            throw new CryptographicException($"Signer must return a {SignatureLength}-byte IEEE P1363 signature.");

        var envWriter = new ArrayBufferWriter<byte>(1 + kidBytes.Length + 2 + payload.Length + SignatureLength);
        AssistWireEncoding.WriteLv8(envWriter, kidBytes);
        AssistWireEncoding.WriteLv16(envWriter, payload);
        AssistWireEncoding.WriteRaw(envWriter, signature);
        return envWriter.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Convenience overload for signing directly with an ECDsa P-256 key.
    /// </summary>
    public static byte[] Create(
        string domainSeparator,
        string kid,
        ReadOnlySpan<byte> payload,
        ECDsa signingKey)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        return Create(
            domainSeparator,
            kid,
            payload,
            sigInput => signingKey.SignData(
                sigInput.Span,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    /// <summary>
    /// Verifies exact wire bounds, looks up kid in the active non-revoked keyset for the required
    /// purpose and validity window, and verifies the ECDSA-P256-SHA256 P1363 signature over the
    /// exact received bytes before returning the payload for parsing.
    /// </summary>
    public static EnvelopeVerificationResult Verify(
        ReadOnlySpan<byte> envelopeBytes,
        string expectedDomainSeparator,
        string requiredPurpose,
        PinnedKeySet keySet,
        long trustedNowUnixSeconds)
    {
        ArgumentNullException.ThrowIfNull(keySet);

        if (!TryParseFrame(envelopeBytes, out var kid, out var signedPart, out var payload, out var signature, out var parseFailure, out var parseError))
            return EnvelopeVerificationResult.Fail(parseFailure, parseError!);

        if (!keySet.TryResolveActiveKey(kid, requiredPurpose, trustedNowUnixSeconds, out var keyEntry, out var keyFailure))
            return EnvelopeVerificationResult.Fail(keyFailure, $"Key lookup failed for kid '{kid}': {keyFailure}.");

        var domainBytes = AssistWireEncoding.EncodeAsciiNoNul(expectedDomainSeparator, nameof(expectedDomainSeparator));
        if (domainBytes.Length == 0)
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.InvalidFormat, "Domain separator must not be empty.");

        var sigInput = new byte[domainBytes.Length + signedPart.Length];
        domainBytes.CopyTo(sigInput, 0);
        signedPart.CopyTo(sigInput.AsSpan(domainBytes.Length));

        if (!keyEntry!.VerifyP1363(sigInput, signature))
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.InvalidSignature, "Envelope signature verification failed.");

        var payloadCopy = payload.ToArray();
        var sigCopy = signature.ToArray();
        var payloadHash = SHA256.HashData(payloadCopy);

        return EnvelopeVerificationResult.Ok(new VerifiedEnvelope(kid, payloadCopy, sigCopy, payloadHash));
    }

    /// <summary>
    /// Verifies a SignedEnvelope directly against a single canonical P-256 SPKI public key
    /// (for example, verifying a device-signed local audit checkpoint against K_dev).
    /// </summary>
    public static EnvelopeVerificationResult VerifyWithSpki(
        ReadOnlySpan<byte> envelopeBytes,
        string expectedDomainSeparator,
        ReadOnlySpan<byte> expectedSpkiDer,
        string? expectedKid = null)
    {
        if (!PinnedKeyEntry.IsValidCanonicalP256Spki(expectedSpkiDer))
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.InvalidFormat, "Expected SPKI is not a canonical P-256 public key.");

        if (!TryParseFrame(envelopeBytes, out var kid, out var signedPart, out var payload, out var signature, out var parseFailure, out var parseError))
            return EnvelopeVerificationResult.Fail(parseFailure, parseError!);

        if (expectedKid is not null && !string.Equals(kid, expectedKid, StringComparison.Ordinal))
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.UnknownKid, $"Envelope kid '{kid}' does not match expected kid.");

        var domainBytes = AssistWireEncoding.EncodeAsciiNoNul(expectedDomainSeparator, nameof(expectedDomainSeparator));
        if (domainBytes.Length == 0)
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.InvalidFormat, "Domain separator must not be empty.");

        var sigInput = new byte[domainBytes.Length + signedPart.Length];
        domainBytes.CopyTo(sigInput, 0);
        signedPart.CopyTo(sigInput.AsSpan(domainBytes.Length));

        var entry = new PinnedKeyEntry(kid, expectedSpkiDer, long.MinValue, long.MaxValue, [AssistKeyPurposes.DeviceAudit]);
        if (!entry.VerifyP1363(sigInput, signature))
            return EnvelopeVerificationResult.Fail(EnvelopeVerificationFailure.InvalidSignature, "Envelope signature verification failed.");

        var payloadCopy = payload.ToArray();
        var sigCopy = signature.ToArray();
        var payloadHash = SHA256.HashData(payloadCopy);

        return EnvelopeVerificationResult.Ok(new VerifiedEnvelope(kid, payloadCopy, sigCopy, payloadHash));
    }

    /// <summary>
    /// Parses the raw binary framing without verifying the signature or parsing JSON.
    /// Enforces exact byte bounds and zero trailing bytes.
    /// </summary>
    private static bool TryParseFrame(
        ReadOnlySpan<byte> envelopeBytes,
        out string kid,
        out ReadOnlySpan<byte> signedPart,
        out ReadOnlySpan<byte> payload,
        out ReadOnlySpan<byte> signature,
        out EnvelopeVerificationFailure failure,
        out string? error)
    {
        kid = string.Empty;
        signedPart = default;
        payload = default;
        signature = default;

        // Minimum size: 1 (kid len) + 1 (kid) + 2 (payload len) + 1 (payload) + 64 (sig) = 69 bytes.
        const int minEnvelopeBytes = 1 + MinKidLength + 2 + MinPayloadLength + SignatureLength;
        if (envelopeBytes.Length < minEnvelopeBytes)
        {
            failure = EnvelopeVerificationFailure.InvalidFormat;
            error = "Envelope is shorter than the minimum valid length.";
            return false;
        }

        int kidLen = envelopeBytes[0];
        if (kidLen < MinKidLength || kidLen > MaxKidLength)
        {
            failure = EnvelopeVerificationFailure.InvalidKid;
            error = $"kid length {kidLen} is outside allowed bounds ({MinKidLength}..{MaxKidLength}).";
            return false;
        }

        var payloadLenOffset = 1 + kidLen;
        if (payloadLenOffset + 2 + SignatureLength > envelopeBytes.Length)
        {
            failure = EnvelopeVerificationFailure.InvalidFormat;
            error = "Envelope is truncated before payload length.";
            return false;
        }

        var kidSpan = envelopeBytes.Slice(1, kidLen);
        for (var i = 0; i < kidSpan.Length; i++)
        {
            var b = kidSpan[i];
            if (b == 0 || b > 0x7F)
            {
                failure = EnvelopeVerificationFailure.InvalidKid;
                error = "kid must contain only NUL-free ASCII bytes.";
                return false;
            }
        }

        int payloadLen = BinaryPrimitives.ReadUInt16BigEndian(envelopeBytes.Slice(payloadLenOffset, 2));
        if (payloadLen < MinPayloadLength || payloadLen > MaxPayloadLength)
        {
            failure = EnvelopeVerificationFailure.InvalidPayloadBounds;
            error = $"payload length {payloadLen} is outside allowed bounds ({MinPayloadLength}..{MaxPayloadLength}).";
            return false;
        }

        var signedPartLen = 1 + kidLen + 2 + payloadLen;
        var expectedTotalLen = signedPartLen + SignatureLength;
        if (envelopeBytes.Length < expectedTotalLen)
        {
            failure = EnvelopeVerificationFailure.InvalidFormat;
            error = "Envelope is truncated before end of signature.";
            return false;
        }

        if (envelopeBytes.Length > expectedTotalLen)
        {
            failure = EnvelopeVerificationFailure.TrailingBytes;
            error = "Envelope contains trailing bytes.";
            return false;
        }

        kid = Encoding.ASCII.GetString(kidSpan);
        signedPart = envelopeBytes.Slice(0, signedPartLen);
        payload = envelopeBytes.Slice(payloadLenOffset + 2, payloadLen);
        signature = envelopeBytes.Slice(signedPartLen, SignatureLength);
        failure = EnvelopeVerificationFailure.None;
        error = null;
        return true;
    }
}
