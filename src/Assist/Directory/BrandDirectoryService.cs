using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Directory;

public interface IBrandDirectoryService
{
    bool HasPinnedRootKeys { get; }
    ulong PinnedMinVersion { get; }
    ulong HighWaterVersion { get; }
    bool IsPersistedStateCorrupt { get; }

    BrandDirectoryUpdateResult ApplySignedDirectory(ReadOnlySpan<byte> envelopeBytes, long trustedNowUnixSeconds);

    bool TryGetActiveDirectory(long trustedNowUnixSeconds, out BrandDirectory? directory, out BrandDirectoryFailure failure);

    bool TryGetActiveApiKeySet(long trustedNowUnixSeconds, out PinnedKeySet? apiKeys, out BrandDirectoryFailure failure);

    EnvelopeVerificationResult VerifyApiEnvelope(
        ReadOnlySpan<byte> envelopeBytes,
        string expectedDomainSeparator,
        string requiredPurpose,
        long trustedNowUnixSeconds);

    bool TryFindActiveBrandForApp(string appId, long trustedNowUnixSeconds, out BrandEntry? brand, out BrandDirectoryFailure failure);

    bool IsAllowedRelayUrl(string? relayUrl, long trustedNowUnixSeconds);
}

/// <summary>
/// Manages verification, anti-rollback persistence, freshness/expiry enforcement, and K_api delegation
/// for the offline-signed Nexus Assist brand directory (Spec Section 6.1).
/// Fails closed whenever the directory is absent, expired, invalid, rolled back, or kill-switched.
/// </summary>
public sealed class BrandDirectoryService : IBrandDirectoryService
{
    private readonly object _gate = new();
    private readonly PinnedKeySet _directoryRootKeys;
    private readonly IReadOnlyList<PinnedKeyEntry> _bootstrapApiKeys;
    private readonly string _stateFilePath;
    private readonly Action<string> _log;
    private readonly Func<long> _bootNowUnixSeconds;

    private ulong _persistedVersion;
    private byte[]? _persistedPayloadSha256;
    private BrandDirectory? _current;
    private bool _persistedStateCorrupt;
    private bool _stateReadFailed;

    public bool HasPinnedRootKeys => _directoryRootKeys.Count > 0;

    public ulong PinnedMinVersion { get; }

    public bool IsPersistedStateCorrupt
    {
        get
        {
            lock (_gate)
            {
                RetryUnreadableStateLocked();
                return _persistedStateCorrupt;
            }
        }
    }

