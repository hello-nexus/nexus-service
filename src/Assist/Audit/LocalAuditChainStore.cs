using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Audit;

public interface ILocalAuditChainStore
{
    string AuditDirectoryPath { get; }

    /// <summary>
    /// True when chain verification or startup recovery detected a corrupt, tampered,
    /// or key-mismatched audit file. When true, new sessions fail closed.
    /// </summary>
    bool IsChainIntegrityCompromised { get; }

    /// <summary>
    /// Paths of audit files that failed integrity verification or recovery.
    /// </summary>
    IReadOnlyList<string> CompromisedSessionFiles { get; }

    /// <summary>
    /// Creates a new local audit session chain with a fresh UUID local_session_id and persists the genesis entry.
    /// Fails closed if the store has detected a broken audit chain.
    /// </summary>
    AuditSessionReceipt StartSession(
        string localSessionId,
        AuditEntryInput genesisEntry);

    /// <summary>
    /// Verifies the existing chain and device key, appends a canonical hash-chained entry to an open local session,
    /// signs a checkpoint if required (or if forceCheckpoint is true), and durably flushes to disk before returning.
    /// </summary>
    AuditEntry Append(
        string localSessionId,
        AuditEntryInput input,
        bool forceCheckpoint = false);

    /// <summary>
    /// Appends the terminal session_end entry with a mandatory K_dev-signed checkpoint,
    /// marks the session closed, and durably flushes to disk.
    /// </summary>
    AuditSessionReceipt FinalizeSession(
        string localSessionId,
        ulong timestampMonoMs,
        ulong timestampUtcMs,
        string sessionId,
        byte[]? transcriptHash,
        string endReason,
        uint grantEpoch = 0);

    /// <summary>
    /// Lists all parseable local audit session receipts stored on disk (newest first).
    /// </summary>
    IReadOnlyList<AuditSessionReceipt> ListSessions() => Array.Empty<AuditSessionReceipt>();

    /// <summary>
    /// Loads a stored session receipt from disk.
    /// </summary>
    AuditSessionReceipt? LoadSession(string localSessionId);

    /// <summary>
    /// Exports a self-contained UTF-8 JSON receipt for the specified local session.
    /// </summary>
    byte[] ExportReceiptJson(string localSessionId);

    /// <summary>
    /// Scans the audit directory for any unclosed session chains after an abrupt shutdown,
    /// verifies device key continuity, intact hash links, and existing checkpoints on the intact prefix,
    /// appends a session_abrupted entry + signed checkpoint, and marks closed.
    /// Corrupt, tampered, or key-mismatched files are reported and cause new sessions to fail closed.
    /// </summary>
    IReadOnlyList<string> RecoverUnclosedSessions(ulong timestampMonoMs, ulong timestampUtcMs);
}

/// <summary>
/// Append-only per-session local audit hash chain persisted in the protected data root
/// with K_dev-signed lifecycle checkpoints and flush-to-disk durability (Spec Section 7.5, PLAN.md 6.4).
/// </summary>
public sealed class LocalAuditChainStore : ILocalAuditChainStore
{
    private readonly object _gate = new();
    private readonly IDeviceIdentityKeyProvider _deviceKeyProvider;
    private readonly string _auditDir;
    private readonly Action<string> _log;
    private readonly List<string> _compromisedFiles = new();
    private bool _chainIntegrityCompromised;

    public string AuditDirectoryPath => _auditDir;

    public bool IsChainIntegrityCompromised
    {
        get
        {
            lock (_gate)
            {
                return _chainIntegrityCompromised;
            }
        }
    }

    public IReadOnlyList<string> CompromisedSessionFiles
    {
        get
        {
            lock (_gate)
            {
                return _compromisedFiles.ToArray();
            }
        }
    }

    public LocalAuditChainStore(
        IDeviceIdentityKeyProvider deviceKeyProvider,
        string? protectedDataRoot = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(deviceKeyProvider);
        _deviceKeyProvider = deviceKeyProvider;
        _log = log ?? (msg => Console.Error.WriteLine(msg));

        var root = string.IsNullOrWhiteSpace(protectedDataRoot)
            ? NexusDataPaths.NexusRoot()
            : Path.GetFullPath(protectedDataRoot);
        _auditDir = Path.Combine(root, "assist", "audit");
    }

