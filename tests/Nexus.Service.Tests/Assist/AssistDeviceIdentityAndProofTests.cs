using System;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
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
    public void DeviceIdentityKey_CreateReusePermissionsAndHonestExportableReporting()
    {
        using var store1 = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var key1 = store1.GetOrCreateKey();

        Assert.Equal(PinnedKeyEntry.CanonicalP256SpkiLength, key1.PublicKeySpkiDer.Length);
        Assert.Equal(32, key1.Fingerprint.Length);
        Assert.Equal(64, key1.FingerprintHex.Length);
        Assert.True(StrictJsonReader.IsLowercaseHex(key1.FingerprintHex, 64));
        // File-backed test/DevTools store must NEVER claim to be non-exportable.
        Assert.True(key1.IsExportable);
        Assert.False(key1.IsHardwareBacked);
        Assert.Equal(DeviceKeyStorageBackend.ProtectedFile, key1.StorageBackend);
        Assert.Equal(ProtectedFileDeviceIdentityKeyStore.FileProviderName, key1.ProviderName);
        Assert.True(File.Exists(store1.KeyFilePath));

        // Capability status reports available + exact provider.
        var cap = store1.GetCapabilityStatus();
        Assert.True(cap.IsAvailable);
        Assert.Equal(DeviceKeyCapabilityState.Available, cap.State);
        Assert.Equal(DeviceKeyStorageBackend.ProtectedFile, cap.Backend);
        Assert.True(cap.IsExportable);

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(store1.KeyFilePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            var dirMode = File.GetUnixFileMode(Path.GetDirectoryName(store1.KeyFilePath)!);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dirMode);
        }

        // Reuse within same store returns identical live singleton (not IDisposable on caller).
        var key1Again = store1.GetOrCreateKey();
        Assert.Same(key1, key1Again);
        Assert.False(key1 is IDisposable);

        // Reuse from a fresh store instance loads the exact same persisted key.
        using var store2 = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var key2 = store2.GetOrCreateKey();
        Assert.Equal(key1.FingerprintHex, key2.FingerprintHex);
        Assert.Equal(key1.PublicKeySpkiDer.ToArray(), key2.PublicKeySpkiDer.ToArray());

        // Signatures created by key1 verify under key2 and under standalone PinnedKeyEntry.
        var msg = "nexus-assist-device-key-test"u8.ToArray();
        var sig = key1.SignData(msg);
        Assert.Equal(SignedEnvelope.SignatureLength, sig.Length);
        Assert.True(key2.VerifyData(msg, sig));

        var pinned = new PinnedKeyEntry(key1.FingerprintHex, key1.PublicKeySpkiDer.Span, 0, long.MaxValue, [AssistKeyPurposes.DeviceAudit]);
        Assert.True(pinned.VerifyP1363(msg, sig));
    }

    [Fact]
    public void DeviceIdentityKey_RejectsCorruptTrailingBytesAndNonP256KeyFiles()
    {
        var assistDir = Path.Combine(_tempRoot, "assist");
        System.IO.Directory.CreateDirectory(assistDir);
        var keyPath = Path.Combine(assistDir, ProtectedFileDeviceIdentityKeyStore.KeyFileName);

        // 1. Garbage / invalid PKCS#8 bytes.
        File.WriteAllBytes(keyPath, [0x30, 0x01, 0x02, 0x03]);
        if (OperatingSystem.IsWindows())
            NexusDataPaths.CreateRestricted(keyPath, failClosed: true);
        else
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using (var storeBad = new ProtectedFileDeviceIdentityKeyStore(_tempRoot))
        {
            Assert.Throws<CryptographicException>(() => storeBad.GetOrCreateKey());
            Assert.False(storeBad.TryGetOrCreateKey(out _, out var badStatus));
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, badStatus.State);
        }

        // 2. Valid P-256 PKCS#8 with trailing byte.
        using (var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var pkcs8 = p256.ExportPkcs8PrivateKey();
            var withTrailing = new byte[pkcs8.Length + 1];
            pkcs8.CopyTo(withTrailing, 0);
            withTrailing[^1] = 0xAA;
            File.WriteAllBytes(keyPath, withTrailing);
            if (OperatingSystem.IsWindows())
                NexusDataPaths.CreateRestricted(keyPath, failClosed: true);
            else
                File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        using (var storeTrailing = new ProtectedFileDeviceIdentityKeyStore(_tempRoot))
        {
            Assert.Throws<CryptographicException>(() => storeTrailing.GetOrCreateKey());
        }

        // 3. Valid PKCS#8 but wrong curve (P-384 instead of P-256).
        using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
        {
            File.WriteAllBytes(keyPath, p384.ExportPkcs8PrivateKey());
            if (OperatingSystem.IsWindows())
                NexusDataPaths.CreateRestricted(keyPath, failClosed: true);
            else
                File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        using (var storeP384 = new ProtectedFileDeviceIdentityKeyStore(_tempRoot))
        {
            Assert.Throws<CryptographicException>(() => storeP384.GetOrCreateKey());
        }

        // 4. Overly permissive existing key file on Unix must fail closed (never silently chmod 0600).
        if (!OperatingSystem.IsWindows())
        {
            using (var validP256 = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                File.WriteAllBytes(keyPath, validP256.ExportPkcs8PrivateKey());
            }
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            using var storePermissive = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
            Assert.Throws<UnauthorizedAccessException>(() => storePermissive.GetOrCreateKey());
            Assert.False(storePermissive.TryGetOrCreateKey(out _, out var permStatus));
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, permStatus.State);
            Assert.NotEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        }
    }

    [Fact]
    public void DeviceIdentityKeyProviderFactory_ReturnsExpectedProviderForBuildFlavorAndFailsClosed()
    {
        using var provider = DeviceIdentityKeyProviderFactory.CreateDefault();
#if WINDOWS
        Assert.IsType<WindowsDeviceIdentityKeyStore>(provider);
#elif DEV_TOOLS
        Assert.IsType<ProtectedFileDeviceIdentityKeyStore>(provider);
#else
        Assert.IsType<DeviceIdentityKeyProviderFactory.UnavailableDeviceIdentityKeyProvider>(provider);
        var status = provider.GetCapabilityStatus();
        Assert.False(status.IsAvailable);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableUnsupportedPlatform, status.State);
        Assert.False(provider.TryGetOrCreateKey(out var key, out _));
        Assert.Null(key);
        Assert.Throws<PlatformNotSupportedException>(() => provider.GetOrCreateKey());
