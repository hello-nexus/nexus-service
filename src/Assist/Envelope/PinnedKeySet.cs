using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Assist.Envelope;

/// <summary>
/// A single pinned ECDSA P-256 public key entry with key id, validity window, and allowed purposes
/// (Spec Section 3.3 and Section 6.1).
/// </summary>
public sealed class PinnedKeyEntry
{
    /// <summary>Canonical DER SubjectPublicKeyInfo length for NIST P-256 (secp256r1).</summary>
    public const int CanonicalP256SpkiLength = 91;

    private readonly byte[] _spkiDer;
    private readonly HashSet<string> _purposes;

    public string Kid { get; }
    public ReadOnlyMemory<byte> SpkiDer => _spkiDer;
    public long NotBeforeUnixSeconds { get; }
    public long NotAfterUnixSeconds { get; }
    public IReadOnlyCollection<string> Purposes => _purposes;

    public PinnedKeyEntry(
        string kid,
        ReadOnlySpan<byte> spkiDer,
        long notBeforeUnixSeconds,
        long notAfterUnixSeconds,
        IEnumerable<string> purposes)
    {
        if (!IsValidKid(kid))
            throw new ArgumentException("kid must be 1..64 NUL-free ASCII characters.", nameof(kid));
        if (!IsValidCanonicalP256Spki(spkiDer))
            throw new ArgumentException("spkiDer must be a valid canonical 91-byte P-256 SubjectPublicKeyInfo.", nameof(spkiDer));
        if (notAfterUnixSeconds < notBeforeUnixSeconds)
            throw new ArgumentException("notAfterUnixSeconds must be >= notBeforeUnixSeconds.", nameof(notAfterUnixSeconds));
        ArgumentNullException.ThrowIfNull(purposes);

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var purpose in purposes)
        {
            if (string.IsNullOrWhiteSpace(purpose))
                throw new ArgumentException("Key purpose must not be empty.", nameof(purposes));
            set.Add(purpose);
        }

        if (set.Count == 0)
            throw new ArgumentException("At least one key purpose is required.", nameof(purposes));

        Kid = kid;
        _spkiDer = spkiDer.ToArray();
        NotBeforeUnixSeconds = notBeforeUnixSeconds;
        NotAfterUnixSeconds = notAfterUnixSeconds;
        _purposes = set;
    }

    public bool HasPurpose(string purpose) => _purposes.Contains(purpose);

    public bool IsValidAt(long unixSeconds) =>
        unixSeconds >= NotBeforeUnixSeconds && unixSeconds <= NotAfterUnixSeconds;

    /// <summary>
    /// Verifies an IEEE P1363 64-byte ECDSA-P256-SHA256 signature over exact bytes,
    /// reusing the StoreSignature pinned-key verification pattern.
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

    /// <summary>
    /// Strict directory key identifier charset (/^[a-zA-Z0-9._-]{1,64}$/) for
    /// K_dir keyring kids, api_keys[].kid, and revoked_api_kids[].
    /// </summary>
    public static bool IsValidDirectoryKid(string? kid)
    {
        if (string.IsNullOrEmpty(kid) || kid.Length > SignedEnvelope.MaxKidLength)
            return false;

        for (var i = 0; i < kid.Length; i++)
        {
            var ch = kid[i];
            var ok = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '.'
                || ch == '_'
                || ch == '-';
            if (!ok)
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

/// <summary>
/// Immutable keyset for a single key class (e.g., K_dir or K_api) with explicit revocation overrides.
/// </summary>
public sealed class PinnedKeySet
{
    private readonly Dictionary<string, PinnedKeyEntry> _keys;
    private readonly HashSet<string> _revokedKids;

    public static PinnedKeySet Empty { get; } = new(Array.Empty<PinnedKeyEntry>());

    public int Count => _keys.Count;
    public IReadOnlyCollection<string> Kids => _keys.Keys;
    public IReadOnlyCollection<string> RevokedKids => _revokedKids;

    public PinnedKeySet(IEnumerable<PinnedKeyEntry> keys, IEnumerable<string>? revokedKids = null)
    {
        ArgumentNullException.ThrowIfNull(keys);

        _keys = new Dictionary<string, PinnedKeyEntry>(StringComparer.Ordinal);
        foreach (var entry in keys)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (!_keys.TryAdd(entry.Kid, entry))
                throw new ArgumentException($"Duplicate kid '{entry.Kid}' in keyset.", nameof(keys));
        }

        _revokedKids = new HashSet<string>(StringComparer.Ordinal);
        if (revokedKids is not null)
        {
            foreach (var kid in revokedKids)
            {
                if (!string.IsNullOrEmpty(kid))
                    _revokedKids.Add(kid);
            }
        }
    }

    public bool IsRevoked(string kid) => _revokedKids.Contains(kid);

    public bool TryResolveActiveKey(
        string kid,
        string requiredPurpose,
        long trustedNowUnixSeconds,
        out PinnedKeyEntry? entry,
        out EnvelopeVerificationFailure failure)
    {
        entry = null;

        if (_revokedKids.Contains(kid))
        {
            failure = EnvelopeVerificationFailure.RevokedKid;
            return false;
        }

        if (!_keys.TryGetValue(kid, out var candidate))
        {
            failure = EnvelopeVerificationFailure.UnknownKid;
            return false;
        }

        if (!candidate.HasPurpose(requiredPurpose))
        {
            failure = EnvelopeVerificationFailure.PurposeMismatch;
            return false;
        }

        if (!candidate.IsValidAt(trustedNowUnixSeconds))
        {
            failure = EnvelopeVerificationFailure.KeyOutsideValidityWindow;
            return false;
        }

        entry = candidate;
        failure = EnvelopeVerificationFailure.None;
        return true;
    }
}