    public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput genesisEntry)
    {
        ValidateLocalSessionId(localSessionId);
        ArgumentNullException.ThrowIfNull(genesisEntry);

        lock (_gate)
        {
            if (_chainIntegrityCompromised)
            {
                throw new InvalidOperationException(
                    $"Cannot start new audit session '{localSessionId}': local audit chain integrity is compromised ({_compromisedFiles.Count} file(s)).");
            }

            var path = SessionFilePath(localSessionId);
            if (File.Exists(path))
                throw new InvalidOperationException($"Audit session '{localSessionId}' already exists.");

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            if (!string.IsNullOrEmpty(genesisEntry.SessionId) && !StrictJsonReader.IsCanonicalUuid(genesisEntry.SessionId))
                throw new ArgumentException("sessionId must be empty or a canonical lowercase UUID.", nameof(genesisEntry));
            if (genesisEntry.TranscriptHash is not null && genesisEntry.TranscriptHash.Length != AuditEntry.HashLength)
                throw new ArgumentException("TranscriptHash must be 32 bytes when provided.", nameof(genesisEntry));
            var entryHash = AuditEntry.ComputeHash(
                eventSeq: 0,
                localSessionId: localSessionId,
                sessionId: genesisEntry.SessionId,
                transcriptHash: genesisEntry.TranscriptHash,
                timestampMonoMs: genesisEntry.TimestampMonoMs,
                timestampUtcMs: genesisEntry.TimestampUtcMs,
                eventType: genesisEntry.EventType,
                routeTemplate: genesisEntry.RouteTemplate,
                routeClass: genesisEntry.RouteClass,
                grantEpoch: genesisEntry.GrantEpoch,
                changeSeq: genesisEntry.ChangeSeq,
                resultCode: genesisEntry.ResultCode,
                redactedSummary: genesisEntry.RedactedSummary,
                prevHash: AuditEntry.GenesisPrevHash);

            var entry = new AuditEntry(
                EventSeq: 0,
                LocalSessionId: localSessionId,
                SessionId: genesisEntry.SessionId,
                TranscriptHash: genesisEntry.TranscriptHash?.ToArray(),
                TimestampMonoMs: genesisEntry.TimestampMonoMs,
                TimestampUtcMs: genesisEntry.TimestampUtcMs,
                EventType: genesisEntry.EventType,
                RouteTemplate: genesisEntry.RouteTemplate,
                RouteClass: genesisEntry.RouteClass,
                GrantEpoch: genesisEntry.GrantEpoch,
                ChangeSeq: genesisEntry.ChangeSeq,
                ResultCode: genesisEntry.ResultCode,
                RedactedSummary: genesisEntry.RedactedSummary,
                PrevHash: AuditEntry.GenesisPrevHash.ToArray(),
                EntryHash: entryHash);

            var entries = new List<AuditEntry> { entry };
            var checkpoints = new List<AuditSignedCheckpoint>();

            if (AuditEventTypes.RequiresCheckpoint(entry.EventType, entry.RouteClass, entry.ResultCode))
            {
                checkpoints.Add(CreateSignedCheckpoint(deviceKey, entry));
            }

            var isClosed = AuditEventTypes.IsTerminal(entry.EventType);
            var receipt = new AuditSessionReceipt(
                localSessionId,
                entry.SessionId,
                deviceKey.FingerprintHex,
                deviceKey.PublicKeySpkiDer.ToArray(),
                isClosed,
                entries,
                checkpoints);

            PersistReceiptAtomically(path, receipt);
            return receipt;
        }
    }

    public AuditEntry Append(string localSessionId, AuditEntryInput input, bool forceCheckpoint = false)
    {
        ValidateLocalSessionId(localSessionId);
        ArgumentNullException.ThrowIfNull(input);

        lock (_gate)
        {
            var path = SessionFilePath(localSessionId);
            if (!File.Exists(path))
                throw new InvalidOperationException($"Audit session '{localSessionId}' does not exist.");

            if (!TryLoadReceiptUnlocked(path, out var existing, out var parseError) || existing is null)
            {
                RecordCompromisedFile(path, $"Audit session '{localSessionId}' failed JSON parsing before append: {parseError}");
                throw new InvalidOperationException($"Audit session '{localSessionId}' is corrupt and cannot be appended: {parseError}");
            }

            if (existing.IsClosed)
                throw new InvalidOperationException($"Audit session '{localSessionId}' is already closed.");

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();

            // Verify device key continuity before appending.
            if (!CryptographicOperations.FixedTimeEquals(existing.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
            {
                RecordCompromisedFile(path, $"Audit session '{localSessionId}' device key SPKI does not match active device identity key.");
                throw new InvalidOperationException($"Audit session '{localSessionId}' device key mismatch; refusing to append.");
            }

            // Verify existing chain hashes and all intermediate checkpoints before appending.
            var existingVerify = AuditChainVerifier.VerifyChain(
                existing.Entries,
                existing.Checkpoints,
                deviceKey.PublicKeySpkiDer.Span,
                requireFinalCheckpoint: false,
                requireTerminalEvent: false);
            if (!existingVerify.IsValid)
            {
                RecordCompromisedFile(
                    path,
                    $"Audit session '{localSessionId}' failed integrity verification before append: {existingVerify.Failure} ({existingVerify.Error}).");
                throw new InvalidOperationException(
                    $"Audit session '{localSessionId}' integrity check failed ({existingVerify.Failure}); refusing to append.");
            }

            var prevEntry = existing.Entries[^1];
            if (input.TimestampMonoMs < prevEntry.TimestampMonoMs)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(input),
                    $"TimestampMonoMs ({input.TimestampMonoMs}) cannot be less than previous entry ({prevEntry.TimestampMonoMs}).");
            }

            var nextSeq = checked(prevEntry.EventSeq + 1);
            if (!string.IsNullOrEmpty(input.SessionId) && !StrictJsonReader.IsCanonicalUuid(input.SessionId))
                throw new ArgumentException("sessionId must be empty or a canonical lowercase UUID.", nameof(input));
            if (!string.IsNullOrEmpty(existing.SessionId) &&
                !string.IsNullOrEmpty(input.SessionId) &&
                !string.Equals(existing.SessionId, input.SessionId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"sessionId cannot change from '{existing.SessionId}' to '{input.SessionId}'.",
                    nameof(input));
            }

            if (input.TranscriptHash is not null)
            {
                if (input.TranscriptHash.Length != AuditEntry.HashLength)
                    throw new ArgumentException("TranscriptHash must be 32 bytes when provided.", nameof(input));
                if (prevEntry.TranscriptHash is not null &&
                    !CryptographicOperations.FixedTimeEquals(prevEntry.TranscriptHash, input.TranscriptHash))
                {
                    throw new ArgumentException(
                        "TranscriptHash cannot change from the previously established transcript hash.",
                        nameof(input));
                }
            }

            var effectiveSessionId = string.IsNullOrEmpty(input.SessionId) ? existing.SessionId : input.SessionId;
            var effectiveTHash = input.TranscriptHash ?? prevEntry.TranscriptHash;

            var entryHash = AuditEntry.ComputeHash(
                eventSeq: nextSeq,
                localSessionId: localSessionId,
                sessionId: effectiveSessionId,
                transcriptHash: effectiveTHash,
                timestampMonoMs: input.TimestampMonoMs,
                timestampUtcMs: input.TimestampUtcMs,
                eventType: input.EventType,
                routeTemplate: input.RouteTemplate,
                routeClass: input.RouteClass,
                grantEpoch: input.GrantEpoch,
                changeSeq: input.ChangeSeq,
                resultCode: input.ResultCode,
                redactedSummary: input.RedactedSummary,
                prevHash: prevEntry.EntryHash);

            var entry = new AuditEntry(
                EventSeq: nextSeq,
                LocalSessionId: localSessionId,
                SessionId: effectiveSessionId,
                TranscriptHash: effectiveTHash?.ToArray(),
                TimestampMonoMs: input.TimestampMonoMs,
                TimestampUtcMs: input.TimestampUtcMs,
                EventType: input.EventType,
                RouteTemplate: input.RouteTemplate,
                RouteClass: input.RouteClass,
                GrantEpoch: input.GrantEpoch,
                ChangeSeq: input.ChangeSeq,
                ResultCode: input.ResultCode,
                RedactedSummary: input.RedactedSummary,
                PrevHash: prevEntry.EntryHash.ToArray(),
                EntryHash: entryHash);

            var entries = new List<AuditEntry>(existing.Entries.Count + 1);
            entries.AddRange(existing.Entries);
            entries.Add(entry);

            var checkpoints = new List<AuditSignedCheckpoint>(existing.Checkpoints.Count + 1);
            checkpoints.AddRange(existing.Checkpoints);

            var shouldSign = forceCheckpoint || AuditEventTypes.RequiresCheckpoint(entry.EventType, entry.RouteClass, entry.ResultCode);
            if (shouldSign)
            {
                checkpoints.Add(CreateSignedCheckpoint(deviceKey, entry));
            }

            var isClosed = AuditEventTypes.IsTerminal(entry.EventType);
            var updated = new AuditSessionReceipt(
                localSessionId,
                effectiveSessionId,
                deviceKey.FingerprintHex,
                deviceKey.PublicKeySpkiDer.ToArray(),
                isClosed,
                entries,
                checkpoints);

            PersistReceiptAtomically(path, updated);
            return entry;
        }
    }

    public AuditSessionReceipt FinalizeSession(
        string localSessionId,
        ulong timestampMonoMs,
        ulong timestampUtcMs,
        string sessionId,
        byte[]? transcriptHash,
        string endReason,
        uint grantEpoch = 0)
    {
        if (string.IsNullOrWhiteSpace(endReason))
            throw new ArgumentException("endReason must not be empty.", nameof(endReason));

        _ = Append(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.SessionEnd,
                TimestampMonoMs: timestampMonoMs,
                TimestampUtcMs: timestampUtcMs,
                SessionId: sessionId,
                TranscriptHash: transcriptHash,
                GrantEpoch: grantEpoch,
                RedactedSummary: endReason),
            forceCheckpoint: true);

        return LoadSession(localSessionId)
            ?? throw new InvalidOperationException($"Failed to reload finalized session '{localSessionId}'.");
    }

    public IReadOnlyList<AuditSessionReceipt> ListSessions()
    {
        var list = new List<AuditSessionReceipt>();
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_auditDir))
                return list;

            var files = System.IO.Directory.GetFiles(_auditDir, "*.json", SearchOption.TopDirectoryOnly);
            for (var i = 0; i < files.Length; i++)
            {
                if (TryLoadReceiptUnlocked(files[i], out var receipt, out _) && receipt is not null)
                    list.Add(receipt);
            }
        }

        list.Sort((a, b) =>
        {
            var aTs = a.Entries.Count > 0 ? a.Entries[0].TimestampUtcMs : 0UL;
            var bTs = b.Entries.Count > 0 ? b.Entries[0].TimestampUtcMs : 0UL;
            return bTs.CompareTo(aTs);
        });
        return list;
    }

    public AuditSessionReceipt? LoadSession(string localSessionId)
    {
        ValidateLocalSessionId(localSessionId);
        lock (_gate)
        {
            var path = SessionFilePath(localSessionId);
            return TryLoadReceiptUnlocked(path, out var receipt, out _) ? receipt : null;
        }
    }

    public byte[] ExportReceiptJson(string localSessionId)
    {
        ValidateLocalSessionId(localSessionId);
        lock (_gate)
        {
            var path = SessionFilePath(localSessionId);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Audit session '{localSessionId}' not found.");

            if (!TryLoadReceiptUnlocked(path, out var receipt, out var parseError) || receipt is null)
            {
                RecordCompromisedFile(path, $"Audit session '{localSessionId}' failed JSON parsing during export: {parseError}");
                throw new InvalidOperationException($"Audit session '{localSessionId}' is corrupt and cannot be exported: {parseError}");
            }

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            if (!CryptographicOperations.FixedTimeEquals(receipt.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
            {
                RecordCompromisedFile(path, $"Audit session '{localSessionId}' device key SPKI does not match active device identity key during export.");
                throw new InvalidOperationException($"Audit session '{localSessionId}' device key mismatch; refusing to export.");
            }

            var verify = AuditChainVerifier.VerifyChain(
                receipt.Entries,
                receipt.Checkpoints,
                deviceKey.PublicKeySpkiDer.Span,
                requireFinalCheckpoint: receipt.IsClosed,
                requireTerminalEvent: receipt.IsClosed);
            if (!verify.IsValid)
            {
                RecordCompromisedFile(
                    path,
                    $"Audit session '{localSessionId}' failed integrity verification during export: {verify.Failure} ({verify.Error}).");
                throw new InvalidOperationException(
                    $"Audit session '{localSessionId}' integrity check failed ({verify.Failure}); refusing to export.");
            }

            return AuditChainVerifier.SerializeReceiptJson(receipt);
        }
    }

    public IReadOnlyList<string> RecoverUnclosedSessions(ulong timestampMonoMs, ulong timestampUtcMs)
    {
        var recovered = new List<string>();
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_auditDir))
                return recovered;

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            var files = System.IO.Directory.GetFiles(_auditDir, "*.json", SearchOption.TopDirectoryOnly);

            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                if (!TryLoadReceiptUnlocked(file, out var receipt, out var parseError) || receipt is null)
                {
                    RecordCompromisedFile(file, $"Corrupt audit receipt JSON during recovery: {parseError}");
                    continue;
                }

                if (receipt.Entries.Count == 0)
                {
                    RecordCompromisedFile(file, "Audit receipt contains zero entries.");
                    continue;
                }

                if (!CryptographicOperations.FixedTimeEquals(receipt.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
                {
                    RecordCompromisedFile(
                        file,
                        $"Audit receipt '{receipt.LocalSessionId}' device key SPKI does not match current device key.");
                    continue;
                }

                if (receipt.IsClosed)
                {
                    var closedVerify = AuditChainVerifier.VerifyChain(
                        receipt.Entries,
                        receipt.Checkpoints,
                        deviceKey.PublicKeySpkiDer.Span,
                        requireFinalCheckpoint: true,
                        requireTerminalEvent: true);
                    if (!closedVerify.IsValid)
                    {
                        RecordCompromisedFile(
                            file,
                            $"Closed audit receipt '{receipt.LocalSessionId}' failed integrity check: {closedVerify.Failure} ({closedVerify.Error}).");
                    }
                    continue;
                }

                // Because receipts are persisted via AtomicJsonFile.Write (flush + atomic rename),
                // any entry hash mismatch, broken link, or checkpoint anomaly in an unclosed JSON
                // file indicates tampering or corruption. Never truncate or drop signed checkpoints;
                // verify the entire chain and fail closed if anything is not intact.
                var fullVerify = AuditChainVerifier.VerifyChain(
                    receipt.Entries,
                    receipt.Checkpoints,
                    deviceKey.PublicKeySpkiDer.Span,
                    requireFinalCheckpoint: false,
                    requireTerminalEvent: false);
                if (!fullVerify.IsValid)
                {
                    RecordCompromisedFile(
                        file,
                        $"Unclosed audit receipt '{receipt.LocalSessionId}' failed integrity verification: {fullVerify.Failure} ({fullVerify.Error}).");
                    continue;
                }

                var lastEntry = receipt.Entries[^1];
                var effectiveMonoMs = Math.Max(timestampMonoMs, lastEntry.TimestampMonoMs);
                var nextSeq = checked(lastEntry.EventSeq + 1);
                const string summary = "recovered_after_abrupt_termination";

                var entryHash = AuditEntry.ComputeHash(
                    eventSeq: nextSeq,
                    localSessionId: receipt.LocalSessionId,
                    sessionId: lastEntry.SessionId,
                    transcriptHash: lastEntry.TranscriptHash,
                    timestampMonoMs: effectiveMonoMs,
                    timestampUtcMs: timestampUtcMs,
                    eventType: AuditEventTypes.SessionAbrupted,
                    routeTemplate: string.Empty,
                    routeClass: AuditRouteClasses.None,
                    grantEpoch: lastEntry.GrantEpoch,
                    changeSeq: 0,
                    resultCode: 0,
                    redactedSummary: summary,
                    prevHash: lastEntry.EntryHash);

                var abruptedEntry = new AuditEntry(
                    EventSeq: nextSeq,
                    LocalSessionId: receipt.LocalSessionId,
                    SessionId: lastEntry.SessionId,
                    TranscriptHash: lastEntry.TranscriptHash?.ToArray(),
                    TimestampMonoMs: effectiveMonoMs,
                    TimestampUtcMs: timestampUtcMs,
                    EventType: AuditEventTypes.SessionAbrupted,
                    RouteTemplate: string.Empty,
                    RouteClass: AuditRouteClasses.None,
                    GrantEpoch: lastEntry.GrantEpoch,
                    ChangeSeq: 0,
                    ResultCode: 0,
                    RedactedSummary: summary,
                    PrevHash: lastEntry.EntryHash.ToArray(),
                    EntryHash: entryHash);

                var entries = new List<AuditEntry>(receipt.Entries.Count + 1);
                entries.AddRange(receipt.Entries);
                entries.Add(abruptedEntry);

                var checkpoints = new List<AuditSignedCheckpoint>(receipt.Checkpoints.Count + 1);
                checkpoints.AddRange(receipt.Checkpoints);
                checkpoints.Add(CreateSignedCheckpoint(deviceKey, abruptedEntry));

                var closedReceipt = new AuditSessionReceipt(
                    receipt.LocalSessionId,
                    lastEntry.SessionId,
                    deviceKey.FingerprintHex,
                    deviceKey.PublicKeySpkiDer.ToArray(),
                    IsClosed: true,
                    entries,
                    checkpoints);

                PersistReceiptAtomically(file, closedReceipt);
                recovered.Add(receipt.LocalSessionId);
            }
        }

        return recovered;
    }

    private void RecordCompromisedFile(string filePath, string reason)
    {
        _chainIntegrityCompromised = true;
        if (!_compromisedFiles.Contains(filePath))
            _compromisedFiles.Add(filePath);
        _log($"[assist-audit] INTEGRITY FAILURE ({filePath}): {reason}");
    }

    private static AuditSignedCheckpoint CreateSignedCheckpoint(IDeviceIdentityKey deviceKey, AuditEntry entry)
    {
        var payload = AuditChainVerifier.SerializeCheckpointPayload(
            deviceKey.FingerprintHex,
            entry.LocalSessionId,
            entry.SessionId,
            entry.EventSeq,
            entry.EntryHashHex,
            entry.EventType,
            entry.TimestampMonoMs,
            entry.TimestampUtcMs);

        var envelope = SignedEnvelope.Create(
            AssistDomainSeparators.LocalAudit,
            deviceKey.FingerprintHex,
            payload,
            sigInput => deviceKey.SignData(sigInput.Span));

        return new AuditSignedCheckpoint(entry.EventSeq, entry.EventType, entry.EntryHashHex, envelope);
    }

    private static bool TryLoadReceiptUnlocked(string path, out AuditSessionReceipt? receipt, out string? error)
    {
        receipt = null;
        error = null;
        if (!File.Exists(path))
            return false;

        try
        {
            var bytes = File.ReadAllBytes(path);
            return AuditChainVerifier.TryParseReceiptJson(bytes, out receipt, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private void PersistReceiptAtomically(string path, AuditSessionReceipt receipt)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(_auditDir);
            NexusDataPaths.CreateRestrictedDirectory(_auditDir, failClosed: true);
        }
        else
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            System.IO.Directory.CreateDirectory(_auditDir, dirMode);
            File.SetUnixFileMode(_auditDir, dirMode);
        }

        var jsonBytes = AuditChainVerifier.SerializeReceiptJson(receipt);
        var tmpPath = AtomicJsonFile.TempPathFor(path);
        NexusDataPaths.CreateRestricted(tmpPath, failClosed: true);
        AtomicJsonFile.Write(path, jsonBytes, keepBackup: false, flushToDisk: true, restrictToOwner: true);
    }

    private string SessionFilePath(string localSessionId) =>
        Path.Combine(_auditDir, localSessionId + ".json");

    private static void ValidateLocalSessionId(string localSessionId)
    {
        if (!StrictJsonReader.IsCanonicalUuid(localSessionId))
            throw new ArgumentException("localSessionId must be a canonical lowercase UUID.", nameof(localSessionId));
    }
}
