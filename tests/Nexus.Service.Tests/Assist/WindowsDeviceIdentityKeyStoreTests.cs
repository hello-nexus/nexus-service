#if WINDOWS
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Xunit;

namespace Nexus.Service.Tests.Assist;

[SupportedOSPlatform("windows")]
public sealed class WindowsDeviceIdentityKeyStoreTests : IDisposable
{
    private const int GenericAllAccessMask = unchecked((int)0x10000000);
    private const CngPropertyOptions OwnerSecurityInformation = (CngPropertyOptions)0x00000001;
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x00000004;
    private const CngPropertyOptions OwnerAndDaclSecurityInformation = OwnerSecurityInformation | DaclSecurityInformation;
    private const int HResultNtePerm = unchecked((int)0x80090010);
    private const int HResultNteExists = unchecked((int)0x8009000F);
    private const int HResultNteFail = unchecked((int)0x80090020);
    private const int HResultTpmLockout = unchecked((int)0x80280121);
    private const int HResultNteDeviceNotReady = unchecked((int)0x80090030);

    private readonly string _tempRoot;

    public WindowsDeviceIdentityKeyStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexus-win-key-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    [Fact]
    public void CreatesTpmKeyWhenAvailable_AndRecordsChosenProvider()
    {
        var backend = new FakeCngKeyStoreBackend();
        var logs = new List<string>();
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot, log: logs.Add);

