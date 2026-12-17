#if WINDOWS
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Windows device identity key store (Spec Section 6.2).
/// Prefers the Windows TPM 2.0 Platform Crypto Provider (hardware-backed, non-exportable)
/// and uses the Windows CNG machine key storage provider ONLY when the TPM provider is
/// genuinely absent or reports itself unsupported (explicit HRESULT allowlist) and no prior
/// TPM key was recorded for this install. Any other error from probing, creating, opening,
/// or verifying a TPM key fails closed. Keys are created non-exportable with a protected
/// SYSTEM-owned, SYSTEM-only DACL and verified on every open (provider, machine scope,
/// export policy, key usage, owner, DACL, canonical P-256 SPKI).
/// Isolated from non-Windows builds via #if WINDOWS and csproj Compile Remove.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDeviceIdentityKeyStore : IDeviceIdentityKeyProvider
{
    public const string DefaultKeyName = "NexusAssistDeviceIdentityKeyV1";
    public const string PlatformCryptoProviderName = "Microsoft Platform Crypto Provider";
    public const string SoftwareKeyStorageProviderName = "Microsoft Software Key Storage Provider";
    public const string ProviderStateFileName = "device-identity-provider.json";

    private const string SecurityDescriptorPropertyName = "Security Descr";
    private const CngPropertyOptions OwnerSecurityInformation = (CngPropertyOptions)0x00000001;
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x00000004;
    private const CngPropertyOptions OwnerAndDaclSecurityInformation = OwnerSecurityInformation | DaclSecurityInformation;
    private const int GenericAllAccessMask = unchecked((int)0x10000000);

    // Explicit allowlist of HRESULTs where the Windows TPM Platform Crypto Provider is
    // genuinely absent, disabled/deactivated in firmware, or does not support the required
    // P-256 operation. Any other error (e.g. NTE_PERM, NTE_EXISTS, NTE_DEVICE_NOT_READY,
    // TPM lockout, TBS internal/service errors, UnauthorizedAccessException) fails closed
    // and is never treated as "no TPM".
    internal const int HResultTbsTpmNotFound = unchecked((int)0x8028400F);    // TBS_E_TPM_NOT_FOUND
    internal const int HResultTpmDisabled = unchecked((int)0x80280007);       // TPM_E_DISABLED
    internal const int HResultTpmDeactivated = unchecked((int)0x80280006);    // TPM_E_DEACTIVATED
    internal const int HResultNteDeviceNotFound = unchecked((int)0x80090035); // NTE_DEVICE_NOT_FOUND
    internal const int HResultNteNotSupported = unchecked((int)0x80090029);   // NTE_NOT_SUPPORTED
    internal const int HResultNteProvTypeNotDef = unchecked((int)0x80090017); // NTE_PROV_TYPE_NOT_DEF

    private const string BackendValueTpm = "windows_tpm";
    private const string BackendValueCngMachine = "windows_cng_machine";

    private readonly object _gate = new();
    private readonly ICngKeyStoreBackend _backend;
    private readonly string _keyName;
    private readonly string _stateFilePath;
    private readonly Action<string> _log;
    private IOwnedDeviceIdentityKey? _cached;
    private DeviceKeyCapabilityStatus? _lastStatus;
    private bool _disposed;

    public string ProviderStateFilePath => _stateFilePath;

    public WindowsDeviceIdentityKeyStore(
        string keyName = DefaultKeyName,
        string? protectedDataRoot = null,
        Action<string>? log = null)
        : this(RealCngKeyStoreBackend.Instance, keyName, protectedDataRoot, log)
    {
    }

    internal WindowsDeviceIdentityKeyStore(
        ICngKeyStoreBackend backend,
        string keyName = DefaultKeyName,
        string? protectedDataRoot = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (string.IsNullOrWhiteSpace(keyName))
            throw new ArgumentException("keyName must not be empty.", nameof(keyName));

        _backend = backend;
        _keyName = keyName;
        var root = string.IsNullOrWhiteSpace(protectedDataRoot)
            ? NexusDataPaths.NexusRoot()
            : Path.GetFullPath(protectedDataRoot);
        _stateFilePath = Path.Combine(root, "assist", ProviderStateFileName);
        _log = log ?? (msg => Console.Error.WriteLine(msg));
    }

    internal static bool IsTpmAbsentOrUnsupportedError(Exception ex)
    {
        if (ex is PlatformNotSupportedException)
            return true;

        if (ex is CryptographicException cryptoEx)
        {
            return cryptoEx.HResult is
                HResultTbsTpmNotFound or
                HResultTpmDisabled or
                HResultTpmDeactivated or
                HResultNteDeviceNotFound or
                HResultNteNotSupported or
                HResultNteProvTypeNotDef;
        }

        return false;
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

            if (!TryLoadPersistedProviderState(out var persisted, out var stateError))
            {
                key = null;
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Persisted device identity provider state is invalid or unreadable: {stateError}");
                return false;
            }

            // Step 1: Probe TPM provider. Only allowlisted "no TPM / unsupported" results may
            // be treated as TPM absence; any other error fails closed immediately.
            var tpmProbe = ProbeKeyExists(PlatformCryptoProviderName, isTpm: true, out var tpmProbeError);
            if (tpmProbe == ProbeOutcome.Error)
            {
                key = null;
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"TPM provider probe failed; refusing silent fallback to Software CNG: {tpmProbeError}");
                return false;
            }

            if (tpmProbe == ProbeOutcome.KeyExists)
            {
                if (persisted is not null && persisted.Backend != DeviceKeyStorageBackend.WindowsTpm)
                {
                    key = null;
                    status = RecordFailure(
                        DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                        $"Found TPM device identity key, but persisted provider state expects '{persisted.ProviderName}'.");
                    return false;
                }

                return TryOpenExistingAndCache(
                    PlatformCryptoProviderName,
                    DeviceKeyStorageBackend.WindowsTpm,
                    isHardwareBacked: true,
                    persisted,
                    out key,
                    out status);
            }

            // If this install previously provisioned a TPM key, never downgrade to Software CNG.
            if (persisted is not null && persisted.Backend == DeviceKeyStorageBackend.WindowsTpm
                && tpmProbe == ProbeOutcome.KeyAbsent)
            {
                // The TPM answered and the key is gone (a TPM clear or reset). Provision a fresh TPM key and
                // overwrite the recorded state; the audit store archives receipts signed by the old key.
                // Never falls back to Software CNG here.
                _log($"[assist-identity] Previously provisioned TPM key {persisted.FingerprintHex} is gone; provisioning a new TPM key.");
                return TryCreateAndCache(
                    PlatformCryptoProviderName,
                    DeviceKeyStorageBackend.WindowsTpm,
                    isHardwareBacked: true,
                    allowFallbackOnUnsupportedCreateError: false,
                    out key,
                    out status,
                    out _);
            }

            if (persisted is not null && persisted.Backend == DeviceKeyStorageBackend.WindowsTpm)
            {
                key = null;
                var detail = tpmProbe == ProbeOutcome.ProviderAbsentOrUnsupported
                    ? $"TPM provider reported unavailable ({tpmProbeError})"
                    : "previously provisioned TPM key is missing";
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"Previously provisioned TPM device identity key cannot be used ({detail}); refusing downgrade to Software CNG.");
                return false;
            }

            // Step 2: Check whether a Software CNG machine key already exists.
            var softwareProbe = ProbeKeyExists(SoftwareKeyStorageProviderName, isTpm: false, out var softwareProbeError);
            if (softwareProbe == ProbeOutcome.KeyExists)
            {
                if (persisted is not null && persisted.Backend != DeviceKeyStorageBackend.WindowsCngMachine)
                {
                    key = null;
                    status = RecordFailure(
                        DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                        $"Found Software CNG device identity key, but persisted provider state expects '{persisted.ProviderName}'.");
                    return false;
                }

                return TryOpenExistingAndCache(
                    SoftwareKeyStorageProviderName,
                    DeviceKeyStorageBackend.WindowsCngMachine,
                    isHardwareBacked: false,
                    persisted,
                    out key,
                    out status);
            }

            // If this install previously provisioned a Software CNG key, fail closed rather than rotating.
            if (persisted is not null && persisted.Backend == DeviceKeyStorageBackend.WindowsCngMachine)
            {
                key = null;
                var detail = softwareProbe == ProbeOutcome.KeyAbsent
                    ? "previously provisioned Software CNG key is missing"
                    : $"Software CNG provider probe failed ({softwareProbeError})";
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"Previously provisioned Software CNG device identity key cannot be used ({detail}); refusing silent key rotation.");
                return false;
            }

            // Step 3: Neither key exists yet and no prior provider was recorded. Prefer TPM when available.
            if (tpmProbe == ProbeOutcome.KeyAbsent)
            {
                if (TryCreateAndCache(
                    PlatformCryptoProviderName,
                    DeviceKeyStorageBackend.WindowsTpm,
                    isHardwareBacked: true,
                    allowFallbackOnUnsupportedCreateError: true,
                    out key,
                    out status,
                    out var shouldFailClosed))
                {
                    return true;
                }

                if (shouldFailClosed)
                    return false;

                _log($"[assist-identity] TPM provider reported unsupported during key creation ({status.Reason}); attempting Software CNG machine key store.");
            }
            else
            {
                _log($"[assist-identity] TPM provider absent or unsupported ({tpmProbeError}); attempting Software CNG machine key store.");
            }

            // Step 4: TPM is genuinely absent or unsupported and no prior TPM key existed.
            // Create in Software CNG machine key storage provider.
            if (softwareProbe != ProbeOutcome.KeyAbsent)
            {
                key = null;
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"Neither TPM nor Software CNG key storage provider is available: {softwareProbeError}");
                return false;
            }

            return TryCreateAndCache(
                SoftwareKeyStorageProviderName,
                DeviceKeyStorageBackend.WindowsCngMachine,
                isHardwareBacked: false,
                allowFallbackOnUnsupportedCreateError: false,
                out key,
                out status,
                out _);
        }
    }

    public IReadOnlyCollection<string> PreviousKeyFingerprintsHex
    {
        get
        {
            lock (_gate)
            {
                return TryLoadPersistedProviderState(out var state, out _) && state is not null
                    ? state.PreviousFingerprintsHex
                    : Array.Empty<string>();
            }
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

    private ProbeOutcome ProbeKeyExists(string providerName, bool isTpm, out string? error)
    {
        error = null;
        try
        {
            return _backend.KeyExists(_keyName, providerName)
                ? ProbeOutcome.KeyExists
                : ProbeOutcome.KeyAbsent;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            error = FormatCryptoError(ex);
            if (isTpm && IsTpmAbsentOrUnsupportedError(ex))
                return ProbeOutcome.ProviderAbsentOrUnsupported;
            return ProbeOutcome.Error;
        }
    }

    private bool TryOpenExistingAndCache(
        string expectedProviderName,
        DeviceKeyStorageBackend backend,
        bool isHardwareBacked,
        PersistedProviderState? persisted,
        out IDeviceIdentityKey? key,
        out DeviceKeyCapabilityStatus status)
    {
        key = null;
        try
        {
            using var handle = _backend.OpenKey(_keyName, expectedProviderName);
            if (!VerifyKeyCompliance(handle, expectedProviderName, out var complianceError))
            {
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Existing {expectedProviderName} device identity key failed security check: {complianceError}");
                return false;
            }

            var wrapped = handle.WrapVerified(backend, expectedProviderName, isHardwareBacked);
            if (persisted is not null &&
                !string.Equals(wrapped.FingerprintHex, persisted.FingerprintHex, StringComparison.Ordinal))
            {
                wrapped.DisposeOwned();
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Existing {expectedProviderName} device identity key fingerprint does not match persisted provider state.");
                return false;
            }

            if (persisted is null && !TryPersistProviderState(backend, expectedProviderName, wrapped.FingerprintHex, out var persistError))
            {
                wrapped.DisposeOwned();
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    $"Failed to record chosen device identity key provider: {persistError}");
                return false;
            }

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
                $"Failed to open existing {expectedProviderName} device identity key: {FormatCryptoError(ex)}");
            return false;
        }
    }

    private bool TryCreateAndCache(
        string expectedProviderName,
        DeviceKeyStorageBackend backend,
        bool isHardwareBacked,
        bool allowFallbackOnUnsupportedCreateError,
        out IDeviceIdentityKey? key,
        out DeviceKeyCapabilityStatus status,
        out bool shouldFailClosed)
    {
        key = null;
        shouldFailClosed = true;

        ICngKeyHandle? created = null;
        try
        {
            var sdBytes = BuildSystemOnlySecurityDescriptorBytes();
            created = _backend.CreateKey(_keyName, expectedProviderName, sdBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            var canFallback = allowFallbackOnUnsupportedCreateError && IsTpmAbsentOrUnsupportedError(ex);
            shouldFailClosed = !canFallback;
            var reason = $"Failed to create {expectedProviderName} device identity key: {FormatCryptoError(ex)}";

            if (shouldFailClosed)
            {
                status = RecordFailure(DeviceKeyCapabilityState.UnavailableKeyStoreError, reason);
            }
            else
            {
                status = new DeviceKeyCapabilityStatus(
                    DeviceKeyCapabilityState.UnavailableKeyStoreError,
                    Backend: null,
                    ProviderName: null,
                    IsHardwareBacked: false,
                    IsExportable: false,
                    Reason: reason);
            }
            return false;
        }

        // Once the key is created, any verification or state-persistence failure fails closed.
        shouldFailClosed = true;
        using (created)
        {
            try
            {
                if (!VerifyKeyCompliance(created, expectedProviderName, out var complianceError))
                {
                    TryDeleteNonCompliantKey(created, expectedProviderName);
                    status = RecordFailure(
                        DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                        $"Newly created {expectedProviderName} device identity key failed security check: {complianceError}");
                    return false;
                }

                var wrapped = created.WrapVerified(backend, expectedProviderName, isHardwareBacked);
                if (!TryPersistProviderState(backend, expectedProviderName, wrapped.FingerprintHex, out var persistError))
                {
                    wrapped.DisposeOwned();
                    TryDeleteNonCompliantKey(created, expectedProviderName);
                    status = RecordFailure(
                        DeviceKeyCapabilityState.UnavailableKeyStoreError,
                        $"Failed to record chosen device identity key provider: {persistError}");
                    return false;
                }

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
                TryDeleteNonCompliantKey(created, expectedProviderName);
                status = RecordFailure(
                    DeviceKeyCapabilityState.UnavailableSecurityCheckFailed,
                    $"Newly created {expectedProviderName} device identity key failed validation: {FormatCryptoError(ex)}");
                return false;
            }
        }
    }

    private void TryDeleteNonCompliantKey(ICngKeyHandle handle, string providerName)
    {
        try
        {
            handle.Delete();
        }
        catch (Exception ex)
        {
            _log($"[assist-identity] Failed to delete non-compliant {providerName} key '{_keyName}': {ex.Message}");
        }
    }

    private bool TryLoadPersistedProviderState(out PersistedProviderState? state, out string? error)
    {
        state = null;
        error = null;
        if (!File.Exists(_stateFilePath))
            return true;

        try
        {
            var bytes = File.ReadAllBytes(_stateFilePath);
            if (!StrictJsonReader.ValidateStructure(bytes, out var jsonError))
            {
                error = $"Invalid provider state JSON: {jsonError}";
                return false;
            }
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Provider state JSON root must be an object.";
                return false;
            }

            if (!doc.RootElement.TryGetProperty("backend", out var backendEl) || backendEl.ValueKind != JsonValueKind.String ||
                !doc.RootElement.TryGetProperty("provider_name", out var providerEl) || providerEl.ValueKind != JsonValueKind.String ||
                !doc.RootElement.TryGetProperty("fingerprint_hex", out var fpEl) || fpEl.ValueKind != JsonValueKind.String)
            {
                error = "Provider state JSON is missing required fields.";
                return false;
            }

            var backendStr = backendEl.GetString();
            var providerName = providerEl.GetString()!;
            var fingerprintHex = fpEl.GetString()!;

            DeviceKeyStorageBackend backend;
            string expectedProvider;
            if (string.Equals(backendStr, BackendValueTpm, StringComparison.Ordinal))
            {
                backend = DeviceKeyStorageBackend.WindowsTpm;
                expectedProvider = PlatformCryptoProviderName;
            }
            else if (string.Equals(backendStr, BackendValueCngMachine, StringComparison.Ordinal))
            {
                backend = DeviceKeyStorageBackend.WindowsCngMachine;
                expectedProvider = SoftwareKeyStorageProviderName;
            }
            else
            {
                error = $"Unknown persisted backend '{backendStr}'.";
                return false;
            }

            if (!string.Equals(providerName, expectedProvider, StringComparison.Ordinal))
            {
                error = $"Persisted provider_name '{providerName}' does not match backend '{backendStr}'.";
                return false;
            }

            if (!StrictJsonReader.IsLowercaseHex(fingerprintHex, 64))
            {
                error = "Persisted fingerprint_hex must be 64 lowercase hex characters.";
                return false;
            }

            var previous = new List<string>();
            if (doc.RootElement.TryGetProperty("previous_fingerprints_hex", out var prevEl))
            {
                if (prevEl.ValueKind != JsonValueKind.Array)
                {
                    error = "Persisted previous_fingerprints_hex must be an array.";
                    return false;
                }
                foreach (var item in prevEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } prevHex
                        || !StrictJsonReader.IsLowercaseHex(prevHex, 64))
                    {
                        error = "Persisted previous_fingerprints_hex entries must be 64 lowercase hex characters.";
                        return false;
                    }
                    previous.Add(prevHex);
                }
            }

            state = new PersistedProviderState(backend, providerName, fingerprintHex, previous);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool TryPersistProviderState(
        DeviceKeyStorageBackend backend,
        string providerName,
        string fingerprintHex,
        out string? error)
    {
        try
        {
            // Carry every earlier fingerprint forward, and record the one being replaced, before this write
            // overwrites it. A state file that cannot be read stops the write rather than dropping history.
            if (!TryLoadPersistedProviderState(out var prior, out var priorError))
            {
                error = priorError;
                return false;
            }
            var previous = new List<string>(prior?.PreviousFingerprintsHex ?? []);
            if (prior is not null
                && !string.Equals(prior.FingerprintHex, fingerprintHex, StringComparison.Ordinal)
                && !previous.Contains(prior.FingerprintHex))
            {
                previous.Add(prior.FingerprintHex);
            }

            var dir = Path.GetDirectoryName(_stateFilePath)!;
            System.IO.Directory.CreateDirectory(dir);
            NexusDataPaths.CreateRestrictedDirectory(dir, failClosed: true);

            var backendValue = backend switch
            {
                DeviceKeyStorageBackend.WindowsTpm => BackendValueTpm,
                DeviceKeyStorageBackend.WindowsCngMachine => BackendValueCngMachine,
                _ => throw new ArgumentOutOfRangeException(nameof(backend)),
            };

            using var ms = new MemoryStream(256);
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("backend", backendValue);
                writer.WriteString("provider_name", providerName);
                writer.WriteString("fingerprint_hex", fingerprintHex);
                writer.WriteStartArray("previous_fingerprints_hex");
                foreach (var old in previous)
                    writer.WriteStringValue(old);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            var tmpPath = AtomicJsonFile.TempPathFor(_stateFilePath);
            NexusDataPaths.CreateRestricted(tmpPath, failClosed: true);
            AtomicJsonFile.Write(_stateFilePath, ms.ToArray(), keepBackup: false, flushToDisk: true, restrictToOwner: true);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string FormatCryptoError(Exception ex) =>
        ex is CryptographicException cryptoEx
            ? $"{cryptoEx.Message} (HRESULT 0x{cryptoEx.HResult:X8})"
            : ex.Message;

    private static WindowsDeviceIdentityKey WrapVerifiedCngKey(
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

    internal static byte[] BuildSystemOnlySecurityDescriptorBytes()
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

    internal static bool VerifyKeyCompliance(ICngKeyHandle handle, string expectedProviderName, out string? error)
    {
        if (string.IsNullOrEmpty(handle.ProviderName) ||
            !string.Equals(handle.ProviderName, expectedProviderName, StringComparison.Ordinal))
        {
            error = $"Unexpected CNG provider '{handle.ProviderName ?? "<null>"}' (expected '{expectedProviderName}').";
            return false;
        }

        if (!handle.IsMachineKey)
        {
            error = "Device identity key is not a machine-scope CNG key.";
            return false;
        }

        if (handle.ExportPolicy != CngExportPolicies.None)
        {
            error = $"Device identity key export policy is '{handle.ExportPolicy}' (must be None).";
            return false;
        }

        if (handle.KeyUsage != CngKeyUsages.Signing)
        {
            error = $"Device identity key usage is '{handle.KeyUsage}' (must be Signing only).";
            return false;
        }

        // Query OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION together first.
        // If a KSP does not support the combined flag, fall back to querying Owner and DACL
        // separately and verify both.
        if (handle.TryGetSecurityDescriptor(OwnerAndDaclSecurityInformation, out var combinedSdBytes, out _)
            && combinedSdBytes is { Length: > 0 })
        {
            return VerifySystemOnlySecurityDescriptor(combinedSdBytes, out error);
        }

        if (!handle.TryGetSecurityDescriptor(OwnerSecurityInformation, out var ownerSdBytes, out var ownerError)
            || ownerSdBytes is null || ownerSdBytes.Length == 0)
        {
            error = ownerError ?? "Unable to read device identity key security descriptor owner.";
            return false;
        }

        if (!VerifySystemOnlyOwner(ownerSdBytes, out error))
            return false;

        if (!handle.TryGetSecurityDescriptor(DaclSecurityInformation, out var daclSdBytes, out var daclError)
            || daclSdBytes is null || daclSdBytes.Length == 0)
        {
            error = daclError ?? "Unable to read device identity key security descriptor DACL.";
            return false;
        }

        return VerifySystemOnlyDacl(daclSdBytes, out error);
    }

    internal static bool VerifySystemOnlySecurityDescriptor(byte[] sdBytes, out string? error)
    {
        if (!TryParseSecurityDescriptor(sdBytes, out var sd, out error) || sd is null)
            return false;

        if (!VerifyOwner(sd, out error))
            return false;

        return VerifyDacl(sd, out error);
    }

    internal static bool VerifySystemOnlyOwner(byte[] sdBytes, out string? error)
    {
        if (!TryParseSecurityDescriptor(sdBytes, out var sd, out error) || sd is null)
            return false;

        return VerifyOwner(sd, out error);
    }

    internal static bool VerifySystemOnlyDacl(byte[] sdBytes, out string? error)
    {
        if (!TryParseSecurityDescriptor(sdBytes, out var sd, out error) || sd is null)
            return false;

        return VerifyDacl(sd, out error);
    }

    private static bool TryParseSecurityDescriptor(byte[] sdBytes, out CommonSecurityDescriptor? sd, out string? error)
    {
        sd = null;
        if (sdBytes is null || sdBytes.Length == 0)
        {
            error = "Device identity key security descriptor is empty.";
            return false;
        }

        try
        {
            sd = new CommonSecurityDescriptor(isContainer: false, isDS: false, sdBytes, offset: 0);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid security descriptor binary form: {ex.Message}";
            return false;
        }
    }

    private static bool VerifyOwner(CommonSecurityDescriptor sd, out string? error)
    {
        if (sd.Owner is not SecurityIdentifier ownerSid)
        {
            error = "Key security descriptor has no owner SID.";
            return false;
        }

        if (!ownerSid.IsWellKnown(WellKnownSidType.LocalSystemSid))
        {
            error = $"Key security descriptor owner is non-SYSTEM principal '{ownerSid.Value}'.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool VerifyDacl(CommonSecurityDescriptor sd, out string? error)
    {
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

    private enum ProbeOutcome
    {
        KeyExists,
        KeyAbsent,
        ProviderAbsentOrUnsupported,
        Error,
    }

    private sealed record PersistedProviderState(
        DeviceKeyStorageBackend Backend,
        string ProviderName,
        string FingerprintHex,
        IReadOnlyList<string> PreviousFingerprintsHex);

    internal interface IOwnedDeviceIdentityKey : IDeviceIdentityKey
    {
        void DisposeOwned();
    }

    internal interface ICngKeyHandle : IDisposable
    {
        string? ProviderName { get; }
        bool IsMachineKey { get; }
        CngExportPolicies ExportPolicy { get; }
        CngKeyUsages KeyUsage { get; }
        bool TryGetSecurityDescriptor(CngPropertyOptions options, out byte[]? bytes, out string? error);
        IOwnedDeviceIdentityKey WrapVerified(DeviceKeyStorageBackend backend, string providerName, bool isHardwareBacked);
        void Delete();
    }

    internal interface ICngKeyStoreBackend
    {
        bool KeyExists(string keyName, string providerName);
        ICngKeyHandle OpenKey(string keyName, string providerName);
        ICngKeyHandle CreateKey(string keyName, string providerName, byte[] securityDescriptorBytes);
    }

    private sealed class RealCngKeyStoreBackend : ICngKeyStoreBackend
    {
        public static readonly RealCngKeyStoreBackend Instance = new();

        public bool KeyExists(string keyName, string providerName) =>
            CngKey.Exists(keyName, ResolveProvider(providerName), CngKeyOpenOptions.MachineKey);

        public ICngKeyHandle OpenKey(string keyName, string providerName) =>
            new RealCngKeyHandle(CngKey.Open(keyName, ResolveProvider(providerName), CngKeyOpenOptions.MachineKey));

        public ICngKeyHandle CreateKey(string keyName, string providerName, byte[] securityDescriptorBytes)
        {
            var creationParams = new CngKeyCreationParameters
            {
                Provider = ResolveProvider(providerName),
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Signing,
            };
            creationParams.Parameters.Add(new CngProperty(
                SecurityDescriptorPropertyName,
                securityDescriptorBytes,
                // Owner too: without it the key takes the creator's default owner, which for
                // the LocalSystem service token is BUILTIN\Administrators, and VerifyOwner fails.
                CngPropertyOptions.Persist | OwnerAndDaclSecurityInformation));

            return new RealCngKeyHandle(CngKey.Create(CngAlgorithm.ECDsaP256, keyName, creationParams));
        }

        private static CngProvider ResolveProvider(string providerName) =>
            string.Equals(providerName, SoftwareKeyStorageProviderName, StringComparison.Ordinal)
                ? CngProvider.MicrosoftSoftwareKeyStorageProvider
                : new CngProvider(providerName);
    }

    private sealed class RealCngKeyHandle : ICngKeyHandle
    {
        private readonly CngKey _key;
        private bool _deletedOrDisposed;

        public RealCngKeyHandle(CngKey key) => _key = key;

        public string? ProviderName => _key.Provider?.Provider;
        public bool IsMachineKey => _key.IsMachineKey;
        public CngExportPolicies ExportPolicy => _key.ExportPolicy;
        public CngKeyUsages KeyUsage => _key.KeyUsage;

        public bool TryGetSecurityDescriptor(CngPropertyOptions options, out byte[]? bytes, out string? error)
        {
            bytes = null;
            error = null;
            try
            {
                if (!_key.HasProperty(SecurityDescriptorPropertyName, options))
                {
                    error = "Device identity key is missing a persisted security descriptor.";
                    return false;
                }

                var prop = _key.GetProperty(SecurityDescriptorPropertyName, options);
                bytes = prop.GetValue();
                if (bytes is null || bytes.Length == 0)
                {
                    error = "Device identity key security descriptor is empty.";
                    return false;
                }

                return true;
            }
            catch (CryptographicException ex)
            {
                error = $"Unable to read device identity key security descriptor: {ex.Message}";
                return false;
            }
        }

        public IOwnedDeviceIdentityKey WrapVerified(DeviceKeyStorageBackend backend, string providerName, bool isHardwareBacked) =>
            WrapVerifiedCngKey(_key, backend, providerName, isHardwareBacked);

        public void Delete()
        {
            if (_deletedOrDisposed)
                return;
            _deletedOrDisposed = true;
            _key.Delete();
        }

        public void Dispose()
        {
            if (_deletedOrDisposed)
                return;
            _deletedOrDisposed = true;
            _key.Dispose();
        }
    }

    private sealed class WindowsDeviceIdentityKey : IOwnedDeviceIdentityKey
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
            if (!AssistPublicKey.IsValidCanonicalP256Spki(_spkiDer))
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

        public void DisposeOwned()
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
