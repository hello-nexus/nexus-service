using System;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Service.Update;

/// <summary>
/// Verifies the detached ECDSA P-256 signature over a Linux release tarball's
/// version, asset filename, and SHA-256 hash. The signing key lives outside the
/// GitHub release (in the protected release-signing environment or offline), so
/// release-write access alone cannot forge an update that runs as root.
///
/// The message format must match <c>installer/linux/sign-release.mjs</c> byte
/// for byte.
/// </summary>
public static class UpdateSignature
{
    public const string SignatureDomain = "nexus-release-signature-v1";

    /// <summary>
    /// P-256 SubjectPublicKeyInfo (DER, base64) keys trusted to sign Linux
    /// release tarballs. Populated before cutting the first release carrying
    /// H5; an empty list fails closed. Keep the prior key alongside the new
    /// key for one release window when rotating.
    /// </summary>
    public static readonly string[] TrustedPublicKeysSpki =
    [
        // Linux release signing key (ECDSA P-256, created 2026-12-14,
        // SHA-256(SPKI DER): a6849348d50ed9133804a1d3289a121d24527b8500542d3fe82f679b504ec5d4).
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEYqiC0KGX/k21aNpmG2UeOMZotKM00MTJQn48o9ks+ihkPj1638cR5Kz3CyU+QnJ3M9uL6CWKX3ei0kDfDC9JZw==",
    ];

    /// <summary>Exact UTF-8 bytes signed over version, asset filename, and lowercase SHA-256.</summary>
    public static byte[] Message(string version, string assetName, string sha256) =>
        Encoding.UTF8.GetBytes($"{SignatureDomain}\n{version}\n{assetName}\n{sha256.ToLowerInvariant()}");

    /// <summary>
    /// Verifies <paramref name="signature"/> against the compiled-in
    /// <see cref="TrustedPublicKeysSpki"/>. Fails closed when no key is pinned.
    /// </summary>
    public static bool Verify(string version, string assetName, string sha256, string? signature) =>
        Verify(version, assetName, sha256, signature, TrustedPublicKeysSpki);

    /// <summary>ECDSA P-256 / SHA-256, IEEE P1363 (r||s) signature in standard base64.</summary>
    internal static bool Verify(
        string version,
        string assetName,
        string sha256,
        string? signature,
        ReadOnlySpan<string> trustedKeysSpki)
    {
        if (string.IsNullOrWhiteSpace(version)
            || string.IsNullOrWhiteSpace(assetName)
            || string.IsNullOrWhiteSpace(sha256)
            || string.IsNullOrWhiteSpace(signature)
            || version.IndexOfAny(['\r', '\n']) >= 0
            || assetName.IndexOfAny(['\r', '\n']) >= 0
            || trustedKeysSpki.Length == 0)
        {
            return false;
        }

        byte[] sigBytes;
        try
        {
            sigBytes = Convert.FromBase64String(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var message = Message(version, assetName, sha256);
        foreach (var spki in trustedKeysSpki)
        {
            if (string.IsNullOrWhiteSpace(spki))
            {
                continue;
            }

            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki.Trim()), out _);
                if (key.VerifyData(
                    message,
                    sigBytes,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                // Try any remaining pinned keys.
            }
        }

        return false;
    }
}
