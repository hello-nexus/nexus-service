using System;
using System.Collections.Generic;

namespace Nexus.Service.Assist.Identity;

public enum DeviceKeyStorageBackend
{
    WindowsTpm = 1,
    WindowsCngMachine = 2,
    ProtectedFile = 3,
    Ephemeral = 4,
}

public enum DeviceKeyCapabilityState
{
    Available = 1,
    UnavailableUnsupportedPlatform = 2,
    UnavailableKeyStoreError = 3,
    UnavailableSecurityCheckFailed = 4,
}

public sealed record DeviceKeyCapabilityStatus(
    DeviceKeyCapabilityState State,
    DeviceKeyStorageBackend? Backend,
    string? ProviderName,
    bool IsHardwareBacked,
    bool IsExportable,
    string? Reason)
{
    public bool IsAvailable => State == DeviceKeyCapabilityState.Available;
}

/// <summary>
/// Per-install ECDSA P-256 device identity key (K_dev, Spec Section 6.2).
/// Lifetime is owned by the <see cref="IDeviceIdentityKeyProvider"/>; callers must not dispose it.
/// Never exposes private key material or export methods.
/// </summary>
public interface IDeviceIdentityKey
{
    /// <summary>Canonical 91-byte DER SubjectPublicKeyInfo for NIST P-256.</summary>
    ReadOnlyMemory<byte> PublicKeySpkiDer { get; }

    /// <summary>32-byte raw SHA-256(PublicKeySpkiDer).</summary>
    ReadOnlyMemory<byte> Fingerprint { get; }

    /// <summary>64-character lowercase hex SHA-256(PublicKeySpkiDer).</summary>
    string FingerprintHex { get; }

    DeviceKeyStorageBackend StorageBackend { get; }

    /// <summary>Human-readable storage provider name (e.g. Microsoft Platform Crypto Provider vs Microsoft Software Key Storage Provider).</summary>
    string ProviderName { get; }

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

public interface IDeviceIdentityKeyProvider : IDisposable
{
    /// <summary>
    /// Returns the existing per-install device identity key, or creates and persists one on first use.
    /// Fails closed if no compliant key store is available or a security check fails.
    /// </summary>
    IDeviceIdentityKey GetOrCreateKey();

    /// <summary>
    /// Attempts to open or create the device identity key and reports the capability state and chosen provider.
    /// </summary>
    bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status);

    /// <summary>
    /// Returns the current capability status (provider, hardware backing, or unavailability reason).
    /// </summary>
    DeviceKeyCapabilityStatus GetCapabilityStatus();

    /// <summary>
    /// Lowercase hex fingerprints of device keys this install provisioned earlier and later replaced (a TPM clear
    /// that re-provisioned). Empty when none is recorded or the record cannot be read; the audit store archives a
    /// receipt as a key change only when its key is listed here.
    /// </summary>
    IReadOnlyCollection<string> PreviousKeyFingerprintsHex => Array.Empty<string>();
}
