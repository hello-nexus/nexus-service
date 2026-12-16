using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Audit;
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
    public void AuditChain_AppendSignFinalizeExportAndVerifyReceipt()
    {
        var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        using var deviceKey = keyStore.GetOrCreateKey();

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

        var e2 = auditStore.Append(
            localSessionId,
            new AuditEntryInput(
                EventType: AuditEventTypes.IdentityDecision,
                TimestampMonoMs: 3000,
                TimestampUtcMs: 1_790_000_002_000,
                RedactedSummary: "allowed"));
        Assert.Equal(2UL, e2.EventSeq);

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
        // Checkpoints at identity_decision (seq 2), change route_request (seq 3), session_end (seq 4).
        Assert.Equal(3, finalized.Checkpoints.Count);
        Assert.NotNull(finalized.FinalCheckpoint);
        Assert.Equal(4UL, finalized.FinalCheckpoint!.EventSeq);

        // Full chain verification passes.
        var verify = AuditChainVerifier.VerifyChain(
            finalized.Entries,
            finalized.Checkpoints,
            deviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true);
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
    public void AuditChain_DetectsTamperedEntryBrokenLinkBadSignatureAndWrongKey()
    {
        var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        using var deviceKey = keyStore.GetOrCreateKey();

        var localSessionId = "22222222-3333-4444-5555-666666666666";
        auditStore.StartSession(localSessionId, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.Download, 200, 1_790_000_000_200, RedactedSummary: "support_bundle"));
        var receipt = auditStore.FinalizeSession(localSessionId, 300, 1_790_000_000_300, "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", null, "customer_end");

        // 1. Tamper with entry summary.
        var tamperedEntries = new List<AuditEntry>(receipt.Entries);
        tamperedEntries[1] = tamperedEntries[1] with { RedactedSummary = "tampered_bundle" };
        var tamperRes = AuditChainVerifier.VerifyChain(tamperedEntries, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span);
        Assert.False(tamperRes.IsValid);
        Assert.Equal(AuditVerificationFailure.EntryHashMismatch, tamperRes.Failure);
        Assert.Equal(1UL, tamperRes.FailedEventSeq);

        // 2. Tamper with prev_hash link.
        var brokenLinkEntries = new List<AuditEntry>(receipt.Entries);
        var badPrev = (byte[])brokenLinkEntries[2].PrevHash.Clone();
        badPrev[0] ^= 0xFF;
        brokenLinkEntries[2] = brokenLinkEntries[2] with { PrevHash = badPrev };
        var brokenLinkRes = AuditChainVerifier.VerifyChain(brokenLinkEntries, receipt.Checkpoints, deviceKey.PublicKeySpkiDer.Span);
        Assert.False(brokenLinkRes.IsValid);
        Assert.Equal(AuditVerificationFailure.BrokenHashLink, brokenLinkRes.Failure);
        Assert.Equal(2UL, brokenLinkRes.FailedEventSeq);

        // 3. Corrupt checkpoint signature.
        var badCheckpoints = new List<AuditSignedCheckpoint>(receipt.Checkpoints);
        var badEnv = (byte[])badCheckpoints[^1].EnvelopeBytes.Clone();
        badEnv[^1] ^= 0xAA;
        badCheckpoints[^1] = badCheckpoints[^1] with { EnvelopeBytes = badEnv };
        var badSigRes = AuditChainVerifier.VerifyChain(receipt.Entries, badCheckpoints, deviceKey.PublicKeySpkiDer.Span);
        Assert.False(badSigRes.IsValid);
        Assert.Equal(AuditVerificationFailure.InvalidCheckpointSignature, badSigRes.Failure);

        // 4. Verify with wrong device key.
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var wrongKeyRes = AuditChainVerifier.VerifyChain(receipt.Entries, receipt.Checkpoints, otherKey.ExportSubjectPublicKeyInfo());
        Assert.False(wrongKeyRes.IsValid);
        Assert.Equal(AuditVerificationFailure.InvalidCheckpointSignature, wrongKeyRes.Failure);

        // 5. Missing final checkpoint rejected when required.
        var missingFinal = new List<AuditSignedCheckpoint> { receipt.Checkpoints[0] };
        var missingFinalRes = AuditChainVerifier.VerifyChain(receipt.Entries, missingFinal, deviceKey.PublicKeySpkiDer.Span, requireFinalCheckpoint: true);
        Assert.False(missingFinalRes.IsValid);
        Assert.Equal(AuditVerificationFailure.MissingFinalCheckpoint, missingFinalRes.Failure);

        // 6. Tampered exported receipt JSON fails verification.
        var receiptJsonText = Encoding.UTF8.GetString(auditStore.ExportReceiptJson(localSessionId));
        var tamperedJson = Encoding.UTF8.GetBytes(receiptJsonText.Replace("support_bundle", "altered_bundle", StringComparison.Ordinal));
        var tamperedReceiptRes = AuditChainVerifier.VerifyReceiptJson(tamperedJson, deviceKey.PublicKeySpkiDer.Span);
        Assert.False(tamperedReceiptRes.IsValid);
        Assert.Equal(AuditVerificationFailure.EntryHashMismatch, tamperedReceiptRes.Failure);
    }

    [Fact]
    public void AuditChain_RecoverUnclosedSessionsAppendsSignedAbruptedCheckpoint()
    {
        var keyStore = new ProtectedFileDeviceIdentityKeyStore(_tempRoot);
        var auditStore = new LocalAuditChainStore(keyStore, _tempRoot);
        using var deviceKey = keyStore.GetOrCreateKey();

        var localSessionId = "33333333-4444-5555-6666-777777777777";
        auditStore.StartSession(localSessionId, new AuditEntryInput(AuditEventTypes.OfferCreated, 100, 1_790_000_000_100));
        auditStore.Append(localSessionId, new AuditEntryInput(AuditEventTypes.IdentityDecision, 200, 1_790_000_000_200, RedactedSummary: "allowed"));

        // Simulate restart recovery.
        var recovered = auditStore.RecoverUnclosedSessions(timestampMonoMs: 500, timestampUtcMs: 1_790_000_005_000);
        Assert.Single(recovered);
        Assert.Equal(localSessionId, recovered[0]);

        var loaded = auditStore.LoadSession(localSessionId);
        Assert.NotNull(loaded);
        Assert.True(loaded!.IsClosed);
        Assert.Equal(AuditEventTypes.SessionAbrupted, loaded.Entries[^1].EventType);

        var verify = AuditChainVerifier.VerifyChain(loaded.Entries, loaded.Checkpoints, deviceKey.PublicKeySpkiDer.Span, requireFinalCheckpoint: true);
        Assert.True(verify.IsValid);
    }
}
