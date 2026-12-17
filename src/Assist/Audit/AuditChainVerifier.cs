using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Audit;

/// <summary>
/// Verifies local audit hash chains, K_dev-signed checkpoint envelopes, and exported JSON receipts
/// (Spec Section 7.5 and PLAN.md 6.4).
/// </summary>
public static class AuditChainVerifier
{
    public static AuditVerificationResult VerifyChain(
        IReadOnlyList<AuditEntry> entries,
        IReadOnlyList<AuditSignedCheckpoint> checkpoints,
        ReadOnlySpan<byte> devicePublicKeySpkiDer,
        bool requireFinalCheckpoint = true,
        bool requireTerminalEvent = false)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(checkpoints);

        if (!AssistPublicKey.IsValidCanonicalP256Spki(devicePublicKeySpkiDer))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.DeviceKeyMismatch,
                "Device public key SPKI is not a canonical 91-byte P-256 key.");
        }

        if (entries.Count == 0)
            return AuditVerificationResult.Fail(AuditVerificationFailure.EmptyChain, "Audit chain contains no entries.");

        var expectedDeviceFpHex = Convert.ToHexStringLower(SHA256.HashData(devicePublicKeySpkiDer));
        var expectedLocalSessionId = entries[0].LocalSessionId;
        if (!StrictJsonReader.IsCanonicalUuid(expectedLocalSessionId))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.InvalidSchema,
                "local_session_id must be a canonical lowercase UUID.",
                0);
        }

        string? establishedSessionId = null;
        byte[]? establishedTranscriptHash = null;
        var handshakeCompleted = false;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var expectedSeq = (ulong)i;

            if (entry.EventSeq != expectedSeq)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.SequenceMismatch,
                    $"Expected event_seq {expectedSeq} but found {entry.EventSeq}.",
                    entry.EventSeq);
            }

            if (!string.Equals(entry.LocalSessionId, expectedLocalSessionId, StringComparison.Ordinal))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.LocalSessionIdMismatch,
                    $"Entry {entry.EventSeq} has mismatched local_session_id.",
                    entry.EventSeq);
            }

            if (i > 0 && entry.TimestampMonoMs < entries[i - 1].TimestampMonoMs)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.NonMonotonicTimestamp,
                    $"Entry {entry.EventSeq} timestamp_mono_ms ({entry.TimestampMonoMs}) regressed below prior entry ({entries[i - 1].TimestampMonoMs}).",
                    entry.EventSeq);
            }

            if (AuditEventTypes.IsTerminal(entry.EventType) && i != entries.Count - 1)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidSchema,
                    $"Terminal event '{entry.EventType}' at seq {entry.EventSeq} must be the final entry.",
                    entry.EventSeq);
            }

            if (!string.IsNullOrEmpty(entry.SessionId))
            {
                if (!StrictJsonReader.IsCanonicalUuid(entry.SessionId))
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.InvalidSchema,
                        $"Entry {entry.EventSeq} session_id must be empty or a canonical lowercase UUID.",
                        entry.EventSeq);
                }

                if (establishedSessionId is null)
                {
                    establishedSessionId = entry.SessionId;
                }
                else if (!string.Equals(entry.SessionId, establishedSessionId, StringComparison.Ordinal))
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.SessionIdMismatch,
                        $"Entry {entry.EventSeq} session_id changed from '{establishedSessionId}' to '{entry.SessionId}'.",
                        entry.EventSeq);
                }
            }
            else if (establishedSessionId is not null)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.SessionIdMismatch,
                    $"Entry {entry.EventSeq} cleared previously established session_id '{establishedSessionId}'.",
                    entry.EventSeq);
            }

            if (string.Equals(entry.EventType, AuditEventTypes.HandshakeComplete, StringComparison.Ordinal))
                handshakeCompleted = true;

            if (!handshakeCompleted)
            {
                if (entry.TranscriptHash is not null)
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.TranscriptHashMismatch,
                        $"Entry {entry.EventSeq} must not include t_hash before handshake_complete.",
                        entry.EventSeq);
                }
            }
            else
            {
                if (entry.TranscriptHash is null || entry.TranscriptHash.Length != AuditEntry.HashLength)
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.TranscriptHashMismatch,
                        $"Entry {entry.EventSeq} is missing required 32-byte t_hash after handshake_complete.",
                        entry.EventSeq);
                }
            }

            var isRouteRequest = string.Equals(entry.EventType, AuditEventTypes.RouteRequest, StringComparison.Ordinal);
            var isChangeRoute = isRouteRequest && string.Equals(entry.RouteClass, AuditRouteClasses.Change, StringComparison.Ordinal);
            if (!isRouteRequest &&
                (!string.IsNullOrEmpty(entry.RouteTemplate) ||
                 !string.IsNullOrEmpty(entry.RouteClass) ||
                 entry.ResultCode != 0))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidSchema,
                    $"Entry {entry.EventSeq} ('{entry.EventType}') must have empty route_template/route_class and result_code == 0.",
                    entry.EventSeq);
            }

            if (!isChangeRoute && entry.ChangeSeq != 0)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidSchema,
                    $"Entry {entry.EventSeq} must have change_seq == 0 when not a Change route_request.",
                    entry.EventSeq);
            }

            if (entry.TranscriptHash is not null)
            {
                if (entry.TranscriptHash.Length != AuditEntry.HashLength)
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.TranscriptHashMismatch,
                        $"Entry {entry.EventSeq} has invalid t_hash length.",
                        entry.EventSeq);
                }

                if (establishedTranscriptHash is null)
                {
                    establishedTranscriptHash = entry.TranscriptHash;
                }
                else if (!CryptographicOperations.FixedTimeEquals(establishedTranscriptHash, entry.TranscriptHash))
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.TranscriptHashMismatch,
                        $"Entry {entry.EventSeq} t_hash does not match established transcript hash.",
                        entry.EventSeq);
                }
            }

            if (entry.PrevHash.Length != AuditEntry.HashLength || entry.EntryHash.Length != AuditEntry.HashLength)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.EntryHashMismatch,
                    $"Entry {entry.EventSeq} has invalid hash length.",
                    entry.EventSeq);
            }

            if (i == 0)
            {
                if (!CryptographicOperations.FixedTimeEquals(entry.PrevHash, AuditEntry.GenesisPrevHash))
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.InvalidGenesisPrevHash,
                        "Genesis entry prev_hash must be 32 zero bytes.",
                        0);
                }
            }
            else
            {
                if (!CryptographicOperations.FixedTimeEquals(entry.PrevHash, entries[i - 1].EntryHash))
                {
                    return AuditVerificationResult.Fail(
                        AuditVerificationFailure.BrokenHashLink,
                        $"Entry {entry.EventSeq} prev_hash does not match entry {i - 1} entry_hash.",
                        entry.EventSeq);
                }
            }

            byte[] recomputed;
            try
            {
                recomputed = entry.RecomputeHash();
            }
            catch (ArgumentException ex)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidSchema,
                    $"Entry {entry.EventSeq} failed canonical validation: {ex.Message}",
                    entry.EventSeq);
            }

            if (!CryptographicOperations.FixedTimeEquals(recomputed, entry.EntryHash))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.EntryHashMismatch,
                    $"Entry {entry.EventSeq} entry_hash does not match canonical preimage.",
                    entry.EventSeq);
            }
        }

        var finalEntrySeq = (ulong)(entries.Count - 1);
        var verifiedCheckpointSeqs = new HashSet<ulong>();
        ulong? lastCheckpointSeq = null;

        for (var i = 0; i < checkpoints.Count; i++)
        {
            var cp = checkpoints[i];
            var envResult = SignedEnvelope.VerifyWithSpki(
                cp.EnvelopeBytes,
                AssistDomainSeparators.LocalAudit,
                devicePublicKeySpkiDer,
                expectedKid: expectedDeviceFpHex);

            if (!envResult.IsValid || envResult.Envelope is not { } verified)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidCheckpointSignature,
                    $"Checkpoint signature verification failed at seq {cp.EventSeq}: {envResult.Error}",
                    cp.EventSeq);
            }

            if (!TryParseCheckpointPayload(
                verified.Payload.Span,
                out var payload,
                out var parseError))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.InvalidCheckpointPayload,
                    $"Checkpoint payload invalid at seq {cp.EventSeq}: {parseError}",
                    cp.EventSeq);
            }

            if (!string.Equals(payload.DeviceKeyFp, expectedDeviceFpHex, StringComparison.Ordinal))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.DeviceKeyMismatch,
                    $"Checkpoint device_key_fp mismatch at seq {payload.EventSeq}.",
                    payload.EventSeq);
            }

            if (!string.Equals(payload.LocalSessionId, expectedLocalSessionId, StringComparison.Ordinal))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.CheckpointMismatch,
                    $"Checkpoint local_session_id mismatch at seq {payload.EventSeq}.",
                    payload.EventSeq);
            }

            if (payload.EventSeq >= (ulong)entries.Count)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.CheckpointMismatch,
                    $"Checkpoint references out-of-range event_seq {payload.EventSeq}.",
                    payload.EventSeq);
            }

            var targetEntry = entries[(int)payload.EventSeq];
            if (!string.Equals(payload.ChainHeadHex, targetEntry.EntryHashHex, StringComparison.Ordinal) ||
                !string.Equals(payload.EventType, targetEntry.EventType, StringComparison.Ordinal) ||
                !string.Equals(cp.EventType, targetEntry.EventType, StringComparison.Ordinal) ||
                !string.Equals(payload.SessionId, targetEntry.SessionId, StringComparison.Ordinal) ||
                payload.TimestampMonoMs != targetEntry.TimestampMonoMs ||
                payload.TimestampUtcMs != targetEntry.TimestampUtcMs ||
                payload.EventSeq != cp.EventSeq ||
                !string.Equals(payload.ChainHeadHex, cp.ChainHeadHex, StringComparison.Ordinal))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.CheckpointMismatch,
                    $"Checkpoint fields do not match entry {payload.EventSeq}.",
                    payload.EventSeq);
            }

            if (lastCheckpointSeq.HasValue && payload.EventSeq <= lastCheckpointSeq.Value)
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.CheckpointMismatch,
                    $"Checkpoints must have strictly increasing unique event_seq (duplicate or out-of-order seq {payload.EventSeq}).",
                    payload.EventSeq);
            }

            if (!verifiedCheckpointSeqs.Add(payload.EventSeq))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.CheckpointMismatch,
                    $"Duplicate checkpoint for event_seq {payload.EventSeq}.",
                    payload.EventSeq);
            }

            lastCheckpointSeq = payload.EventSeq;
        }

        // Every lifecycle milestone entry must have a verified signed checkpoint. A successful change only needs a
        // checkpoint at its own sequence or later, because a checkpoint signs the chain head and so covers every
        // earlier entry. An open chain may end with changes no checkpoint covers yet (a crash before the next one);
        // closing the chain, or recovering it, adds the final checkpoint that covers them.
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (AuditEventTypes.RequiresCheckpoint(entry.EventType) &&
                !verifiedCheckpointSeqs.Contains(entry.EventSeq))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.MissingRequiredCheckpoint,
                    $"Required checkpoint missing for '{entry.EventType}' at seq {entry.EventSeq}.",
                    entry.EventSeq);
            }

            if (requireFinalCheckpoint
                && AuditEventTypes.IsSuccessfulChange(entry.EventType, entry.RouteClass, entry.ResultCode)
                && !(lastCheckpointSeq.HasValue && lastCheckpointSeq.Value >= entry.EventSeq))
            {
                return AuditVerificationResult.Fail(
                    AuditVerificationFailure.MissingRequiredCheckpoint,
                    $"No checkpoint covers the change '{entry.RouteTemplate}' at seq {entry.EventSeq}.",
                    entry.EventSeq);
            }
        }

        if (requireTerminalEvent && !AuditEventTypes.IsTerminal(entries[^1].EventType))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.MissingTerminalEvent,
                $"Final audit entry (seq {finalEntrySeq}, '{entries[^1].EventType}') is not a terminal event (session_end or session_abrupted); possible tail truncation.",
                finalEntrySeq);
        }

        if (requireFinalCheckpoint && !verifiedCheckpointSeqs.Contains(finalEntrySeq))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.MissingFinalCheckpoint,
                $"Final audit entry (seq {finalEntrySeq}) is missing a valid signed checkpoint.",
                finalEntrySeq);
        }

        return AuditVerificationResult.Ok();
    }

    public static byte[] SerializeReceiptJson(AuditSessionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        using var ms = new MemoryStream(1024 + receipt.Entries.Count * 256);
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 3);
            writer.WriteString("local_session_id", receipt.LocalSessionId);
            writer.WriteString("session_id", receipt.SessionId);
            writer.WriteString("device_key_fp", receipt.DeviceKeyFingerprintHex);
            writer.WriteString("device_key_spki_der", Convert.ToBase64String(receipt.DeviceKeySpkiDer));
            writer.WriteBoolean("closed", receipt.IsClosed);
            writer.WriteNumber("entry_count", receipt.Entries.Count);
            writer.WriteString("chain_head", receipt.ChainHeadHex);

            writer.WriteStartArray("entries");
            for (var i = 0; i < receipt.Entries.Count; i++)
                WriteEntryObject(writer, receipt.Entries[i]);
            writer.WriteEndArray();

            writer.WriteStartArray("checkpoints");
            for (var i = 0; i < receipt.Checkpoints.Count; i++)
                WriteCheckpointObject(writer, receipt.Checkpoints[i]);
            writer.WriteEndArray();

            if (receipt.FinalCheckpoint is { } finalCp)
            {
                writer.WriteStartObject("final_checkpoint");
                writer.WriteNumber("event_seq", finalCp.EventSeq);
                writer.WriteString("event_type", finalCp.EventType);
                writer.WriteString("chain_head", finalCp.ChainHeadHex);
                writer.WriteString("envelope_b64", Convert.ToBase64String(finalCp.EnvelopeBytes));
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("final_checkpoint");
            }

            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    internal static void WriteEntryObject(Utf8JsonWriter writer, AuditEntry e)
    {
        writer.WriteStartObject();
        writer.WriteNumber("event_seq", e.EventSeq);
        writer.WriteString("local_session_id", e.LocalSessionId);
        writer.WriteString("session_id", e.SessionId);
        if (e.TranscriptHash is not null)
            writer.WriteString("t_hash", Convert.ToHexStringLower(e.TranscriptHash));
        else
            writer.WriteNull("t_hash");
        writer.WriteNumber("timestamp_mono_ms", e.TimestampMonoMs);
        writer.WriteNumber("timestamp_utc_ms", e.TimestampUtcMs);
        writer.WriteString("event_type", e.EventType);
        writer.WriteString("route_template", e.RouteTemplate);
        writer.WriteString("route_class", e.RouteClass);
        writer.WriteNumber("grant_epoch", e.GrantEpoch);
        writer.WriteNumber("change_seq", e.ChangeSeq);
        writer.WriteNumber("result_code", e.ResultCode);
        writer.WriteString("redacted_summary", e.RedactedSummary);
        writer.WriteString("prev_hash", e.PrevHashHex);
        writer.WriteString("entry_hash", e.EntryHashHex);
        writer.WriteEndObject();
    }

    internal static void WriteCheckpointObject(Utf8JsonWriter writer, AuditSignedCheckpoint cp)
    {
        writer.WriteStartObject();
        writer.WriteNumber("event_seq", cp.EventSeq);
        writer.WriteString("event_type", cp.EventType);
        writer.WriteString("chain_head", cp.ChainHeadHex);
        writer.WriteString("envelope_b64", Convert.ToBase64String(cp.EnvelopeBytes));
        writer.WriteEndObject();
    }

    /// <summary>Parses a JSON array of entry objects (the journal replays entries in the receipt's own shape).</summary>
    internal static bool TryParseEntryArray(ReadOnlySpan<byte> arrayJson, out List<AuditEntry> entries, out string? error)
    {
        entries = new List<AuditEntry>();
        if (!StrictJsonReader.ValidateStructure(arrayJson, out error))
            return false;
        var reader = new Utf8JsonReader(arrayJson, StrictJsonReader.StrictOptions);
        if (!reader.Read())
        {
            error = "Empty entry array.";
            return false;
        }
        return TryReadEntries(ref reader, out entries, out error);
    }

    internal static bool TryParseCheckpointArray(ReadOnlySpan<byte> arrayJson, out List<AuditSignedCheckpoint> checkpoints, out string? error)
    {
        checkpoints = new List<AuditSignedCheckpoint>();
        if (!StrictJsonReader.ValidateStructure(arrayJson, out error))
            return false;
        var reader = new Utf8JsonReader(arrayJson, StrictJsonReader.StrictOptions);
        if (!reader.Read())
        {
            error = "Empty checkpoint array.";
            return false;
        }
        return TryReadCheckpoints(ref reader, out checkpoints, out error);
    }

    public static bool TryParseReceiptJson(
        ReadOnlySpan<byte> receiptJson,
        out AuditSessionReceipt? receipt,
        out string? error)
    {
        receipt = null;

        if (!StrictJsonReader.ValidateStructure(receiptJson, out var jsonError))
        {
            error = jsonError;
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(receiptJson, StrictJsonReader.StrictOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Receipt must be a JSON object.";
                return false;
            }

            long? version = null;
            string? localSessionId = null;
            string? sessionId = null;
            string? deviceKeyFp = null;
            string? spkiB64 = null;
            bool? closed = null;
            ulong? entryCount = null;
            string? chainHead = null;
            bool finalCheckpointSeen = false;
            AuditSignedCheckpoint? finalCheckpoint = null;
            List<AuditEntry>? entries = null;
            List<AuditSignedCheckpoint>? checkpoints = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Expected property name in receipt JSON.";
                    return false;
                }

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of receipt JSON.";
                    return false;
                }

                switch (prop)
                {
                    case "v":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var v) || v != 3)
                        {
                            error = "Receipt version v must equal 3.";
                            return false;
                        }
                        version = v;
                        break;
                    case "local_session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "local_session_id must be a string.";
                            return false;
                        }
                        localSessionId = reader.GetString();
                        break;
                    case "session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "session_id must be a string.";
                            return false;
                        }
                        sessionId = reader.GetString();
                        break;
                    case "device_key_fp":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "device_key_fp must be a string.";
                            return false;
                        }
                        deviceKeyFp = reader.GetString();
                        break;
                    case "device_key_spki_der":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "device_key_spki_der must be a string.";
                            return false;
                        }
                        spkiB64 = reader.GetString();
                        break;
                    case "closed":
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                        {
                            error = "closed must be a boolean.";
                            return false;
                        }
                        closed = reader.GetBoolean();
                        break;
                    case "entry_count":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var ec))
                        {
                            error = "entry_count must be a safe uint64.";
                            return false;
                        }
                        entryCount = ec;
                        break;
                    case "chain_head":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "chain_head must be a string.";
                            return false;
                        }
                        chainHead = reader.GetString();
                        break;
                    case "entries":
                        if (!TryReadEntries(ref reader, out entries, out error))
                            return false;
                        break;
                    case "checkpoints":
                        if (!TryReadCheckpoints(ref reader, out checkpoints, out error))
                            return false;
                        break;
                    case "final_checkpoint":
                        finalCheckpointSeen = true;
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            finalCheckpoint = null;
                        }
                        else if (!TryReadCheckpointObject(ref reader, out finalCheckpoint, out error))
                        {
                            return false;
                        }
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (version != 3 ||
                !StrictJsonReader.IsCanonicalUuid(localSessionId) ||
                sessionId is null ||
                (!string.IsNullOrEmpty(sessionId) && !StrictJsonReader.IsCanonicalUuid(sessionId)) ||
                !StrictJsonReader.IsLowercaseHex(deviceKeyFp, 64) ||
                !AssistPublicKey.TryDecodeSpkiBase64(spkiB64, out var spkiDer) ||
                closed is null ||
                entryCount is null ||
                chainHead is null ||
                !finalCheckpointSeen ||
                entries is null ||
                checkpoints is null)
            {
                error = "Receipt JSON is missing or has invalid required fields.";
                return false;
            }

            if (entryCount.Value != (ulong)entries.Count)
            {
                error = $"Receipt entry_count ({entryCount.Value}) does not match entries length ({entries.Count}).";
                return false;
            }

            var expectedChainHead = entries.Count > 0 ? entries[^1].EntryHashHex : string.Empty;
            if (!string.Equals(chainHead, expectedChainHead, StringComparison.Ordinal))
            {
                error = "Receipt chain_head does not match final entry entry_hash.";
                return false;
            }

            if (entries.Count > 0)
            {
                if (!string.Equals(localSessionId, entries[0].LocalSessionId, StringComparison.Ordinal))
                {
                    error = "Receipt local_session_id does not match entries[0].local_session_id.";
                    return false;
                }

                if (!string.Equals(sessionId, entries[^1].SessionId, StringComparison.Ordinal))
                {
                    error = "Receipt session_id does not match final entry session_id.";
                    return false;
                }
            }

            var expectedFinalCp = checkpoints.Count > 0 ? checkpoints[^1] : null;
            if (expectedFinalCp is null)
            {
                if (finalCheckpoint is not null)
                {
                    error = "Receipt final_checkpoint must be null when checkpoints array is empty.";
                    return false;
                }
            }
            else
            {
                if (finalCheckpoint is null ||
                    finalCheckpoint.EventSeq != expectedFinalCp.EventSeq ||
                    !string.Equals(finalCheckpoint.EventType, expectedFinalCp.EventType, StringComparison.Ordinal) ||
                    !string.Equals(finalCheckpoint.ChainHeadHex, expectedFinalCp.ChainHeadHex, StringComparison.Ordinal) ||
                    !finalCheckpoint.EnvelopeBytes.AsSpan().SequenceEqual(expectedFinalCp.EnvelopeBytes))
                {
                    error = "Receipt final_checkpoint does not match the last entry in checkpoints.";
                    return false;
                }
            }

            var actualFp = Convert.ToHexStringLower(SHA256.HashData(spkiDer));
            if (!string.Equals(actualFp, deviceKeyFp, StringComparison.Ordinal))
            {
                error = "Receipt device_key_fp does not match device_key_spki_der.";
                return false;
            }

            receipt = new AuditSessionReceipt(
                localSessionId!,
                sessionId,
                deviceKeyFp!,
                spkiDer,
                closed.Value,
                entries,
                checkpoints);
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid receipt JSON: {ex.Message}";
            return false;
        }
    }

    public static AuditVerificationResult VerifyReceiptJson(
        ReadOnlySpan<byte> receiptJson,
        ReadOnlySpan<byte> expectedDeviceSpkiDer,
        bool requireFinalCheckpoint = true,
        bool requireTerminalEvent = true)
    {
        if (!AssistPublicKey.IsValidCanonicalP256Spki(expectedDeviceSpkiDer))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.DeviceKeyMismatch,
                "Expected device public key SPKI is required and must be a canonical 91-byte P-256 key.");
        }

        if (!TryParseReceiptJson(receiptJson, out var receipt, out var error) || receipt is null)
            return AuditVerificationResult.Fail(AuditVerificationFailure.InvalidJson, error ?? "Invalid receipt JSON.");

        if (!CryptographicOperations.FixedTimeEquals(receipt.DeviceKeySpkiDer, expectedDeviceSpkiDer))
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.DeviceKeyMismatch,
                "Receipt device_key_spki_der does not match expected device key.");
        }

        if (requireTerminalEvent && !receipt.IsClosed)
        {
            return AuditVerificationResult.Fail(
                AuditVerificationFailure.MissingTerminalEvent,
                "Receipt is marked open (closed=false) where a closed terminal receipt is required.");
        }

        var mustHaveTerminal = requireTerminalEvent || receipt.IsClosed;
        var mustHaveFinalCp = requireFinalCheckpoint || receipt.IsClosed;
        return VerifyChain(
            receipt.Entries,
            receipt.Checkpoints,
            receipt.DeviceKeySpkiDer,
            requireFinalCheckpoint: mustHaveFinalCp,
            requireTerminalEvent: mustHaveTerminal);
    }

    internal static byte[] SerializeCheckpointPayload(
        string deviceKeyFpHex,
        string localSessionId,
        string sessionId,
        ulong eventSeq,
        string chainHeadHex,
        string eventType,
        ulong timestampMonoMs,
        ulong timestampUtcMs)
    {
        using var ms = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 3);
            writer.WriteString("device_key_fp", deviceKeyFpHex);
            writer.WriteString("local_session_id", localSessionId);
            writer.WriteString("session_id", sessionId);
            writer.WriteNumber("event_seq", eventSeq);
            writer.WriteString("chain_head", chainHeadHex);
            writer.WriteString("event_type", eventType);
            writer.WriteNumber("timestamp_mono_ms", timestampMonoMs);
            writer.WriteNumber("timestamp_utc_ms", timestampUtcMs);
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    private readonly record struct CheckpointPayload(
        string DeviceKeyFp,
        string LocalSessionId,
        string SessionId,
        ulong EventSeq,
        string ChainHeadHex,
        string EventType,
        ulong TimestampMonoMs,
        ulong TimestampUtcMs);

    private static bool TryParseCheckpointPayload(
        ReadOnlySpan<byte> payloadUtf8,
        out CheckpointPayload payload,
        out string? error)
    {
        payload = default;

        if (!StrictJsonReader.ValidateStructure(payloadUtf8, out var jsonError))
        {
            error = jsonError;
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(payloadUtf8, StrictJsonReader.StrictOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Checkpoint payload must be a JSON object.";
                return false;
            }

            long? v = null;
            string? deviceKeyFp = null;
            string? localSessionId = null;
            string? sessionId = null;
            ulong? eventSeq = null;
            string? chainHead = null;
            string? eventType = null;
            ulong? tsMono = null;
            ulong? tsUtc = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Expected property name in checkpoint payload.";
                    return false;
                }

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of checkpoint payload.";
                    return false;
                }

                switch (prop)
                {
                    case "v":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var parsedV) || parsedV != 3)
                        {
                            error = "Checkpoint v must equal 3.";
                            return false;
                        }
                        v = parsedV;
                        break;
                    case "device_key_fp":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "Checkpoint device_key_fp must be a string.";
                            return false;
                        }
                        deviceKeyFp = reader.GetString();
                        break;
                    case "local_session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "Checkpoint local_session_id must be a string.";
                            return false;
                        }
                        localSessionId = reader.GetString();
                        break;
                    case "session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "Checkpoint session_id must be a string.";
                            return false;
                        }
                        sessionId = reader.GetString();
                        break;
                    case "event_seq":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var seq))
                        {
                            error = "Checkpoint event_seq must be a safe uint64.";
                            return false;
                        }
                        eventSeq = seq;
                        break;
                    case "chain_head":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "Checkpoint chain_head must be a string.";
                            return false;
                        }
                        chainHead = reader.GetString();
                        break;
                    case "event_type":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "Checkpoint event_type must be a string.";
                            return false;
                        }
                        eventType = reader.GetString();
                        break;
                    case "timestamp_mono_ms":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var mono))
                        {
                            error = "Checkpoint timestamp_mono_ms must be a safe uint64.";
                            return false;
                        }
                        tsMono = mono;
                        break;
                    case "timestamp_utc_ms":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var utc))
                        {
                            error = "Checkpoint timestamp_utc_ms must be a safe uint64.";
                            return false;
                        }
                        tsUtc = utc;
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (v != 3 ||
                !StrictJsonReader.IsLowercaseHex(deviceKeyFp, 64) ||
                !StrictJsonReader.IsCanonicalUuid(localSessionId) ||
                sessionId is null ||
                (!string.IsNullOrEmpty(sessionId) && !StrictJsonReader.IsCanonicalUuid(sessionId)) ||
                eventSeq is null ||
                !StrictJsonReader.IsLowercaseHex(chainHead, 64) ||
                !AuditEventTypes.IsValid(eventType) ||
                tsMono is null ||
                tsUtc is null)
            {
                error = "Checkpoint payload is missing or has invalid fields.";
                return false;
            }

            payload = new CheckpointPayload(
                deviceKeyFp!,
                localSessionId!,
                sessionId,
                eventSeq.Value,
                chainHead!,
                eventType!,
                tsMono.Value,
                tsUtc.Value);
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid checkpoint JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryReadEntries(ref Utf8JsonReader reader, out List<AuditEntry> entries, out string? error)
    {
        entries = new List<AuditEntry>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "entries must be an array.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "entries elements must be objects.";
                return false;
            }

            ulong? eventSeq = null;
            string? localSessionId = null;
            string? sessionId = null;
            string? tHashHex = null;
            bool tHashSeen = false;
            ulong? tsMono = null;
            ulong? tsUtc = null;
            string? eventType = null;
            string? routeTemplate = null;
            string? routeClass = null;
            uint? grantEpoch = null;
            ulong? changeSeq = null;
            ushort? resultCode = null;
            string? redactedSummary = null;
            string? prevHashHex = null;
            string? entryHashHex = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Expected property name in audit entry.";
                    return false;
                }

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of audit entry.";
                    return false;
                }

                switch (prop)
                {
                    case "event_seq":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var seq))
                        {
                            error = "entry.event_seq invalid.";
                            return false;
                        }
                        eventSeq = seq;
                        break;
                    case "local_session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.local_session_id must be a string.";
                            return false;
                        }
                        localSessionId = reader.GetString();
                        break;
                    case "session_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.session_id must be a string.";
                            return false;
                        }
                        sessionId = reader.GetString();
                        break;
                    case "t_hash":
                        tHashSeen = true;
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            tHashHex = null;
                        }
                        else if (reader.TokenType == JsonTokenType.String)
                        {
                            tHashHex = reader.GetString();
                        }
                        else
                        {
                            error = "entry.t_hash must be null or 64-char hex string.";
                            return false;
                        }
                        break;
                    case "timestamp_mono_ms":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var mono))
                        {
                            error = "entry.timestamp_mono_ms invalid.";
                            return false;
                        }
                        tsMono = mono;
                        break;
                    case "timestamp_utc_ms":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var utc))
                        {
                            error = "entry.timestamp_utc_ms invalid.";
                            return false;
                        }
                        tsUtc = utc;
                        break;
                    case "event_type":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.event_type must be a string.";
                            return false;
                        }
                        eventType = reader.GetString();
                        break;
                    case "route_template":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.route_template must be a string.";
                            return false;
                        }
                        routeTemplate = reader.GetString();
                        break;
                    case "route_class":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.route_class must be a string.";
                            return false;
                        }
                        routeClass = reader.GetString();
                        break;
                    case "grant_epoch":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var ge) || ge > uint.MaxValue)
                        {
                            error = "entry.grant_epoch invalid.";
                            return false;
                        }
                        grantEpoch = (uint)ge;
                        break;
                    case "change_seq":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var cs))
                        {
                            error = "entry.change_seq invalid.";
                            return false;
                        }
                        changeSeq = cs;
                        break;
                    case "result_code":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var rc) || rc > ushort.MaxValue)
                        {
                            error = "entry.result_code invalid.";
                            return false;
                        }
                        resultCode = (ushort)rc;
                        break;
                    case "redacted_summary":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.redacted_summary must be a string.";
                            return false;
                        }
                        redactedSummary = reader.GetString();
                        break;
                    case "prev_hash":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.prev_hash must be a string.";
                            return false;
                        }
                        prevHashHex = reader.GetString();
                        break;
                    case "entry_hash":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "entry.entry_hash must be a string.";
                            return false;
                        }
                        entryHashHex = reader.GetString();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (eventSeq is null ||
                string.IsNullOrEmpty(localSessionId) ||
                sessionId is null ||
                !tHashSeen ||
                tsMono is null ||
                tsUtc is null ||
                string.IsNullOrEmpty(eventType) ||
                routeTemplate is null ||
                routeClass is null ||
                grantEpoch is null ||
                changeSeq is null ||
                resultCode is null ||
                redactedSummary is null ||
                !StrictJsonReader.IsLowercaseHex(prevHashHex, 64) ||
                !StrictJsonReader.IsLowercaseHex(entryHashHex, 64))
            {
                error = "Audit entry is missing or has invalid required fields.";
                return false;
            }

            byte[]? tHashBytes = null;
            if (tHashHex is not null)
            {
                if (!StrictJsonReader.IsLowercaseHex(tHashHex, 64))
                {
                    error = "entry.t_hash must be 64-char lowercase hex.";
                    return false;
                }
                tHashBytes = Convert.FromHexString(tHashHex);
            }

            entries.Add(new AuditEntry(
                eventSeq.Value,
                localSessionId,
                sessionId,
                tHashBytes,
                tsMono.Value,
                tsUtc.Value,
                eventType,
                routeTemplate,
                routeClass,
                grantEpoch.Value,
                changeSeq.Value,
                resultCode.Value,
                redactedSummary,
                Convert.FromHexString(prevHashHex!),
                Convert.FromHexString(entryHashHex!)));
        }

        error = "Unexpected end of entries array.";
        return false;
    }

    private static bool TryReadCheckpoints(ref Utf8JsonReader reader, out List<AuditSignedCheckpoint> checkpoints, out string? error)
    {
        checkpoints = new List<AuditSignedCheckpoint>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "checkpoints must be an array.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                error = null;
                return true;
            }

            if (!TryReadCheckpointObject(ref reader, out var checkpoint, out error) || checkpoint is null)
                return false;

            checkpoints.Add(checkpoint);
        }

        error = "Unexpected end of checkpoints array.";
        return false;
    }

    private static bool TryReadCheckpointObject(ref Utf8JsonReader reader, out AuditSignedCheckpoint? checkpoint, out string? error)
    {
        checkpoint = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "checkpoint element must be an object.";
            return false;
        }

        ulong? eventSeq = null;
        string? eventType = null;
        string? chainHeadHex = null;
        string? envelopeB64 = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Expected property name in checkpoint entry.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = "Unexpected end of checkpoint entry.";
                return false;
            }

            switch (prop)
            {
                case "event_seq":
                    if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var seq))
                    {
                        error = "checkpoint.event_seq invalid.";
                        return false;
                    }
                    eventSeq = seq;
                    break;
                case "event_type":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "checkpoint.event_type must be a string.";
                        return false;
                    }
                    eventType = reader.GetString();
                    break;
                case "chain_head":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "checkpoint.chain_head must be a string.";
                        return false;
                    }
                    chainHeadHex = reader.GetString();
                    break;
                case "envelope_b64":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "checkpoint.envelope_b64 must be a string.";
                        return false;
                    }
                    envelopeB64 = reader.GetString();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (eventSeq is null ||
            string.IsNullOrEmpty(eventType) ||
            !StrictJsonReader.IsLowercaseHex(chainHeadHex, 64) ||
            string.IsNullOrWhiteSpace(envelopeB64))
        {
            error = "Checkpoint entry is missing or has invalid fields.";
            return false;
        }

        byte[] envBytes;
        try
        {
            envBytes = Convert.FromBase64String(envelopeB64);
        }
        catch (FormatException)
        {
            error = "checkpoint.envelope_b64 is not valid base64.";
            return false;
        }

        checkpoint = new AuditSignedCheckpoint(eventSeq.Value, eventType, chainHeadHex!, envBytes);
        error = null;
        return true;
    }
}
