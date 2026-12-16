using System;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Protected-store device identity key store for macOS/Linux (and isolated test roots)
/// (Spec Section 6.2). Stores a single per-install P-256 key in the protected data root
/// with owner-only file permissions (0600 on Unix) and never exposes private key bytes.
/// </summary>
public sealed class ProtectedFileDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
{
    public const string KeyFileName = "device-identity.key";

    private readonly object _gate = new();
    private readonly string _keyFilePath;
    private ProtectedDeviceIdentityKey? _cached;

    public string KeyFilePath => _keyFilePath;

    public ProtectedFileDeviceIdentityKeyStore(string? protectedDataRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(protectedDataRoot)
            ? NexusDataPaths.NexusRoot()
            : Path.GetFullPath(protectedDataRoot);
        _keyFilePath = Path.Combine(root, "assist", KeyFileName);
    }

    public IDeviceIdentityKey GetOrCreateKey()
    {
        lock (_gate)
        {
            if (_cached is not null && !_cached.IsDisposed)
                return _cached;

            var dir = Path.GetDirectoryName(_keyFilePath)!;
            System.IO.Directory.CreateDirectory(dir);
            NexusDataPaths.CreateRestrictedDirectory(dir);
            RestrictDirectoryUnix(dir);

            ECDsa ecdsa;
            if (File.Exists(_keyFilePath))
            {
                var pkcs8 = File.ReadAllBytes(_keyFilePath);
                try
                {
                    ecdsa = ECDsa.Create();
                    ecdsa.ImportPkcs8PrivateKey(pkcs8, out var bytesRead);
                    if (bytesRead != pkcs8.Length)
                    {
                        ecdsa.Dispose();
                        throw new CryptographicException("Device identity key file contains trailing bytes.");
                    }

                    var spki = ecdsa.ExportSubjectPublicKeyInfo();
                    if (!PinnedKeyEntry.IsValidCanonicalP256Spki(spki))
                    {
                        ecdsa.Dispose();
                        throw new CryptographicException("Persisted device identity key is not a valid P-256 key.");
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }
            else
            {
                ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
                try
                {
                    var tmpPath = AtomicJsonFile.TempPathFor(_keyFilePath);
                    NexusDataPaths.CreateRestricted(tmpPath);
                    CreateRestrictedUnixFile(tmpPath);
                    AtomicJsonFile.Write(_keyFilePath, pkcs8, keepBackup: false, flushToDisk: true);
                    RestrictFileUnix(_keyFilePath);
                }
                catch
                {
                    ecdsa.Dispose();
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }

            _cached = new ProtectedDeviceIdentityKey(ecdsa);
            return _cached;
        }
    }

    private static void RestrictDirectoryUnix(string dirPath)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(
                dirPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Best-effort on filesystems without POSIX mode support.
        }
    }

    private static void CreateRestrictedUnixFile(string filePath)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            if (!File.Exists(filePath))
            {
                using var _ = File.Create(filePath);
            }
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best-effort on filesystems without POSIX mode support.
        }
    }

    private static void RestrictFileUnix(string filePath)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best-effort on filesystems without POSIX mode support.
        }
    }

    private sealed class ProtectedDeviceIdentityKey : IDeviceIdentityKey
    {
        private readonly object _signGate = new();
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spkiDer;
        private readonly byte[] _fingerprint;
        private bool _disposed;

        public bool IsDisposed => _disposed;
        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spkiDer;
        public ReadOnlyMemory<byte> Fingerprint => _fingerprint;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend => DeviceKeyStorageBackend.ProtectedFile;
        public bool IsHardwareBacked => false;
        public bool IsExportable => false;

        public ProtectedDeviceIdentityKey(ECDsa ecdsa)
        {
            _ecdsa = ecdsa;
            _spkiDer = ecdsa.ExportSubjectPublicKeyInfo();
            if (!PinnedKeyEntry.IsValidCanonicalP256Spki(_spkiDer))
                throw new CryptographicException("Device identity key SPKI is not canonical 91-byte P-256.");

            _fingerprint = SHA256.HashData(_spkiDer);
            FingerprintHex = Convert.ToHexStringLower(_fingerprint);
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
