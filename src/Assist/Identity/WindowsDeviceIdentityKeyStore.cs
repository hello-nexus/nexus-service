#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Windows device identity key store (Spec Section 6.2).
/// Prefers the Windows TPM 2.0 Platform Crypto Provider (hardware-backed, non-exportable)
/// and uses the Windows CNG machine key storage provider only when no usable TPM is present
/// and no TPM key exists. Keys are created non-exportable with a protected DACL restricted
/// to SYSTEM and verified on every open (provider, machine scope, export policy, key usage,
/// DACL, canonical P-256 SPKI). Fails closed on any security check or open failure.
/// Isolated from non-Windows builds via #if WINDOWS and csproj Compile Remove.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
{
    public const string DefaultKeyName = "NexusAssistDeviceIdentityKeyV1";
    public const string PlatformCryptoProviderName = "Microsoft Platform Crypto Provider";
    public const string SoftwareKeyStorageProviderName = "Microsoft Software Key Storage Provider";

    private const string SecurityDescriptorPropertyName = "Security Descr";
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x00000004;
    private const int GenericAllAccessMask = unchecked((int)0x10000000);

    private readonly object _gate = new();
    private readonly string _keyName;
    private readonly Action<string> _log;
    private WindowsDeviceIdentityKey? _cached;
    private DeviceKeyCapabilityStatus? _lastStatus;
    private bool _disposed;

    public WindowsDeviceIdentityKeyStore(
        string keyName = DefaultKeyName,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(keyName))
            throw new ArgumentException("keyName must not be empty.", nameof(keyName));
        _keyName = keyName;
        _log = log ?? (msg => Console.Error.WriteLine(msg));
    }

    public IDeviceIdentityKey GetOrCreateKey()
    {
        if (TryGetOrCreateKey(out var key, out var status) && key is not null)
            return key;

        throw new CryptographicException(
            status.Reason ?? "Unable to open or create a compliant non-exportable Windows P-256 device identity key.");
    }

    public bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_cached is not null)
            {
                key = _cached;
                status = _lastStatus!;
                return true;
            }

            var tpmProvider = new CngProvider(PlatformCryptoProviderName);
            var softwareProvider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

            // Step 1: Check whether a TPM key already exists. If it does, we must open and
            // verify it; never silently fall back to Software CNG when a TPM key exists.
            var tpmAvailable = TryCheckKeyExists(tpmProvider, out var tpmKeyExists, out var tpmProbeError);
            if (tpmKeyExists)
            {
                return TryOpenExistingAndCache(
                    tpmProvider,
                    PlatformCryptoProviderName,
                    DeviceKeyStorageBackend.WindowsTpm,
                    isHardwareBacked: true,
                    out key,
                    out status);
            }

            // Step 2: Check whether a Software CNG machine key already exists.
            var softwareAvailable = TryCheckKeyExists(softwareProvider, out var softwareKeyExists, out var softwareProbeError);
            if (softwareKeyExists)
            {
                return TryOpenExistingAndCache(
                    softwareProvider,
                    SoftwareKeyStorageProviderName,
                    DeviceKeyStorageBackend.WindowsCngMachine,
                    isHardwareBacked: false,
                    out key,
                    out status);
            }

            // Step 3: Neither key exists yet. Prefer TPM when available.
            if (tpmAvailable)
            {
                if (TryCreateAndCache(
                    tpmProvider,
                    PlatformCryptoProviderName,
                    DeviceKeyStorageBackend.WindowsTpm,
                    isHardwareBacked: true,
                    allowFallbackOnCreateFailure: true,
                    out key,
                    out status,
                    out var shouldFailClosed))
                {
                    return true;
                }

                if (shouldFailClosed)
                    return false;

                _log($"[assist-identity] TPM key creation unavailable ({status.Reason}); attempting Software CNG machine key store.");
            }
            else
            {
                _log($"[assist-identity] TPM provider unavailable ({tpmProbeError}); attempting Software CNG machine key store.");
            }

            // Step 4: No usable TPM. Create in Software CNG machine key storage provider.
            if (!softwareAvailable)
            {
                key = null;
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"Neither TPM nor Software CNG key storage provider is available: {softwareProbeError}");
                return false;
            }

            return TryCreateAndCache(
                softwareProvider,
                SoftwareKeyStorageProviderName,
                DeviceKeyStorageBackend.WindowsCngMachine,
                isHardwareBacked: false,
                allowFallbackOnCreateFailure: false,
                out key,
                out status,
                out _);
        }
    }

    public DeviceKeyCapabilityStatus GetCapabilityStatus()
    {
        lock (_gate)
        {
            if (_lastStatus is not null)
                return _lastStatus;
        }

        TryGetOrCreateKey(out _, out var status);
        return status;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _cached?.DisposeOwned();
            _cached = null;
        }
    }

    private bool TryCheckKeyExists(CngProvider provider, out bool exists, out string? error)
    {
        exists = false;
        error = null;
        try
        {
            exists = CngKey.Exists(_keyName, provider, CngKeyOpenOptions.MachineKey);
            return true;
        }
        catch (CryptographicException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (PlatformNotSupportedException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool TryOpenExistingAndCache(
        CngProvider provider,
        string expectedProviderName,
        DeviceKeyStorageBackend backend,
        bool isHardwareBacked,
        out IDeviceIdentityKey? key,
        out DeviceKeyCapabilityStatus status)
    {
        key = null;
        try
        {
            using var cngKey = CngKey.Open(_keyName, provider, CngKeyOpenOptions.MachineKey);
            if (!VerifyKeyCompliance(cngKey, expectedProviderName, out var complianceError))
            {
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Existing {expectedProviderName} device identity key failed security check: {complianceError}");
                return false;
            }

            var wrapped = WrapVerifiedKey(cngKey, backend, expectedProviderName, isHardwareBacked);
            _cached = wrapped;
            status = new DeviceKeyCapabilityStatus(
                DeviceKeyCapabilityState.Available,
                backend,
                expectedProviderName,
                isHardwareBacked,
                IsExportable: false,
                Reason: null);
            _lastStatus = status;
            key = wrapped;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            status = RecordFailure(
                DeviceKeyCapabilityState.UnavailableKeyStoreError,
                $"Failed to open existing {expectedProviderName} device identity key: {ex.Message}");
            return false;
        }
    }

    private bool TryCreateAndCache(
        CngProvider provider,
        string expectedProviderName,
        DeviceKeyStorageBackend backend,
        bool isHardwareBacked,
        bool allowFallbackOnCreateFailure,
        out IDeviceIdentityKey? key,
        out DeviceKeyCapabilityStatus status,
        out bool shouldFailClosed)
    {
        key = null;
        shouldFailClosed = !allowFallbackOnCreateFailure;

        CngKey? created = null;
        try
        {
            var sdBytes = BuildSystemOnlySecurityDescriptorBytes();
            var creationParams = new CngKeyCreationParameters
            {
                Provider = provider,
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Signing,
            };
            creationParams.Parameters.Add(new CngProperty(
                SecurityDescriptorPropertyName,
                sdBytes,
                CngPropertyOptions.Persist | DaclSecurityInformation));

            created = CngKey.Create(CngAlgorithm.ECDsaP256, _keyName, creationParams);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            status = new DeviceKeyCapabilityStatus(
                DeviceKeyCapabilityState.UnavailableKeyStoreError,
                Backend: null,
                ProviderName: null,
                IsHardwareBacked: false,
                IsExportable: false,
                Reason: $"Failed to create {expectedProviderName} device identity key: {ex.Message}");
            if (!allowFallbackOnCreateFailure)
            {
                _lastStatus = status;
                _log($"[assist-identity] {status.Reason}");
            }
            return false;
        }

        // Once the key is created, any verification failure fails closed (no silent fallback).
        shouldFailClosed = true;
        using (created)
        {
            try
            {
                if (!VerifyKeyCompliance(created, expectedProviderName, out var complianceError))
                {
                    status = RecordFailure(
                        DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                        $"Newly created {expectedProviderName} device identity key failed security check: {complianceError}");
                    return false;
                }

                var wrapped = WrapVerifiedKey(created, backend, expectedProviderName, isHardwareBacked);
                _cached = wrapped;
                status = new DeviceKeyCapabilityStatus(
                    DeviceKeyCapabilityState.Available,
                    backend,
                    expectedProviderName,
                    isHardwareBacked,
                    IsExportable: false,
                    Reason: null);
                _lastStatus = status;
                key = wrapped;
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Newly created {expectedProviderName} device identity key failed validation: {ex.Message}");
                return false;
            }
        }
    }

    private static WindowsDeviceIdentityKey WrapVerifiedKey(
        CngKey cngKey,
        DeviceKeyStorageBackend backend,
        string providerName,
        bool isHardwareBacked)
    {
        var ecdsa = new ECDsaCng(cngKey)
        {
            HashAlgorithm = CngAlgorithm.Sha256,
        };
        try
        {
            return new WindowsDeviceIdentityKey(ecdsa, backend, providerName, isHardwareBacked);
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    private static byte[] BuildSystemOnlySecurityDescriptorBytes()
    {
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var dacl = new DiscretionaryAcl(isContainer: false, isDS: false, capacity: 1);
        dacl.AddAccess(
            AccessControlType.Allow,
            systemSid,
            GenericAllAccessMask,
            InheritanceFlags.None,
            PropagationFlags.None);

        var sd = new CommonSecurityDescriptor(
            isContainer: false,
            isDS: false,
            ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected,
            owner: systemSid,
            group: null,
            systemAcl: null,
            discretionaryAcl: dacl);

        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static bool VerifyKeyCompliance(CngKey cngKey, string expectedProviderName, out string? error)
    {
        if (cngKey.Provider is null ||
            !string.Equals(cngKey.Provider.Provider, expectedProviderName, StringComparison.Ordinal))
        {
            error = $"Unexpected CNG provider '{cngKey.Provider?.Provider ?? "<null>"}' (expected '{expectedProviderName}').";
            return false;
        }

        if (!cngKey.IsMachineKey)
        {
            error = "Device identity key is not a machine-scope CNG key.";
            return false;
        }

        if (cngKey.ExportPolicy != CngExportPolicies.None)
        {
            error = $"Device identity key export policy is '{cngKey.ExportPolicy}' (must be None).";
            return false;
        }

        if (cngKey.KeyUsage != CngKeyUsages.Signing)
        {
            error = $"Device identity key usage is '{cngKey.KeyUsage}' (must be Signing only).";
            return false;
        }

        byte[]? sdBytes;
        try
        {
            if (!cngKey.HasProperty(SecurityDescriptorPropertyName, DaclSecurityInformation))
            {
                error = "Device identity key is missing a persisted security descriptor.";
                return false;
            }

            var prop = cngKey.GetProperty(SecurityDescriptorPropertyName, DaclSecurityInformation);
            sdBytes = prop.GetValue();
        }
        catch (CryptographicException ex)
        {
            error = $"Unable to read device identity key security descriptor: {ex.Message}";
            return false;
        }

        if (sdBytes is null || sdBytes.Length == 0)
        {
            error = "Device identity key security descriptor is empty.";
            return false;
        }

        return VerifySystemOnlyDacl(sdBytes, out error);
    }

    internal static bool VerifySystemOnlyDacl(byte[] sdBytes, out string? error)
    {
        CommonSecurityDescriptor sd;
        try
        {
            sd = new CommonSecurityDescriptor(isContainer: false, isDS: false, sdBytes, offset: 0);
        }
        catch (Exception ex)
        {
            error = $"Invalid security descriptor binary form: {ex.Message}";
            return false;
        }

        if ((sd.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
        {
            error = "Key DACL is not protected against inheritance.";
            return false;
        }

        if (sd.DiscretionaryAcl is null || sd.DiscretionaryAcl.Count == 0)
        {
            error = "Key DACL is absent or empty.";
            return false;
        }

        var hasSystemAllow = false;
        foreach (GenericAce ace in sd.DiscretionaryAcl)
        {
            if (ace is not CommonAce commonAce)
            {
                error = $"Unexpected ACE type '{ace.GetType().Name}' in key DACL.";
                return false;
            }

            if (commonAce.AceQualifier == AceQualifier.AccessAllowed)
            {
                if (!commonAce.SecurityIdentifier.IsWellKnown(WellKnownSidType.LocalSystemSid))
                {
                    error = $"Key DACL grants access to non-SYSTEM principal '{commonAce.SecurityIdentifier.Value}'.";
                    return false;
                }
                hasSystemAllow = true;
            }
        }

        if (!hasSystemAllow)
        {
            error = "Key DACL does not grant access to SYSTEM.";
            return false;
        }

        error = null;
        return true;
    }

    private DeviceKeyCapabilityStatus RecordFailure(DeviceKeyCapabilityState state, string reason)
    {
        var status = new DeviceKeyCapabilityStatus(
            state,
            Backend: null,
            ProviderName: null,
            IsHardwareBacked: false,
            IsExportable: false,
            Reason: reason);
        _lastStatus = status;
        _log($"[assist-identity] {reason}");
        return status;
    }

    private sealed class WindowsDeviceIdentityKey : IDeviceIdentityKey
    {
        private readonly object _signGate = new();
        private readonly ECDsaCng _ecdsa;
        private readonly byte[] _spkiDer;
        private readonly byte[] _fingerprint;
        private bool _disposed;

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spkiDer;
        public ReadOnlyMemory<byte> Fingerprint => _fingerprint;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend { get; }
        public string ProviderName { get; }
        public bool IsHardwareBacked { get; }
        public bool IsExportable => false;

        public WindowsDeviceIdentityKey(
            ECDsaCng ecdsa,
            DeviceKeyStorageBackend backend,
            string providerName,
            bool isHardwareBacked)
        {
            _ecdsa = ecdsa;
            _spkiDer = ecdsa.ExportSubjectPublicKeyInfo();
            if (!PinnedKeyEntry.IsValidCanonicalP256Spki(_spkiDer))
                throw new CryptographicException("Windows device key SPKI is not canonical 91-byte P-256.");

            _fingerprint = SHA256.HashData(_spkiDer);
            FingerprintHex = Convert.ToHexStringLower(_fingerprint);
            StorageBackend = backend;
            ProviderName = providerName;
            IsHardwareBacked = isHardwareBacked;
        }

        public byte[] SignData(ReadOnlySpan<byte> data)
        {
            lock (_signGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _ecdsa.SignData(
                    data,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
        }

        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
        {
            if (signature.Length != SignedEnvelope.SignatureLength)
                return false;

            lock (_signGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _ecdsa.VerifyData(
                    data,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
        }

        internal void DisposeOwned()
        {
            lock (_signGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _ecdsa.Dispose();
            }
        }
    }
}
#endif
