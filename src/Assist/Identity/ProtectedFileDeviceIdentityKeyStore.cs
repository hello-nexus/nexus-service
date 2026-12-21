using System;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// File-based device identity key store for DevTools builds and unit tests only.
/// Never used in production customer builds (remote assistance is Windows-only per PLAN section 10).
/// Always reports <see cref="IDeviceIdentityKey.IsExportable"/> as <c>true</c>.
/// </summary>
#if DEV_TOOLS
public sealed class ProtectedFileDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
#else
internal sealed class ProtectedFileDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
#endif
{
    public const string KeyFileName = "device-identity.key";
    public const string FileProviderName = "ProtectedFile (DevTools/Test)";

    private readonly object _gate = new();
    private readonly string _keyFilePath;
    private ProtectedDeviceIdentityKey? _cached;
    private DeviceKeyCapabilityStatus? _lastStatus;
    private bool _disposed;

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
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_cached is not null)
                return _cached;

            var dir = Path.GetDirectoryName(_keyFilePath)!;
            EnsureOwnerOnlyDirectory(dir);

            ECDsa ecdsa;
            if (File.Exists(_keyFilePath))
            {
                VerifyOwnerOnlyFile(_keyFilePath);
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
                    if (!AssistPublicKey.IsValidCanonicalP256Spki(spki))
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
                    NexusDataPaths.CreateRestricted(tmpPath, failClosed: true);
                    AtomicJsonFile.Write(_keyFilePath, pkcs8, keepBackup: false, flushToDisk: true, restrictToOwner: true);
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

            try
            {
                _cached = new ProtectedDeviceIdentityKey(ecdsa);
            }
            catch
            {
                ecdsa.Dispose();
                throw;
            }

            _lastStatus = new DeviceKeyCapabilityStatus(
                DeviceKeyCapabilityState.Available,
                DeviceKeyStorageBackend.ProtectedFile,
                FileProviderName,
                IsHardwareBacked: false,
                IsExportable: true,
                Reason: null);
            return _cached;
        }
    }

    public bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status)
    {
        try
        {
            key = GetOrCreateKey();
            status = _lastStatus!;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            key = null;
            status = new DeviceKeyCapabilityStatus(
                DeviceKeyCapabilityState.UnavailableKeyStoreError,
                Backend: null,
                ProviderName: null,
                IsHardwareBacked: false,
                IsExportable: true,
                Reason: ex.Message);
            lock (_gate)
            {
                _lastStatus = status;
            }
            return false;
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

    private static void EnsureOwnerOnlyDirectory(string dirPath)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(dirPath);
            NexusDataPaths.CreateRestrictedDirectory(dirPath, failClosed: true);
            return;
        }

        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        System.IO.Directory.CreateDirectory(dirPath, dirMode);
        File.SetUnixFileMode(dirPath, dirMode);
    }

    private static void VerifyOwnerOnlyFile(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Platform.WindowsDirectorySecurity.IsProtectedPrivate(filePath))
            {
                throw new UnauthorizedAccessException(
                    $"Device identity key file '{filePath}' does not have a protected SYSTEM/Administrators-only Windows ACL; refusing to load potentially exposed key.");
            }
            return;
        }

        const UnixFileMode forbiddenMask =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        var mode = File.GetUnixFileMode(filePath);
        if ((mode & forbiddenMask) != 0)
        {
            throw new UnauthorizedAccessException(
                $"Device identity key file '{filePath}' has overly permissive Unix mode ({Convert.ToString((int)mode, 8)}); refusing to load potentially exposed key.");
        }
    }

    private sealed class ProtectedDeviceIdentityKey : IDeviceIdentityKey
    {
        private readonly object _signGate = new();
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spkiDer;
        private readonly byte[] _fingerprint;
        private bool _disposed;

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spkiDer;
        public ReadOnlyMemory<byte> Fingerprint => _fingerprint;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend => DeviceKeyStorageBackend.ProtectedFile;
        public string ProviderName => FileProviderName;
        public bool IsHardwareBacked => false;
        public bool IsExportable => true;

        public ProtectedDeviceIdentityKey(ECDsa ecdsa)
        {
            _ecdsa = ecdsa;
            _spkiDer = ecdsa.ExportSubjectPublicKeyInfo();
            if (!AssistPublicKey.IsValidCanonicalP256Spki(_spkiDer))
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