#endif

        // Directly verify UnavailableDeviceIdentityKeyProvider fails closed on every build flavor.
        using var unavailable = new DeviceIdentityKeyProviderFactory.UnavailableDeviceIdentityKeyProvider("unsupported platform");
        var unavailStatus = unavailable.GetCapabilityStatus();
        Assert.False(unavailStatus.IsAvailable);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableUnsupportedPlatform, unavailStatus.State);
        Assert.False(unavailable.TryGetOrCreateKey(out var unavailKey, out _));
        Assert.Null(unavailKey);
        Assert.Throws<PlatformNotSupportedException>(() => unavailable.GetOrCreateKey());
    }

    [Fact]
    public void ProtectedFileDeviceIdentityKeyStore_DisposeBlocksGetOrCreateAndSignData()
    {
        var store = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var key = store.GetOrCreateKey();
        store.Dispose();

        Assert.Throws<ObjectDisposedException>(() => store.GetOrCreateKey());
        Assert.Throws<ObjectDisposedException>(() => key.SignData("after-dispose"u8));
    }

    [Fact]
    public void NexusDataPaths_FailClosedWindowsAclGuardThrowsWhenNotPrivileged()
    {
        Assert.True(NexusDataPaths.CanApplyWindowsAclOrThrow("C:\\ProgramData\\Nexus\\assist", failClosed: true, isLocalSystemOrElevated: true));
        Assert.True(NexusDataPaths.CanApplyWindowsAclOrThrow("C:\\ProgramData\\Nexus\\assist", failClosed: false, isLocalSystemOrElevated: true));
        Assert.False(NexusDataPaths.CanApplyWindowsAclOrThrow("C:\\ProgramData\\Nexus\\settings.json", failClosed: false, isLocalSystemOrElevated: false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            NexusDataPaths.CanApplyWindowsAclOrThrow("C:\\ProgramData\\Nexus\\assist", failClosed: true, isLocalSystemOrElevated: false));
    }

    [Fact]
    public void DeviceSignatureContracts_MatchesIndependentPythonPreimageVectorsAndSignsAllEndReasons()
    {
        // Independent SHA-256 expected values computed via Python per Spec Sections 5.1, 5.3, 6.3.
        var sessionId = "550e8400-e29b-41d4-a716-446655440000";
        var fixedFp = Convert.FromHexString("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");
        var challenge = Convert.FromHexString("101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f");
        var relayNonce = Convert.FromHexString("a0a1a2a3a4a5a6a7a8a9aaabacadaeaf");
        var webCommit = "0123456789abcdef0123456789abcdef01234567";

        var activateMsg = DeviceSignatureContracts.BuildSessionActivateMessage(sessionId, fixedFp, challenge);
        Assert.Equal(204, activateMsg.Length);
        Assert.Equal(
            "1456f5fff1f9d038df29667eb96f883f1c9fd69f101c8e6b197bff040790679c",
            Convert.ToHexStringLower(SHA256.HashData(activateMsg)));

        var endMsg = DeviceSignatureContracts.BuildDeviceEndMessage(sessionId, fixedFp, "customer_end", challenge);
        Assert.Equal(214, endMsg.Length);
        Assert.Equal(
            "c7f500735e5cc1ff78cc505c14fe342a5fdff8bbea5c2d9b3b24cbf8c389dfcb",
            Convert.ToHexStringLower(SHA256.HashData(endMsg)));

        var offerMsg = DeviceSignatureContracts.BuildOfferRegistrationMessage(
            challenge,
            brandId: "ibuypower",
            appId: "com.ibuypower.control",
            smbiosManufacturer: "iBUYPOWER",
            smbiosModel: "Y70 Touch",
            serviceVersion: "2.4.0",
            webCommit: webCommit,
            deviceKeyFp: fixedFp);
        Assert.Equal(190, offerMsg.Length);
        Assert.Equal(
            "6da19f559bf1b174fefa1920c2d1e032fbfb5722f38b91f2b66b428d11dbfe78",
            Convert.ToHexStringLower(SHA256.HashData(offerMsg)));

        var popMsg = DeviceSignatureContracts.BuildRelayHostPopMessage(sessionId, "rid-rest-1234567890", relayNonce);
        Assert.Equal(101, popMsg.Length);
        Assert.Equal(
            "15587238c240d7f463d2374e33a61fba18e7eea1758bdf8f08f675f1a155d699",
            Convert.ToHexStringLower(SHA256.HashData(popMsg)));

        // Sign and verify with a real device key across all 6 allowed end_reason values.
        using var store = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var key = store.GetOrCreateKey();

        var activateSig = DeviceSignatureContracts.SignSessionActivate(key, sessionId, challenge);
        Assert.True(key.VerifyData(DeviceSignatureContracts.BuildSessionActivateMessage(sessionId, key.Fingerprint.Span, challenge), activateSig));

        foreach (var reason in new[] { "customer_end", "identity_declined", "identity_timeout", "idle_timeout", "offer_burned", "local_error" })
        {
            var sig = DeviceSignatureContracts.SignDeviceEnd(key, sessionId, reason, challenge);
            Assert.True(key.VerifyData(DeviceSignatureContracts.BuildDeviceEndMessage(sessionId, key.Fingerprint.Span, reason, challenge), sig));
        }

        var offerSig = DeviceSignatureContracts.SignOfferRegistration(
            key, challenge, "ibuypower", "com.ibuypower.control", "iBUYPOWER", "Y70 Touch", "2.4.0", webCommit);
        Assert.True(key.VerifyData(
            DeviceSignatureContracts.BuildOfferRegistrationMessage(
                challenge, "ibuypower", "com.ibuypower.control", "iBUYPOWER", "Y70 Touch", "2.4.0", webCommit, key.Fingerprint.Span),
            offerSig));

        var popSig = DeviceSignatureContracts.SignRelayHostPop(key, sessionId, "rid-rest-1234567890", relayNonce);
        Assert.True(key.VerifyData(popMsg, popSig));
    }

    [Fact]
    public void DeviceSignatureContracts_RejectsInvalidLengthsEmptyNulsAndNonCanonicalFields()
    {
        var validSid = "550e8400-e29b-41d4-a716-446655440000";
        var validFp = new byte[32];
        var validChallenge = new byte[32];
        var validNonce = new byte[16];
        var validCommit = "0123456789abcdef0123456789abcdef01234567";

        // Non-UUID sessionId rejected.
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildSessionActivateMessage("not-a-uuid", validFp, validChallenge));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildSessionActivateMessage(validSid.ToUpperInvariant(), validFp, validChallenge));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildDeviceEndMessage("not-a-uuid", validFp, "customer_end", validChallenge));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildRelayHostPopMessage("not-a-uuid", "rid-1", validNonce));

        // Invalid end_reason rejected.
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildDeviceEndMessage(validSid, validFp, "invalid_reason", validChallenge));

        // Invalid lengths rejected.
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildSessionActivateMessage(validSid, new byte[31], validChallenge));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildSessionActivateMessage(validSid, validFp, new byte[16]));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildDeviceEndMessage(validSid, new byte[31], "customer_end", validChallenge));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildDeviceEndMessage(validSid, validFp, "customer_end", new byte[16]));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildRelayHostPopMessage(validSid, "rid-1", new byte[15]));

        // BuildOfferRegistrationMessage handles null and empty smbiosManufacturer / smbiosModel identically.
        var emptySmbiosMsg = DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", "", "", "1.0", validCommit, validFp);
        var nullSmbiosMsg = DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", null!, null!, "1.0", validCommit, validFp);
        Assert.Equal(emptySmbiosMsg, nullSmbiosMsg);

        // Empty / NUL / invalid webCommit rejected.
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildRelayHostPopMessage(validSid, "", validNonce));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildRelayHostPopMessage(validSid, "rid\0bad", validNonce));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "", "app", "mfg", "mod", "1.0", validCommit, validFp));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "", "mfg", "mod", "1.0", validCommit, validFp));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", "mfg\0", "mod", "1.0", validCommit, validFp));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", "mfg", "mod", "", validCommit, validFp));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", "mfg", "mod", "1.0", "not-40-hex", validFp));
        Assert.Throws<ArgumentException>(() => DeviceSignatureContracts.BuildOfferRegistrationMessage(validChallenge, "brand", "app", "mfg", "mod", "1.0", validCommit.ToUpperInvariant(), validFp));
    }

    [Fact]
    public void SmbiosProofChecker_MatchesCaseInsensitiveAndHandlesNullEmptyAndOemInfoCtor()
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

        // Null / empty SMBIOS manufacturer fails closed.
        var nullMfgChecker = new SmbiosProofChecker(() => (null, null));
        Assert.False(nullMfgChecker.Check(activeBrand).IsMatched);
        var emptyMfgChecker = new SmbiosProofChecker(() => ("   ", ""));
        Assert.False(emptyMfgChecker.Check(activeBrand).IsMatched);

        // Empty smbios_manufacturers list fails closed.
        var emptyBrandList = activeBrand with { PcProof = new BrandPcProofPolicy(1, Array.Empty<string>(), Array.Empty<string>()) };
        Assert.False(matchingChecker.Check(emptyBrandList).IsMatched);

        var suspendedBrand = activeBrand with { Status = BrandStatus.Suspended };
        Assert.False(matchingChecker.Check(suspendedBrand).IsMatched);

        var higherProofBrand = activeBrand with { PcProof = new BrandPcProofPolicy(3, ["iBUYPOWER"], Array.Empty<string>()) };
        Assert.False(matchingChecker.Check(higherProofBrand).IsMatched);

        // OemInfo constructor uses the supplied OemInfo manufacturer and model (not hardcoded).
        var oemMatchChecker = new SmbiosProofChecker(new OemInfo("  iBUYPOWER  ", "Y70 Touch"));
        var oemMatchResult = oemMatchChecker.Check(activeBrand);
        Assert.True(oemMatchResult.IsMatched);
        Assert.Equal(1, oemMatchResult.ProofLevel);
        Assert.True(oemMatchResult.IsSelfReported);
        Assert.Equal(SmbiosProofChecker.SelfReportedDisclosure, oemMatchResult.DisclosureLabel);
        Assert.Equal("iBUYPOWER", oemMatchResult.ReportedManufacturer);
        Assert.Equal("Y70 Touch", oemMatchResult.ReportedModel);

        var oemMismatchChecker = new SmbiosProofChecker(new OemInfo("OtherOEM", "ModelX"));
        var oemMismatchResult = oemMismatchChecker.Check(activeBrand);
        Assert.False(oemMismatchResult.IsMatched);
        Assert.Equal(0, oemMismatchResult.ProofLevel);
        Assert.Equal("OtherOEM", oemMismatchResult.ReportedManufacturer);
        Assert.Equal("ModelX", oemMismatchResult.ReportedModel);
    }
}