    public ulong HighWaterVersion
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(PinnedMinVersion, _persistedVersion);
            }
        }
    }

    /// <summary>
    /// Creates a production-default BrandDirectoryService rooted under the protected Nexus data root.
    /// Defaults to an empty K_dir keyset (fail closed) until offline root keys are provisioned.
    /// </summary>
    public BrandDirectoryService(
        PinnedKeySet? directoryRootKeys = null,
        ulong pinnedMinVersion = 1,
        IReadOnlyList<PinnedKeyEntry>? bootstrapApiKeys = null,
        string? protectedDataRoot = null,
        Action<string>? log = null,
        Func<long>? bootNowUnixSeconds = null)
    {
        _bootNowUnixSeconds = bootNowUnixSeconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (pinnedMinVersion == 0)
            throw new ArgumentOutOfRangeException(nameof(pinnedMinVersion), "pinnedMinVersion must be >= 1.");

        _directoryRootKeys = directoryRootKeys ?? PinnedKeySet.Empty;
        foreach (var dirKid in _directoryRootKeys.Kids)
        {
            if (!PinnedKeyEntry.IsValidDirectoryKid(dirKid))
                throw new ArgumentException($"Invalid K_dir keyring kid '{dirKid}'.", nameof(directoryRootKeys));
        }
        PinnedMinVersion = pinnedMinVersion;
        _bootstrapApiKeys = ValidateBootstrapApiKeys(bootstrapApiKeys);
        _log = log ?? (msg => Console.Error.WriteLine(msg));

        var root = string.IsNullOrWhiteSpace(protectedDataRoot)
            ? NexusDataPaths.NexusRoot()
            : Path.GetFullPath(protectedDataRoot);
        var assistDir = Path.Combine(root, "assist");
        _stateFilePath = Path.Combine(assistDir, "brand-directory-state.json");

        LoadPersistedState();
    }

    public BrandDirectoryUpdateResult ApplySignedDirectory(ReadOnlySpan<byte> envelopeBytes, long trustedNowUnixSeconds)
    {
        // Step 1: Verify exact wire bounds, kid lookup in pinned K_dir keyset, and ECDSA signature
        // BEFORE parsing payload JSON (Spec Section 3.3 Rule 1 & 2).
        var envResult = SignedEnvelope.Verify(
            envelopeBytes,
            AssistDomainSeparators.BrandDirectory,
            AssistKeyPurposes.BrandDirectory,
            _directoryRootKeys,
            trustedNowUnixSeconds);

        if (!envResult.IsValid || envResult.Envelope is not { } verified)
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.InvalidEnvelope,
                envResult.Error ?? "Brand directory envelope verification failed.");
        }

        if (!PinnedKeyEntry.IsValidDirectoryKid(verified.Kid))
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.InvalidEnvelope,
                $"Brand directory signing kid '{verified.Kid}' is invalid.");
        }

        // Step 2: Strict JSON parsing and schema validation (Spec Section 3.3 Rule 3 and Section 6.1).
        if (!BrandDirectoryParser.TryParse(
            verified.Payload.Span,
            verified.PayloadSha256,
            verified.Kid,
            out var parsed,
            out var parseFailure,
            out var parseError) || parsed is null)
        {
            return BrandDirectoryUpdateResult.Fail(parseFailure, parseError ?? "Brand directory schema invalid.");
        }

        // Step 3: Freshness and expiry rules (Spec Section 6.1).
        long maxIssuedAt;
        try
        {
            maxIssuedAt = checked(trustedNowUnixSeconds + BrandDirectory.IssuedAtFutureSkewSeconds);
        }
        catch (OverflowException)
        {
            return BrandDirectoryUpdateResult.Fail(BrandDirectoryFailure.NotYetValid, "Trusted clock overflow.");
        }

        if (parsed.IssuedAtUnixSeconds > maxIssuedAt)
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.NotYetValid,
                $"Directory issued_at ({parsed.IssuedAtUnixSeconds}) exceeds trusted_now + {BrandDirectory.IssuedAtFutureSkewSeconds}.");
        }

        if (parsed.ExpiresAtUnixSeconds <= trustedNowUnixSeconds)
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.Expired,
                $"Directory expired at {parsed.ExpiresAtUnixSeconds} (trusted_now = {trustedNowUnixSeconds}).");
        }

        // Step 4: Monotonic floor, anti-rollback, same-version digest check, and atomic persistence.
        lock (_gate)
        {
            RetryUnreadableStateLocked();
            if (_persistedStateCorrupt)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.PersistenceFailed,
                    "Persisted brand directory anti-rollback state is corrupt; refusing directory updates (fail closed).");
            }

            if (parsed.Version < PinnedMinVersion)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.VersionBelowFloor,
                    $"Directory version {parsed.Version} is below pinned_min_version {PinnedMinVersion}.");
            }

            if (parsed.Version < _persistedVersion)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.VersionRollback,
                    $"Directory version {parsed.Version} is below persisted version {_persistedVersion}.");
            }

            if (parsed.Version == _persistedVersion &&
                _persistedPayloadSha256 is not null &&
                !CryptographicOperations.FixedTimeEquals(_persistedPayloadSha256, parsed.PayloadSha256))
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.SameVersionDigestConflict,
                    $"Directory version {parsed.Version} has a conflicting payload digest.");
            }

            if (!TryPersistState(parsed.Version, parsed.PayloadSha256, envelopeBytes, out var persistError))
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.PersistenceFailed,
                    persistError ?? "Failed to persist brand directory state.");
            }

            _persistedVersion = parsed.Version;
            _persistedPayloadSha256 = parsed.PayloadSha256;
            _current = parsed;
            return BrandDirectoryUpdateResult.Ok(parsed);
        }
    }

    public bool TryGetActiveDirectory(
        long trustedNowUnixSeconds,
        out BrandDirectory? directory,
        out BrandDirectoryFailure failure)
    {
        lock (_gate)
        {
            RetryUnreadableStateLocked();
            if (_persistedStateCorrupt)
            {
                directory = null;
                failure = BrandDirectoryFailure.PersistenceFailed;
                return false;
            }

            if (_current is null)
            {
                directory = null;
                failure = BrandDirectoryFailure.MissingDirectory;
                return false;
            }

            if (_current.Version < Math.Max(PinnedMinVersion, _persistedVersion))
            {
                directory = null;
                failure = BrandDirectoryFailure.VersionRollback;
                return false;
            }

            long maxIssuedAt;
            try
            {
                maxIssuedAt = checked(trustedNowUnixSeconds + BrandDirectory.IssuedAtFutureSkewSeconds);
            }
            catch (OverflowException)
            {
                directory = null;
                failure = BrandDirectoryFailure.NotYetValid;
                return false;
            }

            if (_current.IssuedAtUnixSeconds > maxIssuedAt)
            {
                directory = null;
                failure = BrandDirectoryFailure.NotYetValid;
                return false;
            }

            if (_current.ExpiresAtUnixSeconds <= trustedNowUnixSeconds)
            {
                directory = null;
                failure = BrandDirectoryFailure.Expired;
                return false;
            }

            if (_current.GlobalKillSwitch)
            {
                directory = null;
                failure = BrandDirectoryFailure.GlobalKillSwitchActive;
                return false;
            }

            directory = _current;
            failure = BrandDirectoryFailure.None;
            return true;
        }
    }

    public bool TryGetActiveApiKeySet(
        long trustedNowUnixSeconds,
        out PinnedKeySet? apiKeys,
        out BrandDirectoryFailure failure)
    {
        if (!TryGetActiveDirectory(trustedNowUnixSeconds, out var dir, out failure) || dir is null)
        {
            apiKeys = null;
            return false;
        }

        // Merge directory-delegated api_keys with bootstrap pins (directory entries take precedence
        // if a kid appears in both; revoked_api_kids overrides both).
        var merged = new Dictionary<string, PinnedKeyEntry>(StringComparer.Ordinal);
        for (var i = 0; i < _bootstrapApiKeys.Count; i++)
        {
            merged[_bootstrapApiKeys[i].Kid] = _bootstrapApiKeys[i];
        }

        for (var i = 0; i < dir.ApiKeys.Count; i++)
        {
            merged[dir.ApiKeys[i].Kid] = dir.ApiKeys[i];
        }

        apiKeys = new PinnedKeySet(merged.Values, dir.RevokedApiKids);
        failure = BrandDirectoryFailure.None;
        return true;
    }

    public EnvelopeVerificationResult VerifyApiEnvelope(
        ReadOnlySpan<byte> envelopeBytes,
        string expectedDomainSeparator,
        string requiredPurpose,
        long trustedNowUnixSeconds)
    {
        if (!TryGetActiveApiKeySet(trustedNowUnixSeconds, out var apiKeys, out var dirFailure) || apiKeys is null)
        {
            return EnvelopeVerificationResult.Fail(
                EnvelopeVerificationFailure.UnknownKid,
                $"Cannot verify API envelope: brand directory unavailable ({dirFailure}).");
        }

        return SignedEnvelope.Verify(
            envelopeBytes,
            expectedDomainSeparator,
            requiredPurpose,
            apiKeys,
            trustedNowUnixSeconds);
    }

    public bool TryFindActiveBrandForApp(
        string appId,
        long trustedNowUnixSeconds,
        out BrandEntry? brand,
        out BrandDirectoryFailure failure)
    {
        brand = null;
        if (!TryGetActiveDirectory(trustedNowUnixSeconds, out var dir, out failure) || dir is null)
            return false;

        var candidate = dir.FindBrandByEntryPointAppId(appId);
        if (candidate is null)
        {
            failure = BrandDirectoryFailure.BrandNotFound;
            return false;
        }

        if (candidate.Status != BrandStatus.Active)
        {
            failure = BrandDirectoryFailure.BrandSuspended;
            return false;
        }

        brand = candidate;
        failure = BrandDirectoryFailure.None;
        return true;
    }

    public bool IsAllowedRelayUrl(string? relayUrl, long trustedNowUnixSeconds)
    {
        if (!TryGetActiveDirectory(trustedNowUnixSeconds, out var dir, out _) || dir is null)
            return false;

        return dir.IsAllowedRelayUrl(relayUrl);
    }

    private static IReadOnlyList<PinnedKeyEntry> ValidateBootstrapApiKeys(IReadOnlyList<PinnedKeyEntry>? bootstrapApiKeys)
    {
        if (bootstrapApiKeys is null || bootstrapApiKeys.Count == 0)
            return Array.Empty<PinnedKeyEntry>();

        var seenKids = new HashSet<string>(StringComparer.Ordinal);
        var copy = new PinnedKeyEntry[bootstrapApiKeys.Count];
        for (var i = 0; i < bootstrapApiKeys.Count; i++)
        {
            var entry = bootstrapApiKeys[i]
                ?? throw new ArgumentException("bootstrapApiKeys must not contain null entries.", nameof(bootstrapApiKeys));
            if (!seenKids.Add(entry.Kid))
                throw new ArgumentException($"Duplicate bootstrap API key kid '{entry.Kid}'.", nameof(bootstrapApiKeys));

            foreach (var purpose in entry.Purposes)
            {
                if (!AssistKeyPurposes.IsValidApiKeyPurpose(purpose))
                {
                    throw new ArgumentException(
                        $"Unsupported bootstrap API key purpose '{purpose}' for kid '{entry.Kid}'.",
                        nameof(bootstrapApiKeys));
                }
            }

            copy[i] = entry;
        }

        return copy;
    }

    private void RetryUnreadableStateLocked()
    {
        if (!_stateReadFailed)
            return;
        _persistedStateCorrupt = false;
        _stateReadFailed = false;
        LoadPersistedState();
    }

    private void LoadPersistedState()
    {
        if (!File.Exists(_stateFilePath))
            return;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(_stateFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a parse or structure failure may drop the anti-rollback floor. A file that cannot be read right
            // now (locked, permissions) may be perfectly valid, so fail closed, keep it in place, and retry later.
            _persistedStateCorrupt = true;
            _stateReadFailed = true;
            _log($"[assist-directory] Persisted directory state '{_stateFilePath}' could not be read ({ex.Message}); failing closed and retrying later.");
            return;
        }

        try
        {
            if (!StrictJsonReader.ValidateStructure(bytes, out var jsonError))
            {
                MarkPersistedStateCorrupt($"Invalid JSON structure: {jsonError}");
                return;
            }

            var reader = new Utf8JsonReader(bytes, StrictJsonReader.StrictOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                MarkPersistedStateCorrupt("Root JSON value is not an object.");
                return;
            }

            ulong? version = null;
            string? digestHex = null;
            string? envelopeB64 = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    MarkPersistedStateCorrupt("Unexpected token in persisted state object.");
                    return;
                }

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    MarkPersistedStateCorrupt($"Unexpected end of JSON reading '{prop}'.");
                    return;
                }

                switch (prop)
                {
                    case "version":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var v) || v == 0)
                        {
                            MarkPersistedStateCorrupt("Persisted version is missing or invalid.");
                            return;
                        }
                        version = v;
                        break;
                    case "payload_sha256":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            MarkPersistedStateCorrupt("Persisted payload_sha256 must be a string.");
                            return;
                        }
                        digestHex = reader.GetString();
                        break;
                    case "envelope_b64":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            MarkPersistedStateCorrupt("Persisted envelope_b64 must be a string.");
                            return;
                        }
                        envelopeB64 = reader.GetString();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (version is > 0 && StrictJsonReader.IsLowercaseHex(digestHex, 64))
            {
                _persistedVersion = version.Value;
                _persistedPayloadSha256 = Convert.FromHexString(digestHex!);
                TryReloadPersistedDirectory(envelopeB64);
            }
            else
            {
                MarkPersistedStateCorrupt("Persisted state is missing valid version or payload_sha256.");
            }
        }
        catch (Exception ex)
        {
            MarkPersistedStateCorrupt($"Failed to read or parse persisted state: {ex.Message}");
        }
    }

    /// <summary>
    /// Restores the last verified directory at boot so Remote Assist does not wait for a fetch. The envelope is verified
    /// again against the pinned K_dir keys and must match the persisted version and digest; anything else is ignored
    /// (the version floor stays and the next fetch replaces it). Expiry and freshness are enforced at use with the trusted clock.
    /// </summary>
    private void TryReloadPersistedDirectory(string? envelopeB64)
    {
        if (string.IsNullOrEmpty(envelopeB64) || _persistedPayloadSha256 is null)
            return;
        try
        {
            var envelope = Convert.FromBase64String(envelopeB64);
            var verified = SignedEnvelope.Verify(
                envelope,
                AssistDomainSeparators.BrandDirectory,
                AssistKeyPurposes.BrandDirectory,
                _directoryRootKeys,
                _bootNowUnixSeconds());
            if (!verified.IsValid || verified.Envelope is not { } ok
                || !CryptographicOperations.FixedTimeEquals(ok.PayloadSha256, _persistedPayloadSha256)
                || !BrandDirectoryParser.TryParse(ok.Payload.Span, ok.PayloadSha256, ok.Kid, out var parsed, out _, out _)
                || parsed is null
                || parsed.Version != _persistedVersion)
            {
                _log("[assist-directory] Persisted directory envelope did not verify at boot; waiting for a fresh fetch.");
                return;
            }
            _current = parsed;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            _log("[assist-directory] Persisted directory envelope is unreadable; waiting for a fresh fetch.");
        }
    }

    /// <summary>
    /// A corrupt state file is moved aside and forgotten so one bad write cannot disable Remote Assist for good: the
    /// version floor falls back to the pinned minimum and the next fetch re-establishes it. Only when the file cannot be
    /// moved does the store stay corrupt and fail closed.
    /// </summary>
    private void MarkPersistedStateCorrupt(string reason)
    {
        try
        {
            var aside = Path.ChangeExtension(_stateFilePath, ".corrupt");
            File.Move(_stateFilePath, aside, overwrite: true);
            _persistedVersion = 0;
            _persistedPayloadSha256 = null;
            _current = null;
            _log($"[assist-directory] Persisted directory state '{_stateFilePath}' was corrupt ({reason}); moved aside to '{aside}', refetching.");
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _persistedStateCorrupt = true;
            _log($"[assist-directory] SECURITY ERROR: Persisted anti-rollback state '{_stateFilePath}' is corrupt ({reason}) and could not be moved aside ({ex.Message}); failing closed.");
        }
    }

    private bool TryPersistState(ulong version, byte[] payloadSha256, ReadOnlySpan<byte> envelopeBytes, out string? error)
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath)!;
            if (OperatingSystem.IsWindows())
            {
                System.IO.Directory.CreateDirectory(dir);
                NexusDataPaths.CreateRestrictedDirectory(dir, failClosed: true);
            }
            else
            {
                const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                System.IO.Directory.CreateDirectory(dir, dirMode);
                File.SetUnixFileMode(dir, dirMode);
            }

            using var ms = new MemoryStream(256 + envelopeBytes.Length * 2);
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", version);
                writer.WriteString("payload_sha256", Convert.ToHexStringLower(payloadSha256));
                writer.WriteString("envelope_b64", Convert.ToBase64String(envelopeBytes));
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
            error = $"Failed to persist brand directory state: {ex.Message}";
            return false;
        }
    }
}
