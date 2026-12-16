#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Windows device identity key store (Spec Section 6.2).
/// Prefers the Windows TPM 2.0 Platform Crypto Provider (hardware-backed, non-exportable)
/// and falls back to the Windows CNG machine key store (non-exportable, machine-scope).
/// Isolated from non-Windows builds via #if WINDOWS and csproj Compile Remove.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
{
    public const string DefaultKeyName = "NexusAssistDeviceIdentityKeyV1";
    private const string PlatformCryptoProviderName = "Microsoft Platform Crypto Provider";

    private readonly object _gate = new();
    private readonly string _keyName;
    private WindowsDeviceIdentityKey? _cached;

    public WindowsDeviceIdentityKeyStore(string keyName = DefaultKeyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
            throw new ArgumentException("keyName must not be empty.", nameof(keyName));
        _keyName = keyName;
    }

    public IDeviceIdentityKey GetOrCreateKey()
    {
        lock (_gate)
        {
            if (_cached is not null && !_cached.IsDisposed)
                return _cached;

            var tpmProvider = new CngProvider(PlatformCryptoProviderName);
            if (TryOpenOrCreate(tpmProvider, DeviceKeyStorageBackend.WindowsTpm, isHardwareBacked: true, out var tpmKey))
            {
                _cached = tpmKey;
                return _cached;
            }

            if (TryOpenOrCreate(
                CngProvider.MicrosoftSoftwareKeyStorageProvider,
                DeviceKeyStorageBackend.WindowsCngMachine,
                isHardwareBacked: false,
                out var cngKey))
            {
                _cached = cngKey;
                return _cached;
            }

            throw new CryptographicException("Unable to open or create a non-exportable Windows P-256 device identity key.");
        }
    }

    private bool TryOpenOrCreate(
        CngProvider provider,
        DeviceKeyStorageBackend backend,
        bool isHardwareBacked,
        out WindowsDeviceIdentityKey? key)
    {
        key = null;
        try
        {
            CngKey cngKey;
            if (CngKey.Exists(_keyName, provider, CngKeyOpenOptions.MachineKey))
            {
                cngKey = CngKey.Open(_keyName, provider, CngKeyOpenOptions.MachineKey);
            }
            else
            {
                var creationParams = new CngKeyCreationParameters
                {
                    Provider = provider,
                    KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing,
                };
                cngKey = CngKey.Create(CngAlgorithm.ECDsaP256, _keyName, creationParams);
            }

            var ecdsa = new ECDsaCng(cngKey)
            {
                HashAlgorithm = CngAlgorithm.Sha256,
            };

            key = new WindowsDeviceIdentityKey(ecdsa, backend, isHardwareBacked);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private sealed class WindowsDeviceIdentityKey : IDeviceIdentityKey
    {
        private readonly object _signGate = new();
        private readonly ECDsaCng _ecdsa;
        private readonly byte[] _spkiDer;
        private readonly byte[] _fingerprint;
        private bool _disposed;

        public bool IsDisposed => _disposed;
        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spkiDer;
        public ReadOnlyMemory<byte> Fingerprint => _fingerprint;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend { get; }
        public bool IsHardwareBacked { get; }
        public bool IsExportable => false;

        public WindowsDeviceIdentityKey(ECDsaCng ecdsa, DeviceKeyStorageBackend backend, bool isHardwareBacked)
        {
            _ecdsa = ecdsa;
            _spkiDer = ecdsa.ExportSubjectPublicKeyInfo();
            if (!PinnedKeyEntry.IsValidCanonicalP256Spki(_spkiDer))
                throw new CryptographicException("Windows device key SPKI is not canonical 91-byte P-256.");

            _fingerprint = SHA256.HashData(_spkiDer);
            FingerprintHex = Convert.ToHexStringLower(_fingerprint);
            StorageBackend = backend;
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

        public void Dispose()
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
