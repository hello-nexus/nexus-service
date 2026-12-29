using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Update;

/// <summary>
/// Integrity and publisher-authenticity checks for a staged update payload.
///
/// - SHA-256 is always enforced on every platform.
/// - Windows: unconditionally verifies the Authenticode signature via
///   <c>WinVerifyTrust</c> and pins the verified signer chain to our Azure
///   Trusted Signing publisher identity (durable-identity EKU + Microsoft
///   Identity Verification Root CA).
/// - Linux: unconditionally verifies the detached ECDSA P-256 signature over
///   version, asset filename, and SHA-256 against the compiled-in public key
///   (<see cref="UpdateSignature"/>) before anything is extracted or run as root.
/// - macOS: SHA-256 is verified here; <see cref="UnixUpdateApplier"/> verifies
///   <c>codesign --verify --deep --strict</c> plus matching Team ID and bundle
///   identifier before swapping <c>Nexus.app</c>.
/// </summary>
public static class UpdateIntegrity
{
    // Azure Artifact Signing renews the leaf signing cert every 72h, so its
    // thumbprint is not durable. Microsoft embeds a per-subscriber "durable
    // identity" EKU (prefix 1.3.6.1.4.1.311.97.) unique to the subscriber's
    // identity validation; this is the EKU on the nexus-public certificate
    // profile (American Future Technology Corp).
    internal const string DurableIdentityEku = "1.3.6.1.4.1.311.97.136769232.76527832.760955542.540107317";
    internal const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";
    private const string CommonNameOid = "2.5.4.3";
    private const string OrganizationOid = "2.5.4.10";
    private const string MicrosoftIdentityRootPrefix = "Microsoft Identity Verification Root Certificate Authority";
    private const string MicrosoftOrganization = "Microsoft Corporation";

    private const int BufferSize = 81920;

    /// <summary>
    /// Verifies the staged payload at <paramref name="path"/>. Throws
    /// <see cref="InvalidDataException"/> on any integrity or authenticity failure.
    /// </summary>
    public static async Task VerifyAsync(
        string path,
        string expectedSha256,
        CancellationToken ct,
        string? version = null,
        string? assetName = null,
        string? signature = null,
        bool allowOfflineRevocation = false)
    {
        if (string.IsNullOrEmpty(expectedSha256))
        {
            throw new InvalidDataException("Cannot verify: SHA-256 is required.");
        }

        if (!File.Exists(path))
        {
            throw new InvalidDataException($"Staged installer not found at {path}.");
        }

        var actualSha = await ComputeSha256Async(path, ct);
        if (!string.Equals(actualSha, expectedSha256.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"SHA-256 mismatch on {Path.GetFileName(path)}: got {actualSha}, expected {expectedSha256.ToLowerInvariant()}.");
        }

#if WINDOWS
        VerifyAuthenticode(path, version, allowOfflineRevocation);
#elif LINUX
        VerifyLinuxSignature(version, assetName, actualSha, signature, UpdateSignature.TrustedPublicKeysSpki);
#else
        _ = version;
        _ = assetName;
        _ = signature;
        _ = allowOfflineRevocation;
#endif
    }

