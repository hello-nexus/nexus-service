using System;
using System.Security.Cryptography;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Assist.Envelope;

/// <summary>An ECDSA P-256 public key with its key id.</summary>
public sealed class AssistPublicKey
{
    /// <summary>Canonical DER SubjectPublicKeyInfo length for NIST P-256 (secp256r1).</summary>
    public const int CanonicalP256SpkiLength = 91;

    private readonly byte[] _spkiDer;

    public string Kid { get; }
    public ReadOnlyMemory<byte> SpkiDer => _spkiDer;

    public AssistPublicKey(string kid, ReadOnlySpan<byte> spkiDer)
    {
        if (!IsValidKid(kid))
            throw new ArgumentException("kid must be 1..64 NUL-free ASCII characters.", nameof(kid));
        if (!IsValidCanonicalP256Spki(spkiDer))
            throw new ArgumentException("spkiDer must be a valid canonical 91-byte P-256 SubjectPublicKeyInfo.", nameof(spkiDer));

        Kid = kid;
        _spkiDer = spkiDer.ToArray();
    }

    /// <summary>
    /// Verifies an IEEE P1363 64-byte ECDSA-P256-SHA256 signature over exact bytes.
    /// </summary>
    public bool VerifyP1363(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignedEnvelope.SignatureLength)
            return false;

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(_spkiDer, out var bytesRead);
            if (bytesRead != _spkiDer.Length)
                return false;

            return key.VerifyData(
                data,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool IsValidKid(string? kid)
    {
        if (string.IsNullOrEmpty(kid) || kid.Length > SignedEnvelope.MaxKidLength)
            return false;

        for (var i = 0; i < kid.Length; i++)
        {
            var ch = kid[i];
            if (ch == '\0' || ch > 0x7F)
                return false;
        }

        return true;
    }

    public static bool IsValidCanonicalP256Spki(ReadOnlySpan<byte> spkiDer)
    {
        if (spkiDer.Length != CanonicalP256SpkiLength)
            return false;

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spkiDer, out var bytesRead);
            if (bytesRead != CanonicalP256SpkiLength)
                return false;

            var parameters = key.ExportParameters(includePrivateParameters: false);
            if (parameters.Curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                return false;

            var reEncoded = key.ExportSubjectPublicKeyInfo();
            return reEncoded.AsSpan().SequenceEqual(spkiDer);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool TryDecodeSpkiBase64(string? base64, out byte[] spkiDer)
    {
        spkiDer = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(base64))
            return false;

        try
        {
            var decoded = Convert.FromBase64String(base64);
            if (!IsValidCanonicalP256Spki(decoded))
                return false;
            spkiDer = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes a canonical 91-byte P-256 SPKI DER encoded as strict unpadded canonical base64url
    /// (Spec Section 0.1; 122 base64url characters, no '=', '+', or '/').
    /// </summary>
    public static bool TryDecodeSpkiBase64Url(string? base64Url, out byte[] spkiDer)
    {
        spkiDer = Array.Empty<byte>();
        if (!AssistWireEncoding.TryBase64UrlDecode(base64Url, out var decoded))
            return false;
        if (!IsValidCanonicalP256Spki(decoded))
            return false;
        spkiDer = decoded;
        return true;
    }
}
