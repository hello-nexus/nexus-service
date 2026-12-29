using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Update;
using Xunit;

namespace Nexus.Service.Tests.Update;

public sealed class UpdateIntegrityTests
{
    // Cross-language test vector produced by installer/linux/sign-release.mjs with an
    // ephemeral test key (not a production key). Pins the message layout and IEEE P1363
    // encoding between the Node release signer and the C# verifier.
    private const string NodeTestKeySpki =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEm5z+3GWw5Tcem46EgMr5vfMrMY4sZKZzKfyEgBBO6DSvSjQu5s/xDp5eBsch77S1A8qM27VI+gbQvnUZPmSRZg==";
    private const string NodeTestVersion = "v3.1.14";
    private const string NodeTestAsset = "Nexus-Linux-x64.tar.gz";
    private const string NodeTestSha = "2579179b569448f4025b6d6dd852f00ffff49c9f29d54c17cd9a4f762df403eb";
    private const string NodeTestSignature =
        "Bejxcjz1854bTZWh4JxgYi9OMgc0+ruGJsvyvsyrO8oxqbSA+GAefUFS8jSTKY8S0YsYU5XPJVuhzP+2gs0PMA==";

    [Fact]
    public void LinuxSignature_VerifiesVectorProducedBySignReleaseScript()
    {
        Assert.True(UpdateSignature.Verify(
            NodeTestVersion,
            NodeTestAsset,
            NodeTestSha,
            NodeTestSignature,
            [NodeTestKeySpki]));

        // Must not throw through the UpdateIntegrity entry point.
        UpdateIntegrity.VerifyLinuxSignature(
            NodeTestVersion,
            NodeTestAsset,
            NodeTestSha,
            NodeTestSignature,
            [NodeTestKeySpki]);
    }

