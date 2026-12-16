using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Session;
using Nexus.Service.Models.Panel;
using Xunit;
using static Nexus.Service.Tests.Assist.AssistSessionEndToEndTests;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistSessionMustCoverageTests
{
    private const string ValidWebCommit = "0123456789abcdef0123456789abcdef01234567";

    // =========================================================================
    // C1: Concurrent AEAD send + terminate serialization and idempotent teardown
    // =========================================================================

    [Fact]
    public async Task C1_ConcurrentRestSendsAndTerminate_SerializedCountersNoRaceAndIdempotent()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // Pause the first outbound REST response mid-send so TerminateSessionAsync runs concurrently
        // with RunOutboundRestWriterAsync. Any concurrent Seal/Dispose race will drop session_end or reorder counters.
        var writerInSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedOnce = 0;
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (Interlocked.Exchange(ref pausedOnce, 1) == 0)
            {
                writerInSend.TrySetResult();
                await releaseWriter.Task;
            }
        };

        var sendTasks = new List<Task>();
        for (var i = 1; i <= 6; i++)
        {
            var id = i;
            sendTasks.Add(console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(
                new RelayHttpRequest { Id = id, Method = "GET", Path = "/e2e/view" })));
        }
        await Task.WhenAll(sendTasks);
        await writerInSend.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var termTasks = new[]
        {
            env.Coordinator.EndSessionByCustomerAsync(),
            env.Coordinator.EndSessionByCustomerAsync(),
            env.Coordinator.EndSessionByCustomerAsync(),
        };
        await Task.Delay(30);
        releaseWriter.TrySetResult();
        await Task.WhenAll(termTasks);
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);

        // Drain all frames sent by PC: SupportAeadChannel.Open enforces exact sequential counters 0, 1, 2, ...
        // Any concurrent Seal/Send overtaking would throw a counter mismatch exception here!
        bool sawSessionEnd = false;
        while (true)
        {
            var incoming = await console.RestConn!.ReceiveAsync(CancellationToken.None);
            if (incoming.Kind == RelayFrameKind.Close)
                break;
            Assert.Equal(RelayFrameKind.Binary, incoming.Kind);
            var pt = console.RestAead!.Open(incoming.Payload);
            using var doc = JsonDocument.Parse(pt);
            if (doc.RootElement.TryGetProperty("t", out var tProp) && tProp.GetString() == "session_end")
            {
                sawSessionEnd = true;
                Assert.Equal("customer_end", doc.RootElement.GetProperty("reason").GetString());
            }
        }
        Assert.True(sawSessionEnd, "Expected serialized sealed session_end frame before close.");
    }

    // =========================================================================
    // Section 2.2 + H1, H2, H3, H4, H5: Offer lifecycle, TTL, single-active, attempts
    // =========================================================================

    [Fact]
    public async Task Section2_2_SingleActiveOfferConcurrentGuardAndEarlyFailures()
    {
        await using var env = await TestHarness.CreateAsync();
        var enteredCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Api.OnCreateOfferAsync = async () =>
        {
            enteredCreate.TrySetResult();
            await releaseCreate.Task;
        };

        var firstTask = env.Coordinator.StartOfferAsync("com.ibuypower.control");
        await enteredCreate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second concurrent StartOfferAsync MUST be refused immediately while first is in flight (H1).
        var secondRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.False(secondRes.Succeeded);

        releaseCreate.TrySetResult();
        var firstRes = await firstTask;
        Assert.True(firstRes.Succeeded, firstRes.FailureReason);

        // Third StartOfferAsync while OfferOpen MUST also be refused.
        var thirdRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.False(thirdRes.Succeeded);
        Assert.Equal(1, env.Relay.HostConnectAttempts);

        await env.Coordinator.CancelOfferAsync();
        Assert.False(env.Coordinator.IsPrsPresentInMemory);

        // Early failure paths: rtt > 15, bad host_ticket signature, mismatched host_ticket session_id -> fail closed, no PRS retained.
        env.Api.OnCreateOfferAsync = null;
        env.Api.SimulatedOfferRttSeconds = 16;
        var rttFail = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.False(rttFail.Succeeded);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);

        env.Api.SimulatedOfferRttSeconds = 0;
        env.Api.CorruptHostTicketSignature = true;
        var sigFail = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.False(sigFail.Succeeded);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);

        env.Api.CorruptHostTicketSignature = false;
        env.Api.MismatchHostTicketSessionId = true;
        var mismatchFail = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.False(mismatchFail.Succeeded);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
    }

    [Fact]
    public async Task Section2_2_OfferTtlAnchoredToMonoReqStartAndCappedByHostTicketExp()
    {
        await using var env = await TestHarness.CreateAsync();
        var monoStart = env.Clock.MonotonicNowSeconds;
        env.Api.SimulatedOfferRttSeconds = 5;
        env.Api.OverrideHostTicketTtlSeconds = 300; // shorter than 600s OfferTtlSeconds (H2)

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);

        // Anchored to monoReqStart (1000) and capped by host_ticket.exp with +2s conservative margin => 1000 + 298 = 1298.
        Assert.Equal(monoStart + 298, offerRes.Code!.OfferExpiresAtMonoSeconds);

        // Advance past deadline -> CheckDeadlinesOnceAsync terminates offer cleanly as offer_expired.
        env.Clock.AdvanceSeconds(295);
        await env.Coordinator.CheckDeadlinesOnceAsync();
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
        Assert.Equal("offer_expired", env.UiSink.LastEndedReason);
    }

    [Fact]
    public async Task Section2_2_AttemptTimeoutNoStaleRetransmitReplayCompletedNonceSingleClientCPaceAndOfferDisconnect()
    {
        // 1. 30s attempt timeout counts as failure, prevents stale retransmission (H4), and burns on 3rd.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);

            // Attempt 1: send ClientInit, advance 30s without ClientCPace -> retransmit of expired attempt MUST NOT return cached ServerCPace (H4).
            var (init1, _, cNonce1) = await console.SendClientInitAndReceiveServerCPaceAsync();
            env.Clock.AdvanceSeconds(30);
            await console.SendRawHandshakeAsync(init1);
            var expiredRetransmitResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(expiredRetransmitResp, out var expCode));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, expCode);

            // Replay of already-completed c_nonce1 -> HandshakeAbort(0x03).
            await console.SendRawHandshakeAsync(init1);
            var replayResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(replayResp, out var replayCode));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, replayCode);

            // Attempt 2: timeout via CheckDeadlinesOnceAsync.
            _ = await console.SendClientInitAndReceiveServerCPaceAsync();
            env.Clock.AdvanceSeconds(30);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(2, env.Coordinator.CPaceAttempts);
            Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

            // Attempt 3: while in-flight, a 4th new c_nonce MUST return 0x04; then attempt 3 timeout burns offer.
            _ = await console.SendClientInitAndReceiveServerCPaceAsync();
            Assert.Equal(3, env.Coordinator.CPaceAttempts);
            var fourthInit = console.BuildSignedClientInitWithSameNonce(
                RandomNumberGenerator.GetBytes(16),
                env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds));
            await console.SendRawHandshakeAsync(fourthInit);
            var fourthResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(fourthResp, out var fourthCode));
            Assert.Equal(HandshakeAbortCode.OfferExpiredOrBurned, fourthCode);

            // Reset clock and test attempt 3 timeout burning on a fresh offer (since 4th nonce closed relay link per Spec 9).
        }
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            for (var i = 0; i < 3; i++)
            {
                _ = await console.SendClientInitAndReceiveServerCPaceAsync();
                env.Clock.AdvanceSeconds(30);
                await env.Coordinator.CheckDeadlinesOnceAsync();
            }
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.BurnOfferCalled);
        }

        // 2. Offer expired at ClientCPace on attempt 3 terminates cleanly as offer_expired instead of burning (H5).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var realPrs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var wrongPrs = realPrs == "000000" ? "999999" : "000000";
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);

            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, await console.RunFailingCPaceAttemptAsync(wrongPrs));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, await console.RunFailingCPaceAttemptAsync(wrongPrs));

            var (init3, sc3, cNonce3) = await console.SendClientInitAndReceiveServerCPaceAsync();
            // Advance past 10-minute offer TTL before ClientCPace arrives.
            env.Clock.AdvanceSeconds(601);
            var abort3 = await console.FinishFailingCPaceAttemptAsync(realPrs, cNonce3, init3, sc3);
            Assert.Equal(HandshakeAbortCode.OfferExpiredOrBurned, abort3);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.False(env.Api.BurnOfferCalled);
            Assert.Equal("offer_expired", env.UiSink.LastEndedReason);
        }

        // 3. Single ClientCPace per s_nonce + OfferOpen relay disconnect wipes PRS and ends offer (H4).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            var (init1, sc1, cNonce1) = await console.SendClientInitAndReceiveServerCPaceAsync();

            // Send invalid ClientCPace (1st) -> fails attempt 1; sending a 2nd ClientCPace for same s_nonce -> 0x03.
            var bogusCPace = AssistHandshakeWire.EncodeClientCPace(new byte[32], new byte[] { 1, 2, 3 }, new byte[32], new byte[64]);
            await console.SendRawHandshakeAsync(bogusCPace);
            var r1 = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(r1, out var a1));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, a1);

            await console.SendRawHandshakeAsync(bogusCPace);
            var r2 = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(r2, out var a2));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, a2);

            // Drop parked offer socket from relay -> OfferOpen fails closed, PRS wiped (H4).
            await env.Relay.CloseRestHostFromRelayAsync(env.Api.LastRidRest!);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
            Assert.False(env.Coordinator.IsPrsPresentInMemory);
        }
    }

    // =========================================================================
    // Section 3.5 & 9: Handshake negative cases, ClientFinishAck, Identity Decline/Timeout
    // =========================================================================

    [Fact]
    public async Task Section3_5_And_9_HandshakeNegativeCasesClientReadyAndIdentityDecline()
    {
        // 1. Bad rep_credential / lease / brand_id / web_commit / spki -> 0x02 (without consuming attempt slots!)
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.ReconnectRestAsync(env.Relay);

            var validLease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            var badCreds = new[]
            {
                env.Api.MintRepCredential(offerRes.Code.SessionId, console.ConsoleKeyFpHex, env.Clock.UtcNowUnixSeconds, expOffset: -10), // expired cred
                env.Api.MintRepCredential(offerRes.Code.SessionId, console.ConsoleKeyFpHex, env.Clock.UtcNowUnixSeconds, brandId: "other"), // brand mismatch
                env.Api.MintRepCredential(offerRes.Code.SessionId, console.ConsoleKeyFpHex, env.Clock.UtcNowUnixSeconds, webCommit: new string('f', 40)), // web_commit mismatch
            };
            foreach (var badCred in badCreds)
            {
                var init = console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), validLease, badCred);
                await console.SendRawHandshakeAsync(init);
                var resp = await console.ReceiveRawHandshakeAsync();
                Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(resp, out var code));
                Assert.Equal(HandshakeAbortCode.CredentialOrLeaseInvalid, code);
            }

            // Bad console_key_spki_der -> 0x02
            var badSpkiInit = console.BuildSignedClientInitWithSameNonce(
                RandomNumberGenerator.GetBytes(16),
                validLease,
                env.Api.MintRepCredential(offerRes.Code.SessionId, console.ConsoleKeyFpHex, env.Clock.UtcNowUnixSeconds),
                spkiOverride: new byte[91]);
            await console.SendRawHandshakeAsync(badSpkiInit);
            var badSpkiResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(badSpkiResp, out var spkiCode));
            Assert.Equal(HandshakeAbortCode.CredentialOrLeaseInvalid, spkiCode);

            // Expired lease -> 0x02
            var expLease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds - 200, expOverride: env.Clock.UtcNowUnixSeconds - 20);
            var expLeaseInit = console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), expLease);
            await console.SendRawHandshakeAsync(expLeaseInit);
            var expLeaseResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(expLeaseResp, out var expLeaseCode));
            Assert.Equal(HandshakeAbortCode.CredentialOrLeaseInvalid, expLeaseCode);

            // None of these pre-CPace 0x02 rejections consumed an attempt slot!
            Assert.Equal(0, env.Coordinator.CPaceAttempts);

            // 2. Low-order Yb -> 0x05 + attempt counted; ADb mismatch -> 0x03; invalid console_sig -> 0x03.
            // Attempt 1: ADb mismatch
            var (init1, sc1, cNonce1) = await console.SendClientInitAndReceiveServerCPaceAsync();
            Assert.True(AssistHandshakeWire.TryDecodeServerCPace(sc1, out var sc1Dec, out _));
            var badAdB = AssistTranscript.BuildResponderAd(offerRes.Code.SessionId, "wrong-brand", env.DeviceKey.Fingerprint.Span, SHA256.HashData(console.ConsoleSpki), ValidWebCommit, SHA256.HashData(env.Api.LastRepCredEnv!), SHA256.HashData(console.LatestLeaseEnv!));
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeClientCPace(RandomNumberGenerator.GetBytes(32), badAdB, new byte[32], new byte[64]));
            var adbResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(adbResp, out var adbCode));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, adbCode);
            Assert.Equal(1, env.Coordinator.CPaceAttempts);

            // Attempt 2: valid ADb, invalid console_sig -> 0x03
            var (init2, sc2, cNonce2) = await console.SendClientInitAndReceiveServerCPaceAsync();
            var goodAdB = AssistTranscript.BuildResponderAd(offerRes.Code.SessionId, "ibuypower", env.DeviceKey.Fingerprint.Span, SHA256.HashData(console.ConsoleSpki), ValidWebCommit, SHA256.HashData(env.Api.LastRepCredEnv!), SHA256.HashData(console.LatestLeaseEnv!));
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeClientCPace(RandomNumberGenerator.GetBytes(32), goodAdB, new byte[32], new byte[64]));
            var sigResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(sigResp, out var sigCode));
            Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, sigCode);
            Assert.Equal(2, env.Coordinator.CPaceAttempts);

            // Attempt 3: valid ADb + valid console_sig + all-zero low-order Yb -> 0x05 + burns offer on 3rd!
            var (init3, sc3, cNonce3) = await console.SendClientInitAndReceiveServerCPaceAsync();
            Assert.True(AssistHandshakeWire.TryDecodeServerCPace(sc3, out var sc3Dec, out _));
            var sid3 = AssistTranscript.BuildSid(cNonce3, sc3Dec!.ServerNonce);
            var ci3 = AssistTranscript.BuildChannelIdentifier("ibuypower", offerRes.Code.Locator4, env.DeviceKey.Fingerprint.Span, SHA256.HashData(console.ConsoleSpki));
            var goodAdB3 = AssistTranscript.BuildResponderAd(offerRes.Code.SessionId, "ibuypower", env.DeviceKey.Fingerprint.Span, SHA256.HashData(console.ConsoleSpki), ValidWebCommit, SHA256.HashData(env.Api.LastRepCredEnv!), SHA256.HashData(console.LatestLeaseEnv!));
            var lowOrderYb = new byte[32]; // all-zero point u0
            var kcB3 = new byte[32];
            var tHash3 = AssistTranscript.ComputeTranscriptHash(ci3, sid3, sc3Dec.Ya, sc3Dec.AdA, lowOrderYb, goodAdB3);
            var validConSig3 = console.SignConsoleData(AssistTranscript.BuildConsoleSigInput(tHash3, kcB3));
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeClientCPace(lowOrderYb, goodAdB3, kcB3, validConSig3));
            var lowResp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(lowResp, out var lowCode));
            Assert.Equal(HandshakeAbortCode.InvalidPeerShareOrCryptoAbort, lowCode);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.Api.BurnOfferCalled);
            Assert.True(env.Api.BurnOfferCalled);
        }

        // 3. Disconnect during AwaitingIdentityApproval -> ENDED (never FrozenForResumption).
        //    (ClientFinishAck 10s timeout, disconnect, wrong counter, and wrong epoch are covered in Section3_5_ClientFinishAckTimeoutDisconnectCounterAndEpoch.)
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);

            // Disconnect during AwaitingIdentityApproval MUST transition to ENDED (never FrozenForResumption).
            await console.RestConn!.CloseAsync(1001, "drop_during_prompt");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }

        // 4. Customer Identity Decline -> sealed session_end(identity_declined), NEVER plaintext HandshakeAbort.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);

            var declined = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: false);
            Assert.True(declined);
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);

            var endDoc = await console.ReadNextSealedJsonAsync();
            Assert.Equal("session_end", endDoc.RootElement.GetProperty("t").GetString());
            Assert.Equal("identity_declined", endDoc.RootElement.GetProperty("reason").GetString());
        }

        // 5. Identity prompt 60s timeout -> sealed session_end(identity_timeout).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);

            env.Clock.AdvanceSeconds(61);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            var endDoc = await console.ReadNextSealedJsonAsync();
            Assert.Equal("session_end", endDoc.RootElement.GetProperty("t").GetString());
            Assert.Equal("identity_timeout", endDoc.RootElement.GetProperty("reason").GetString());
        }
    }

    // =========================================================================
    // Section 3.8 + H6 + M3: AEAD key limits, nonce/dir checks, rid_live expiry & freeze
    // =========================================================================

    [Fact]
    public async Task Section3_8_AeadHeadroomNonceDirAndRidLiveExpiryAndFreeze()
    {
        // 1. SupportAeadChannel per-key rekey_required headroom on rid_rest (MAX_FRAMES_PER_KEY - 1 / MAX_BYTES_PER_KEY - 256).
        var sendKey = RandomNumberGenerator.GetBytes(32);
        var recvKey = RandomNumberGenerator.GetBytes(32);
        var sid = Guid.NewGuid().ToString("D");
        using (var chFrames = new SupportAeadChannel(sendKey, recvKey, sid, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: SupportAeadChannel.MaxFramesPerKey - 1, initialBytesSent: 0, initialRecvCounter: 0, initialBytesReceived: 0))
        {
            Assert.True(chFrames.NeedsRekey);
            Assert.False(chFrames.CanSeal(16, isRekeySignal: false));
            Assert.True(chFrames.CanSeal(64, isRekeySignal: true));
            var rekeyFrame = chFrames.Seal(AssistControlMessages.SerializeRekeyRequired("key_limit"), isRekeySignal: true);
            Assert.NotEmpty(rekeyFrame);
            Assert.False(chFrames.CanSeal(1, isRekeySignal: true)); // headroom exhausted!
        }
        using (var chBytes = new SupportAeadChannel(sendKey, recvKey, sid, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: 0, initialBytesSent: SupportAeadChannel.MaxBytesPerKey - SupportAeadChannel.RekeyHeadroomBytes, initialRecvCounter: 0, initialBytesReceived: 0))
        {
            Assert.True(chBytes.NeedsRekey);
            Assert.False(chBytes.CanSeal(1, isRekeySignal: false));
            Assert.True(chBytes.CanSeal(64, isRekeySignal: true));
        }

        // 2. Non-zero nonce[1..5], non-zero nonce[9..11], and wrong dir freeze session in E2E.
        foreach (var corruptKind in new[] { "nonce10", "nonce1", "wrong_dir" })
        {
            await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();
            await console.AttachLiveAsync();

            var validFrame = console.RestAead!.Seal(AssistControlMessages.SerializeLivenessResponse(0, "a", "b"));
            if (corruptKind == "nonce10")
                validFrame[10] = 0x01; // non-zero reserved trailing byte
            else if (corruptKind == "nonce1")
                validFrame[1] = 0x01; // non-zero high counter byte nonce[1..5]
            else
                validFrame[0] = (byte)SupportDirection.HostToClient; // wrong dir

            await console.RestConn!.SendBinaryAsync(validFrame, CancellationToken.None);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption);
            await WaitUntilAsync(() => !env.Relay.IsLiveHostOpen(env.Api.LastRidLive!));
        }

        // 3. rid_live AEAD error freezes BOTH legs, and synchronous lease expiry on rid_live receive terminates immediately (H6).
        await using (var env = await TestHarness.CreateAsync(enableLiveHub: true))
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();
            await console.AttachLiveAsync();

            // Corrupt rid_live frame -> freezes BOTH legs!
            var prevConnects = env.Relay.HostConnectAttempts;
            var badLive = new byte[40];
            badLive[0] = (byte)SupportDirection.ClientToHost;
            await console.LiveConn!.SendBinaryAsync(badLive, CancellationToken.None);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption &&
                                       env.Relay.HostConnectAttempts > prevConnects &&
                                       env.Relay.IsRestHostOpen(env.Api.LastRidRest!));

            // Resume to epoch 1, re-attach rid_live, then advance past lease expiry WITHOUT calling CheckDeadlinesOnceAsync:
            // sending a frame on rid_live MUST synchronously terminate the session (H6)!
            await console.ReconnectRestAsync(env.Relay);
            await console.CompleteResumptionAsync(epoch: 1);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 1);
            _ = await console.ReadNextSealedJsonAsync();
            await console.AttachLiveAsync();

            env.Clock.AdvanceSeconds(181);
            await console.SendLiveSealedTextAsync("{\"sub\":[\"cpu\"]}");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("lease_expired", env.UiSink.LastEndedReason);
        }
    }

    // =========================================================================
    // Section 4 + H8 + H9 + M1: Resumption MUSTs, MAX_RECONNECTS, backoff, brand suspension
    // =========================================================================

    [Fact]
    public async Task Section4_ResumptionRetriesBackoffBadR1RenewedLeaseAuditPostR3FailureAndMax20()
    {
        // 1. Transient relay connect failure retried with backoff (H8), uncommitted R1 drop allows retry,
        //    bad R1 variants (wrong epoch, replayed c_nonce, low-order E_c, seq rollback, seq conflict) -> 0x07,
        //    unauthenticated R3 with no staged R1 -> 0x07 without terminating (H3),
        //    and renewed lease in R1 commits + audits AuditEventTypes.LeaseUpdate (H9).
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            // Simulate 2 transient relay connect failures during relay restart (H8).
            var prevRestHost = env.Relay.GetHostConnection(env.Api.LastRidRest!);
            env.Relay.FailNextHostConnects = 2;
            await console.RestConn!.CloseAsync(1001, "relay_restart");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption);
            // Backoff loop must recover and connect a new host socket!
            await WaitUntilAsync(() =>
                !ReferenceEquals(env.Relay.GetHostConnection(env.Api.LastRidRest!), prevRestHost) &&
                env.Relay.IsRestHostOpen(env.Api.LastRidRest!), timeoutMs: 5000);

            await console.ReconnectRestAsync(env.Relay);

            // Unauthenticated R3 before any R1 staged -> 0x07, session stays FrozenForResumption (H3).
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionFinish(new byte[32]));
            var earlyR3 = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(earlyR3, out var earlyR3Code));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, earlyR3Code);
            Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);

            // Bad R1: wrong epoch (epoch = 2 instead of 1) -> 0x07
            var wrongEpochNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var macWrongEp = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 2, wrongEpochNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 2, wrongEpochNonce, pubC, console.LatestLeaseEnv!, macWrongEp));
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(await console.ReceiveRawHandshakeAsync(), out var weCode));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, weCode);

            // Bad R1: low-order E_c (all zeros) with valid MAC_R1 -> 0x07
            var lowEc = new byte[32];
            var lowNonce = RandomNumberGenerator.GetBytes(16);
            var macLow = console.EpochKeys.ComputeResumptionInitMac(offerRes.Code.SessionId, 1, lowNonce, lowEc, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, lowNonce, lowEc, console.LatestLeaseEnv!, macLow));
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(await console.ReceiveRawHandshakeAsync(), out var lowCode));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, lowCode);

            // Bad R1: equal lease.seq == 1 with conflicting digest -> 0x07
            var conflictLease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds, extraSalt: 99);
            var confNonce = RandomNumberGenerator.GetBytes(16);
            var macConf = console.EpochKeys.ComputeResumptionInitMac(offerRes.Code.SessionId, 1, confNonce, pubC, conflictLease);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, confNonce, pubC, conflictLease, macConf));
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(await console.ReceiveRawHandshakeAsync(), out var confCode));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, confCode);

            // Uncommitted R1 + socket drop before R3 -> clears staged keys, retains epoch 0 secrets, allows fresh-c_nonce retry!
            var retryNonce = RandomNumberGenerator.GetBytes(16);
            var macRetry = console.EpochKeys.ComputeResumptionInitMac(offerRes.Code.SessionId, 1, retryNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, retryNonce, pubC, console.LatestLeaseEnv!, macRetry));
            var r2Drop = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2Drop, out _, out _));

            // Drop socket before R3!
            var prevConnects = env.Relay.HostConnectAttempts;
            await console.RestConn.CloseAsync(1001, "drop_before_r3");
            await WaitUntilAsync(() => env.Relay.HostConnectAttempts > prevConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!), timeoutMs: 5000);
            await console.ReconnectRestAsync(env.Relay);

            // Replayed c_nonce (retryNonce) -> 0x07!
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, retryNonce, pubC, console.LatestLeaseEnv!, macRetry));
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(await console.ReceiveRawHandshakeAsync(), out var repNonceCode));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, repNonceCode);

            // Complete resumption with a RENEWED lease (seq = 2) -> commits lease AND records AuditEventTypes.LeaseUpdate (H9)!
            env.Clock.AdvanceSeconds(10);
            var lease2 = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 2, env.Clock.UtcNowUnixSeconds);
            await console.CompleteResumptionAsync(epoch: 1, customLeaseEnv: lease2);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 1);
            _ = await console.ReadNextSealedJsonAsync();

            var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
            Assert.NotNull(receipt);
            Assert.Contains(receipt!.Entries, e => e.EventType == AuditEventTypes.LeaseUpdate && e.RedactedSummary.Contains("seq=2"));

            // Now freeze again and verify R1 with lease.seq < active (seq 1 < seq 2) returns 0x07!
            var prevConnects2 = env.Relay.HostConnectAttempts;
            await console.RestConn.CloseAsync(1001, "drop_for_rollback_check");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects2 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await console.ReconnectRestAsync(env.Relay);
            var oldLease1 = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            var rbNonce = RandomNumberGenerator.GetBytes(16);
            var rbPub = X25519.DerivePublicKey(RandomNumberGenerator.GetBytes(32));
            var rbMac = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code.SessionId, 2, rbNonce, rbPub, oldLease1);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 2, rbNonce, rbPub, oldLease1, rbMac));
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(await console.ReceiveRawHandshakeAsync(), out var rbCode));
            Assert.Equal(HandshakeAbortCode.ResumptionRejected, rbCode);
        }

        // 1b. Post-R3 disconnect before resume_client_ready -> terminal ENDED.
        //     (resume_client_ready 10s stage timeout and second-61 combined deadline are covered in Section4_ResumeClientReadyTimeoutsAndMaxUncommittedR1Retries.)
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var prevConnects3 = env.Relay.HostConnectAttempts;
            await console.RestConn!.CloseAsync(1001, "drop_post_r3");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects3 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await console.ReconnectRestAsync(env.Relay);

            // Complete R1/R2/R3, read resume_ack, then disconnect BEFORE sending resume_client_ready -> terminal ENDED!
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var macR1 = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!, macR1));
            var r2Bytes = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2Bytes, out var r2, out _));
            var rHash = AssistTranscript.ComputeResumptionHash(offerRes.Code.SessionId, 1, console.TranscriptHash!, cNonce, r2!.ServerNonce, pubC, r2.ServerEphemeralPub, console.LatestLeaseEnv!);
            using var nextKeys = console.EpochKeys.DeriveNextResumptionKeysWithX25519(1, eC, r2.ServerEphemeralPub, rHash);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionFinish(nextKeys.ComputeResumeKcB(rHash)));
            _ = await console.ReceiveRawHandshakeAsync(); // sealed resume_ack

            await console.RestConn.CloseAsync(1001, "drop_after_r3");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }

        // 2. R3 bad KC_B_N -> terminal ENDED.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var prevConnects4 = env.Relay.HostConnectAttempts;
            await console.RestConn!.CloseAsync(1001, "drop");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects4 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await console.ReconnectRestAsync(env.Relay);

            var cNonce = RandomNumberGenerator.GetBytes(16);
            var pubC = X25519.DerivePublicKey(RandomNumberGenerator.GetBytes(32));
            var macR1 = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!, macR1));
            _ = await console.ReceiveRawHandshakeAsync(); // R2

            // Send bad KC_B_N in R3 -> terminal ENDED!
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionFinish(RandomNumberGenerator.GetBytes(32)));
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }

        // 3. MAX_RECONNECTS = 20 cap: epochs 1..20 succeed, epoch 21 freezes and terminates reconnect_impossible!
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            for (uint ep = 1; ep <= AssistSessionCoordinator.MaxReconnectEpochs; ep++)
            {
                var prevConnects = env.Relay.HostConnectAttempts;
                await console.RestConn!.CloseAsync(1001, $"drop-{ep}");
                await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
                await console.ReconnectRestAsync(env.Relay);
                await console.CompleteResumptionAsync(epoch: ep);
                await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == ep);
                _ = await console.ReadNextSealedJsonAsync();
            }

            // 21st disconnect cannot resume past MAX_RECONNECTS = 20 -> terminal ENDED!
            await console.RestConn!.CloseAsync(1001, "drop-21");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }
    }

    // =========================================================================
    // Section 5, 6.1, 7.3, 7.5 + M1 + H9: Timers, policy, env triggers, outage, audit recovery
    // =========================================================================

    [Fact]
    public async Task Section5_6_7_IdleTimerSessionCeilingDirectoryPolicyEnvTriggersOutageAndAuditRecovery()
    {
        // 1. 10-minute idle_timeout NOT reset by liveness_response, lease_update, or /ws traffic!
        await using (var env = await TestHarness.CreateAsync(enableLiveHub: true))
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            var liv = await console.ReadNextSealedJsonAsync();
            await console.AttachLiveAsync();

            // Advance 5 minutes and send liveness_response, lease_update, and /ws subscribe (none may reset idle timer!)
            env.Clock.AdvanceSeconds(10);
            await console.SendLivenessResponseAsync(
                liv.RootElement.GetProperty("epoch").GetUInt32(),
                liv.RootElement.GetProperty("challenge_id").GetString()!,
                liv.RootElement.GetProperty("nonce").GetString()!);

            // Send an invalid lease_update (bad base64url) -> audited as rejected (H9)
            await console.SendSealedAsync(Encoding.UTF8.GetBytes("{\"t\":\"lease_update\",\"lease\":\"!!!invalid!!!\"}"));
            // Wait for liveness_response and invalid lease_update to be processed before advancing the clock by 100s.
            await WaitUntilAsync(() => env.AuditStore.LoadSession(offerRes.LocalSessionId!)!.Entries.Any(e => e.EventType == AuditEventTypes.LeaseUpdate));

            // Renew lease periodically so lease does NOT expire before 10-minute idle timeout
            for (ulong seq = 2; seq <= 6; seq++)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                env.Clock.AdvanceSeconds(100);
                var nextLease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: seq, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(nextLease));
                await WaitUntilAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline);
                await console.SendLiveSealedTextAsync("{\"sub\":[\"cpu\"]}");
                await Task.Delay(20);
            }

            // Total elapsed = 510s (< 600s idle); advance 91s more => 601s (> 600s idle) -> idle_timeout!
            env.Clock.AdvanceSeconds(91);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("idle_timeout", env.UiSink.LastEndedReason);

            var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
            Assert.Contains(receipt!.Entries, e => e.EventType == AuditEventTypes.LeaseUpdate && e.RedactedSummary.StartsWith("rejected:", StringComparison.Ordinal));
        }

        // 1b. local_max_session_mono hard cap termination (60-minute default ceiling).
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            // Advance in 100s steps renewing lease and issuing interactive REST calls so neither lease nor idle fires first.
            for (ulong seq = 2; seq <= 36; seq++)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                env.Clock.AdvanceSeconds(100);
                var nextLease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: seq, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(nextLease));
                if (seq < 36)
                    await WaitUntilAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline);
                var resp = await console.SendRestRequestAsync(new RelayHttpRequest { Id = (int)seq, Method = "GET", Path = "/e2e/view" });
                Assert.Equal(200, resp.Status);
            }
            // Total elapsed = 3500s; advance 105s => 3605s (> 3598s local_max_session_mono) -> session_limit_reached!
            env.Clock.AdvanceSeconds(105);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("session_limit_reached", env.UiSink.LastEndedReason);
        }

        // 2. brand_suspended in ClientInit (M1), active session brand_suspended, revoked_api_kids, and directory expiry.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.ReconnectRestAsync(env.Relay);

            // Suspend brand in directory BEFORE ClientInit (without running CheckDeadlinesOnceAsync first, M1).
            env.ApplyDirectoryUpdate(version: 2, brandStatus: "suspended");
            var lease1 = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            await console.SendRawHandshakeAsync(console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), lease1));
            var resp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(resp, out var code));
            Assert.Equal(HandshakeAbortCode.OfferExpiredOrBurned, code);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }

        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.ApplyDirectoryUpdate(version: 2, revokedApiKids: ["api-1"]);
            await env.Coordinator.EvaluateDirectoryPolicyAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("api_key_revoked", env.UiSink.LastEndedReason);
        }

        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.ApplyDirectoryUpdate(version: 2, expiresAtOffset: 30);
            env.Clock.AdvanceSeconds(31);
            await env.Coordinator.EvaluateDirectoryPolicyAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("directory_invalid", env.UiSink.LastEndedReason);
        }

        // 3. All remaining OS/environment triggers: UserSwitch, Logoff, Sleep, AppCapabilityRevoked, AppRemoved.
        foreach (var ev in new[]
        {
            SessionEnvironmentEvent.UserSwitch,
            SessionEnvironmentEvent.Logoff,
            SessionEnvironmentEvent.Sleep,
            SessionEnvironmentEvent.AppCapabilityRevoked,
            SessionEnvironmentEvent.AppRemoved,
        })
        {
            await using var env = await TestHarness.CreateAsync();
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();
            env.EnvironmentMonitor.Trigger(ev);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        }

        // 4. nexus-api /activate outage fails closed to ENDED + sends best-effort device End.
        await using (var env = await TestHarness.CreateAsync())
        {
            env.Api.FailActivate = true;
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);

            var activated = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true);
            Assert.False(activated);
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.DeviceEndCalled);
        }

        // 5. audit_flush_failed aborts identity_decision activation and terminates session (Spec 7.5).
        await using (var env = await TestHarness.CreateAsync(
            auditStoreFactory: (kp, root) => new ThrowOnCheckpointAuditStore(new LocalAuditChainStore(kp, root))))
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);

            var activated = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true);
            Assert.False(activated);
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("audit_flush_failed", env.UiSink.LastEndedReason);
        }

        // 6. StartAsync RecoverUnclosedSessions crash recovery appends session_abrupted checkpoint (Spec 7.5).
        await using (var env = await TestHarness.CreateAsync())
        {
            var unclosedId = Guid.NewGuid().ToString("D");
            env.AuditStore.StartSession(unclosedId, new AuditEntryInput(
                AuditEventTypes.OfferCreated, 1000, 1_790_000_000_000UL, SessionId: Guid.NewGuid().ToString("D"), RedactedSummary: "crash_test"));

            await env.Coordinator.StartAsync(CancellationToken.None);
            var recovered = env.AuditStore.LoadSession(unclosedId);
            Assert.NotNull(recovered);
            Assert.True(recovered!.IsClosed);
            Assert.Contains(recovered.Entries, e => e.EventType == AuditEventTypes.SessionAbrupted);
        }
    }

    // =========================================================================
    // H1 & M1: Stalled rid_live abort on teardown, no deadline self-wait, bounded session_end
    // =========================================================================

    [Fact]
    public async Task H1_StalledRidLiveRelay_AbortsWithinBoundZeroesKeysAndWritesAuditEnd()
    {
        // 1. E2E: Relay on rid_live never reads (SendBinaryAsync stalls ignoring CT until Abort()).
        //    Termination MUST complete within a fixed bound, abort liveConn (not gracefully close),
        //    zero/dispose keys, and write the terminal audit session_end entry.
        await using (var env = await TestHarness.CreateAsync(enableLiveHub: true))
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();
            await console.AttachLiveAsync();

            await console.SendLiveSealedTextAsync("{\"sub\":[\"cpu\"]}");
            await WaitUntilAsync(() => env.Relay.IsLiveHostOpen(env.Api.LastRidLive!));
            // Give MultiplexHub subscribe loop a moment to register the "cpu" subscription.
            await Task.Delay(50);

            var liveHostConn = env.Relay.GetHostConnection(env.Api.LastRidLive!);
            Assert.NotNull(liveHostConn);

            var liveSendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            liveHostConn!.CustomSendHandler = async (_, _, abortCt) =>
            {
                liveSendEntered.TrySetResult();
                // Simulate a half-open TCP socket to a relay that never reads: ignores caller CT, unblocks only on Abort().
                await Task.Delay(Timeout.Infinite, abortCt).ConfigureAwait(false);
            };

            var broadcastTask = env.LiveHub!.BroadcastTopicAsync("cpu", Encoding.UTF8.GetBytes("{\"topic\":\"cpu\",\"temp\":55}"));
            await liveSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await env.Coordinator.EndSessionByCustomerAsync();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000, $"Termination stalled for {sw.ElapsedMilliseconds} ms on unresponsive rid_live.");
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(liveHostConn.Aborted, "Stalled rid_live connection must be aborted when drain bound passes.");
            Assert.False(liveHostConn.GracefulCloseCalled, "Aborted rid_live connection must not be gracefully closed.");
            Assert.False(env.Coordinator.HasLiveAeadForTest);
            Assert.False(env.Coordinator.HasEpochKeysForTest);

            var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
            Assert.NotNull(receipt);
            Assert.True(receipt!.IsClosed);
            Assert.Contains(receipt.Entries, e => e.EventType == AuditEventTypes.SessionEnd);

            try { await broadcastTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        // 2. Unit: SupportLiveWebSocketAdapter links epochCt/CloseAndDrain into SendBinaryAsync even when caller passes CancellationToken.None,
        //    and CloseAndDrainAsync honors its own CancellationToken bound if SendBinaryAsync does not unblock.
        {
            var sendKey = RandomNumberGenerator.GetBytes(32);
            var recvKey = RandomNumberGenerator.GetBytes(32);
            using var aead = new SupportAeadChannel(sendKey, recvKey, Guid.NewGuid().ToString("D"), SupportLeg.Live, SupportDirection.HostToClient, 0);
            var conn = new InMemoryRelayPeerConnection("ridlive_test_12345678", SupportLeg.Live);
            var observedCt = default(CancellationToken);
            var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            conn.CustomSendHandler = async (_, ct, abortCt) =>
            {
                observedCt = ct;
                sendEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, abortCt).ConfigureAwait(false);
            };

            using var epochCts = new CancellationTokenSource();
            using var adapter = new SupportLiveWebSocketAdapter(conn, aead, _ => { }, epochCt: epochCts.Token);

            var sendTask = adapter.SendAsync(new ArraySegment<byte>("{\"ok\":1}"u8.ToArray()), System.Net.WebSockets.WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(observedCt.CanBeCanceled, "SupportLiveWebSocketAdapter must pass a cancellable token even when MultiplexHub passes CancellationToken.None.");

            using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.CloseAndDrainAsync(drainCts.Token));
            Assert.True(observedCt.IsCancellationRequested);

            conn.Abort();
            try { await sendTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task M1_NoDeadlineSelfWaitAndBoundedCancellableTerminalSessionEnd()
    {
        // 1. Timer-driven termination from inside RunDeadlineWatcherAsync must NOT self-wait on _deadlineTask (old bug guaranteed >= 1000ms stall).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);

            await WaitUntilAsync(() => env.Clock.HasPendingDelays);

            var endedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            env.UiSink.OnEndedCallback = (_, reason) => endedTcs.TrySetResult(reason);

            env.Clock.AdvanceSeconds(601);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            env.Clock.ReleasePendingDelays();
            var reason = await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            sw.Stop();

            Assert.Equal("offer_expired", reason);
            Assert.Equal(0, env.Coordinator.DeadlineTaskWaitCountForTest);
            Assert.True(sw.ElapsedMilliseconds < 500, $"Timer-driven termination took {sw.ElapsedMilliseconds} ms (self-wait regression).");
        }

        // 2. Terminal session_end on rid_rest must receive a real bounded cancellable CancellationToken and complete within bound on stalled restConn.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var restHostConn = env.Relay.GetHostConnection(env.Api.LastRidRest!);
            Assert.NotNull(restHostConn);

            var observedSendCt = default(CancellationToken);
            var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            restHostConn!.CustomSendHandler = async (_, ct, _) =>
            {
                observedSendCt = ct;
                sendEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await env.Coordinator.EndSessionByCustomerAsync();
            sw.Stop();

            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(observedSendCt.CanBeCanceled, "Terminal session_end SendBinaryAsync must receive a cancellable token.");
            Assert.True(observedSendCt.IsCancellationRequested, "Terminal session_end SendBinaryAsync token must cancel when stalled.");
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Stalled terminal session_end took {sw.ElapsedMilliseconds} ms.");
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);

            var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
            Assert.NotNull(receipt);
            Assert.True(receipt!.IsClosed);
        }
    }

    [Fact]
    public async Task L1_ReceiveLoopTerminationAfterLivenessFreeze_StillJoinsDeadlineTask()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        await WaitUntilAsync(() => env.Clock.HasPendingDelays);

        var prevConnects = env.Relay.HostConnectAttempts;
        var deadlineLoopReentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeadlineTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold RunDeadlineWatcherAsync open on its next loop iteration (after the liveness-timeout freeze returns)
        // so deadlineTask.IsCompleted remains false when receive-loop termination reaches the bounded join.
        env.Clock.CustomDelayHandler = (_, _) =>
        {
            deadlineLoopReentered.TrySetResult();
            return releaseDeadlineTask.Task;
        };

        try
        {
            // Trigger liveness-timeout freeze from inside RunDeadlineWatcherAsync (15s liveness deadline, 60s reconnect window).
            env.Clock.AdvanceSeconds(20);
            env.Clock.ReleasePendingDelays();

            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption &&
                                       env.Relay.HostConnectAttempts > prevConnects &&
                                       env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await deadlineLoopReentered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await console.ReconnectRestAsync(env.Relay);
            await console.CompleteResumptionAsync(epoch: 1);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 1);
            _ = await console.ReadNextSealedJsonAsync();

            env.Coordinator.OnDeadlineTaskWaitForTest = () => releaseDeadlineTask.TrySetResult();

            // Drive termination from RunRestReceiveLoopAsync (spawned during the liveness-timeout freeze).
            await console.SendSealedAsync(AssistControlMessages.SerializeSessionEnd("remote_end"));
            await releaseDeadlineTask.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => env.UiSink.LastEndedReason == "remote_end");

            Assert.Equal(1, env.Coordinator.DeadlineTaskWaitCountForTest);
        }
        finally
        {
            releaseDeadlineTask.TrySetResult();
        }
    }

    // =========================================================================
    // Review 2 Untested MUSTs: ClientFinishAck, resume_client_ready, R1 retry cap,
    // ClientInit after expiry/consumed, E2E auto-rekey_required + freeze
    // =========================================================================

    [Fact]
    public async Task Section3_5_ClientFinishAckTimeoutDisconnectCounterAndEpoch()
    {
        // 1. client_ready 10-second timeout -> ENDED (client_ready_timeout).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs, sendClientReady: false);

            env.Clock.AdvanceSeconds(10);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("client_ready_timeout", env.UiSink.LastEndedReason);
        }

        // 2. Disconnect during AwaitingClientFinishAck (before client_ready) -> ENDED (never FrozenForResumption).
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs, sendClientReady: false);

            await console.RestConn!.CloseAsync(1001, "drop_before_client_ready");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("disconnect_before_active", env.UiSink.LastEndedReason);
        }

        // 3. Wrong counter (!= 0) on client_ready -> ENDED.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs, sendClientReady: false);

            // Advance console send counter from 0 to 1 without sending counter 0, then send counter-1 client_ready.
            _ = console.RestAead!.Seal(AssistControlMessages.SerializeClientReady(0));
            var counter1Ready = console.RestAead.Seal(AssistControlMessages.SerializeClientReady(0));
            await console.RestConn!.SendBinaryAsync(counter1Ready, CancellationToken.None);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
            Assert.Null(env.NativeApproval.LastPrompt);
        }

        // 4. Wrong epoch (!= 0) on client_ready at counter 0 -> ENDED.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs, sendClientReady: false);

            await console.SendSealedAsync(AssistControlMessages.SerializeClientReady(1));
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
            Assert.Null(env.NativeApproval.LastPrompt);
        }
    }

    [Fact]
    public async Task Section4_ResumeClientReadyTimeoutsAndMaxUncommittedR1Retries()
    {
        // 1. resume_client_ready 10-second stage timeout -> terminal ENDED (resume_ready_timeout).
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var prevConnects = env.Relay.HostConnectAttempts;
            await console.RestConn!.CloseAsync(1001, "drop_for_resume_timeout");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await console.ReconnectRestAsync(env.Relay);

            // Complete R1/R2/R3 and read resume_ack, then let 10s resume_client_ready stage timeout expire.
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var macR1 = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!, macR1));
            var r2Bytes = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2Bytes, out var r2, out _));
            var rHash = AssistTranscript.ComputeResumptionHash(offerRes.Code.SessionId, 1, console.TranscriptHash!, cNonce, r2!.ServerNonce, pubC, r2.ServerEphemeralPub, console.LatestLeaseEnv!);
            using var nextKeys = console.EpochKeys.DeriveNextResumptionKeysWithX25519(1, eC, r2.ServerEphemeralPub, rHash);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionFinish(nextKeys.ComputeResumeKcB(rHash)));
            _ = await console.ReceiveRawHandshakeAsync(); // sealed resume_ack

            env.Clock.AdvanceSeconds(10);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("resume_ready_timeout", env.UiSink.LastEndedReason);
        }

        // 2. resume_client_ready arriving past 60-second combined deadline (second 61) -> terminal ENDED (resume_ready_failed).
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var prevConnects = env.Relay.HostConnectAttempts;
            await console.RestConn!.CloseAsync(1001, "drop_for_sec61");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));
            await console.ReconnectRestAsync(env.Relay);

            // Advance to second 55 (inside 60s window), complete R1/R2/R3, then advance 6 more seconds to second 61 before sending resume_client_ready.
            env.Clock.AdvanceSeconds(55);
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var macR1 = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!, macR1));
            var r2Bytes = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2Bytes, out var r2, out _));
            var rHash = AssistTranscript.ComputeResumptionHash(offerRes.Code.SessionId, 1, console.TranscriptHash!, cNonce, r2!.ServerNonce, pubC, r2.ServerEphemeralPub, console.LatestLeaseEnv!);
            using var nextKeys = console.EpochKeys.DeriveNextResumptionKeysWithX25519(1, eC, r2.ServerEphemeralPub, rHash);
            await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionFinish(nextKeys.ComputeResumeKcB(rHash)));
            _ = await console.ReceiveRawHandshakeAsync(); // sealed resume_ack

            // Advance to second 61 WITHOUT calling CheckDeadlinesOnceAsync: handler itself must reject resume_client_ready!
            env.Clock.AdvanceSeconds(6);
            using var nextRestAead = nextKeys.CreateChannel(offerRes.Code.SessionId, SupportLeg.Rest, SupportDirection.ClientToHost);
            var readyFrame = nextRestAead.Seal(AssistControlMessages.SerializeResumeClientReady(1));
            await console.RestConn.SendBinaryAsync(readyFrame, CancellationToken.None);

            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("resume_ready_failed", env.UiSink.LastEndedReason);
        }

        // 3. MaxUncommittedR1Retries = 3 cap -> 3rd uncommitted R1 drop terminates with reconnect_exhausted.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var prevConnects = env.Relay.HostConnectAttempts;
            await console.RestConn!.CloseAsync(1001, "freeze_for_r1_cap");
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption && env.Relay.HostConnectAttempts > prevConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!));

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await console.ReconnectRestAsync(env.Relay);
                var cNonce = RandomNumberGenerator.GetBytes(16);
                var pubC = X25519.DerivePublicKey(RandomNumberGenerator.GetBytes(32));
                var macR1 = console.EpochKeys!.ComputeResumptionInitMac(offerRes.Code!.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!);
                await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeResumptionInit(offerRes.Code.SessionId, 1, cNonce, pubC, console.LatestLeaseEnv!, macR1));
                var r2 = await console.ReceiveRawHandshakeAsync();
                Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2, out _, out _));

                var beforeDropConnects = env.Relay.HostConnectAttempts;
                await console.RestConn.CloseAsync(1001, $"uncommitted_r1_drop_{attempt}");
                if (attempt < 3)
                {
                    await WaitUntilAsync(() => env.Relay.HostConnectAttempts > beforeDropConnects && env.Relay.IsRestHostOpen(env.Api.LastRidRest!), timeoutMs: 5000);
                    Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);
                }
            }

            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("reconnect_exhausted", env.UiSink.LastEndedReason);
        }
    }

    [Fact]
    public async Task Section2_2_ClientInitAfterOfferExpiryOrConsumed_AndSection3_8_E2eAutoRekeyRequired()
    {
        // 1. ClientInit arriving after offer expiry (before deadline tick) -> HandshakeAbort(0x04) + offer_expired.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.ReconnectRestAsync(env.Relay);

            // Advance past 10-minute offer TTL WITHOUT calling CheckDeadlinesOnceAsync.
            env.Clock.AdvanceSeconds(601);
            var lease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            var initAfterExpiry = console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), lease);
            await console.SendRawHandshakeAsync(initAfterExpiry);

            var resp = await console.ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(resp, out var code));
            Assert.Equal(HandshakeAbortCode.OfferExpiredOrBurned, code);
            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.UiSink.LastEndedReason is not null);
            Assert.Equal("offer_expired", env.UiSink.LastEndedReason);
        }

        // 2. ClientInit arriving after offer is consumed -> fails closed, never re-issues ServerCPace.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs, sendClientReady: false);

            var lease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            var strayClientInit = console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), lease);
            await console.SendRawHandshakeAsync(strayClientInit);

            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
            Assert.Null(env.NativeApproval.LastPrompt);
        }

        // 3. Section 3.8 E2E: RunOutboundRestWriterAsync approaching per-key cap automatically emits rekey_required and freezes rid_rest.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

            // Position host rid_rest send counter at the reserved headroom boundary (MaxFramesPerKey - 1).
            var headroomBoundary = SupportAeadChannel.MaxFramesPerKey - 1;
            env.Coordinator.SetRestSendCountersForTest(headroomBoundary, 0);
            console.RestAead!.SetRecvCountersForTest(headroomBoundary, 0);

            // Trigger an outbound REST response through the coordinator's RunOutboundRestWriterAsync.
            var reqBytes = Encoding.UTF8.GetBytes("{\"id\":77,\"method\":\"GET\",\"path\":\"/e2e/read\"}");
            await console.SendSealedAsync(reqBytes);

            var rekeyDoc = await console.ReadNextSealedJsonAsync();
            Assert.Equal("rekey_required", rekeyDoc.RootElement.GetProperty("t").GetString());
            Assert.Equal("key_limit", rekeyDoc.RootElement.GetProperty("reason").GetString());

            await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption);
        }
    }

    private sealed class ThrowOnCheckpointAuditStore : ILocalAuditChainStore
    {
        private readonly LocalAuditChainStore _inner;
        public ThrowOnCheckpointAuditStore(LocalAuditChainStore inner) => _inner = inner;
        public string AuditDirectoryPath => _inner.AuditDirectoryPath;
        public bool IsChainIntegrityCompromised => _inner.IsChainIntegrityCompromised;
        public IReadOnlyList<string> CompromisedSessionFiles => _inner.CompromisedSessionFiles;
        public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput initialEntry) =>
            _inner.StartSession(localSessionId, initialEntry);
        public AuditEntry Append(string localSessionId, AuditEntryInput input, bool forceCheckpoint = false)
        {
            if (forceCheckpoint && input.EventType == AuditEventTypes.IdentityDecision)
                throw new InvalidOperationException("Simulated fsync failure.");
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