        Assert.True(store.TryGetOrCreateKey(out var key, out var status));
        Assert.NotNull(key);
        Assert.True(status.IsAvailable);
        Assert.Equal(DeviceKeyStorageBackend.WindowsTpm, status.Backend);
        Assert.Equal(WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, status.ProviderName);
        Assert.True(status.IsHardwareBacked);
        Assert.False(status.IsExportable);
        Assert.True(File.Exists(store.ProviderStateFilePath));
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);

        // Re-opening from a new store instance loads the same TPM key and preserves fingerprint.
        using var store2 = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot, log: logs.Add);
        Assert.True(store2.TryGetOrCreateKey(out var key2, out var status2));
        Assert.NotNull(key2);
        Assert.Equal(key!.FingerprintHex, key2!.FingerprintHex);
        Assert.Equal(DeviceKeyStorageBackend.WindowsTpm, status2.Backend);
    }

    [Fact]
    public void ReprovisionsTpmKeyAfterTpmClear()
    {
        var backend = new FakeCngKeyStoreBackend();
        string firstFingerprint;
        using (var first = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot))
        {
            Assert.True(first.TryGetOrCreateKey(out var key1, out _));
            firstFingerprint = key1!.FingerprintHex;
        }

        backend.RemoveStoredKey(WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName);
        using var second = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot);
        Assert.True(second.TryGetOrCreateKey(out var key2, out var status));
        Assert.Equal(DeviceKeyStorageBackend.WindowsTpm, status.Backend);
        Assert.NotEqual(firstFingerprint, key2!.FingerprintHex);
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);
        Assert.Equal(new[] { firstFingerprint }, second.PreviousKeyFingerprintsHex);
    }

    [Theory]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultTbsTpmNotFound)]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultTpmDisabled)]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultTpmDeactivated)]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultNteDeviceNotFound)]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultNteNotSupported)]
    [InlineData(WindowsDeviceIdentityKeyStore.HResultNteProvTypeNotDef)]
    public void FallsBackToSoftwareCng_OnlyOnAllowlistedTpmAbsentOrUnsupportedProbeError(int hresult)
    {
        var backend = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new CryptographicException(hresult),
        };
        var logs = new List<string>();
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot, log: logs.Add);

        Assert.True(store.TryGetOrCreateKey(out var key, out var status));
        Assert.NotNull(key);
        Assert.True(status.IsAvailable);
        Assert.Equal(DeviceKeyStorageBackend.WindowsCngMachine, status.Backend);
        Assert.Equal(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, status.ProviderName);
        Assert.False(status.IsHardwareBacked);
        Assert.False(status.IsExportable);
        Assert.True(File.Exists(store.ProviderStateFilePath));
    }

    [Fact]
    public void FallsBackToSoftwareCng_WhenTpmCreateReportsNotSupported()
    {
        var backend = new FakeCngKeyStoreBackend
        {
            TpmCreateException = new CryptographicException(WindowsDeviceIdentityKeyStore.HResultNteNotSupported),
        };
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot);

        Assert.True(store.TryGetOrCreateKey(out var key, out var status));
        Assert.NotNull(key);
        Assert.Equal(DeviceKeyStorageBackend.WindowsCngMachine, status.Backend);
        Assert.False(status.IsHardwareBacked);
    }

    [Theory]
    [InlineData(HResultNtePerm)]
    [InlineData(HResultNteExists)]
    [InlineData(HResultNteFail)]
    [InlineData(HResultTpmLockout)]
    [InlineData(HResultNteDeviceNotReady)]
    public void FailsClosedOnNonAllowlistedTpmProbeErrors_NeverFallsBackToSoftwareCng(int hresult)
    {
        var backend = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new CryptographicException(hresult),
        };
        var logs = new List<string>();
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot, log: logs.Add);

        Assert.False(store.TryGetOrCreateKey(out var key, out var status));
        Assert.Null(key);
        Assert.False(status.IsAvailable);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.ProbeCalls);
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public void FailsClosedOnUnauthorizedAccessDuringTpmProbeOrCreate()
    {
        var probeBackend = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new UnauthorizedAccessException("Access denied"),
        };
        using (var store = new WindowsDeviceIdentityKeyStore(probeBackend, protectedDataRoot: _tempRoot))
        {
            Assert.False(store.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
            Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, probeBackend.CreateCalls);
        }

        var createBackend = new FakeCngKeyStoreBackend
        {
            TpmCreateException = new UnauthorizedAccessException("Access denied"),
        };
        using (var store = new WindowsDeviceIdentityKeyStore(createBackend, protectedDataRoot: _tempRoot))
        {
            Assert.False(store.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
            Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, createBackend.CreateCalls);
        }
    }

    [Theory]
    [InlineData(HResultNtePerm)]
    [InlineData(HResultNteExists)]
    [InlineData(HResultNteFail)]
    [InlineData(HResultTpmLockout)]
    public void FailsClosedOnNonAllowlistedTpmCreateErrors_NeverFallsBackToSoftwareCng(int hresult)
    {
        var backend = new FakeCngKeyStoreBackend
        {
            TpmCreateException = new CryptographicException(hresult),
        };
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot);

        Assert.False(store.TryGetOrCreateKey(out var key, out var status));
        Assert.Null(key);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);
    }

    [Fact]
    public void FailsClosedIfPriorTpmKeyWasRecorded_EvenWhenTpmLaterReportsAbsent()
    {
        var backend = new FakeCngKeyStoreBackend();
        using (var initialStore = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot))
        {
            Assert.True(initialStore.TryGetOrCreateKey(out var key, out var status));
            Assert.NotNull(key);
            Assert.Equal(DeviceKeyStorageBackend.WindowsTpm, status.Backend);
        }

        // Simulate TPM later disappearing or being disabled.
        backend.TpmProbeException = new CryptographicException(WindowsDeviceIdentityKeyStore.HResultTbsTpmNotFound);
        using var laterStore = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot);
        Assert.False(laterStore.TryGetOrCreateKey(out var laterKey, out var laterStatus));
        Assert.Null(laterKey);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, laterStatus.State);
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);
    }

    [Fact]
    public void FailsClosedWhenPersistedStateIsCorruptOrFingerprintChanges()
    {
        var backend = new FakeCngKeyStoreBackend();
        string statePath;
        using (var initialStore = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot))
        {
            Assert.True(initialStore.TryGetOrCreateKey(out _, out _));
            statePath = initialStore.ProviderStateFilePath;
        }

        // Replace stored TPM key with a different keypair (silent rotation attempt).
        backend.RotateStoredKey(WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName);
        using (var rotatedStore = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot))
        {
            Assert.False(rotatedStore.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableSecurityCheckFailed, status.State);
        }

        // Corrupt persisted provider state JSON.
        File.WriteAllText(statePath, "{not-valid-json");
        using (var corruptStore = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot))
        {
            Assert.False(corruptStore.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableSecurityCheckFailed, status.State);
        }
    }

    [Fact]
    public void PostCreateComplianceFailure_DeletesOrphanedKeyAndFailsClosed()
    {
        var backend = new FakeCngKeyStoreBackend
        {
            CreatedKeyOverride = spec => spec with { ExportPolicy = CngExportPolicies.AllowExport },
        };
        using var store = new WindowsDeviceIdentityKeyStore(backend, protectedDataRoot: _tempRoot);

        Assert.False(store.TryGetOrCreateKey(out var key, out var status));
        Assert.Null(key);
        Assert.Equal(DeviceKeyCapabilityState.UnavailableSecurityCheckFailed, status.State);
        Assert.Equal(1, backend.DeleteCount);
        Assert.False(backend.KeyExists(
            WindowsDeviceIdentityKeyStore.DefaultKeyName,
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName));
        Assert.DoesNotContain(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName, backend.CreateCalls);
    }

    [Fact]
    public void VerifyKeyCompliance_RejectsWrongProviderNonMachineExportableWrongUsageAndNonSystemOwner()
    {
        var validSd = WindowsDeviceIdentityKeyStore.BuildSystemOnlySecurityDescriptorBytes();
        var nonSystemOwnerSd = BuildSecurityDescriptor(
            owner: new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            daclProtected: true,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));

        using var good = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            isMachineKey: true,
            CngExportPolicies.None,
            CngKeyUsages.Signing,
            validSd);
        Assert.True(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(good, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var wrongProvider = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName,
            isMachineKey: true,
            CngExportPolicies.None,
            CngKeyUsages.Signing,
            validSd);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(wrongProvider, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var userScope = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            isMachineKey: false,
            CngExportPolicies.None,
            CngKeyUsages.Signing,
            validSd);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(userScope, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var exportable = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            isMachineKey: true,
            CngExportPolicies.AllowPlaintextExport,
            CngKeyUsages.Signing,
            validSd);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(exportable, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var wrongUsage = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            isMachineKey: true,
            CngExportPolicies.None,
            CngKeyUsages.AllUsages,
            validSd);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(wrongUsage, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var badOwner = FakeCngKeyHandle.Create(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            isMachineKey: true,
            CngExportPolicies.None,
            CngKeyUsages.Signing,
            nonSystemOwnerSd);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(badOwner, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out var ownerErr));
        Assert.NotNull(ownerErr);
        Assert.Contains("owner", ownerErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerifySystemOnlySecurityDescriptor_ChecksOwnerProtectionAndDaclPrincipals()
    {
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        // Valid: SYSTEM owner, protected DACL, SYSTEM Allow only.
        var valid = WindowsDeviceIdentityKeyStore.BuildSystemOnlySecurityDescriptorBytes();
        Assert.True(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(valid, out _));

        // Non-SYSTEM owner with SYSTEM-only DACL must fail.
        var adminOwner = BuildSecurityDescriptor(adminsSid, daclProtected: true, systemSid);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(adminOwner, out _));

        // Missing owner must fail.
        var noOwner = BuildSecurityDescriptor(owner: null, daclProtected: true, systemSid);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(noOwner, out _));

        // Unprotected DACL (inheritance allowed) must fail.
        var unprotected = BuildSecurityDescriptor(systemSid, daclProtected: false, systemSid);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(unprotected, out _));

        // Non-SYSTEM Allow ACE (Users) must fail.
        var withUsers = BuildSecurityDescriptor(systemSid, daclProtected: true, systemSid, usersSid);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(withUsers, out _));

        // Non-SYSTEM Allow ACE (Administrators) must fail.
        var withAdmins = BuildSecurityDescriptor(systemSid, daclProtected: true, systemSid, adminsSid);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(withAdmins, out _));

        // Empty DACL must fail.
        var emptyDacl = BuildSecurityDescriptor(systemSid, daclProtected: true);
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor(emptyDacl, out _));

        // Invalid bytes must fail.
        Assert.False(WindowsDeviceIdentityKeyStore.VerifySystemOnlySecurityDescriptor([0x01, 0x02], out _));
    }

    [Fact]
    public void VerifyKeyCompliance_FallsBackToSeparateOwnerAndDaclQueriesWhenCombinedUnavailable()
    {
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var validSd = WindowsDeviceIdentityKeyStore.BuildSystemOnlySecurityDescriptorBytes();
        var badOwnerSd = BuildSecurityDescriptor(adminsSid, daclProtected: true, systemSid);
        var badDaclSd = BuildSecurityDescriptor(systemSid, daclProtected: true, systemSid, adminsSid);

        using var splitValid = FakeCngKeyHandle.CreateWithSecurityDescriptorResolver(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            options => options switch
            {
                OwnerAndDaclSecurityInformation => (false, null, "combined unsupported"),
                OwnerSecurityInformation => (true, validSd, null),
                DaclSecurityInformation => (true, validSd, null),
                _ => (false, null, "unexpected"),
            });
        Assert.True(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(
            splitValid, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var splitBadOwner = FakeCngKeyHandle.CreateWithSecurityDescriptorResolver(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            options => options switch
            {
                OwnerAndDaclSecurityInformation => (false, null, "combined unsupported"),
                OwnerSecurityInformation => (true, badOwnerSd, null),
                DaclSecurityInformation => (true, validSd, null),
                _ => (false, null, "unexpected"),
            });
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(
            splitBadOwner, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));

        using var splitBadDacl = FakeCngKeyHandle.CreateWithSecurityDescriptorResolver(
            WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName,
            options => options switch
            {
                OwnerAndDaclSecurityInformation => (false, null, "combined unsupported"),
                OwnerSecurityInformation => (true, validSd, null),
                DaclSecurityInformation => (true, badDaclSd, null),
                _ => (false, null, "unexpected"),
            });
        Assert.False(WindowsDeviceIdentityKeyStore.VerifyKeyCompliance(
            splitBadDacl, WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName, out _));
    }

    [Fact]
    public void FailsClosedOnProviderStateMismatch_MissingSoftwareKey_AndDuplicateJsonKeys()
    {
        // 1. Persisted backend is Software CNG, but a TPM key appears -> fail closed.
        var root1 = Path.Combine(_tempRoot, "mismatch-cng-to-tpm");
        Directory.CreateDirectory(root1);
        var backend1 = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new CryptographicException(WindowsDeviceIdentityKeyStore.HResultTbsTpmNotFound),
        };
        using (var initCng = new WindowsDeviceIdentityKeyStore(backend1, protectedDataRoot: root1))
        {
            Assert.True(initCng.TryGetOrCreateKey(out _, out var cngStatus));
            Assert.Equal(DeviceKeyStorageBackend.WindowsCngMachine, cngStatus.Backend);
        }

        backend1.TpmProbeException = null;
        backend1.SeedValidKey(WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName);
        using (var mismatchStore = new WindowsDeviceIdentityKeyStore(backend1, protectedDataRoot: root1))
        {
            Assert.False(mismatchStore.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableSecurityCheckFailed, status.State);
        }

        // 2. Persisted backend is Software CNG, but the Software CNG key is missing -> refuse silent rotation.
        backend1.RemoveStoredKey(WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName);
        backend1.RemoveStoredKey(WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName);
        backend1.TpmProbeException = new CryptographicException(WindowsDeviceIdentityKeyStore.HResultTbsTpmNotFound);
        using (var missingCngStore = new WindowsDeviceIdentityKeyStore(backend1, protectedDataRoot: root1))
        {
            Assert.False(missingCngStore.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
        }

        // 3. L1: Duplicate JSON keys in device-identity-provider.json must fail closed.
        var dupJson = "{\"backend\":\"windows_tpm\",\"backend\":\"windows_cng_machine\",\"provider_name\":\"Microsoft Software Key Storage Provider\",\"fingerprint_hex\":\"" + new string('a', 64) + "\"}";
        File.WriteAllText(Path.Combine(root1, "assist", WindowsDeviceIdentityKeyStore.ProviderStateFileName), dupJson);
        using (var dupStore = new WindowsDeviceIdentityKeyStore(backend1, protectedDataRoot: root1))
        {
            Assert.False(dupStore.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableSecurityCheckFailed, status.State);
        }
    }

    [Fact]
    public void CoversPlatformNotSupportedFallback_SoftwareProbeFailure_PersistFailureOrphanDelete_AndDispose()
    {
        // 1. PlatformNotSupportedException during TPM probe falls back to Software CNG.
        var root1 = Path.Combine(_tempRoot, "pnse-probe");
        var pnseProbeBackend = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new PlatformNotSupportedException("TPM not supported"),
        };
        using (var store = new WindowsDeviceIdentityKeyStore(pnseProbeBackend, protectedDataRoot: root1))
        {
            Assert.True(store.TryGetOrCreateKey(out var key, out var status));
            Assert.NotNull(key);
            Assert.Equal(DeviceKeyStorageBackend.WindowsCngMachine, status.Backend);
        }

        // 2. PlatformNotSupportedException during TPM create falls back to Software CNG.
        var root2 = Path.Combine(_tempRoot, "pnse-create");
        var pnseCreateBackend = new FakeCngKeyStoreBackend
        {
            TpmCreateException = new PlatformNotSupportedException("TPM P-256 create not supported"),
        };
        using (var store = new WindowsDeviceIdentityKeyStore(pnseCreateBackend, protectedDataRoot: root2))
        {
            Assert.True(store.TryGetOrCreateKey(out var key, out var status));
            Assert.NotNull(key);
            Assert.Equal(DeviceKeyStorageBackend.WindowsCngMachine, status.Backend);
        }

        // 3. SoftwareProbeException fails closed when TPM is absent.
        var root3 = Path.Combine(_tempRoot, "sw-probe-fail");
        var swFailBackend = new FakeCngKeyStoreBackend
        {
            TpmProbeException = new CryptographicException(WindowsDeviceIdentityKeyStore.HResultTbsTpmNotFound),
            SoftwareProbeException = new CryptographicException(HResultNteFail),
        };
        using (var store = new WindowsDeviceIdentityKeyStore(swFailBackend, protectedDataRoot: root3))
        {
            Assert.False(store.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
        }

        // 4. TryPersistProviderState failure during TryCreateAndCache deletes newly created orphan key.
        var root4 = Path.Combine(_tempRoot, "persist-fail");
        Directory.CreateDirectory(root4);
        File.WriteAllText(Path.Combine(root4, "assist"), "blocks-directory-creation");
        var orphanBackend = new FakeCngKeyStoreBackend();
        using (var store = new WindowsDeviceIdentityKeyStore(orphanBackend, protectedDataRoot: root4))
        {
            Assert.False(store.TryGetOrCreateKey(out var key, out var status));
            Assert.Null(key);
            Assert.Equal(DeviceKeyCapabilityState.UnavailableKeyStoreError, status.State);
            Assert.Equal(1, orphanBackend.DeleteCount);
        }

        // 5. Dispose() causes subsequent GetOrCreateKey() and SignData() to throw ObjectDisposedException.
        var root5 = Path.Combine(_tempRoot, "dispose-test");
        var disposeBackend = new FakeCngKeyStoreBackend();
        var disposeStore = new WindowsDeviceIdentityKeyStore(disposeBackend, protectedDataRoot: root5);
        var liveKey = disposeStore.GetOrCreateKey();
        disposeStore.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposeStore.GetOrCreateKey());
        Assert.Throws<ObjectDisposedException>(() => liveKey.SignData("after-dispose"u8));
    }

    private static byte[] BuildSecurityDescriptor(
        SecurityIdentifier? owner,
        bool daclProtected,
        params SecurityIdentifier[] allowSids)
    {
        var dacl = new DiscretionaryAcl(isContainer: false, isDS: false, capacity: Math.Max(1, allowSids.Length));
        foreach (var sid in allowSids)
        {
            dacl.AddAccess(
                AccessControlType.Allow,
                sid,
                GenericAllAccessMask,
                InheritanceFlags.None,
                PropagationFlags.None);
        }

        var flags = ControlFlags.DiscretionaryAclPresent;
        if (daclProtected)
            flags |= ControlFlags.DiscretionaryAclProtected;

        var sd = new CommonSecurityDescriptor(
            isContainer: false,
            isDS: false,
            flags,
            owner: owner,
            group: null,
            systemAcl: null,
            discretionaryAcl: dacl);

        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private sealed record StoredKeySpec(
        string ProviderName,
        bool IsMachineKey,
        CngExportPolicies ExportPolicy,
        CngKeyUsages KeyUsage,
        byte[] SecurityDescriptorBytes,
        byte[] Pkcs8PrivateKey);

    private sealed class FakeCngKeyStoreBackend : WindowsDeviceIdentityKeyStore.ICngKeyStoreBackend
    {
        private readonly Dictionary<string, StoredKeySpec> _keys = new(StringComparer.Ordinal);

        public Exception? TpmProbeException { get; set; }
        public Exception? TpmCreateException { get; set; }
        public Exception? SoftwareProbeException { get; set; }
        public Func<StoredKeySpec, StoredKeySpec>? CreatedKeyOverride { get; set; }

        public List<string> ProbeCalls { get; } = new();
        public List<string> CreateCalls { get; } = new();
        public int DeleteCount { get; private set; }

        public bool KeyExists(string keyName, string providerName)
        {
            ProbeCalls.Add(providerName);
            if (providerName == WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName && TpmProbeException is not null)
                throw TpmProbeException;
            if (providerName == WindowsDeviceIdentityKeyStore.SoftwareKeyStorageProviderName && SoftwareProbeException is not null)
                throw SoftwareProbeException;

            return _keys.ContainsKey(KeyId(keyName, providerName));
        }

        public WindowsDeviceIdentityKeyStore.ICngKeyHandle OpenKey(string keyName, string providerName)
        {
            var id = KeyId(keyName, providerName);
            if (!_keys.TryGetValue(id, out var spec))
                throw new CryptographicException("Key does not exist.");

            return new FakeCngKeyHandle(spec, () => DeleteStored(id));
        }

        public WindowsDeviceIdentityKeyStore.ICngKeyHandle CreateKey(string keyName, string providerName, byte[] securityDescriptorBytes)
        {
            CreateCalls.Add(providerName);
            if (providerName == WindowsDeviceIdentityKeyStore.PlatformCryptoProviderName && TpmCreateException is not null)
                throw TpmCreateException;

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spec = new StoredKeySpec(
                providerName,
                IsMachineKey: true,
                CngExportPolicies.None,
                CngKeyUsages.Signing,
                securityDescriptorBytes,
                ecdsa.ExportPkcs8PrivateKey());
            if (CreatedKeyOverride is not null)
                spec = CreatedKeyOverride(spec);

            var id = KeyId(keyName, providerName);
            _keys[id] = spec;
            return new FakeCngKeyHandle(spec, () => DeleteStored(id));
        }

        public void RotateStoredKey(string providerName, string keyName = WindowsDeviceIdentityKeyStore.DefaultKeyName)
        {
            var id = KeyId(keyName, providerName);
            var existing = _keys[id];
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _keys[id] = existing with { Pkcs8PrivateKey = ecdsa.ExportPkcs8PrivateKey() };
        }

        public void SeedValidKey(string providerName, string keyName = WindowsDeviceIdentityKeyStore.DefaultKeyName)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var id = KeyId(keyName, providerName);
            _keys[id] = new StoredKeySpec(
                providerName,
                IsMachineKey: true,
                CngExportPolicies.None,
                CngKeyUsages.Signing,
                WindowsDeviceIdentityKeyStore.BuildSystemOnlySecurityDescriptorBytes(),
                ecdsa.ExportPkcs8PrivateKey());
        }

        public void RemoveStoredKey(string providerName, string keyName = WindowsDeviceIdentityKeyStore.DefaultKeyName) =>
            _keys.Remove(KeyId(keyName, providerName));

        private void DeleteStored(string id)
        {
            DeleteCount++;
            _keys.Remove(id);
        }

        private static string KeyId(string keyName, string providerName) => $"{providerName}|{keyName}";
    }

    private sealed class FakeCngKeyHandle : WindowsDeviceIdentityKeyStore.ICngKeyHandle
    {
        private readonly StoredKeySpec _spec;
        private readonly Action? _onDelete;
        private readonly Func<CngPropertyOptions, (bool Ok, byte[]? Bytes, string? Error)>? _sdResolver;

        public FakeCngKeyHandle(
            StoredKeySpec spec,
            Action? onDelete,
            Func<CngPropertyOptions, (bool Ok, byte[]? Bytes, string? Error)>? sdResolver = null)
        {
            _spec = spec;
            _onDelete = onDelete;
            _sdResolver = sdResolver;
        }

        public static FakeCngKeyHandle Create(
            string providerName,
            bool isMachineKey,
            CngExportPolicies exportPolicy,
            CngKeyUsages keyUsage,
            byte[] sdBytes)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return new FakeCngKeyHandle(
                new StoredKeySpec(providerName, isMachineKey, exportPolicy, keyUsage, sdBytes, ecdsa.ExportPkcs8PrivateKey()),
                onDelete: null);
        }

        public static FakeCngKeyHandle CreateWithSecurityDescriptorResolver(
            string providerName,
            Func<CngPropertyOptions, (bool Ok, byte[]? Bytes, string? Error)> sdResolver)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return new FakeCngKeyHandle(
                new StoredKeySpec(providerName, true, CngExportPolicies.None, CngKeyUsages.Signing, Array.Empty<byte>(), ecdsa.ExportPkcs8PrivateKey()),
                onDelete: null,
                sdResolver);
        }

        public string? ProviderName => _spec.ProviderName;
        public bool IsMachineKey => _spec.IsMachineKey;
        public CngExportPolicies ExportPolicy => _spec.ExportPolicy;
        public CngKeyUsages KeyUsage => _spec.KeyUsage;

        public bool TryGetSecurityDescriptor(CngPropertyOptions options, out byte[]? bytes, out string? error)
        {
            if (_sdResolver is not null)
            {
                var res = _sdResolver(options);
                bytes = res.Bytes;
                error = res.Error;
                return res.Ok;
            }

            bytes = _spec.SecurityDescriptorBytes;
            error = null;
            return bytes is { Length: > 0 };
        }

        public WindowsDeviceIdentityKeyStore.IOwnedDeviceIdentityKey WrapVerified(
            DeviceKeyStorageBackend backend,
            string providerName,
            bool isHardwareBacked)
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(_spec.Pkcs8PrivateKey, out _);
            return new FakeOwnedDeviceIdentityKey(ecdsa, backend, providerName, isHardwareBacked);
        }

        public void Delete() => _onDelete?.Invoke();

        public void Dispose()
        {
        }
    }

    private sealed class FakeOwnedDeviceIdentityKey : WindowsDeviceIdentityKeyStore.IOwnedDeviceIdentityKey
    {
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spki;
        private readonly byte[] _fp;

        public FakeOwnedDeviceIdentityKey(
            ECDsa ecdsa,
            DeviceKeyStorageBackend backend,
            string providerName,
            bool isHardwareBacked)
        {
            _ecdsa = ecdsa;
            _spki = ecdsa.ExportSubjectPublicKeyInfo();
            _fp = SHA256.HashData(_spki);
            FingerprintHex = Convert.ToHexStringLower(_fp);
            StorageBackend = backend;
            ProviderName = providerName;
            IsHardwareBacked = isHardwareBacked;
        }

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spki;
        public ReadOnlyMemory<byte> Fingerprint => _fp;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend { get; }
        public string ProviderName { get; }
        public bool IsHardwareBacked { get; }
        public bool IsExportable => false;

        public byte[] SignData(ReadOnlySpan<byte> data) =>
            _ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) =>
            signature.Length == SignedEnvelope.SignatureLength &&
            _ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public void DisposeOwned() => _ecdsa.Dispose();
    }
}
#endif