    [Theory]
    [InlineData("v3.1.15", NodeTestAsset, NodeTestSha)] // version swap / downgrade replay
    [InlineData(NodeTestVersion, "Nexus-Linux-arm64.tar.gz", NodeTestSha)] // asset swap
    [InlineData(NodeTestVersion, NodeTestAsset, "0000000000000000000000000000000000000000000000000000000000000000")] // tampered tarball
    public void LinuxSignature_RejectsModifiedVersionAssetOrHash(string version, string asset, string sha)
    {
        Assert.False(UpdateSignature.Verify(version, asset, sha, NodeTestSignature, [NodeTestKeySpki]));
        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.VerifyLinuxSignature(version, asset, sha, NodeTestSignature, [NodeTestKeySpki]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-valid-base64!!!")]
    public void LinuxSignature_RejectsMissingOrMalformedSignature(string? sig)
    {
        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.VerifyLinuxSignature(NodeTestVersion, NodeTestAsset, NodeTestSha, sig, [NodeTestKeySpki]));
    }

    [Fact]
    public void LinuxSignature_RejectsSignatureFromUntrustedKey()
    {
        using var attackerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forgedSig = Convert.ToBase64String(attackerKey.SignData(
            UpdateSignature.Message(NodeTestVersion, NodeTestAsset, NodeTestSha),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        Assert.False(UpdateSignature.Verify(NodeTestVersion, NodeTestAsset, NodeTestSha, forgedSig, [NodeTestKeySpki]));
        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.VerifyLinuxSignature(NodeTestVersion, NodeTestAsset, NodeTestSha, forgedSig, [NodeTestKeySpki]));
    }

    [Fact]
    public void LinuxSignature_FailsClosedWhenNoKeysArePinned()
    {
        Assert.False(UpdateSignature.Verify(
            NodeTestVersion,
            NodeTestAsset,
            NodeTestSha,
            NodeTestSignature,
            ReadOnlySpan<string>.Empty));
    }

    [Fact]
    public void LinuxSignature_SupportsKeyRotationWithMultiplePinnedKeys()
    {
        using var keyA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var keyB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var keyC = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var spkiA = Convert.ToBase64String(keyA.ExportSubjectPublicKeyInfo());
        var spkiB = Convert.ToBase64String(keyB.ExportSubjectPublicKeyInfo());
        string[] pinned = [spkiA, spkiB];

        var msg = UpdateSignature.Message(NodeTestVersion, NodeTestAsset, NodeTestSha);
        var sigA = Convert.ToBase64String(keyA.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var sigB = Convert.ToBase64String(keyB.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var sigC = Convert.ToBase64String(keyC.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        Assert.True(UpdateSignature.Verify(NodeTestVersion, NodeTestAsset, NodeTestSha, sigA, pinned));
        Assert.True(UpdateSignature.Verify(NodeTestVersion, NodeTestAsset, NodeTestSha, sigB, pinned));
        Assert.False(UpdateSignature.Verify(NodeTestVersion, NodeTestAsset, NodeTestSha, sigC, pinned));
    }

    [Fact]
    public async Task GitHubReleaseProvider_ResolvesDetachedSignatureWhenPresent()
    {
        var handler = new StubHttpHandler(new Dictionary<string, string>
        {
            ["https://example.test/Nexus-Linux-x64.tar.gz.sig"] = NodeTestSignature + "\n",
        });
        using var client = new HttpClient(handler);
        var asset = new GitHubReleaseAsset
        {
            Name = NodeTestAsset,
            BrowserDownloadUrl = "https://example.test/Nexus-Linux-x64.tar.gz",
            Size = 1024,
        };
        var release = new GitHubRelease
        {
            TagName = NodeTestVersion,
            Assets =
            [
                asset,
                new GitHubReleaseAsset
                {
                    Name = NodeTestAsset + ".sig",
                    BrowserDownloadUrl = "https://example.test/Nexus-Linux-x64.tar.gz.sig",
                    Size = NodeTestSignature.Length + 1,
                },
            ],
        };

        var sig = await GitHubReleaseProvider.ResolveSignatureAsync(client, release, asset, CancellationToken.None);
        Assert.Equal(NodeTestSignature, sig);
    }

    [Fact]
    public async Task GitHubReleaseProvider_ReturnsNullWhenSignatureAssetAbsentOrOversized()
    {
        var handler = new StubHttpHandler(new Dictionary<string, string>
        {
            ["https://example.test/big.sig"] = new string('A', 5000),
        });
        using var client = new HttpClient(handler);
        var asset = new GitHubReleaseAsset
        {
            Name = NodeTestAsset,
            BrowserDownloadUrl = "https://example.test/Nexus-Linux-x64.tar.gz",
            Size = 1024,
        };

        var releaseNoSig = new GitHubRelease { TagName = NodeTestVersion, Assets = [asset] };
        Assert.Null(await GitHubReleaseProvider.ResolveSignatureAsync(client, releaseNoSig, asset, CancellationToken.None));

        var releaseBigSig = new GitHubRelease
        {
            TagName = NodeTestVersion,
            Assets =
            [
                asset,
                new GitHubReleaseAsset
                {
                    Name = NodeTestAsset + ".sig",
                    BrowserDownloadUrl = "https://example.test/big.sig",
                    Size = 5000,
                },
            ],
        };
        Assert.Null(await GitHubReleaseProvider.ResolveSignatureAsync(client, releaseBigSig, asset, CancellationToken.None));
    }

    [Fact]
    public void WindowsSignerChain_AcceptsNexusEkuAndMicrosoftIdentityRoot()
    {
        using var leaf = CreateSelfSignedCert(
            "CN=American Future Technology Corp, O=American Future Technology Corp",
            [UpdateIntegrity.CodeSigningEku, UpdateIntegrity.DurableIdentityEku]);
        using var root = CreateSelfSignedCert(
            "CN=Microsoft Identity Verification Root Certificate Authority 2020, O=Microsoft Corporation, C=US",
            []);

        UpdateIntegrity.ValidateVerifiedSignerChain(leaf, root, "Nexus-Setup.exe");
    }

    [Fact]
    public void WindowsSignerChain_RejectsValidPublisherWithoutNexusDurableIdentityEku()
    {
        using var leaf = CreateSelfSignedCert(
            "CN=Some Other Publisher, O=Other Corp",
            [UpdateIntegrity.CodeSigningEku]);
        using var root = CreateSelfSignedCert(
            "CN=Microsoft Identity Verification Root Certificate Authority 2020, O=Microsoft Corporation, C=US",
            []);

        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateVerifiedSignerChain(leaf, root, "Nexus-Setup.exe"));
        Assert.Contains(UpdateIntegrity.DurableIdentityEku, ex.Message);
    }

    [Fact]
    public void WindowsSignerChain_RejectsNonMicrosoftRootEvenWithMatchingEku()
    {
        using var leaf = CreateSelfSignedCert(
            "CN=American Future Technology Corp",
            [UpdateIntegrity.CodeSigningEku, UpdateIntegrity.DurableIdentityEku]);
        using var rogueRoot = CreateSelfSignedCert(
            "CN=Rogue Enterprise Root CA, O=Attacker Corp, C=US",
            []);

        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateVerifiedSignerChain(leaf, rogueRoot, "Nexus-Setup.exe"));
        Assert.Contains("Microsoft Identity Verification Root CA", ex.Message);
    }

    [Fact]
    public void WindowsSignerChain_RejectsSpoofedOrganizationInOuField()
    {
        using var leaf = CreateSelfSignedCert(
            "CN=American Future Technology Corp",
            [UpdateIntegrity.CodeSigningEku, UpdateIntegrity.DurableIdentityEku]);
        using var spoofedRoot = CreateSelfSignedCert(
            "CN=Microsoft Identity Verification Root Certificate Authority 2020, OU=O=Microsoft Corporation, O=Evil Corp, C=US",
            []);

        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateVerifiedSignerChain(leaf, spoofedRoot, "Nexus-Setup.exe"));
    }

    [Fact]
    public void WindowsSignerChain_RejectsLeafWithoutCodeSigningEku()
    {
        using var leaf = CreateSelfSignedCert(
            "CN=American Future Technology Corp",
            [UpdateIntegrity.DurableIdentityEku]);
        using var root = CreateSelfSignedCert(
            "CN=Microsoft Identity Verification Root Certificate Authority 2020, O=Microsoft Corporation, C=US",
            []);

        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateVerifiedSignerChain(leaf, root, "Nexus-Setup.exe"));
    }

    [Fact]
    public void LinuxSignature_RejectsNewlineInjectionInVersionOrAssetName()
    {
        Assert.False(UpdateSignature.Verify("v3.1.14\nv3.1.15", NodeTestAsset, NodeTestSha, NodeTestSignature, [NodeTestKeySpki]));
        Assert.False(UpdateSignature.Verify(NodeTestVersion, "a\nb", NodeTestSha, NodeTestSignature, [NodeTestKeySpki]));
    }

    [Fact]
    public void WindowsSignedPeVersion_AcceptsMatchingCoreAndRejectsRollbackMismatch()
    {
        // New H5+ installers stamp full ProductVersion (VersionInfoProductTextVersion).
        UpdateIntegrity.ValidateSignedPeVersion("v3.1.14", 3, 1, 14, "3.1.14", "Nexus-Setup.exe");
        UpdateIntegrity.ValidateSignedPeVersion("v3.1.14-beta.2", 3, 1, 14, "3.1.14-beta.2", "Nexus-Setup.exe");
        // Customer alpha builds signed with Azure Trusted Signing must pass.
        UpdateIntegrity.ValidateSignedPeVersion("v3.1.14-alpha.12.wingman", 3, 1, 14, "3.1.14-alpha.12.wingman", "Nexus-Setup.exe");
        // Pre-H5 installers (3.1.13) default to 4-part "M.m.p.0" ProductVersion and still pass.
        UpdateIntegrity.ValidateSignedPeVersion("v3.1.13", 3, 1, 13, "3.1.13.0", "Nexus-Setup.exe");

        // Older signed installer re-uploaded under a newer release tag must be rejected.
        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateSignedPeVersion("v3.1.99", 3, 1, 11, "3.1.11.0", "Nexus-Setup.exe"));

        // Same-core prerelease swapped under stable tag must be rejected.
        Assert.Throws<InvalidDataException>(() =>
            UpdateIntegrity.ValidateSignedPeVersion("v3.1.14", 3, 1, 14, "3.1.14-beta.1", "Nexus-Setup.exe"));
    }

#if WINDOWS
    [Fact]
    public async Task WindowsVerifyAsync_RejectsUnsignedPayloadEvenWhenSha256Matches()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"nexus-unsigned-{Guid.NewGuid():N}.exe");
        try
        {
            var bytes = Encoding.UTF8.GetBytes("MZ unsigned payload");
            await File.WriteAllBytesAsync(tmp, bytes);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateIntegrity.VerifyAsync(tmp, sha, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task WindowsVerifyAsync_RejectsSignedNonNexusBinaryEvenWhenSha256Matches()
    {
        // cmd.exe is validly signed by Microsoft, so it proves we pin the Nexus
        // publisher identity rather than accepting any Authenticode-signed binary.
        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.True(File.Exists(cmdPath));
        var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(cmdPath))).ToLowerInvariant();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateIntegrity.VerifyAsync(cmdPath, sha, CancellationToken.None));
    }

    [Fact]
    public async Task WindowsVerifyAsync_AcceptsRealAzureSignedNexusBinaryAndRejectsTamperedCopy()
    {
        var nexusExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Nexus", "Nexus.exe");
        if (!File.Exists(nexusExe))
        {
            return;
        }

        var originalBytes = await File.ReadAllBytesAsync(nexusExe);
        // A locally built Nexus carries no signature, so it cannot stand in for a release. Read from the file
        // header, not from the code under test, so a signed binary that fails verification still fails here.
        using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(originalBytes)))
        {
            if (pe.PEHeaders.PEHeader!.CertificateTableDirectory.Size == 0)
            {
                return;
            }
        }
        var originalSha = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();
        var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(nexusExe);
        var product = (vi.ProductVersion ?? "").Split('+')[0].Trim();
        var actualTag = string.IsNullOrEmpty(product)
            ? $"v{vi.FileMajorPart}.{vi.FileMinorPart}.{vi.FileBuildPart}"
            : $"v{product}";

        // Must pass WinVerifyTrust + Microsoft Identity Verification Root + Nexus durable-identity EKU + matching version (including customer alpha builds).
        await UpdateIntegrity.VerifyAsync(nexusExe, originalSha, CancellationToken.None, version: actualTag);

        // Must reject version swap / rollback (validly signed Nexus binary presented as a different version).
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateIntegrity.VerifyAsync(nexusExe, originalSha, CancellationToken.None, version: "v99.0.0"));

        // If running a prerelease/alpha build, must also reject presenting it under the bare stable tag.
        if (product.Contains('-'))
        {
            var stableTag = $"v{vi.FileMajorPart}.{vi.FileMinorPart}.{vi.FileBuildPart}";
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateIntegrity.VerifyAsync(nexusExe, originalSha, CancellationToken.None, version: stableTag));
        }

        // Tamper 1 byte and recompute SHA-256 (simulating a compromised release + forged SHA256SUMS).
        var tamperedPath = Path.Combine(Path.GetTempPath(), $"nexus-tampered-{Guid.NewGuid():N}.exe");
        try
        {
            var tampered = (byte[])originalBytes.Clone();
            tampered[tampered.Length / 2] ^= 0xFF;
            await File.WriteAllBytesAsync(tamperedPath, tampered);
            var tamperedSha = Convert.ToHexString(SHA256.HashData(tampered)).ToLowerInvariant();

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateIntegrity.VerifyAsync(tamperedPath, tamperedSha, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(tamperedPath)) File.Delete(tamperedPath);
        }
    }
#endif

    private static X509Certificate2 CreateSelfSignedCert(string subject, string[] ekuOids)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);
        if (ekuOids.Length > 0)
        {
            var oids = new OidCollection();
            foreach (var oid in ekuOids)
            {
                oids.Add(new Oid(oid));
            }
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, critical: false));
        }
        var now = DateTimeOffset.UtcNow;
        return req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _responses;
        public StubHttpHandler(Dictionary<string, string> responses) => _responses = responses;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (_responses.TryGetValue(url, out var body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/plain"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
