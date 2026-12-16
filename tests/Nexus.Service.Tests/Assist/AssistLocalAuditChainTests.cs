using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistLocalAuditChainTests : IDisposable
{
    private readonly string _tempRoot;

    public AssistLocalAuditChainTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexus-assist-audit-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    [Fact]
    public void AuditChain_MatchesIndependentPythonHashes_AndVerifiesReceipt()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var deviceKey = keyStore.GetOrCreateKey();

        var localSessionId = "11111111-2222-3333-4444-555555555555";
        var cloudSessionId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var tHash = SHA256.HashData("transcript-test"u8);

        var started = auditStore.StartSession(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.OfferCreated,
                TimestampMonoMs: 1000,
                TimestampUtcMs: 1_790_000_000_000));

        Assert.Single(started.Entries);
        Assert.Equal(AuditEntry.GenesisPrevHash, started.Entries[0].PrevHash);
        Assert.Equal("932bbbac1710a3708d8cb3fc547afcddf17e55f534459e006098eeeed553ed2e", started.Entries[0].EntryHashHex);
        Assert.False(started.IsClosed);

        var e1 = auditStore.Append(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.HandshakeComplete,
                TimestampMonoMs: 2000,
                TimestampUtcMs: 1_790_000_001_000,
                SessionId: cloudSessionId,
                TranscriptHash: tHash));
        Assert.Equal(1UL, e1.EventSeq);
        Assert.Equal(started.Entries[0].EntryHash, e1.PrevHash);
        Assert.Equal("8949ee5aa0c3abd6ef2990ffe393f52dc8c9bbf06c180d38937c67d9b9779d57", e1.EntryHashHex);

        var e2 = auditStore.Append(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.IdentityDecision,
                TimestampMonoMs: 3000,
                TimestampUtcMs: 1_790_000_002_000,
                RedactedSummary: "allowed"));
        Assert.Equal(2UL, e2.EventSeq);
        Assert.Equal("58956e80e3ff9aaddb4c240d800291ebeb9a6647aeff655197a8112a10a5da8d", e2.EntryHashHex);

        var e3 = auditStore.Append(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.RouteRequest,
                TimestampMonoMs: 4000,
                TimestampUtcMs: 1_790_000_003_000,
                RouteTemplate: "/lighting/brightness",
                RouteClass: AuditRouteClasses.Change,
                GrantEpoch: 1,
                ChangeSeq: 1,
                ResultCode: 200,
                RedactedSummary: "brightness=80"));
        Assert.Equal(3UL, e3.EventSeq);
        Assert.Equal("cc44dbc8e6d1392806fb21c1b6a0e9ce2c9c286dd95ad15f6d4ea1abe94a9b34", e3.EntryHashHex);

        var finalized = auditStore.FinalizeSession(
            localSessionId,
            timestampMonoMs: 5000,
            timestampUtcMs: 1_790_000_004_000,
            sessionId: cloudSessionId,
            transcriptHash: tHash,
            endReason: "customer_end",
            grantEpoch: 1);

        Assert.True(finalized.IsClosed);
        Assert.Equal(5, finalized.Entries.Count);
        Assert.Equal("f4bef01d192719df4d20e6fe56eb7d7c9cd0f4370a844ff7a7d657d56004d2d2", finalized.Entries[4].EntryHashHex);
        Assert.Equal(3, finalized.Checkpoints.Count);
        Assert.NotNull(finalized.FinalCheckpoint);
        Assert.Equal(4UL, finalized.FinalCheckpoint!.EventSeq);

        var verify = AuditChainVerifier.VerifyChain(
            finalized.Entries,
            finalized.Checkpoints,
            deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(verify.IsValid);

        // Closed session refuses further appends.
        Assert.Throws<InvalidOperationException>(() => auditStore.Append(
            localSessionId,
            new AuditEntryInput(AuditEventTypes.RouteRequest, 6000, 1_790_000_005_000)));

        // Receipt export and standalone verification pass.
        var receiptJson = auditStore.ExportReceiptJson(localSessionId);
        var receiptVerify = AuditChainVerifier.VerifyReceiptJson(receiptJson, deviceKey.PublicKeySpkiDer.Span);
        Assert.True(receiptVerify.IsValid);
    }

    [Fact]
    public void AuditChain_CheckpointRulesForGrantExtensionAndViewNeverRoutes()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var deviceKey = keyStore.GetOrCreateKey();

        var localSessionId = "44444444-2222-3333-4444-555555555555";
        var cloudSessionId = "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee";
        var tHash = SHA256.HashData("transcript-milestones"u8);

        auditStore.StartSession(localSessionId, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.HandshakeComplete, 200, 1_790_000_000_200, cloudSessionId, tHash));
        // Non-checkpointed view and never route requests.
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.RouteRequest, 300, 1_790_000_000_300, RouteTemplate: "/sensors", RouteClass: AuditRouteClasses.View, ResultCode: 200));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.RouteRequest, 400, 1_790_000_000_400, RouteTemplate: "/auth/token", RouteClass: AuditRouteClasses.Never, ResultCode: 403));
        // Required checkpoints: write_grant_decision, write_grant_revoked, session_extended.
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.WriteGrantDecision, 500, 1_790_000_000_500, GrantEpoch: 1, RedactedSummary: "granted"));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.WriteGrantRevoked, 600, 1_790_000_000_600, GrantEpoch: 1, RedactedSummary: "customer_revoked"));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.SessionExtended, 700, 1_790_000_000_700, RedactedSummary: "+1800s"));
        var finalized = auditStore.FinalizeSession(localSessionId, 800, 1_790_000_000_800, cloudSessionId, tHash, "customer_end");

        // Exactly 4 checkpoints: seq 4 (write_grant_decision), 5 (write_grant_revoked), 6 (session_extended), 7 (session_end).
        // View (seq 2) and Never (seq 3) must NOT have checkpoints.
        Assert.Equal(4, finalized.Checkpoints.Count);
        Assert.Equal(new ulong[] { 4, 5, 6, 7 }, new[]
        {
            finalized.Checkpoints[0].EventSeq,
            finalized.Checkpoints[1].EventSeq,
            finalized.Checkpoints[2].EventSeq,
            finalized.Checkpoints[3].EventSeq,
        });

        Assert.True(AuditChainVerifier.VerifyChain(
            finalized.Entries, finalized.Checkpoints, deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true, requireTerminalEvent: true).IsValid);

        // Removing an intermediate required checkpoint (seq 4) must fail with MissingRequiredCheckpoint.
        var missingMid = new List<AuditSignedCheckpoint>(finalized.Checkpoints);
        missingMid.RemoveAt(0);
        var missingMidRes = AuditChainVerifier.VerifyChain(
            finalized.Entries, missingMid, deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true, requireTerminalEvent: true);
        Assert.False(missingMidRes.IsValid);
        Assert.Equal(AuditVerificationFailure.MissingRequiredCheckpoint, missingMidRes.Failure);
        Assert.Equal(4UL, missingMidRes.FailedEventSeq);
    }

    [Fact]
    public void AuditChain_DetectsTailTruncationHeaderTamperingAndChainAnomalies()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var deviceKey = keyStore.GetOrCreateKey();

        var localSessionId = "22222222-3333-4444-5555-666666666666";
        var cloudSessionId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var tHash = SHA256.HashData("transcript-tamper"u8);

        auditStore.StartSession(localSessionId, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.HandshakeComplete, 200, 1_790_000_000_200, cloudSessionId, tHash));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.IdentityDecision, 300, 1_790_000_000_300, RedactedSummary: "allowed"));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.Download, 400, 1_790_000_000_400, RedactedSummary: "support_bundle"));
        var receipt = auditStore.FinalizeSession(localSessionId, 500, 1_790_000_000_500, cloudSessionId, tHash, "customer_end");

        // 1. Tail truncation back to an earlier checkpoint (identity_decision at seq 2):
        //    even though seq 2 has a valid checkpoint, missing terminal event MUST be detected!
        var truncatedEntries = new List<AuditEntry> { receipt.Entries[0], receipt.Entries[1], receipt.Entries[2] };
        var truncatedCheckpoints = new List<AuditSignedCheckpoint> { receipt.Checkpoints[0] };
        var truncChainRes = AuditChainVerifier.VerifyChain(
            truncatedEntries, truncatedCheckpoints, deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true, requireTerminalEvent: true);
        Assert.False(truncChainRes.IsValid);
        Assert.Equal(AuditVerificationFailure.MissingTerminalEvent, truncChainRes.Failure);

        // Tail-truncated receipt JSON marked closed=true or closed=false both fail VerifyReceiptJson.
        var truncClosedReceipt = new AuditSessionReceipt(
            localSessionId, cloudSessionId, deviceKey.FingerprintHex, deviceKey.PublicKeySpkiDer.ToArray(),
            IsClosed: true, truncatedEntries, truncatedCheckpoints);
        var truncClosedRes = AuditChainVerifier.VerifyReceiptJson(
            AuditChainVerifier.SerializeReceiptJson(truncClosedReceipt), deviceKey.PublicKeySpkiDer.Span);
        Assert.False(truncClosedRes.IsValid);
        Assert.Equal(AuditVerificationFailure.MissingTerminalEvent, truncClosedRes.Failure);

        var truncOpenReceipt = truncClosedReceipt with { IsClosed = false };
        var truncOpenRes = AuditChainVerifier.VerifyReceiptJson(
            AuditChainVerifier.SerializeReceiptJson(truncOpenReceipt), deviceKey.PublicKeySpkiDer.Span);
        Assert.False(truncOpenRes.IsValid);
        Assert.Equal(AuditVerificationFailure.MissingTerminalEvent, truncOpenRes.Failure);

        // 2. Unsigned receipt header tampering (entry_count, chain_head, local_session_id) and pinned SPKI enforcement.
        var validJsonBytes = AuditChainVerifier.SerializeReceiptJson(receipt);
        var validJson = Encoding.UTF8.GetString(validJsonBytes);
        var badCountJson = Encoding.UTF8.GetBytes(validJson.Replace("\"entry_count\": 5", "\"entry_count\": 4", StringComparison.Ordinal));
        Assert.Equal(AuditVerificationFailure.InvalidJson, AuditChainVerifier.VerifyReceiptJson(badCountJson, deviceKey.PublicKeySpkiDer.Span).Failure);

        var badHeadJson = Encoding.UTF8.GetBytes(validJson.Replace(
            $"\"chain_head\": \"{receipt.ChainHeadHex}\"",
            $"\"chain_head\": \"{new string('0', 64)}\"",
            StringComparison.Ordinal));
        Assert.Equal(AuditVerificationFailure.InvalidJson, AuditChainVerifier.VerifyReceiptJson(badHeadJson, deviceKey.PublicKeySpkiDer.Span).Failure);

        // Empty or mismatched expectedDeviceSpkiDer must fail with DeviceKeyMismatch.
        Assert.Equal(AuditVerificationFailure.DeviceKeyMismatch,
            AuditChainVerifier.VerifyReceiptJson(validJsonBytes, ReadOnlySpan<byte>.Empty).Failure);
        using (var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            Assert.Equal(AuditVerificationFailure.DeviceKeyMismatch,
                AuditChainVerifier.VerifyReceiptJson(validJsonBytes, wrongKey.ExportSubjectPublicKeyInfo()).Failure);
        }

        // 3. EmptyChain, InvalidGenesisPrevHash, SequenceMismatch, LocalSessionIdMismatch.
        Assert.Equal(AuditVerificationFailure.EmptyChain,
            AuditChainVerifier.VerifyChain(Array.Empty<AuditEntry>(), Array.Empty<AuditSignedCheckpoint>(), deviceKey.PublicKeySpkiDer.Span).Failure);

        var badGenesis = new List<AuditEntry>(receipt.Entries);
        var nonZeroPrev = new byte[32];
        nonZeroPrev[0] = 1;
        badGenesis[0] = badGenesis[0] with { PrevHash = nonZeroPrev };
        Assert.Equal(AuditVerificationFailure.InvalidGenesisPrevHash,
            AuditChainVerifier.VerifyChain(badGenesis, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        var badSeq = new List<AuditEntry>(receipt.Entries);
        badSeq[1] = badSeq[1] with { EventSeq = 99 };
        Assert.Equal(AuditVerificationFailure.SequenceMismatch,
            AuditChainVerifier.VerifyChain(badSeq, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        var badLocalSid = new List<AuditEntry>(receipt.Entries);
        badLocalSid[1] = badLocalSid[1] with { LocalSessionId = "99999999-3333-4444-5555-666666666666" };
        Assert.Equal(AuditVerificationFailure.LocalSessionIdMismatch,
            AuditChainVerifier.VerifyChain(badLocalSid, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        // 4. Non-monotonic timestamp_mono_ms rejected.
        var regressedTs = new List<AuditEntry>(receipt.Entries);
        regressedTs[2] = regressedTs[2] with { TimestampMonoMs = 150 };
        Assert.Equal(AuditVerificationFailure.NonMonotonicTimestamp,
            AuditChainVerifier.VerifyChain(regressedTs, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        // 5. Missing t_hash after handshake_complete rejected.
        var missingTHash = new List<AuditEntry>(receipt.Entries);
        missingTHash[2] = missingTHash[2] with { TranscriptHash = null };
        Assert.Equal(AuditVerificationFailure.TranscriptHashMismatch,
            AuditChainVerifier.VerifyChain(missingTHash, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        // 6. Wrong domain separator in checkpoint envelope rejected.
        var badDomainPayload = AuditChainVerifier.SerializeCheckpointPayload(
            deviceKey.FingerprintHex, localSessionId, cloudSessionId, 4, receipt.Entries[4].EntryHashHex,
            AuditEventTypes.SessionEnd, 500, 1_790_000_000_500);
        var badDomainEnv = SignedEnvelope.Create(
            AssistDomainSeparators.Lease, deviceKey.FingerprintHex, badDomainPayload,
            sigInput => deviceKey.SignData(sigInput.Span));
        var badDomainCps = new List<AuditSignedCheckpoint>(receipt.Checkpoints);
        badDomainCps[^1] = badDomainCps[^1] with { EnvelopeBytes = badDomainEnv };
        Assert.Equal(AuditVerificationFailure.InvalidCheckpointSignature,
            AuditChainVerifier.VerifyChain(receipt.Entries, badDomainCps, deviceKey.PublicKeySpkiDer.Span).Failure);

        // 7. Checkpoint payload field mismatch (tampered chain_head inside validly signed checkpoint).
        var badPayload = AuditChainVerifier.SerializeCheckpointPayload(
            deviceKey.FingerprintHex, localSessionId, cloudSessionId, 4, new string('f', 64),
            AuditEventTypes.SessionEnd, 500, 1_790_000_000_500);
        var badPayloadEnv = SignedEnvelope.Create(
            AssistDomainSeparators.LocalAudit, deviceKey.FingerprintHex, badPayload,
            sigInput => deviceKey.SignData(sigInput.Span));
        var badPayloadCps = new List<AuditSignedCheckpoint>(receipt.Checkpoints);
        badPayloadCps[^1] = badPayloadCps[^1] with { EnvelopeBytes = badPayloadEnv };
        Assert.Equal(AuditVerificationFailure.CheckpointMismatch,
            AuditChainVerifier.VerifyChain(receipt.Entries, badPayloadCps, deviceKey.PublicKeySpkiDer.Span).Failure);

        // 8. Tampered entry, broken prev_hash link, corrupted sig, wrong key.
        var tamperedEntries = new List<AuditEntry>(receipt.Entries);
        tamperedEntries[3] = tamperedEntries[3] with { RedactedSummary = "tampered_bundle" };
        Assert.Equal(AuditVerificationFailure.EntryHashMismatch,
            AuditChainVerifier.VerifyChain(tamperedEntries, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        var brokenLinkEntries = new List<AuditEntry>(receipt.Entries);
        var badPrev = (byte[])brokenLinkEntries[4].PrevHash.Clone();
        badPrev[0] ^= 0xFF;
        brokenLinkEntries[4] = brokenLinkEntries[4] with { PrevHash = badPrev };
        Assert.Equal(AuditVerificationFailure.BrokenHashLink,
            AuditChainVerifier.VerifyChain(brokenLinkEntries, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span).Failure);

        var badSigCps = new List<AuditSignedCheckpoint>(receipt.Checkpoints);
        var badEnv = (byte[])badSigCps[^1].EnvelopeBytes.Clone();
        badEnv[^1] ^= 0xAA;
        badSigCps[^1] = badSigCps[^1] with { EnvelopeBytes = badEnv };
        Assert.Equal(AuditVerificationFailure.InvalidCheckpointSignature,
            AuditChainVerifier.VerifyChain(receipt.Entries, badSigCps, deviceKey.PublicKeySpkiDer.Span).Failure);

        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(AuditVerificationFailure.InvalidCheckpointSignature,
            AuditChainVerifier.VerifyChain(receipt.Entries, receipt.Checkpoints, otherKey.ExportSubjectPublicKeyInfo()).Failure);
    }

    [Fact]
    public void AuditChain_AppendFailsClosedOnTamperedDiskChainAndBlocksNewSessions()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var localSessionId = "55555555-4444-5555-6666-777777777777";

        auditStore.StartSession(localSessionId, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.IdentityDecision, 200, 1_790_000_000_200, RedactedSummary: "allowed"));

        // Tamper with the persisted file on disk before next Append.
        var filePath = Path.Combine(auditStore.AuditDirectoryPath, localSessionId + ".json");
        var text = File.ReadAllText(filePath).Replace("\"allowed\"", "\"tampered\"", StringComparison.Ordinal);
        File.WriteAllText(filePath, text);

        Assert.Throws<InvalidOperationException>(() =>
            auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.Download, 300, 1_790_000_000_300)));

        Assert.True(auditStore.IsChainIntegrityCompromised);
        Assert.Contains(filePath, auditStore.CompromisedSessionFiles);

        // Broken chain fails closed for new sessions.
        Assert.Throws<InvalidOperationException>(() =>
            auditStore.StartSession("66666666-4444-5555-6666-777777777777",
                new AuditEntryInput(AuditEventTypes.OfferCreated, 400, 1_790_000_000_400)));
    }

    [Fact]
    public void AuditChain_RecoverUnclosedSessions_RecoversCleanChainAndFailsClosedOnTamperingOrCorruptJson()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var deviceKey = keyStore.GetOrCreateKey();

        // 1. Clean unclosed session recovers with session_abrupted + valid checkpoint.
        var cleanSid = "33333333-4444-5555-6666-777777777777";
        auditStore.StartSession(cleanSid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(cleanSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 200, 1_790_000_000_200, RedactedSummary: "allowed"));

        var cleanRecovered = auditStore.RecoverUnclosedSessions(timestampMonoMs: 500, timestampUtcMs: 1_790_000_005_000);
        Assert.Single(cleanRecovered);
        Assert.Contains(cleanSid, cleanRecovered);
        Assert.False(auditStore.IsChainIntegrityCompromised);

        var loadedClean = auditStore.LoadSession(cleanSid)!;
        Assert.True(loadedClean.IsClosed);
        Assert.Equal(AuditEventTypes.SessionAbrupted, loadedClean.Entries[^1].EventType);
        Assert.True(AuditChainVerifier.VerifyChain(
            loadedClean.Entries, loadedClean.Checkpoints, deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true, requireTerminalEvent: true).IsValid);

        // 2. Tampered unclosed session with a signed checkpoint after an earlier milestone MUST NOT be
        //    silently truncated or resigned; it must be flagged compromised and fail closed.
        var tamperedSid = "77777777-4444-5555-6666-777777777777";
        auditStore.StartSession(tamperedSid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(tamperedSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 200, 1_790_000_000_200, RedactedSummary: "allowed"));
        auditStore.Append(tamperedSid, new AuditEntryInput(AuditEventTypes.Download, 300, 1_790_000_000_300, RedactedSummary: "support_bundle"));
        var tamperedFile = Path.Combine(auditStore.AuditDirectoryPath, tamperedSid + ".json");
        var tamperedContent = File.ReadAllText(tamperedFile).Replace("support_bundle", "laundered_tail", StringComparison.Ordinal);
        File.WriteAllText(tamperedFile, tamperedContent);

        var tamperedRecovered = auditStore.RecoverUnclosedSessions(timestampMonoMs: 550, timestampUtcMs: 1_790_000_005_500);
        Assert.Empty(tamperedRecovered);
        Assert.True(auditStore.IsChainIntegrityCompromised);
        Assert.Contains(tamperedFile, auditStore.CompromisedSessionFiles);
        // Tampered file must not be overwritten with a clean closed session_abrupted receipt.
        Assert.Equal(tamperedContent, File.ReadAllText(tamperedFile));

        // 3. Corrupt JSON file in audit directory is NOT silently skipped; marks store compromised and blocks new sessions.
        var corruptFile = Path.Combine(auditStore.AuditDirectoryPath, "88888888-4444-5555-6666-777777777777.json");
        File.WriteAllText(corruptFile, "{not valid json");
        _ = auditStore.RecoverUnclosedSessions(timestampMonoMs: 600, timestampUtcMs: 1_790_000_006_000);
        Assert.True(auditStore.IsChainIntegrityCompromised);
        Assert.Contains(corruptFile, auditStore.CompromisedSessionFiles);
        Assert.Throws<InvalidOperationException>(() =>
            auditStore.StartSession("99999999-4444-5555-6666-777777777777",
                new AuditEntryInput(AuditEventTypes.OfferCreated, 700, 1_790_000_007_000)));
    }

    [Fact]
    public void AuditChain_AppendRejectsNonUuidSessionIdAndSessionOrTranscriptMutationBeforePersisting()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        var deviceKey = keyStore.GetOrCreateKey();

        var localSid = "abababab-4444-5555-6666-777777777777";
        var cloudSid1 = "11111111-aaaa-bbbb-cccc-111111111111";
        var cloudSid2 = "22222222-aaaa-bbbb-cccc-222222222222";
        var tHash1 = SHA256.HashData("transcript-1"u8);
        var tHash2 = SHA256.HashData("transcript-2"u8);

        // Non-UUID sessionId on StartSession rejected.
        Assert.Throws<ArgumentException>(() =>
            auditStore.StartSession(localSid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100, SessionId: "not-a-uuid")));

        auditStore.StartSession(localSid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSid, new AuditEntryInput(AuditEventTypes.HandshakeComplete, 200, 1_790_000_000_200, SessionId: cloudSid1, TranscriptHash: tHash1));

        // Non-UUID sessionId on Append rejected.
        Assert.Throws<ArgumentException>(() =>
            auditStore.Append(localSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 250, 1_790_000_000_250, SessionId: "UPPERCASE-NOT-UUID")));

        // Changing established session_id rejected without corrupting chain.
        Assert.Throws<ArgumentException>(() =>
            auditStore.Append(localSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 250, 1_790_000_000_250, SessionId: cloudSid2)));

        // Changing established t_hash or passing wrong length rejected without corrupting chain.
        Assert.Throws<ArgumentException>(() =>
            auditStore.Append(localSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 250, 1_790_000_000_250, TranscriptHash: tHash2)));
        Assert.Throws<ArgumentException>(() =>
            auditStore.Append(localSid, new AuditEntryInput(AuditEventTypes.IdentityDecision, 250, 1_790_000_000_250, TranscriptHash: new byte[16])));

        // Chain remains intact and can still be finalized cleanly.
        var finalized = auditStore.FinalizeSession(localSid, 300, 1_790_000_000_300, cloudSid1, tHash1, "customer_end");
        Assert.True(AuditChainVerifier.VerifyChain(
            finalized.Entries, finalized.Checkpoints, deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true, requireTerminalEvent: true).IsValid);
    }

    [Fact]
    public void AuditChain_RecoverRefusesDeviceKeyMismatch()
    {
        var keyRoot1 = Path.Combine(_tempRoot, "key1");
        var keyRoot2 = Path.Combine(_tempRoot, "key2");
        using var keyStore1 = new ProtectedFileDeviceIdentityKeyStore(keyRoot1);
        using var keyStore2 = new ProtectedFileDeviceIdentityKeyStore(keyRoot2);

        var store1 = new LocalAuditChainStore(keyStore1, _tempRoot);
        var sid = "12121212-4444-5555-6666-777777777777";
        store1.StartSession(sid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));

        // Second store with a different device key must refuse to recover/overwrite and mark compromised.
        var store2 = new LocalAuditChainStore(keyStore2, _tempRoot);
        var recovered = store2.RecoverUnclosedSessions(200, 1_790_000_000_200);
        Assert.Empty(recovered);
        Assert.True(store2.IsChainIntegrityCompromised);
    }

    [Fact]
    public void AuditChain_RejectsDuplicateInvalidLocalSessionIdAndFlushFailure()
    {
        using var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);

        // Invalid localSessionId rejected.
        Assert.Throws<ArgumentException>(() =>
            auditStore.StartSession("not-a-uuid", new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100)));

        var sid = "34343434-4444-5555-6666-777777777777";
        auditStore.StartSession(sid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));

        // Duplicate localSessionId rejected.
        Assert.Throws<InvalidOperationException>(() =>
            auditStore.StartSession(sid, new AuditEntryInput(AuditEventTypes.OfferCreated, 200, 1_790_000_000_200)));

        // Flush failure when audit directory is blocked by a file at the directory path.
        var blockedRoot = Path.Combine(_tempRoot, "blocked");
        Directory.CreateDirectory(Path.Combine(blockedRoot, "assist"));
        File.WriteAllText(Path.Combine(blockedRoot, "assist", "audit"), "not-a-directory");
        var blockedStore = new LocalAuditChainStore(keyStore, blockedRoot);
        Assert.ThrowsAny<IOException>(() =>
            blockedStore.StartSession(sid, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100)));
    }
}
