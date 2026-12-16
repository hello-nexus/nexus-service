using System;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistDeviceIdentityAndProofTests : IDisposable
{
    private readonly string _tempRoot;

    public AssistDeviceIdentityAndProofTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexus-assist-id-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempRoot))
                System.IO.Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    [Fact]
    public void DeviceIdentityKey_CreateReusePermissionsAndNonExportableHandle()
    {
        var store1 = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var key1 = store1.GetOrCreateKey();

        Assert.Equal(PinnedKeyEntry.CanonicalP256SpkiLength, key1.PublicKeySpkiDer.Length);
        Assert.Equal(32, key1.Fingerprint.Length);
        Assert.Equal(64, key1.FingerprintHex.Length);
        Assert.True(StrictJsonReader.IsLowercaseHex(key1.FingerprintHex, 64));
        Assert.False(key1.IsExportable);
        Assert.Equal(DeviceKeyStorageBackend.ProtectedFile, key1.StorageBackend);
        Assert.True(File.Exists(store1.KeyFilePath));

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(store1.KeyFilePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        // Reuse within same store returns identical key.
        var key1Again = store1.GetOrCreateKey();
        Assert.Equal(key1.FingerprintHex, key1Again.FingerprintHex);

        // Reuse from a fresh store instance loads the exact same persisted key.
        var store2 = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        using var key2 = store2.GetOrCreateKey();
        Assert.Equal(key1.FingerprintHex, key2.FingerprintHex);
        Assert.Equal(key1.PublicKeySpkiDer.ToArray(), key2.PublicKeySpkiDer.ToArray());

        // Signatures created by key1 verify under key2 and under standalone PinnedKeyEntry.
        var msg = "nexus-assist-device-key-test"u8.ToArray();
        var sig = key1.SignData(msg);
        Assert.Equal(SignedEnvelope.SignatureLength, sig.Length);
        Assert.True(key2.VerifyData(msg, sig));

        var pinned = new PinnedKeyEntry(key1.FingerprintHex, key1.PublicKeySpkiDer.Span, 0, long.MaxValue, [AssistKeyPurposes.DeviceAudit]);
        Assert.True(pinned.VerifyP1363(msg, sig));

        key1.Dispose();
    }

    [Fact]
    public void DeviceSignatureContracts_SignAndVerifyActivationEndOfferAndRelayPop()
    {
        var store = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        using var key = store.GetOrCreateKey();

        var sessionId = "550e8400-e29b-41d4-a716-446655440000";
        var challenge = RandomNumberGenerator.GetBytes(32);
        var relayNonce = RandomNumberGenerator.GetBytes(16);

        var activateSig = DeviceSignatureContracts.SignSessionActivate(key, sessionId, challenge);
        var activateMsg = DeviceSignatureContracts.BuildSessionActivateMessage(sessionId, key.Fingerprint.Span, challenge);
        Assert.True(key.VerifyData(activateMsg, activateSig));

        var endSig = DeviceSignatureContracts.SignDeviceEnd(key, sessionId, "customer_end", challenge);
        var endMsg = DeviceSignatureContracts.BuildDeviceEndMessage(sessionId, key.Fingerprint.Span, "customer_end", challenge);
        Assert.True(key.VerifyData(endMsg, endSig));

        Assert.Throws<ArgumentException>(() =>
            DeviceSignatureContracts.SignDeviceEnd(key, sessionId, "invalid_reason", challenge));

        var offerSig = DeviceSignatureContracts.SignOfferRegistration(
            key,
            challenge,
            brandId: "ibuypower",
            appId: "com.ibuypower.control",
            smbiosManufacturer: "iBUYPOWER",
            smbiosModel: "Y70 Touch",
            serviceVersion: "2.4.0",
            webCommit: "0123456789abcdef0123456789abcdef01234567");
        var offerMsg = DeviceSignatureContracts.BuildOfferRegistrationMessage(
            challenge,
            "ibuypower",
            "com.ibuypower.control",
            "iBUYPOWER",
            "Y70 Touch",
            "2.4.0",
            "0123456789abcdef0123456789abcdef01234567",
            key.Fingerprint.Span);
        Assert.True(key.VerifyData(offerMsg, offerSig));

        var popSig = DeviceSignatureContracts.SignRelayHostPop(key, sessionId, "rid-rest-1234567890", relayNonce);
        var popMsg = DeviceSignatureContracts.BuildRelayHostPopMessage(sessionId, "rid-rest-1234567890", relayNonce);
        Assert.True(key.VerifyData(popMsg, popSig));
    }

    [Fact]
    public void SmbiosProofChecker_MatchesCaseInsensitiveAndReportsSelfReported()
    {
        var activeBrand = new BrandEntry(
            BrandId: "ibuypower",
            BrandName: "iBUYPOWER Support",
            Status: BrandStatus.Active,
            EntryPointAppIds: ["com.ibuypower.control"],
            PcProof: new BrandPcProofPolicy(1, ["iBUYPOWER"], Array.Empty<string>()),
            SessionPolicy: new BrandSessionPolicy(60, 120, ["lighting"]));

        var matchingChecker = new SmbiosProofChecker(() => ("  ibuypower  ", "Y70 Touch"));
        var match = matchingChecker.Check(activeBrand);
        Assert.True(match.IsMatched);
        Assert.Equal(1, match.ProofLevel);
        Assert.True(match.IsSelfReported);
        Assert.Equal(SmbiosProofChecker.SelfReportedDisclosure, match.DisclosureLabel);
        Assert.Equal("ibuypower", match.ReportedManufacturer);
        Assert.Equal("Y70 Touch", match.ReportedModel);

        var mismatchChecker = new SmbiosProofChecker(() => ("OtherOEM", "ModelX"));
        var mismatch = mismatchChecker.Check(activeBrand);
        Assert.False(mismatch.IsMatched);
        Assert.Equal(0, mismatch.ProofLevel);
        Assert.True(mismatch.IsSelfReported);

        var suspendedBrand = activeBrand with { Status = BrandStatus.Suspended };
        Assert.False(matchingChecker.Check(suspendedBrand).IsMatched);

        var higherProofBrand = activeBrand with { PcProof = new BrandPcProofPolicy(3, ["iBUYPOWER"], Array.Empty<string>()) };
        Assert.False(matchingChecker.Check(higherProofBrand).IsMatched);
    }
}
