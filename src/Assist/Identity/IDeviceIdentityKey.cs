using System;

namespace Nexus.Service.Assist.Identity;

public enum DeviceKeyStorageBackend
{
    WindowsTpm = 1,
    WindowsCngMachine = 2,
    ProtectedFile = 3,
    Ephemeral = 4,
}

/// <summary>
/// Per-install non-exportable ECDSA P-256 device identity key (K_dev, Spec Section 6.2).
/// Never exposes private key material or export methods.
/// </summary>
public interface IDeviceIdentityKey : IDisposable
{
    /// <summary>Canonical 91-byte DER SubjectPublicKeyInfo for NIST P-256.</summary>
    ReadOnlyMemory<byte> PublicKeySpkiDer { get; }

    /// <summary>32-byte raw SHA-256(PublicKeySpkiDer).</summary>
    ReadOnlyMemory<byte> Fingerprint { get; }

    /// <summary>64-character lowercase hex SHA-256(PublicKeySpkiDer).</summary>
    string FingerprintHex { get; }

    DeviceKeyStorageBackend StorageBackend { get; }

    bool IsHardwareBacked { get; }

    bool IsExportable { get; }

    /// <summary>
    /// Signs <paramref name="data"/> using ECDSA-P256-SHA256 and returns a 64-byte IEEE P1363 (r || s) signature.
    /// </summary>
    byte[] SignData(ReadOnlySpan<byte> data);

    /// <summary>
    /// Verifies a 64-byte IEEE P1363 (r || s) ECDSA-P256-SHA256 signature against this device key's public key.
    /// </summary>
    bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature);
}

public interface IDeviceIdentityKeyProvider
{
    /// <summary>
    /// Returns the existing per-install device identity key, or creates and persists one on first use.
    /// </summary>
    IDeviceIdentityKey GetOrCreateKey();
}
