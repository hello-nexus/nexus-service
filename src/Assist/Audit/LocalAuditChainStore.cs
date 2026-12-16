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
    /// Creates a new local audit session chain with a fresh UUID local_session_id and persists the genesis entry.
    /// </summary>
    AuditSessionReceipt StartSession(
        string localSessionId,
        AuditEntryInput genesisEntry);

    /// <summary>
    /// Appends a canonical hash-chained entry to an open local session, signs a checkpoint if required
    /// (or if forceCheckpoint is true), and durably flushes to disk before returning.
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
    /// Loads and verifies a stored session receipt from disk.
    /// </summary>
    AuditSessionReceipt? LoadSession(string localSessionId);

    /// <summary>
    /// Exports a self-contained UTF-8 JSON receipt for the specified local session.
    /// </summary>
    byte[] ExportReceiptJson(string localSessionId);

    /// <summary>
    /// Scans the audit directory for any unclosed session chains after an abrupt shutdown,
    /// verifies intact hash links, appends a session_abrupted entry + signed checkpoint, and marks closed.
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

    public string AuditDirectoryPath => _auditDir;

    public LocalAuditChainStore(
        IDeviceIdentityKeyProvider deviceKeyProvider,
        string? protectedDataRoot = null)
    {
        ArgumentNullException.ThrowIfNull(deviceKeyProvider);
        _deviceKeyProvider = deviceKeyProvider;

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
            var path = SessionFilePath(localSessionId);
            if (File.Exists(path))
                throw new InvalidOperationException($"Audit session '{localSessionId}' already exists.");

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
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

            if (AuditEventTypes.RequiresCheckpoint(entry.EventType, entry.RouteClass))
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
            var existing = LoadReceiptUnlocked(path)
                ?? throw new InvalidOperationException($"Audit session '{localSessionId}' does not exist.");

            if (existing.IsClosed)
                throw new InvalidOperationException($"Audit session '{localSessionId}' is already closed.");

            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            var prevEntry = existing.Entries[^1];
            var nextSeq = checked(prevEntry.EventSeq + 1);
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

            var shouldSign = forceCheckpoint || AuditEventTypes.RequiresCheckpoint(entry.EventType, entry.RouteClass);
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

    public AuditSessionReceipt? LoadSession(string localSessionId)
    {
        ValidateLocalSessionId(localSessionId);
        lock (_gate)
        {
            return LoadReceiptUnlocked(SessionFilePath(localSessionId));
        }
    }

    public byte[] ExportReceiptJson(string localSessionId)
    {
        ValidateLocalSessionId(localSessionId);
        lock (_gate)
        {
            var receipt = LoadReceiptUnlocked(SessionFilePath(localSessionId))
                ?? throw new FileNotFoundException($"Audit session '{localSessionId}' not found.");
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
                var receipt = LoadReceiptUnlocked(file);
                if (receipt is null || receipt.IsClosed || receipt.Entries.Count == 0)
                    continue;

                // Verify intact prefix before appending session_abrupted.
                var intact = ExtractIntactPrefix(receipt.Entries);
                if (intact.Count == 0)
                    continue;

                var lastIntact = intact[^1];
                var nextSeq = checked(lastIntact.EventSeq + 1);
                var summary = intact.Count == receipt.Entries.Count
                    ? "recovered_after_abrupt_termination"
                    : $"recovered_after_abrupt_termination_truncated_from_{receipt.Entries.Count}";

                var entryHash = AuditEntry.ComputeHash(
                    eventSeq: nextSeq,
                    localSessionId: receipt.LocalSessionId,
                    sessionId: lastIntact.SessionId,
                    transcriptHash: lastIntact.TranscriptHash,
                    timestampMonoMs: timestampMonoMs,
                    timestampUtcMs: timestampUtcMs,
                    eventType: AuditEventTypes.SessionAbrupted,
                    routeTemplate: string.Empty,
                    routeClass: AuditRouteClasses.None,
                    grantEpoch: lastIntact.GrantEpoch,
                    changeSeq: 0,
                    resultCode: 0,
                    redactedSummary: summary,
                    prevHash: lastIntact.EntryHash);

                var abruptedEntry = new AuditEntry(
                    EventSeq: nextSeq,
                    LocalSessionId: receipt.LocalSessionId,
                    SessionId: lastIntact.SessionId,
                    TranscriptHash: lastIntact.TranscriptHash?.ToArray(),
                    TimestampMonoMs: timestampMonoMs,
                    TimestampUtcMs: timestampUtcMs,
                    EventType: AuditEventTypes.SessionAbrupted,
                    RouteTemplate: string.Empty,
                    RouteClass: AuditRouteClasses.None,
                    GrantEpoch: lastIntact.GrantEpoch,
                    ChangeSeq: 0,
                    ResultCode: 0,
                    RedactedSummary: summary,
                    PrevHash: lastIntact.EntryHash.ToArray(),
                    EntryHash: entryHash);

                intact.Add(abruptedEntry);

                var checkpoints = new List<AuditSignedCheckpoint>();
                for (var c = 0; c < receipt.Checkpoints.Count; c++)
                {
                    if (receipt.Checkpoints[c].EventSeq <= lastIntact.EventSeq)
                        checkpoints.Add(receipt.Checkpoints[c]);
                }
                checkpoints.Add(CreateSignedCheckpoint(deviceKey, abruptedEntry));

                var closedReceipt = new AuditSessionReceipt(
                    receipt.LocalSessionId,
                    lastIntact.SessionId,
                    deviceKey.FingerprintHex,
                    deviceKey.PublicKeySpkiDer.ToArray(),
                    IsClosed: true,
                    intact,
                    checkpoints);

                PersistReceiptAtomically(file, closedReceipt);
                recovered.Add(receipt.LocalSessionId);
            }
        }

        return recovered;
    }

    private static List<AuditEntry> ExtractIntactPrefix(IReadOnlyList<AuditEntry> entries)
    {
        var intact = new List<AuditEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.EventSeq != (ulong)i)
                break;

            var expectedPrev = i == 0 ? AuditEntry.GenesisPrevHash : intact[i - 1].EntryHash;
            if (e.PrevHash.Length != AuditEntry.HashLength ||
                !CryptographicOperations.FixedTimeEquals(e.PrevHash, expectedPrev))
            {
                break;
            }

            byte[] recomputed;
            try
            {
                recomputed = e.RecomputeHash();
            }
            catch (ArgumentException)
            {
                break;
            }

            if (e.EntryHash.Length != AuditEntry.HashLength ||
                !CryptographicOperations.FixedTimeEquals(recomputed, e.EntryHash))
            {
                break;
            }

            intact.Add(e);
        }

        return intact;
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

    private static AuditSessionReceipt? LoadReceiptUnlocked(string path)
    {
        if (!File.Exists(path))
            return null;

        var bytes = File.ReadAllBytes(path);
        if (!AuditChainVerifier.TryParseReceiptJson(bytes, out var receipt, out _))
            return null;

        return receipt;
    }

    private void PersistReceiptAtomically(string path, AuditSessionReceipt receipt)
    {
        System.IO.Directory.CreateDirectory(_auditDir);
        NexusDataPaths.CreateRestrictedDirectory(_auditDir);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    _auditDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best-effort on filesystems without POSIX mode support.
            }
        }

        var jsonBytes = AuditChainVerifier.SerializeReceiptJson(receipt);
        var tmpPath = AtomicJsonFile.TempPathFor(path);
        NexusDataPaths.CreateRestricted(tmpPath);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (!File.Exists(tmpPath))
                {
                    using var _ = File.Create(tmpPath);
                }
                File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best-effort on filesystems without POSIX mode support.
            }
        }

        AtomicJsonFile.Write(path, jsonBytes, keepBackup: false, flushToDisk: true);
    }

    private string SessionFilePath(string localSessionId) =>
        Path.Combine(_auditDir, localSessionId + ".json");

    private static void ValidateLocalSessionId(string localSessionId)
    {
        if (!StrictJsonReader.IsCanonicalUuid(localSessionId))
            throw new ArgumentException("localSessionId must be a canonical lowercase UUID.", nameof(localSessionId));
    }
}