    internal static void VerifyLinuxSignature(
        string? version,
        string? assetName,
        string actualSha256,
        string? signature,
        ReadOnlySpan<string> trustedKeysSpki)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(assetName))
        {
            throw new InvalidDataException("Cannot verify Linux update: version and asset name are required.");
        }

        if (string.IsNullOrWhiteSpace(signature))
        {
            throw new InvalidDataException(
                $"Cannot verify Linux update {assetName} ({version}): detached signature is missing.");
        }

        if (!UpdateSignature.Verify(version, assetName, actualSha256, signature, trustedKeysSpki))
        {
            throw new InvalidDataException(
                $"Signature verification failed for Linux update {assetName} ({version}).");
        }
    }

    internal static bool HasDurableIdentityEku(X509Certificate2 cert) =>
        HasEku(cert, DurableIdentityEku);

    internal static bool HasCodeSigningEku(X509Certificate2 cert) =>
        HasEku(cert, CodeSigningEku);

    private static bool HasEku(X509Certificate2 cert, string targetOid)
    {
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509EnhancedKeyUsageExtension eku)
            {
                foreach (var oid in eku.EnhancedKeyUsages)
                {
                    if (string.Equals(oid.Value, targetOid, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Verifies that the chain's root CA is Microsoft's Azure Trusted Signing
    /// root by matching exact CN (OID 2.5.4.3) and Organization (OID 2.5.4.10)
    /// RDNs rather than <c>GetNameInfo</c> fallback semantics.
    /// </summary>
    internal static bool IsMicrosoftTrustedSigningRoot(X509Certificate2 root)
    {
        var hasCn = false;
        var hasOrg = false;
        foreach (var rdn in root.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements)
            {
                continue;
            }

            var oid = rdn.GetSingleElementType().Value;
            var val = rdn.GetSingleElementValue();
            if (string.Equals(oid, CommonNameOid, StringComparison.Ordinal)
                && val is not null
                && val.StartsWith(MicrosoftIdentityRootPrefix, StringComparison.Ordinal))
            {
                hasCn = true;
            }
            else if (string.Equals(oid, OrganizationOid, StringComparison.Ordinal)
                && string.Equals(val, MicrosoftOrganization, StringComparison.Ordinal))
            {
                hasOrg = true;
            }
        }

        return hasCn && hasOrg;
    }

    /// <summary>
    /// Enforces publisher pinning on an already WinVerifyTrust-verified
    /// (leaf, root) certificate pair.
    /// </summary>
    internal static void ValidateVerifiedSignerChain(X509Certificate2 leaf, X509Certificate2 root, string fileName)
    {
        if (!HasCodeSigningEku(leaf))
        {
            throw new InvalidDataException($"{fileName} signer certificate lacks the Code Signing EKU.");
        }

        if (!HasDurableIdentityEku(leaf))
        {
            throw new InvalidDataException(
                $"{fileName} signer lacks the Nexus durable-identity EKU {DurableIdentityEku}.");
        }

        if (!IsMicrosoftTrustedSigningRoot(root))
        {
            throw new InvalidDataException(
                $"{fileName} does not chain to the Microsoft Identity Verification Root CA (got {root.Subject}).");
        }
    }

    /// <summary>
    /// Verifies that a signed Windows PE's embedded version matches the requested
    /// release tag so a compromised release host cannot swap an older signed
    /// installer (or a same-core prerelease) under a newer tag.
    ///
    /// Always checks <c>Major.Minor.Patch</c>. When <paramref name="peProductVersion"/>
    /// carries a full semver string (stamped via <c>VersionInfoProductTextVersion</c>
    /// on H5+ installers and .NET <c>InformationalVersion</c>), also requires an
    /// exact match against <paramref name="expectedTag"/> (without leading <c>v</c>).
    /// Pre-H5 Inno installers whose <c>ProductVersion</c> defaults to 4-part numeric
    /// <c>Major.Minor.Patch.0</c> still pass via the numeric core check.
    /// </summary>
    internal static void ValidateSignedPeVersion(
        string? expectedTag,
        int peMajor,
        int peMinor,
        int peBuild,
        string? peProductVersion,
        string fileName)
    {
        if (string.IsNullOrWhiteSpace(expectedTag))
        {
            return;
        }

        if (!VersionCompare.TryParseSemver(expectedTag, out var expected))
        {
            throw new InvalidDataException($"Cannot verify {fileName}: invalid expected version tag '{expectedTag}'.");
        }

        if (peMajor != expected.Major || peMinor != expected.Minor || peBuild != expected.Patch)
        {
            throw new InvalidDataException(
                $"{fileName} signed version {peMajor}.{peMinor}.{peBuild} does not match expected release {expected.Major}.{expected.Minor}.{expected.Patch} ({expectedTag}).");
        }

        if (!string.IsNullOrWhiteSpace(peProductVersion))
        {
            // Strip any "+gitsha" build metadata suffix that .NET InformationalVersion may append.
            var product = peProductVersion.Trim();
            var plus = product.IndexOf('+');
            if (plus >= 0)
            {
                product = product[..plus];
            }

            // Pre-H5 Inno installers without VersionInfoProductTextVersion default to 4-part "M.m.p.0".
            var isLegacyFourPart = string.Equals(
                product,
                $"{peMajor}.{peMinor}.{peBuild}.0",
                StringComparison.Ordinal);

            if (!isLegacyFourPart)
            {
                var expectedFull = expectedTag.TrimStart('v', 'V');
                if (!string.Equals(product, expectedFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"{fileName} signed product version '{product}' does not match expected release '{expectedFull}'.");
                }
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

#if WINDOWS
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionIgnore = 0;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;

    private const int CertERevocationFailure = unchecked((int)0x800B010E);
    private const int CryptERevocationOffline = unchecked((int)0x80092013);

    /// <summary>
    /// Verifies the file's Authenticode signature via <c>WinVerifyTrust</c>,
    /// pins the exact verified signer chain (leaf + root) to our Azure Trusted
    /// Signing identity, and (when <paramref name="expectedVersion"/> is set)
    /// confirms the signed PE's embedded version matches the requested release.
    /// Never falls back on revoked or untrusted chains.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void VerifyAuthenticode(string path, string? expectedVersion = null, bool allowOfflineRevocation = false)
    {
        var fileName = Path.GetFileName(path);
        var (leaf, root) = VerifyTrustAndExtractChain(path, allowOfflineRevocation);
        using (leaf)
        using (root)
        {
            ValidateVerifiedSignerChain(leaf, root, fileName);
        }

        if (!string.IsNullOrWhiteSpace(expectedVersion))
        {
            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            ValidateSignedPeVersion(expectedVersion, vi.FileMajorPart, vi.FileMinorPart, vi.FileBuildPart, vi.ProductVersion, fileName);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static unsafe (X509Certificate2 Leaf, X509Certificate2 Root) VerifyTrustAndExtractChain(
        string path,
        bool allowOfflineRevocation)
    {
        var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        fixed (char* p = path)
        {
            var fileInfo = new WinVerifyTrustFileInfo
            {
                cbStruct = (uint)sizeof(WinVerifyTrustFileInfo),
                pcwszFilePath = p,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero,
            };

            var trustData = new WinTrustData
            {
                cbStruct = (uint)sizeof(WinTrustData),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = &fileInfo,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = 0,
            };

            var result = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);
            if (allowOfflineRevocation && (result == CertERevocationFailure || result == CryptERevocationOffline))
            {
                // Boot-time ApplyPendingInstall may run before Wi-Fi is up; skip
                // network revocation fetch on offline errors only (CERT_E_REVOKED
                // 0x800B010C never enters this branch).
                CloseTrustState(ref actionGuid, ref trustData);
                trustData.dwStateAction = WtdStateActionVerify;
                trustData.fdwRevocationChecks = WtdRevokeNone;
                trustData.dwProvFlags = WtdCacheOnlyUrlRetrieval;
                trustData.hWVTStateData = IntPtr.Zero;
                result = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);
            }

            try
            {
                if (result != 0)
                {
                    throw new InvalidDataException($"WinVerifyTrust failed with 0x{result:X8}.");
                }

                var provData = WTHelperProvDataFromStateData(trustData.hWVTStateData);
                if (provData == IntPtr.Zero)
                {
                    throw new InvalidDataException("WinVerifyTrust returned no provider data.");
                }

                var signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
                if (signer == IntPtr.Zero)
                {
                    throw new InvalidDataException("WinVerifyTrust returned no signer chain.");
                }

                X509Certificate2? leaf = null;
                X509Certificate2? root = null;
                var chainCount = 0;
                var rootIsTrusted = false;
                try
                {
                    for (uint idx = 0; ; idx++)
                    {
                        var provCertPtr = WTHelperGetProvCertFromChain(signer, idx);
                        if (provCertPtr == IntPtr.Zero)
                        {
                            break;
                        }

                        var provCert = (CryptProviderCert*)provCertPtr;
                        if (provCert->pCert == IntPtr.Zero)
                        {
                            continue;
                        }

                        chainCount++;
                        rootIsTrusted = provCert->fTrustedRoot != 0;
                        var loaded = LoadCertFromContext(provCert->pCert);
                        if (leaf is null)
                        {
                            leaf = loaded;
                            root = loaded;
                        }
                        else
                        {
                            if (!ReferenceEquals(root, leaf))
                            {
                                root?.Dispose();
                            }
                            root = loaded;
                        }
                    }

                    if (leaf is null || root is null || chainCount < 2 || !rootIsTrusted)
                    {
                        throw new InvalidDataException(
                            $"WinVerifyTrust returned an incomplete or untrusted certificate chain (length {chainCount}, trustedRoot={rootIsTrusted}).");
                    }

                    return (leaf, root);
                }
                catch
                {
                    leaf?.Dispose();
                    if (!ReferenceEquals(root, leaf))
                    {
                        root?.Dispose();
                    }
                    throw;
                }
            }
            finally
            {
                CloseTrustState(ref actionGuid, ref trustData);
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CloseTrustState(ref Guid actionGuid, ref WinTrustData trustData)
    {
        if (trustData.hWVTStateData == IntPtr.Zero)
        {
            return;
        }
        trustData.dwStateAction = WtdStateActionClose;
        _ = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);
        trustData.hWVTStateData = IntPtr.Zero;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static unsafe X509Certificate2 LoadCertFromContext(IntPtr pCert)
    {
        var ctx = (CertContext*)pCert;
        var len = (int)ctx->cbCertEncoded;
        var raw = new byte[len];
        System.Runtime.InteropServices.Marshal.Copy(ctx->pbCertEncoded, raw, 0, len);
        return X509CertificateLoader.LoadCertificate(raw);
    }

    /// <summary>WinVerifyTrust: signature hash + chain to a trusted root, plus
    /// whole-chain revocation unless <paramref name="revocation"/> is false
    /// (an offline box fails the revocation fetch, not the signature).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void VerifyTrustChain(string path, bool revocation = true)
    {
        var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        unsafe
        {
            var fileInfo = new WinVerifyTrustFileInfo();
            fixed (char* p = path)
            {
                fileInfo.cbStruct = (uint)sizeof(WinVerifyTrustFileInfo);
                fileInfo.pcwszFilePath = p;
                fileInfo.hFile = IntPtr.Zero;
                fileInfo.pgKnownSubject = IntPtr.Zero;

                var trustData = new WinTrustData();
                trustData.cbStruct = (uint)sizeof(WinTrustData);
                trustData.dwUIChoice = WtdUiNone;
                trustData.fdwRevocationChecks = revocation ? WtdRevokeWholeChain : WtdRevokeNone;
                trustData.dwUnionChoice = WtdChoiceFile;
                trustData.pFile = &fileInfo;
                trustData.dwStateAction = WtdStateActionIgnore;

                var result = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);
                if (result != 0)
                {
                    throw new InvalidDataException($"WinVerifyTrust returned 0x{result:X8}.");
                }
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid pgActionID,
        ref WinTrustData pWVTData);

    [System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool fCounterSigner,
        uint idxCounterSigner);

    [System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperGetProvCertFromChain(
        IntPtr pSgnr,
        uint idxCert);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private unsafe struct WinVerifyTrustFileInfo
    {
        public uint cbStruct;
        public char* pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private unsafe struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public WinVerifyTrustFileInfo* pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CryptProviderCert
    {
        public uint cbStruct;
        public IntPtr pCert;
        public int fCommercial;
        public int fTrustedRoot;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CertContext
    {
        public uint dwCertEncodingType;
        public IntPtr pbCertEncoded;
        public uint cbCertEncoded;
        public IntPtr pCertInfo;
        public IntPtr hCertStore;
    }
#endif
}
