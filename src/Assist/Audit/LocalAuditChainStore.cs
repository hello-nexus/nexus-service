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
/// with K_dev-signed lifecycle checkpoints (Spec Section 7.5, PLAN.md 6.4).
/// An open session is the genesis receipt plus an append-only journal (one line per entry, with its checkpoint
/// when one is required), so an append costs one hash, at most one signature and one small write regardless of
/// session length. The chain is fully verified once when a session is loaded and again when it is closed, at
/// which point the journal folds into the canonical receipt file. Checkpoint-bearing and terminal writes are
/// flushed to disk; plain entries reach the OS and are covered by the next checkpoint's flush.
/// </summary>
public sealed class LocalAuditChainStore : ILocalAuditChainStore
{
    private const string JournalExtension = ".journal";
    private const string ArchiveDirectoryName = "unverifiable";

    // _appendLock serializes mutations (including signing and disk writes); _gate guards the in-memory state and
    // the compromised flags only, so readers never wait behind a slow signature.
    private readonly object _appendLock = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, OpenSession> _open = new(StringComparer.Ordinal);
    private readonly List<string> _archivedFiles = new();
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

    /// <summary>Paths of receipts moved aside because they were signed by a device key that is no longer the current one.</summary>
    public IReadOnlyList<string> ArchivedUnverifiableFiles
    {
        get
        {
            lock (_gate)
            {
                return _archivedFiles.ToArray();
            }
        }
    }

