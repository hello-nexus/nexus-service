using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistAuditVectorTests
{
    private const string ExpectedAuditVectorsSha256 = "3c76d18a8fba9ad1812a1c4a54635ffb0f4023a3f77e566851dc30e3862cb3aa";

    // Fixed NIST P-256 test private keys (PKCS#8 DER, test-only, never used in production).
    private const string FixedDeviceKeyPkcs8Hex =
        "308187020100301306072a8648ce3d020106082a8648ce3d030107046d306b02010104204dbdcac52bd132a1a4ae5b5418877414c414e4827d5880aede7d01dbdd1ca815a14403420004166ded01e0ec6f4cc108ccc670c994054b4aacbe31bf269f8a7120ce50ece96a584eeaeb42707720405bdd23a7c5e990f4b3dc94c6dc8b21c7853f8342b5d4e3";

    private const string WrongDeviceKeyPkcs8Hex =
        "308187020100301306072a8648ce3d020106082a8648ce3d030107046d306b02010104207e860a7fc49dde5386584eae64f632446d148ed79c9c6f96c19a8761748b9350a14403420004a86b53ff87797b84196dadfb2b155157317b76cd0260160ca30969f29172aba60656454f0306d89abb0c6833f4e77c2b231956c394f55690acf259bda3b0e658";

    private const string FixedTranscriptHashHex =
        "9db6b8ef16525e3cbade509f21546d43e8d62617da6ca6f1ea0d5819aa711fc6";

    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Assist", "assist-audit-v3-vectors.json");

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(data);
    private static byte[] FromHex(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void AuditVectorsFixture_Sha256MatchesPinnedHash()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("NEXUS_REGENERATE_AUDIT_VECTORS"), "1", StringComparison.Ordinal))
        {
            var sourceFixturePath = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "Assist", "assist-audit-v3-vectors.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(sourceFixturePath)!);
            var generated = GenerateFixtureJson();
            File.WriteAllBytes(sourceFixturePath, generated);
            File.Copy(sourceFixturePath, FixturePath, overwrite: true);
            var hash = Hex(SHA256.HashData(generated));
            throw new InvalidOperationException($"Regenerated fixture at {sourceFixturePath}. SHA256={hash}");
        }

        Assert.True(File.Exists(FixturePath), $"Missing audit vector fixture at {FixturePath}");
        var bytes = File.ReadAllBytes(FixturePath);
        Assert.Equal(ExpectedAuditVectorsSha256, Hex(SHA256.HashData(bytes)));
    }

    [Fact]
    public void AuditVectorsFixture_AllPositiveScenarios_VerifyThroughProductionVerifierAndStore()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(FixturePath));
        var root = doc.RootElement;

        Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
        Assert.Equal("ra-spec-frozen-v3", root.GetProperty("spec_tag").GetString());
        Assert.Equal(3, root.GetProperty("protocol_version").GetInt32());
        Assert.Equal(AssistDomainSeparators.AuditEntry, root.GetProperty("entry_domain_sep").GetString());
        Assert.Equal(AssistDomainSeparators.LocalAudit, root.GetProperty("checkpoint_domain_sep").GetString());

        var deviceKeyObj = root.GetProperty("device_key");
        var deviceSpkiDer = FromHex(deviceKeyObj.GetProperty("spki_der_hex").GetString()!);
        var deviceFpHex = deviceKeyObj.GetProperty("fingerprint_hex").GetString()!;
        Assert.Equal(Convert.ToBase64String(deviceSpkiDer), deviceKeyObj.GetProperty("spki_der_b64").GetString());
        Assert.Equal(Hex(SHA256.HashData(deviceSpkiDer)), deviceFpHex);

        var scenarios = root.GetProperty("scenarios");
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var scenario in scenarios.EnumerateArray())
        {
            var id = scenario.GetProperty("id").GetString()!;
            seenIds.Add(id);

            var requireFinalCp = scenario.GetProperty("require_final_checkpoint").GetBoolean();
            var requireTerminal = scenario.GetProperty("require_terminal_event").GetBoolean();
            var closed = scenario.GetProperty("closed").GetBoolean();
            var expectedChainHead = scenario.GetProperty("chain_head").GetString()!;

            var entries = ParseEntriesAndAssertCanonicalPreimages(scenario.GetProperty("entries"));
            var checkpoints = ParseCheckpointsAndAssertPayloads(scenario.GetProperty("checkpoints"), entries, deviceFpHex);

            Assert.Equal(expectedChainHead, entries[^1].EntryHashHex);
            Assert.NotEmpty(checkpoints);

            // Verify through the production AuditChainVerifier (not a re-implementation).
            var result = AuditChainVerifier.VerifyChain(
                entries,
                checkpoints,
                deviceSpkiDer,
                requireFinalCheckpoint: requireFinalCp,
                requireTerminalEvent: requireTerminal);
            Assert.True(result.IsValid, $"Scenario '{id}' failed VerifyChain: {result.Failure} ({result.Error})");

            // For closed receipts (d: session_abrupted, e: session_end), also verify full JSON receipt round-trip.
            if (closed)
            {
                var receipt = new AuditSessionReceipt(
                    scenario.GetProperty("local_session_id").GetString()!,
                    scenario.GetProperty("session_id").GetString()!,
                    deviceFpHex,
                    deviceSpkiDer,
                    IsClosed: true,
                    entries,
                    checkpoints);
                var receiptJson = AuditChainVerifier.SerializeReceiptJson(receipt);
                var receiptResult = AuditChainVerifier.VerifyReceiptJson(
                    receiptJson,
                    deviceSpkiDer,
                    requireFinalCheckpoint: requireFinalCp,
                    requireTerminalEvent: requireTerminal);
                Assert.True(receiptResult.IsValid, $"Scenario '{id}' failed VerifyReceiptJson: {receiptResult.Failure} ({receiptResult.Error})");
            }

            // Re-run through production LocalAuditChainStore to ensure zero drift in canonical encoding/chaining.
            AssertScenarioReproducesThroughLocalStore(scenario, entries, checkpoints);
        }

        Assert.Contains("a_pre_handshake_failure", seenIds);
        Assert.Contains("b_write_grant_decision", seenIds);
        Assert.Contains("c_committed_change_route_request", seenIds);
        Assert.Contains("d_session_abrupted_crash_recovery", seenIds);
        Assert.Contains("e_session_end", seenIds);
        Assert.Equal(5, seenIds.Count);
    }

    [Fact]
    public void AuditVectorsFixture_AllNegativeCases_RejectedByProductionVerifier()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(FixturePath));
        var root = doc.RootElement;
        var negativeCases = root.GetProperty("negative_cases");
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var neg in negativeCases.EnumerateArray())
        {
            var id = neg.GetProperty("id").GetString()!;
            seenIds.Add(id);

            var expectedFailure = Enum.Parse<AuditVerificationFailure>(neg.GetProperty("expected_failure").GetString()!);
            ulong? expectedSeq = neg.TryGetProperty("expected_failed_event_seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number
                ? seqEl.GetUInt64()
                : null;
            var requireFinalCp = neg.GetProperty("require_final_checkpoint").GetBoolean();
            var requireTerminal = neg.GetProperty("require_terminal_event").GetBoolean();
            var verifySpki = FromHex(neg.GetProperty("device_key_spki_der_hex").GetString()!);

            var entries = ParseEntriesRaw(neg.GetProperty("entries"));
            var checkpoints = ParseCheckpointsRaw(neg.GetProperty("checkpoints"));

            if (string.Equals(id, "flipped_preimage_byte", StringComparison.Ordinal))
            {
                var mutatedSeq = (int)neg.GetProperty("mutated_entry_seq").GetUInt64();
                var expectedMutatedPreimage = neg.GetProperty("mutated_preimage_hex").GetString()!;
                var e = entries[mutatedSeq];
                var actualMutatedPreimage = AuditEntry.BuildCanonicalPreimage(
                    e.EventSeq,
                    e.LocalSessionId,
                    e.SessionId,
                    e.TranscriptHash is null ? ReadOnlySpan<byte>.Empty : e.TranscriptHash,
                    e.TranscriptHash is not null,
                    e.TimestampMonoMs,
                    e.TimestampUtcMs,
                    e.EventType,
                    e.RouteTemplate,
                    e.RouteClass,
                    e.GrantEpoch,
                    e.ChangeSeq,
                    e.ResultCode,
                    e.RedactedSummary,
                    e.PrevHash);
                Assert.Equal(expectedMutatedPreimage, Hex(actualMutatedPreimage));
            }

            var result = AuditChainVerifier.VerifyChain(
                entries,
                checkpoints,
                verifySpki,
                requireFinalCheckpoint: requireFinalCp,
                requireTerminalEvent: requireTerminal);

            Assert.False(result.IsValid, $"Negative case '{id}' unexpectedly passed VerifyChain.");
            Assert.Equal(expectedFailure, result.Failure);
            if (expectedSeq.HasValue)
            {
                Assert.Equal(expectedSeq.Value, result.FailedEventSeq);
            }
        }

        Assert.Contains("flipped_preimage_byte", seenIds);
        Assert.Contains("reordered_entries", seenIds);
        Assert.Contains("wrong_domain_separator", seenIds);
        Assert.Contains("wrong_device_key", seenIds);
        Assert.Contains("truncated_chain", seenIds);
        Assert.Equal(5, seenIds.Count);
    }

    [Fact]
    public async Task RefusedChange_403_AppendsBestEffort_ForcesNoCheckpoint_AndDoesNotEndSessionWhenStoreThrows()
    {
        // 1. Normal store: refused Change (403) appends best-effort entry with forceCheckpoint=false and creates no checkpoint.
        {
            RecordingAuditStore? recorder = null;
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                auditStoreFactory: (kp, root) => recorder = new RecordingAuditStore(new LocalAuditChainStore(kp, root)));

            var (offer, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

            var reqBytes = Encoding.UTF8.GetBytes("{\"id\":90,\"method\":\"POST\",\"path\":\"/e2e/change\",\"body\":\"{}\"}");
            await console.SendSealedAsync(reqBytes);

            var respDoc = await console.ReadNextSealedJsonAsync();
            Assert.Equal(90, respDoc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(403, respDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

            Assert.NotNull(recorder);
            Assert.Equal(1, recorder!.ChangeRouteAppendCount);
            Assert.False(recorder.LastChangeRouteForceCheckpoint);

            var receipt = env.AuditStore.LoadSession(offer.LocalSessionId!);
            Assert.NotNull(receipt);
            var changeEntry = Assert.Single(receipt!.Entries, e =>
                e.EventType == AuditEventTypes.RouteRequest &&
                e.RouteClass == AuditRouteClasses.Change &&
                e.ResultCode == 403);
            Assert.DoesNotContain(receipt.Checkpoints, cp => cp.EventSeq == changeEntry.EventSeq);

            var verify = AuditChainVerifier.VerifyChain(
                receipt.Entries,
                receipt.Checkpoints,
                receipt.DeviceKeySpkiDer,
                requireFinalCheckpoint: false,
                requireTerminalEvent: false);
            Assert.True(verify.IsValid, $"Chain with refused 403 Change entry failed VerifyChain: {verify.Failure} ({verify.Error})");
        }

        // 2. Throwing store: refused Change (403) does not end the session and still returns 403.
        {
            ThrowOnChangeRouteAuditStore? throwingStore = null;
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                auditStoreFactory: (kp, root) => throwingStore = new ThrowOnChangeRouteAuditStore(new LocalAuditChainStore(kp, root)));

            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

            var changeReq = Encoding.UTF8.GetBytes("{\"id\":92,\"method\":\"POST\",\"path\":\"/e2e/change\",\"body\":\"{}\"}");
            await console.SendSealedAsync(changeReq);

            var changeResp = await console.ReadNextSealedJsonAsync();
            Assert.Equal(92, changeResp.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(403, changeResp.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
            Assert.Null(env.UiSink.LastEndedReason);
            Assert.NotNull(throwingStore);
            Assert.False(throwingStore!.LastChangeRouteForceCheckpoint);

            // Session remains usable for subsequent View requests.
            var viewReq = Encoding.UTF8.GetBytes("{\"id\":93,\"method\":\"GET\",\"path\":\"/e2e/view\"}");
            await console.SendSealedAsync(viewReq);
            var viewResp = await console.ReadNextSealedJsonAsync();
            Assert.Equal(93, viewResp.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(200, viewResp.RootElement.GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public async Task FailedFlush_CommittedIrreversibleChange_NeverRetries_DoesNotAcknowledge_AndTerminates()
    {
        var changeHandlerCalls = 0;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            auditStoreFactory: (kp, root) => new ThrowOnChangeRouteAuditStore(new LocalAuditChainStore(kp, root)),
            mapExtraRoutes: app =>
            {
                app.MapPost("/e2e/irreversible-change", () =>
                {
                    Interlocked.Increment(ref changeHandlerCalls);
                    return Results.Text("{\"committed\":true}", "application/json");
                }).SupportChange();
            });

        var (offer, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // Phase 1 coordinator has no write-grant UI/flow yet; enable write grant directly on the
        // session manager to exercise the committed Change route_request audit-flush failure path (Spec 7.5).
        env.AuthSessionManager.GrantWrite(offer.Code!.SessionId);

        var reqBytes = Encoding.UTF8.GetBytes("{\"id\":91,\"method\":\"POST\",\"path\":\"/e2e/irreversible-change\",\"body\":\"{}\"}");
        await console.SendSealedAsync(reqBytes);

        // Spec Section 7.5: NEVER acknowledge the Change HTTP 200; send terminal session_end(audit_flush_failed).
        var frameDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("session_end", frameDoc.RootElement.GetProperty("t").GetString());
        Assert.Equal("audit_flush_failed", frameDoc.RootElement.GetProperty("reason").GetString());

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && (env.Coordinator.State != AssistProtocolState.Ended || env.UiSink.LastEndedReason is null))
            await Task.Delay(10);

        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.Equal("audit_flush_failed", env.UiSink.LastEndedReason);
        Assert.Equal(1, Volatile.Read(ref changeHandlerCalls));
    }

    private static List<AuditEntry> ParseEntriesAndAssertCanonicalPreimages(JsonElement entriesEl)
    {
        var list = new List<AuditEntry>();
        foreach (var el in entriesEl.EnumerateArray())
        {
            var entry = ParseEntry(el);
            var hasTHash = el.GetProperty("has_t_hash").GetInt32();
            Assert.Equal(entry.TranscriptHash is null ? 0 : 1, hasTHash);

            var actualPreimage = AuditEntry.BuildCanonicalPreimage(
                entry.EventSeq,
                entry.LocalSessionId,
                entry.SessionId,
                entry.TranscriptHash is null ? ReadOnlySpan<byte>.Empty : entry.TranscriptHash,
                entry.TranscriptHash is not null,
                entry.TimestampMonoMs,
                entry.TimestampUtcMs,
                entry.EventType,
                entry.RouteTemplate,
                entry.RouteClass,
                entry.GrantEpoch,
                entry.ChangeSeq,
                entry.ResultCode,
                entry.RedactedSummary,
                entry.PrevHash);

            Assert.Equal(el.GetProperty("preimage_hex").GetString(), Hex(actualPreimage));
            var actualHash = SHA256.HashData(actualPreimage);
            Assert.Equal(entry.EntryHashHex, Hex(actualHash));
            Assert.Equal(entry.EntryHashHex, el.GetProperty("chain_head").GetString());
            list.Add(entry);
        }
        return list;
    }

    private static List<AuditEntry> ParseEntriesRaw(JsonElement entriesEl)
    {
        var list = new List<AuditEntry>();
        foreach (var el in entriesEl.EnumerateArray())
            list.Add(ParseEntry(el));
        return list;
    }

    private static AuditEntry ParseEntry(JsonElement el)
    {
        var tHashEl = el.GetProperty("t_hash");
        byte[]? tHash = tHashEl.ValueKind == JsonValueKind.Null ? null : FromHex(tHashEl.GetString()!);
        return new AuditEntry(
            EventSeq: el.GetProperty("event_seq").GetUInt64(),
            LocalSessionId: el.GetProperty("local_session_id").GetString()!,
            SessionId: el.GetProperty("session_id").GetString()!,
            TranscriptHash: tHash,
            TimestampMonoMs: el.GetProperty("timestamp_mono_ms").GetUInt64(),
            TimestampUtcMs: el.GetProperty("timestamp_utc_ms").GetUInt64(),
            EventType: el.GetProperty("event_type").GetString()!,
            RouteTemplate: el.GetProperty("route_template").GetString()!,
            RouteClass: el.GetProperty("route_class").GetString()!,
            GrantEpoch: el.GetProperty("grant_epoch").GetUInt32(),
            ChangeSeq: el.GetProperty("change_seq").GetUInt64(),
            ResultCode: el.GetProperty("result_code").GetUInt16(),
            RedactedSummary: el.GetProperty("redacted_summary").GetString()!,
            PrevHash: FromHex(el.GetProperty("prev_hash").GetString()!),
            EntryHash: FromHex(el.GetProperty("entry_hash").GetString()!));
    }

    private static List<AuditSignedCheckpoint> ParseCheckpointsAndAssertPayloads(
        JsonElement checkpointsEl,
        IReadOnlyList<AuditEntry> entries,
        string deviceFpHex)
    {
        var list = new List<AuditSignedCheckpoint>();
        foreach (var el in checkpointsEl.EnumerateArray())
        {
            var cp = ParseCheckpoint(el);
            Assert.Equal(Hex(cp.EnvelopeBytes), el.GetProperty("envelope_hex").GetString());

            var entry = entries[(int)cp.EventSeq];
            var expectedPayload = AuditChainVerifier.SerializeCheckpointPayload(
                deviceFpHex,
                entry.LocalSessionId,
                entry.SessionId,
                entry.EventSeq,
                entry.EntryHashHex,
                entry.EventType,
                entry.TimestampMonoMs,
                entry.TimestampUtcMs);
            Assert.Equal(Encoding.UTF8.GetString(expectedPayload), el.GetProperty("payload_utf8").GetString());
            list.Add(cp);
        }
        return list;
    }

    private static List<AuditSignedCheckpoint> ParseCheckpointsRaw(JsonElement checkpointsEl)
    {
        var list = new List<AuditSignedCheckpoint>();
        foreach (var el in checkpointsEl.EnumerateArray())
            list.Add(ParseCheckpoint(el));
        return list;
    }

    private static AuditSignedCheckpoint ParseCheckpoint(JsonElement el) =>
        new(
            EventSeq: el.GetProperty("event_seq").GetUInt64(),
            EventType: el.GetProperty("event_type").GetString()!,
            ChainHeadHex: el.GetProperty("chain_head").GetString()!,
            EnvelopeBytes: Convert.FromBase64String(el.GetProperty("envelope_b64").GetString()!));

    private static void AssertScenarioReproducesThroughLocalStore(
        JsonElement scenario,
        IReadOnlyList<AuditEntry> fixtureEntries,
        IReadOnlyList<AuditSignedCheckpoint> fixtureCheckpoints)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nexus-audit-vec-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var keyProvider = new FixedP256DeviceKeyProvider(FixedDeviceKeyPkcs8Hex);
            var store = new LocalAuditChainStore(keyProvider, tempRoot);
            var localSessionId = scenario.GetProperty("local_session_id").GetString()!;
            var id = scenario.GetProperty("id").GetString()!;

            var first = fixtureEntries[0];
            store.StartSession(localSessionId, ToInput(first));

            for (var i = 1; i < fixtureEntries.Count; i++)
            {
                var e = fixtureEntries[i];
                if (e.EventType == AuditEventTypes.SessionAbrupted)
                {
                    var recovered = store.RecoverUnclosedSessions(e.TimestampMonoMs, e.TimestampUtcMs);
                    Assert.Single(recovered, localSessionId);
                }
                else if (e.EventType == AuditEventTypes.SessionEnd)
                {
                    _ = store.FinalizeSession(
                        localSessionId,
                        e.TimestampMonoMs,
                        e.TimestampUtcMs,
                        e.SessionId,
                        e.TranscriptHash,
                        e.RedactedSummary,
                        e.GrantEpoch);
                }
                else
                {
                    var hasCp = false;
                    for (var c = 0; c < fixtureCheckpoints.Count; c++)
                    {
                        if (fixtureCheckpoints[c].EventSeq == e.EventSeq)
                        {
                            hasCp = true;
                            break;
                        }
                    }
                    _ = store.Append(localSessionId, ToInput(e), forceCheckpoint: hasCp);
                }
            }

            var loaded = store.LoadSession(localSessionId);
            Assert.NotNull(loaded);
            Assert.Equal(fixtureEntries.Count, loaded!.Entries.Count);
            Assert.Equal(fixtureCheckpoints.Count, loaded.Checkpoints.Count);
            for (var i = 0; i < fixtureEntries.Count; i++)
            {
                Assert.Equal(fixtureEntries[i].EntryHashHex, loaded.Entries[i].EntryHashHex);
                Assert.Equal(fixtureEntries[i].PrevHashHex, loaded.Entries[i].PrevHashHex);
            }

            var verify = AuditChainVerifier.VerifyChain(
                loaded.Entries,
                loaded.Checkpoints,
                keyProvider.GetOrCreateKey().PublicKeySpkiDer.Span,
                requireFinalCheckpoint: scenario.GetProperty("require_final_checkpoint").GetBoolean(),
                requireTerminalEvent: scenario.GetProperty("require_terminal_event").GetBoolean());
            Assert.True(verify.IsValid, $"Reproduced store chain for '{id}' failed: {verify.Failure} ({verify.Error})");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static AuditEntryInput ToInput(AuditEntry e) =>
        new(
            EventType: e.EventType,
            TimestampMonoMs: e.TimestampMonoMs,
            TimestampUtcMs: e.TimestampUtcMs,
            SessionId: e.SessionId,
            TranscriptHash: e.TranscriptHash,
            RouteTemplate: e.RouteTemplate,
            RouteClass: e.RouteClass,
            GrantEpoch: e.GrantEpoch,
            ChangeSeq: e.ChangeSeq,
            ResultCode: e.ResultCode,
            RedactedSummary: e.RedactedSummary);

    private static byte[] GenerateFixtureJson()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nexus-audit-vec-gen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var devProvider = new FixedP256DeviceKeyProvider(FixedDeviceKeyPkcs8Hex);
            using var wrongProvider = new FixedP256DeviceKeyProvider(WrongDeviceKeyPkcs8Hex);
            var devKey = devProvider.GetOrCreateKey();
            var wrongKey = wrongProvider.GetOrCreateKey();
            var tHash = FromHex(FixedTranscriptHashHex);

            var scenarios = new List<(string Id, string Description, bool ProducedByPhase1Coordinator, bool RequireFinalCp, bool RequireTerminal, AuditSessionReceipt Receipt)>();

            // (a) offer_created then handshake_failed with has_t_hash = 0
            {
                var store = new LocalAuditChainStore(devProvider, Path.Combine(tempRoot, "a"));
                var localId = "10000000-0000-4000-8000-000000000001";
                var cloudId = "20000000-0000-4000-8000-000000000001";
                store.StartSession(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.OfferCreated,
                    TimestampMonoMs: 1000,
                    TimestampUtcMs: 1_790_000_000_000UL,
                    SessionId: "",
                    TranscriptHash: null,
                    RedactedSummary: "locator=4821"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.HandshakeFailed,
                    TimestampMonoMs: 2500,
                    TimestampUtcMs: 1_790_000_001_500UL,
                    SessionId: cloudId,
                    TranscriptHash: null,
                    RedactedSummary: "cpace_confirm_failed"), forceCheckpoint: true);
                scenarios.Add(("a_pre_handshake_failure", "offer_created then handshake_failed with has_t_hash=0", true, true, false, store.LoadSession(localId)!));
            }

            // (b) write_grant_decision (Phase 1 has no write grant; built via production LocalAuditChainStore & canonical encoder)
            {
                var store = new LocalAuditChainStore(devProvider, Path.Combine(tempRoot, "b"));
                var localId = "10000000-0000-4000-8000-000000000002";
                var cloudId = "20000000-0000-4000-8000-000000000002";
                store.StartSession(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.OfferCreated,
                    TimestampMonoMs: 1000,
                    TimestampUtcMs: 1_790_000_010_000UL,
                    RedactedSummary: "locator=4822"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.HandshakeComplete,
                    TimestampMonoMs: 2000,
                    TimestampUtcMs: 1_790_000_011_000UL,
                    SessionId: cloudId,
                    TranscriptHash: tHash));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.IdentityDecision,
                    TimestampMonoMs: 3000,
                    TimestampUtcMs: 1_790_000_012_000UL,
                    RedactedSummary: "allowed"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.WriteGrantRequested,
                    TimestampMonoMs: 4000,
                    TimestampUtcMs: 1_790_000_013_000UL,
                    RedactedSummary: "scope=change"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.WriteGrantDecision,
                    TimestampMonoMs: 5000,
                    TimestampUtcMs: 1_790_000_014_000UL,
                    GrantEpoch: 1,
                    RedactedSummary: "allowed"));
                scenarios.Add(("b_write_grant_decision", "write_grant_decision (built via canonical encoder; Phase 1 has no write grant)", false, true, false, store.LoadSession(localId)!));
            }

            // (c) committed Change route_request (Phase 1 has no write grant; built via production LocalAuditChainStore & canonical encoder)
            {
                var store = new LocalAuditChainStore(devProvider, Path.Combine(tempRoot, "c"));
                var localId = "10000000-0000-4000-8000-000000000003";
                var cloudId = "20000000-0000-4000-8000-000000000003";
                store.StartSession(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.OfferCreated,
                    TimestampMonoMs: 1000,
                    TimestampUtcMs: 1_790_000_020_000UL,
                    RedactedSummary: "locator=4823"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.HandshakeComplete,
                    TimestampMonoMs: 2000,
                    TimestampUtcMs: 1_790_000_021_000UL,
                    SessionId: cloudId,
                    TranscriptHash: tHash));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.IdentityDecision,
                    TimestampMonoMs: 3000,
                    TimestampUtcMs: 1_790_000_022_000UL,
                    RedactedSummary: "allowed"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.WriteGrantDecision,
                    TimestampMonoMs: 4000,
                    TimestampUtcMs: 1_790_000_023_000UL,
                    GrantEpoch: 1,
                    RedactedSummary: "allowed"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.RouteRequest,
                    TimestampMonoMs: 5000,
                    TimestampUtcMs: 1_790_000_024_000UL,
                    RouteTemplate: "/lighting/brightness",
                    RouteClass: AuditRouteClasses.Change,
                    GrantEpoch: 1,
                    ChangeSeq: 1,
                    ResultCode: 200,
                    RedactedSummary: "PUT /lighting/brightness"));
                scenarios.Add(("c_committed_change_route_request", "committed Change route_request (built via canonical encoder; Phase 1 has no write grant)", false, true, false, store.LoadSession(localId)!));
            }

            // (d) session_abrupted after crash recovery
            {
                var store = new LocalAuditChainStore(devProvider, Path.Combine(tempRoot, "d"));
                var localId = "10000000-0000-4000-8000-000000000004";
                var cloudId = "20000000-0000-4000-8000-000000000004";
                store.StartSession(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.OfferCreated,
                    TimestampMonoMs: 1000,
                    TimestampUtcMs: 1_790_000_030_000UL,
                    RedactedSummary: "locator=4824"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.HandshakeComplete,
                    TimestampMonoMs: 2000,
                    TimestampUtcMs: 1_790_000_031_000UL,
                    SessionId: cloudId,
                    TranscriptHash: tHash));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.IdentityDecision,
                    TimestampMonoMs: 3000,
                    TimestampUtcMs: 1_790_000_032_000UL,
                    RedactedSummary: "allowed"));
                store.RecoverUnclosedSessions(timestampMonoMs: 4000, timestampUtcMs: 1_790_000_033_000UL);
                scenarios.Add(("d_session_abrupted_crash_recovery", "session_abrupted appended by RecoverUnclosedSessions after crash recovery", true, true, true, store.LoadSession(localId)!));
            }

            // (e) session_end
            AuditSessionReceipt scenarioE;
            {
                var store = new LocalAuditChainStore(devProvider, Path.Combine(tempRoot, "e"));
                var localId = "10000000-0000-4000-8000-000000000005";
                var cloudId = "20000000-0000-4000-8000-000000000005";
                store.StartSession(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.OfferCreated,
                    TimestampMonoMs: 1000,
                    TimestampUtcMs: 1_790_000_040_000UL,
                    RedactedSummary: "locator=4825"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.HandshakeComplete,
                    TimestampMonoMs: 2000,
                    TimestampUtcMs: 1_790_000_041_000UL,
                    SessionId: cloudId,
                    TranscriptHash: tHash));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.IdentityDecision,
                    TimestampMonoMs: 3000,
                    TimestampUtcMs: 1_790_000_042_000UL,
                    RedactedSummary: "allowed"));
                store.Append(localId, new AuditEntryInput(
                    EventType: AuditEventTypes.RouteRequest,
                    TimestampMonoMs: 4000,
                    TimestampUtcMs: 1_790_000_043_000UL,
                    RouteTemplate: "/diagnostics/summary",
                    RouteClass: AuditRouteClasses.View,
                    ResultCode: 200,
                    RedactedSummary: "GET /diagnostics/summary"));
                scenarioE = store.FinalizeSession(
                    localId,
                    timestampMonoMs: 5000,
                    timestampUtcMs: 1_790_000_044_000UL,
                    sessionId: cloudId,
                    transcriptHash: tHash,
                    endReason: "customer_end");
                scenarios.Add(("e_session_end", "normal close with session_end and terminal signed checkpoint", true, true, true, scenarioE));
            }

            using var ms = new MemoryStream(16384);
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schema_version", 1);
                w.WriteString("spec_tag", "ra-spec-frozen-v3");
                w.WriteNumber("protocol_version", 3);
                w.WriteString("entry_domain_sep", AssistDomainSeparators.AuditEntry);
                w.WriteString("checkpoint_domain_sep", AssistDomainSeparators.LocalAudit);

                WriteKeyObject(w, "device_key", devKey);
                WriteKeyObject(w, "wrong_device_key", wrongKey);

                w.WriteStartArray("scenarios");
                foreach (var s in scenarios)
                {
                    w.WriteStartObject();
                    w.WriteString("id", s.Id);
                    w.WriteString("description", s.Description);
                    w.WriteBoolean("produced_by_phase1_coordinator", s.ProducedByPhase1Coordinator);
                    w.WriteString("local_session_id", s.Receipt.LocalSessionId);
                    w.WriteString("session_id", s.Receipt.SessionId);
                    w.WriteBoolean("closed", s.Receipt.IsClosed);
                    w.WriteBoolean("require_final_checkpoint", s.RequireFinalCp);
                    w.WriteBoolean("require_terminal_event", s.RequireTerminal);
                    w.WriteString("chain_head", s.Receipt.ChainHeadHex);

                    WriteEntries(w, s.Receipt.Entries);
                    WriteCheckpoints(w, s.Receipt.Checkpoints, s.Receipt.Entries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                // Negative cases derived from scenario (e)
                w.WriteStartArray("negative_cases");

                // 1. One flipped preimage byte (seq 2 redacted_summary "allowed" -> "allowee", 1 bit/byte flip in preimage)
                {
                    var mutatedEntries = new List<AuditEntry>(scenarioE.Entries);
                    var orig = mutatedEntries[2];
                    var mutated = orig with { RedactedSummary = "allowee" };
                    mutatedEntries[2] = mutated;
                    var mutatedPreimage = BuildPreimage(mutated);

                    w.WriteStartObject();
                    w.WriteString("id", "flipped_preimage_byte");
                    w.WriteString("description", "One byte flipped in seq 2 preimage (redacted_summary 'allowed' -> 'allowee') with original entry_hash");
                    w.WriteString("base_scenario_id", "e_session_end");
                    w.WriteString("expected_failure", AuditVerificationFailure.EntryHashMismatch.ToString());
                    w.WriteNumber("expected_failed_event_seq", 2);
                    w.WriteBoolean("require_final_checkpoint", true);
                    w.WriteBoolean("require_terminal_event", true);
                    w.WriteString("device_key_spki_der_hex", Hex(devKey.PublicKeySpkiDer.Span));
                    w.WriteNumber("mutated_entry_seq", 2);
                    w.WriteString("mutated_preimage_hex", Hex(mutatedPreimage));
                    WriteEntries(w, mutatedEntries);
                    WriteCheckpoints(w, scenarioE.Checkpoints, scenarioE.Entries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }

                // 2. Reordered entries (swap seq 2 and seq 3)
                {
                    var reordered = new List<AuditEntry>(scenarioE.Entries);
                    (reordered[2], reordered[3]) = (reordered[3], reordered[2]);

                    w.WriteStartObject();
                    w.WriteString("id", "reordered_entries");
                    w.WriteString("description", "Entries seq 2 and seq 3 swapped in chain order");
                    w.WriteString("base_scenario_id", "e_session_end");
                    w.WriteString("expected_failure", AuditVerificationFailure.SequenceMismatch.ToString());
                    w.WriteNumber("expected_failed_event_seq", 3);
                    w.WriteBoolean("require_final_checkpoint", true);
                    w.WriteBoolean("require_terminal_event", true);
                    w.WriteString("device_key_spki_der_hex", Hex(devKey.PublicKeySpkiDer.Span));
                    WriteEntries(w, reordered);
                    WriteCheckpoints(w, scenarioE.Checkpoints, scenarioE.Entries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }

                // 3. Wrong domain separator (final checkpoint signed with nexus-assist-lease-v3 instead of nexus-assist-audit-v3)
                {
                    var badCps = new List<AuditSignedCheckpoint>(scenarioE.Checkpoints);
                    var lastEntry = scenarioE.Entries[^1];
                    var payload = AuditChainVerifier.SerializeCheckpointPayload(
                        devKey.FingerprintHex,
                        lastEntry.LocalSessionId,
                        lastEntry.SessionId,
                        lastEntry.EventSeq,
                        lastEntry.EntryHashHex,
                        lastEntry.EventType,
                        lastEntry.TimestampMonoMs,
                        lastEntry.TimestampUtcMs);
                    var wrongDomainEnv = SignedEnvelope.Create(
                        AssistDomainSeparators.Lease,
                        devKey.FingerprintHex,
                        payload,
                        sigInput => devKey.SignData(sigInput.Span));
                    badCps[^1] = new AuditSignedCheckpoint(lastEntry.EventSeq, lastEntry.EventType, lastEntry.EntryHashHex, wrongDomainEnv);

                    w.WriteStartObject();
                    w.WriteString("id", "wrong_domain_separator");
                    w.WriteString("description", "Final checkpoint envelope signed with nexus-assist-lease-v3 instead of nexus-assist-audit-v3");
                    w.WriteString("base_scenario_id", "e_session_end");
                    w.WriteString("expected_failure", AuditVerificationFailure.InvalidCheckpointSignature.ToString());
                    w.WriteNumber("expected_failed_event_seq", 4);
                    w.WriteBoolean("require_final_checkpoint", true);
                    w.WriteBoolean("require_terminal_event", true);
                    w.WriteString("device_key_spki_der_hex", Hex(devKey.PublicKeySpkiDer.Span));
                    WriteEntries(w, scenarioE.Entries);
                    WriteCheckpoints(w, badCps, scenarioE.Entries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }

                // 4. Wrong device key (final checkpoint signed by wrong_device_key while verified against device_key)
                {
                    var badCps = new List<AuditSignedCheckpoint>(scenarioE.Checkpoints);
                    var lastEntry = scenarioE.Entries[^1];
                    var payload = AuditChainVerifier.SerializeCheckpointPayload(
                        devKey.FingerprintHex,
                        lastEntry.LocalSessionId,
                        lastEntry.SessionId,
                        lastEntry.EventSeq,
                        lastEntry.EntryHashHex,
                        lastEntry.EventType,
                        lastEntry.TimestampMonoMs,
                        lastEntry.TimestampUtcMs);
                    var wrongKeyEnv = SignedEnvelope.Create(
                        AssistDomainSeparators.LocalAudit,
                        devKey.FingerprintHex,
                        payload,
                        sigInput => wrongKey.SignData(sigInput.Span));
                    badCps[^1] = new AuditSignedCheckpoint(lastEntry.EventSeq, lastEntry.EventType, lastEntry.EntryHashHex, wrongKeyEnv);

                    w.WriteStartObject();
                    w.WriteString("id", "wrong_device_key");
                    w.WriteString("description", "Final checkpoint signed with wrong_device_key instead of device_key");
                    w.WriteString("base_scenario_id", "e_session_end");
                    w.WriteString("expected_failure", AuditVerificationFailure.InvalidCheckpointSignature.ToString());
                    w.WriteNumber("expected_failed_event_seq", 4);
                    w.WriteBoolean("require_final_checkpoint", true);
                    w.WriteBoolean("require_terminal_event", true);
                    w.WriteString("device_key_spki_der_hex", Hex(devKey.PublicKeySpkiDer.Span));
                    WriteEntries(w, scenarioE.Entries);
                    WriteCheckpoints(w, badCps, scenarioE.Entries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }

                // 5. Truncated chain (final session_end entry and its checkpoint dropped)
                {
                    var truncatedEntries = new List<AuditEntry>(scenarioE.Entries);
                    truncatedEntries.RemoveAt(truncatedEntries.Count - 1);
                    var truncatedCps = new List<AuditSignedCheckpoint>(scenarioE.Checkpoints);
                    truncatedCps.RemoveAt(truncatedCps.Count - 1);

                    w.WriteStartObject();
                    w.WriteString("id", "truncated_chain");
                    w.WriteString("description", "Tail-truncated chain missing terminal session_end entry and final checkpoint");
                    w.WriteString("base_scenario_id", "e_session_end");
                    w.WriteString("expected_failure", AuditVerificationFailure.MissingTerminalEvent.ToString());
                    w.WriteNumber("expected_failed_event_seq", 3);
                    w.WriteBoolean("require_final_checkpoint", true);
                    w.WriteBoolean("require_terminal_event", true);
                    w.WriteString("device_key_spki_der_hex", Hex(devKey.PublicKeySpkiDer.Span));
                    WriteEntries(w, truncatedEntries);
                    WriteCheckpoints(w, truncatedCps, truncatedEntries, devKey.FingerprintHex);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            return ms.ToArray();
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void WriteKeyObject(Utf8JsonWriter w, string name, IDeviceIdentityKey key)
    {
        w.WriteStartObject(name);
        w.WriteString("spki_der_hex", Hex(key.PublicKeySpkiDer.Span));
        w.WriteString("spki_der_b64", Convert.ToBase64String(key.PublicKeySpkiDer.Span));
        w.WriteString("fingerprint_hex", key.FingerprintHex);
        w.WriteEndObject();
    }

    private static void WriteEntries(Utf8JsonWriter w, IReadOnlyList<AuditEntry> entries)
    {
        w.WriteStartArray("entries");
        foreach (var e in entries)
        {
            var preimage = BuildPreimage(e);
            w.WriteStartObject();
            w.WriteNumber("event_seq", e.EventSeq);
            w.WriteString("local_session_id", e.LocalSessionId);
            w.WriteString("session_id", e.SessionId);
            w.WriteNumber("has_t_hash", e.TranscriptHash is null ? 0 : 1);
            if (e.TranscriptHash is not null)
                w.WriteString("t_hash", Hex(e.TranscriptHash));
            else
                w.WriteNull("t_hash");
            w.WriteNumber("timestamp_mono_ms", e.TimestampMonoMs);
            w.WriteNumber("timestamp_utc_ms", e.TimestampUtcMs);
            w.WriteString("event_type", e.EventType);
            w.WriteString("route_template", e.RouteTemplate);
            w.WriteString("route_class", e.RouteClass);
            w.WriteNumber("grant_epoch", e.GrantEpoch);
            w.WriteNumber("change_seq", e.ChangeSeq);
            w.WriteNumber("result_code", e.ResultCode);
            w.WriteString("redacted_summary", e.RedactedSummary);
            w.WriteString("prev_hash", e.PrevHashHex);
            w.WriteString("preimage_hex", Hex(preimage));
            w.WriteString("entry_hash", e.EntryHashHex);
            w.WriteString("chain_head", e.EntryHashHex);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteCheckpoints(
        Utf8JsonWriter w,
        IReadOnlyList<AuditSignedCheckpoint> checkpoints,
        IReadOnlyList<AuditEntry> entries,
        string deviceFpHex)
    {
        w.WriteStartArray("checkpoints");
        foreach (var cp in checkpoints)
        {
            var entry = entries[(int)cp.EventSeq];
            var payload = AuditChainVerifier.SerializeCheckpointPayload(
                deviceFpHex,
                entry.LocalSessionId,
                entry.SessionId,
                entry.EventSeq,
                entry.EntryHashHex,
                entry.EventType,
                entry.TimestampMonoMs,
                entry.TimestampUtcMs);

            w.WriteStartObject();
            w.WriteNumber("event_seq", cp.EventSeq);
            w.WriteString("event_type", cp.EventType);
            w.WriteString("chain_head", cp.ChainHeadHex);
            w.WriteString("payload_utf8", Encoding.UTF8.GetString(payload));
            w.WriteString("envelope_hex", Hex(cp.EnvelopeBytes));
            w.WriteString("envelope_b64", Convert.ToBase64String(cp.EnvelopeBytes));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static byte[] BuildPreimage(AuditEntry e) =>
        AuditEntry.BuildCanonicalPreimage(
            e.EventSeq,
            e.LocalSessionId,
            e.SessionId,
            e.TranscriptHash is null ? ReadOnlySpan<byte>.Empty : e.TranscriptHash,
            e.TranscriptHash is not null,
            e.TimestampMonoMs,
            e.TimestampUtcMs,
            e.EventType,
            e.RouteTemplate,
            e.RouteClass,
            e.GrantEpoch,
            e.ChangeSeq,
            e.ResultCode,
            e.RedactedSummary,
            e.PrevHash);

    private sealed class FixedP256DeviceKeyProvider : IDeviceIdentityKeyProvider
    {
        private readonly FixedP256DeviceKey _key;

        public FixedP256DeviceKeyProvider(string pkcs8Hex)
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(Convert.FromHexString(pkcs8Hex), out _);
            _key = new FixedP256DeviceKey(ecdsa);
        }

        public IDeviceIdentityKey GetOrCreateKey() => _key;

        public bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status)
        {
            key = _key;
            status = GetCapabilityStatus();
            return true;
        }

        public DeviceKeyCapabilityStatus GetCapabilityStatus() =>
            new(DeviceKeyCapabilityState.Available, DeviceKeyStorageBackend.Ephemeral, "FixedTestP256", false, false, null);

        public void Dispose() => _key.Dispose();
    }

    private sealed class FixedP256DeviceKey : IDeviceIdentityKey, IDisposable
    {
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spki;
        private readonly byte[] _fp;

        public FixedP256DeviceKey(ECDsa ecdsa)
        {
            _ecdsa = ecdsa;
            _spki = ecdsa.ExportSubjectPublicKeyInfo();
            _fp = SHA256.HashData(_spki);
            FingerprintHex = Convert.ToHexStringLower(_fp);
        }

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spki;
        public ReadOnlyMemory<byte> Fingerprint => _fp;
        public string FingerprintHex { get; }
        public DeviceKeyStorageBackend StorageBackend => DeviceKeyStorageBackend.Ephemeral;
        public string ProviderName => "FixedTestP256";
        public bool IsHardwareBacked => false;
        public bool IsExportable => false;

        public byte[] SignData(ReadOnlySpan<byte> data) =>
            _ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) =>
            _ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public void Dispose() => _ecdsa.Dispose();
    }

    private sealed class RecordingAuditStore : ILocalAuditChainStore
    {
        private readonly LocalAuditChainStore _inner;

        public RecordingAuditStore(LocalAuditChainStore inner) => _inner = inner;

        public int ChangeRouteAppendCount { get; private set; }
        public bool LastChangeRouteForceCheckpoint { get; private set; }

        public string AuditDirectoryPath => _inner.AuditDirectoryPath;
        public bool IsChainIntegrityCompromised => _inner.IsChainIntegrityCompromised;
        public IReadOnlyList<string> CompromisedSessionFiles => _inner.CompromisedSessionFiles;

        public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput genesisEntry) =>
            _inner.StartSession(localSessionId, genesisEntry);

        public AuditEntry Append(string localSessionId, AuditEntryInput input, bool forceCheckpoint = false)
        {
            if (string.Equals(input.EventType, AuditEventTypes.RouteRequest, StringComparison.Ordinal) &&
                string.Equals(input.RouteClass, AuditRouteClasses.Change, StringComparison.Ordinal))
            {
                ChangeRouteAppendCount++;
                LastChangeRouteForceCheckpoint = forceCheckpoint;
            }
            return _inner.Append(localSessionId, input, forceCheckpoint);
        }

        public AuditSessionReceipt FinalizeSession(string localSessionId, ulong timestampMonoMs, ulong timestampUtcMs, string sessionId, byte[]? transcriptHash, string endReason, uint grantEpoch = 0) =>
            _inner.FinalizeSession(localSessionId, timestampMonoMs, timestampUtcMs, sessionId, transcriptHash, endReason, grantEpoch);

        public AuditSessionReceipt? LoadSession(string localSessionId) => _inner.LoadSession(localSessionId);
        public byte[] ExportReceiptJson(string localSessionId) => _inner.ExportReceiptJson(localSessionId);
        public IReadOnlyList<string> RecoverUnclosedSessions(ulong timestampMonoMs, ulong timestampUtcMs) =>
            _inner.RecoverUnclosedSessions(timestampMonoMs, timestampUtcMs);
    }

    private sealed class ThrowOnChangeRouteAuditStore : ILocalAuditChainStore
    {
        private readonly LocalAuditChainStore _inner;

        public ThrowOnChangeRouteAuditStore(LocalAuditChainStore inner) => _inner = inner;

        public bool LastChangeRouteForceCheckpoint { get; private set; }

        public string AuditDirectoryPath => _inner.AuditDirectoryPath;
        public bool IsChainIntegrityCompromised => _inner.IsChainIntegrityCompromised;
        public IReadOnlyList<string> CompromisedSessionFiles => _inner.CompromisedSessionFiles;

        public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput genesisEntry) =>
            _inner.StartSession(localSessionId, genesisEntry);

        public AuditEntry Append(string localSessionId, AuditEntryInput input, bool forceCheckpoint = false)
        {
            if (string.Equals(input.EventType, AuditEventTypes.RouteRequest, StringComparison.Ordinal) &&
                string.Equals(input.RouteClass, AuditRouteClasses.Change, StringComparison.Ordinal))
            {
                LastChangeRouteForceCheckpoint = forceCheckpoint;
                throw new IOException("Simulated fsync failure after committed Change.");
            }
            return _inner.Append(localSessionId, input, forceCheckpoint);
        }

        public AuditSessionReceipt FinalizeSession(string localSessionId, ulong timestampMonoMs, ulong timestampUtcMs, string sessionId, byte[]? transcriptHash, string endReason, uint grantEpoch = 0) =>
            _inner.FinalizeSession(localSessionId, timestampMonoMs, timestampUtcMs, sessionId, transcriptHash, endReason, grantEpoch);

        public AuditSessionReceipt? LoadSession(string localSessionId) => _inner.LoadSession(localSessionId);
        public byte[] ExportReceiptJson(string localSessionId) => _inner.ExportReceiptJson(localSessionId);
        public IReadOnlyList<string> RecoverUnclosedSessions(ulong timestampMonoMs, ulong timestampUtcMs) =>
            _inner.RecoverUnclosedSessions(timestampMonoMs, timestampUtcMs);
    }
}