    public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput genesisEntry)
    {
        ValidateLocalSessionId(localSessionId);
        ArgumentNullException.ThrowIfNull(genesisEntry);

        lock (_appendLock)
        {
            lock (_gate)
            {
                if (_chainIntegrityCompromised)
                {
                    throw new InvalidOperationException(
                        $"Cannot start new audit session '{localSessionId}': local audit chain integrity is compromised ({_compromisedFiles.Count} file(s)).");
                }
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

            if (AuditEventTypes.RequiresCheckpoint(entry.EventType))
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
            if (!isClosed)
            {
                lock (_gate)
                {
                    _open[localSessionId] = OpenSession.From(path, JournalPathFor(localSessionId), receipt);
                }
            }
            return receipt;
        }
    }

    public AuditEntry Append(string localSessionId, AuditEntryInput input, bool forceCheckpoint = false)
    {
        ValidateLocalSessionId(localSessionId);
        ArgumentNullException.ThrowIfNull(input);

        lock (_appendLock)
        {
            OpenSession session;
            IDeviceIdentityKey deviceKey;
            AuditEntry entry;
            bool shouldSign;

            lock (_gate)
            {
                deviceKey = _deviceKeyProvider.GetOrCreateKey();
                session = GetOpenSessionLocked(localSessionId, deviceKey);
                var prevEntry = session.Last;

                if (input.TimestampMonoMs < prevEntry.TimestampMonoMs)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(input),
                        $"TimestampMonoMs ({input.TimestampMonoMs}) cannot be less than previous entry ({prevEntry.TimestampMonoMs}).");
                }

                var nextSeq = checked(prevEntry.EventSeq + 1);
                if (!string.IsNullOrEmpty(input.SessionId) && !StrictJsonReader.IsCanonicalUuid(input.SessionId))
                    throw new ArgumentException("sessionId must be empty or a canonical lowercase UUID.", nameof(input));
                if (!string.IsNullOrEmpty(prevEntry.SessionId) &&
                    !string.IsNullOrEmpty(input.SessionId) &&
                    !string.Equals(prevEntry.SessionId, input.SessionId, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"sessionId cannot change from '{prevEntry.SessionId}' to '{input.SessionId}'.",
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

                var effectiveSessionId = string.IsNullOrEmpty(input.SessionId) ? prevEntry.SessionId : input.SessionId;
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

                entry = new AuditEntry(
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

                shouldSign = forceCheckpoint || AuditEventTypes.RequiresCheckpoint(entry.EventType);
            }

            // The signature (a TPM round trip on Windows) runs outside the state gate.
            var checkpoint = shouldSign ? CreateSignedCheckpoint(deviceKey, entry) : null;

            if (AuditEventTypes.IsTerminal(entry.EventType))
            {
                CloseSession(session, entry, checkpoint!, deviceKey);
                return entry;
            }

            WriteJournalLine(session, entry, checkpoint);
            lock (_gate)
            {
                session.Last = entry;
                session.RefreshStat();
            }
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
        lock (_appendLock)
        {
            if (!System.IO.Directory.Exists(_auditDir))
                return recovered;

            // An unavailable device key (an official build after a dev build created this folder, a cleared TPM
            // that could not re-provision) must never stop the service from booting. The receipts stay on disk
            // untouched and are recovered on a boot where the key is available.
            IDeviceIdentityKey deviceKey;
            try
            {
                deviceKey = _deviceKeyProvider.GetOrCreateKey();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log($"[assist-audit] Device identity key unavailable; skipping audit recovery: {ex.Message}");
                return recovered;
            }

            var files = System.IO.Directory.GetFiles(_auditDir, "*.json", SearchOption.TopDirectoryOnly);

            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                AuditSessionReceipt? receipt;
                string? parseError;
                bool loaded;
                lock (_gate)
                    loaded = TryLoadReceiptUnlocked(file, out receipt, out parseError);
                if (!loaded || receipt is null)
                {
                    lock (_gate)
                        RecordCompromisedFile(file, $"Corrupt audit receipt JSON during recovery: {parseError}");
                    continue;
                }

                if (receipt.Entries.Count == 0)
                {
                    lock (_gate)
                        RecordCompromisedFile(file, "Audit receipt contains zero entries.");
                    continue;
                }

                if (!CryptographicOperations.FixedTimeEquals(receipt.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
                {
                    // A receipt signed by a key this install provisioned earlier and later replaced (the identity
                    // store records the old fingerprint before it overwrites it) and intact under that key is a
                    // device key change (TPM clear), not tampering. It is moved aside and a fresh chain starts.
                    // A key named only inside the receipt proves nothing: anyone can re-sign edited entries with a
                    // fresh key and embed it, so any other fingerprint fails closed.
                    var receiptKeyFingerprint = Convert.ToHexStringLower(SHA256.HashData(receipt.DeviceKeySpkiDer));
                    var knownPrevious = ContainsFingerprint(_deviceKeyProvider.PreviousKeyFingerprintsHex, receiptKeyFingerprint);
                    var own = AuditChainVerifier.VerifyChain(
                        receipt.Entries,
                        receipt.Checkpoints,
                        receipt.DeviceKeySpkiDer,
                        requireFinalCheckpoint: receipt.IsClosed,
                        requireTerminalEvent: receipt.IsClosed);
                    lock (_gate)
                    {
                        if (knownPrevious && own.IsValid)
                        {
                            try
                            {
                                ArchiveUnverifiableLocked(file, receipt.LocalSessionId);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                RecordCompromisedFile(
                                    file,
                                    $"Audit receipt '{receipt.LocalSessionId}' could not be archived after a device key change: {ex.Message}");
                            }
                        }
                        else
                        {
                            RecordCompromisedFile(
                                file,
                                knownPrevious
                                    ? $"Audit receipt '{receipt.LocalSessionId}' does not verify under its recorded previous device key: {own.Failure}."
                                    : $"Audit receipt '{receipt.LocalSessionId}' device key does not match the current device key and is not a recorded previous device key.");
                        }
                    }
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
                        lock (_gate)
                        {
                            RecordCompromisedFile(
                                file,
                                $"Closed audit receipt '{receipt.LocalSessionId}' failed integrity check: {closedVerify.Failure} ({closedVerify.Error}).");
                        }
                    }
                    TryDeleteFile(JournalPathFor(receipt.LocalSessionId));
                    continue;
                }

                // Never truncate or drop signed checkpoints; verify the entire chain and fail closed if anything
                // is not intact. A torn final journal line is the only tolerated damage (it never entered the chain).
                var fullVerify = AuditChainVerifier.VerifyChain(
                    receipt.Entries,
                    receipt.Checkpoints,
                    deviceKey.PublicKeySpkiDer.Span,
                    requireFinalCheckpoint: false,
                    requireTerminalEvent: false);
                if (!fullVerify.IsValid)
                {
                    lock (_gate)
                    {
                        RecordCompromisedFile(
                            file,
                            $"Unclosed audit receipt '{receipt.LocalSessionId}' failed integrity verification: {fullVerify.Failure} ({fullVerify.Error}).");
                    }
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
                TryDeleteFile(JournalPathFor(receipt.LocalSessionId));
                lock (_gate)
                    _open.Remove(receipt.LocalSessionId);
                recovered.Add(receipt.LocalSessionId);
            }
        }

        return recovered;
    }

    private static bool ContainsFingerprint(IReadOnlyCollection<string> fingerprints, string fingerprintHex)
    {
        foreach (var fp in fingerprints)
        {
            if (string.Equals(fp, fingerprintHex, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void RecordCompromisedFile(string filePath, string reason)
    {
        _chainIntegrityCompromised = true;
        if (!_compromisedFiles.Contains(filePath))
            _compromisedFiles.Add(filePath);
        _log($"[assist-audit] INTEGRITY FAILURE ({filePath}): {reason}");
    }

    private void ArchiveUnverifiableLocked(string receiptPath, string localSessionId)
    {
        var archiveDir = Path.Combine(_auditDir, ArchiveDirectoryName);
        System.IO.Directory.CreateDirectory(archiveDir);
        if (OperatingSystem.IsWindows())
            NexusDataPaths.CreateRestrictedDirectory(archiveDir, failClosed: true);
        else
            File.SetUnixFileMode(archiveDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8];
        var target = Path.Combine(archiveDir, localSessionId + "." + stamp + ".json");
        File.Move(receiptPath, target, overwrite: false);
        var journal = JournalPathFor(localSessionId);
        if (File.Exists(journal))
            File.Move(journal, Path.Combine(archiveDir, localSessionId + "." + stamp + JournalExtension), overwrite: false);
        _open.Remove(localSessionId);
        _archivedFiles.Add(target);
        _log($"[assist-audit] Device identity key changed: archived receipt '{localSessionId}' as unverifiable under the new key ({target}).");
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

    /// <summary>Returns the cached open session, or loads and fully verifies it (the only O(n) step before close).</summary>
    private OpenSession GetOpenSessionLocked(string localSessionId, IDeviceIdentityKey deviceKey)
    {
        var path = SessionFilePath(localSessionId);
        if (_open.TryGetValue(localSessionId, out var cached))
        {
            if (cached.StatMatches()
                && CryptographicOperations.FixedTimeEquals(cached.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
            {
                return cached;
            }
            _open.Remove(localSessionId);
        }

        if (!File.Exists(path))
            throw new InvalidOperationException($"Audit session '{localSessionId}' does not exist.");

        if (!TryLoadReceiptUnlocked(path, out var existing, out var parseError) || existing is null)
        {
            RecordCompromisedFile(path, $"Audit session '{localSessionId}' failed JSON parsing before append: {parseError}");
            throw new InvalidOperationException($"Audit session '{localSessionId}' is corrupt and cannot be appended: {parseError}");
        }

        if (existing.IsClosed)
            throw new InvalidOperationException($"Audit session '{localSessionId}' is already closed.");

        if (!CryptographicOperations.FixedTimeEquals(existing.DeviceKeySpkiDer, deviceKey.PublicKeySpkiDer.Span))
        {
            RecordCompromisedFile(path, $"Audit session '{localSessionId}' device key SPKI does not match active device identity key.");
            throw new InvalidOperationException($"Audit session '{localSessionId}' device key mismatch; refusing to append.");
        }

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

        var journalPath = JournalPathFor(localSessionId);
        TrimTornJournalTail(journalPath);
        var session = OpenSession.From(path, journalPath, existing);
        _open[localSessionId] = session;
        return session;
    }

    private void WriteJournalLine(OpenSession session, AuditEntry entry, AuditSignedCheckpoint? checkpoint)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(768);
        using (var w = new System.Text.Json.Utf8JsonWriter(buffer))
            AuditChainVerifier.WriteEntryObject(w, entry);
        if (checkpoint is not null)
        {
            System.Buffers.BuffersExtensions.Write(buffer, "\t"u8);
            using var w = new System.Text.Json.Utf8JsonWriter(buffer);
            AuditChainVerifier.WriteCheckpointObject(w, checkpoint);
        }
        System.Buffers.BuffersExtensions.Write(buffer, "\n"u8);

        var isNew = !File.Exists(session.JournalPath);
        if (isNew && OperatingSystem.IsWindows())
            NexusDataPaths.CreateRestricted(session.JournalPath, failClosed: true);

        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(session.JournalPath, options);
        fs.Write(buffer.WrittenSpan);
        if (checkpoint is not null)
            fs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Folds the journal into the canonical closed receipt: one full read, one atomic flushed write, then the journal goes away.
    /// </summary>
    private void CloseSession(OpenSession session, AuditEntry terminal, AuditSignedCheckpoint checkpoint, IDeviceIdentityKey deviceKey)
    {
        lock (_gate)
        {
            if (!TryLoadReceiptUnlocked(session.Path, out var existing, out var error) || existing is null)
            {
                RecordCompromisedFile(session.Path, $"Audit session failed JSON parsing while closing: {error}");
                throw new InvalidOperationException($"Audit session is corrupt and cannot be closed: {error}");
            }

            var entries = new List<AuditEntry>(existing.Entries.Count + 1);
            entries.AddRange(existing.Entries);
            entries.Add(terminal);
            var checkpoints = new List<AuditSignedCheckpoint>(existing.Checkpoints.Count + 1);
            checkpoints.AddRange(existing.Checkpoints);
            checkpoints.Add(checkpoint);

            var closed = new AuditSessionReceipt(
                existing.LocalSessionId,
                terminal.SessionId,
                deviceKey.FingerprintHex,
                deviceKey.PublicKeySpkiDer.ToArray(),
                IsClosed: true,
                entries,
                checkpoints);

            var verify = AuditChainVerifier.VerifyChain(
                closed.Entries,
                closed.Checkpoints,
                deviceKey.PublicKeySpkiDer.Span,
                requireFinalCheckpoint: true,
                requireTerminalEvent: true);
            if (!verify.IsValid)
            {
                RecordCompromisedFile(session.Path, $"Audit session failed integrity verification while closing: {verify.Failure} ({verify.Error}).");
                throw new InvalidOperationException($"Audit session integrity check failed ({verify.Failure}); refusing to close.");
            }

            PersistReceiptAtomically(session.Path, closed);
            TryDeleteFile(session.JournalPath);
            _open.Remove(existing.LocalSessionId);
        }
    }

    /// <summary>
    /// Reads the receipt file and replays its journal. A final journal line without its newline is a crash
    /// remnant that never entered the chain and is ignored; any other malformed line fails the load.
    /// </summary>
    private bool TryLoadReceiptUnlocked(string path, out AuditSessionReceipt? receipt, out string? error)
    {
        receipt = null;
        error = null;
        if (!File.Exists(path))
            return false;

        try
        {
            var bytes = File.ReadAllBytes(path);
            if (!AuditChainVerifier.TryParseReceiptJson(bytes, out var baseReceipt, out error) || baseReceipt is null)
                return false;

            if (baseReceipt.IsClosed)
            {
                receipt = baseReceipt;
                return true;
            }

            var journalPath = JournalPathFor(baseReceipt.LocalSessionId);
            if (!File.Exists(journalPath))
            {
                receipt = baseReceipt;
                return true;
            }

            if (!TryReadJournal(journalPath, out var entries, out var checkpoints, out _, out error))
                return false;

            var allEntries = new List<AuditEntry>(baseReceipt.Entries.Count + entries.Count);
            allEntries.AddRange(baseReceipt.Entries);
            allEntries.AddRange(entries);
            var allCheckpoints = new List<AuditSignedCheckpoint>(baseReceipt.Checkpoints.Count + checkpoints.Count);
            allCheckpoints.AddRange(baseReceipt.Checkpoints);
            allCheckpoints.AddRange(checkpoints);
            receipt = baseReceipt with
            {
                SessionId = allEntries[^1].SessionId,
                Entries = allEntries,
                Checkpoints = allCheckpoints,
            };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryReadJournal(
        string journalPath,
        out List<AuditEntry> entries,
        out List<AuditSignedCheckpoint> checkpoints,
        out long validLength,
        out string? error)
    {
        entries = new List<AuditEntry>();
        checkpoints = new List<AuditSignedCheckpoint>();
        validLength = 0;
        error = null;

        var bytes = File.ReadAllBytes(journalPath);
        var offset = 0;
        while (offset < bytes.Length)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', offset);
            if (newline < 0)
                break;

            var line = bytes.AsSpan(offset, newline - offset);
            var tab = line.IndexOf((byte)'\t');
            var entryPart = tab < 0 ? line : line[..tab];
            if (!TryParseSingle(entryPart, out var entry, out error))
                return false;
            entries.Add(entry!);

            if (tab >= 0)
            {
                var cpPart = line[(tab + 1)..];
                var wrapped = new byte[cpPart.Length + 2];
                wrapped[0] = (byte)'[';
                cpPart.CopyTo(wrapped.AsSpan(1));
                wrapped[^1] = (byte)']';
                if (!AuditChainVerifier.TryParseCheckpointArray(wrapped, out var cps, out error) || cps.Count != 1)
                {
                    error ??= "Journal checkpoint element is malformed.";
                    return false;
                }
                checkpoints.Add(cps[0]);
            }

            offset = newline + 1;
            validLength = offset;
        }

        return true;

        static bool TryParseSingle(ReadOnlySpan<byte> part, out AuditEntry? entry, out string? parseError)
        {
            entry = null;
            var wrapped = new byte[part.Length + 2];
            wrapped[0] = (byte)'[';
            part.CopyTo(wrapped.AsSpan(1));
            wrapped[^1] = (byte)']';
            if (!AuditChainVerifier.TryParseEntryArray(wrapped, out var list, out parseError) || list.Count != 1)
            {
                parseError ??= "Journal entry element is malformed.";
                return false;
            }
            entry = list[0];
            return true;
        }
    }

    private static void TrimTornJournalTail(string journalPath)
    {
        if (!File.Exists(journalPath))
            return;
        if (!TryReadJournal(journalPath, out _, out _, out var validLength, out _))
            return;
        var info = new FileInfo(journalPath);
        if (info.Length > validLength)
        {
            using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.SetLength(validLength);
            fs.Flush(flushToDisk: true);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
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

    private string JournalPathFor(string localSessionId) =>
        Path.Combine(_auditDir, localSessionId + JournalExtension);

    private static void ValidateLocalSessionId(string localSessionId)
    {
        if (!StrictJsonReader.IsCanonicalUuid(localSessionId))
            throw new ArgumentException("localSessionId must be a canonical lowercase UUID.", nameof(localSessionId));
    }

    private sealed class OpenSession
    {
        public required string Path { get; init; }
        public required string JournalPath { get; init; }
        public required byte[] DeviceKeySpkiDer { get; init; }
        public required AuditEntry Last { get; set; }
        private long _baseLength;
        private long _baseTicks;
        private long _journalLength;
        private long _journalTicks;

        public static OpenSession From(string path, string journalPath, AuditSessionReceipt receipt)
        {
            var session = new OpenSession
            {
                Path = path,
                JournalPath = journalPath,
                DeviceKeySpkiDer = receipt.DeviceKeySpkiDer,
                Last = receipt.Entries[^1],
            };
            session.RefreshStat();
            return session;
        }

        public void RefreshStat()
        {
            (_baseLength, _baseTicks) = Stat(Path);
            (_journalLength, _journalTicks) = Stat(JournalPath);
        }

        /// <summary>True when neither file changed behind the store's back since its last own write.</summary>
        public bool StatMatches() =>
            Stat(Path) == (_baseLength, _baseTicks) && Stat(JournalPath) == (_journalLength, _journalTicks);

        private static (long Length, long Ticks) Stat(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
        }
    }
}
