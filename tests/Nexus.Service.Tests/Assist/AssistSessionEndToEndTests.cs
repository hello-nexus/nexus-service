using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistSessionEndToEndTests
{
    private const long BaseUnixNow = 1_790_000_000L;
    private const string ValidWebCommit = "0123456789abcdef0123456789abcdef01234567";
    private const string ValidRelayUrl = "wss://relay.hellonexus.com:443/ws/support";

    [Fact]
    public async Task EndToEnd_HappyPath_HandshakeViewOnlyAuthLeaseRenewalAndAuditChain()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        Assert.NotNull(offerRes.Code);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);
        Assert.True(env.Coordinator.IsPrsPresentInMemory);

        var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);

        // Complete CPace handshake + sealed ClientFinishAck
        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
        Assert.NotNull(env.NativeApproval.LastPrompt);
        Assert.Equal("iBUYPOWER", env.NativeApproval.LastPrompt!.BrandName);
        Assert.Equal("Jane D.", env.NativeApproval.LastPrompt.RepDisplayName);

        // Customer approves identity
        var approved = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt.ApprovalId, allowed: true);
        Assert.True(approved);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        Assert.True(env.Api.ActivateCalled);

        // Console receives identity_decision(allowed=true) and initial liveness_challenge
        var idDecision = await console.ReadNextSealedJsonAsync();
        Assert.Equal("identity_decision", idDecision.RootElement.GetProperty("t").GetString());
        Assert.True(idDecision.RootElement.GetProperty("allowed").GetBoolean());

        var liveness = await console.ReadNextSealedJsonAsync();
        Assert.Equal("liveness_challenge", liveness.RootElement.GetProperty("t").GetString());
        await console.SendLivenessResponseAsync(
            liveness.RootElement.GetProperty("epoch").GetUInt32(),
            liveness.RootElement.GetProperty("challenge_id").GetString()!,
            liveness.RootElement.GetProperty("nonce").GetString()!);

        // Route succeeds and secret-named fields are redacted before leaving
        var viewResp = await console.SendRestRequestAsync(new RelayHttpRequest { Id = 1, Method = "GET", Path = "/e2e/view" });
        Assert.Equal(200, viewResp.Status);
        Assert.Contains("\"ok\":true", viewResp.Body);
        Assert.DoesNotContain("acct-secret-e2e", viewResp.Body);

        // rid_live + MultiplexHub + denylist: ordinary topic ("cpu") delivered, denied topic ("assist/x") blocked
        await console.AttachLiveAsync();
        await console.SendLiveSealedTextAsync("{\"sub\":[\"cpu\",\"assist/x\"]}");
        await env.WaitForTopicSubscriberAsync("cpu");
        await env.LiveHub!.BroadcastTopicAsync("assist/x", Encoding.UTF8.GetBytes("{\"topic\":\"assist/x\",\"secret\":1}"));
        await env.LiveHub.BroadcastTopicAsync("cpu", Encoding.UTF8.GetBytes("{\"topic\":\"cpu\",\"temp\":42}"));
        var liveMsg = await console.ReadNextLiveSealedTextAsync();
        Assert.Contains("\"topic\":\"cpu\"", liveMsg);
        Assert.DoesNotContain("assist/x", liveMsg);

        // Change routes work once the customer has allowed the session
        var changeResp = await console.SendRestRequestAsync(new RelayHttpRequest { Id = 2, Method = "POST", Path = "/e2e/change" });
        Assert.Equal(200, changeResp.Status);

        // Denylisted route denied with 403
        var deniedResp = await console.SendRestRequestAsync(new RelayHttpRequest { Id = 3, Method = "GET", Path = "/system/open-path" });
        Assert.Equal(403, deniedResp.Status);

        // A body larger than one frame streams as chunks and reassembles whole
        await console.SendSealedAsync(TunnelTestWire.Req(new RelayHttpRequest { Id = 4, Method = "GET", Path = "/e2e/large" }));
        var (largeResp, largeBytes, frameTypes) = await TunnelTestWire.ReadResponseAsync(console.ReadNextSealedJsonAsync, console.SendSealedAsync);
        Assert.Equal(200, largeResp.Status);
        Assert.Equal(SupportTunnelWire.ChunkMaxRawBytes * 3 + 512, largeBytes.Length);
        Assert.Equal(4, frameTypes.Count(t => t == SupportTunnelTypes.Chunk));
        Assert.Equal(SupportTunnelTypes.End, frameTypes[^1]);

        // Lease renewal (seq = 2) advances lease_deadline_mono
        var oldDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
        env.Clock.AdvanceSeconds(10);
        var lease2 = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 2, iat: env.Clock.UtcNowUnixSeconds);
        await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(lease2));
        await env.WaitForAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > oldDeadline, "lease deadline advance");

        // Customer ends session -> sealed session_end + API device_end + verified audit chain
        await env.Coordinator.EndSessionByCustomerAsync();
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.True(env.Api.DeviceEndCalled);

        var endMsg = await console.ReadNextSealedJsonAsync();
        Assert.Equal("session_end", endMsg.RootElement.GetProperty("t").GetString());
        Assert.Equal("customer_end", endMsg.RootElement.GetProperty("reason").GetString());

        var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
        Assert.NotNull(receipt);
        Assert.True(receipt!.IsClosed);
        var verify = AuditChainVerifier.VerifyChain(
            receipt.Entries,
            receipt.Checkpoints,
            env.DeviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(verify.IsValid, verify.Error);

        // Explicitly assert every expected lifecycle EventType is present in the audit chain (weak test #5 fix).
        var eventTypes = new HashSet<string>(receipt.Entries.Select(e => e.EventType), StringComparer.Ordinal);
        Assert.Contains(AuditEventTypes.OfferCreated, eventTypes);
        Assert.Contains(AuditEventTypes.HandshakeComplete, eventTypes);
        Assert.Contains(AuditEventTypes.IdentityDecision, eventTypes);
        Assert.Contains(AuditEventTypes.RouteRequest, eventTypes);
        Assert.Contains(AuditEventTypes.LeaseUpdate, eventTypes);
        Assert.Contains(AuditEventTypes.SessionEnd, eventTypes);
    }

    [Fact]
    public async Task EndToEnd_WrongDigits_BurnsOfferOnThirdAttemptAndAllowsExactThirdRetransmission()
    {
        await using var env = await TestHarness.CreateAsync();

        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var realPrs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var wrongPrs = realPrs == "000000" ? "999999" : "000000";

        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);

        // Attempt 1: wrong digits -> HandshakeAbort(0x03)
        var abort1 = await console.RunFailingCPaceAttemptAsync(wrongPrs);
        Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, abort1);
        Assert.Equal(1, env.Coordinator.CPaceAttempts);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

        // Attempt 2: wrong digits -> HandshakeAbort(0x03)
        var abort2 = await console.RunFailingCPaceAttemptAsync(wrongPrs);
        Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, abort2);
        Assert.Equal(2, env.Coordinator.CPaceAttempts);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

        // Attempt 3: send ClientInit, then retransmit byte-identical ClientInit (must return cached ServerCPace!)
        var (clientInit3, serverCPace3a, cNonce3) = await console.SendClientInitAndReceiveServerCPaceAsync();
        Assert.Equal(3, env.Coordinator.CPaceAttempts);

        await console.SendRawHandshakeAsync(clientInit3);
        var serverCPace3b = await console.ReceiveRawHandshakeAsync();
        Assert.Equal(serverCPace3a, serverCPace3b);
        Assert.Equal(3, env.Coordinator.CPaceAttempts);

        // Modified ClientInit with SAME in-flight cNonce3 AND valid init_sig -> HandshakeAbort(0x03) without replacing Party (weak test #1 fix).
        var validModifiedInit = console.BuildSignedClientInitWithSameNonce(cNonce3, env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds, extraSalt: 7));
        await console.SendRawHandshakeAsync(validModifiedInit);
        var modResp = await console.ReceiveRawHandshakeAsync();
        Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(modResp, out var modAbort));
        Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, modAbort);
        Assert.Equal(3, env.Coordinator.CPaceAttempts);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

        // Unauthenticated HandshakeAbort injected by relay MUST NOT destroy in-flight Party or burn offer (H3).
        await console.SendRawHandshakeAsync(AssistHandshakeWire.EncodeHandshakeAbort(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed));
        await console.SendRawHandshakeAsync(clientInit3);
        var serverCPace3c = await console.ReceiveRawHandshakeAsync();
        Assert.Equal(serverCPace3a, serverCPace3c);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

        // Complete 3rd attempt with wrong digits -> burned!
        var abort3 = await console.FinishFailingCPaceAttemptAsync(wrongPrs, cNonce3, clientInit3, serverCPace3a);
        Assert.Equal(HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed, abort3);

        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.Ended && env.Api.BurnOfferCalled, "burned offer ended");
        Assert.False(env.Coordinator.IsPrsPresentInMemory);
        Assert.True(env.Api.BurnOfferCalled);
        Assert.Equal(AssistSessionCoordinator.OfferBurnedUiMessage, env.UiSink.BurnMessage);
    }

    [Fact]
    public async Task EndToEnd_ReplayAndCounterSkip_FreezeAndResumeCleanly()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();
        await console.AttachLiveAsync();

        // Capture a valid sealed frame (counter 0 -> liveness_response)
        var liveness = await console.ReadNextSealedJsonAsync();
        var livePayload = AssistControlMessages.SerializeLivenessResponse(
            liveness.RootElement.GetProperty("epoch").GetUInt32(),
            liveness.RootElement.GetProperty("challenge_id").GetString()!,
            liveness.RootElement.GetProperty("nonce").GetString()!);
        var frame0 = console.RestAead!.Seal(livePayload);

        // Send frame0 once (accepted), then replay frame0 (counter mismatch -> fail-closed freeze on BOTH legs!)
        var prevRestHost1 = env.Relay.GetHostConnection(env.Api.LastRidRest!);
        await console.RestConn!.SendBinaryAsync(frame0, CancellationToken.None);
        await console.RestConn.SendBinaryAsync(frame0, CancellationToken.None);

        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen after replay");
        // Verify rid_live was also frozen/closed on rid_rest AEAD error (weak test #4 fix).
        await env.WaitForAsync(() => !env.Relay.IsLiveHostOpen(env.Api.LastRidLive!), "rid_live closed on freeze");
        // Wait until coordinator has replaced oldRest with a fresh open host socket before client reconnects.
        await env.WaitForAsync(() =>
            !ReferenceEquals(env.Relay.GetHostConnection(env.Api.LastRidRest!), prevRestHost1) &&
            env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "fresh rid_rest host open");

        // Bad MAC_R1 must return HandshakeAbort(0x07) WITHOUT wiping epoch 0 resumption secrets
        await console.ReconnectRestAsync(env.Relay);
        await console.SendBadMacResumptionInitAsync(epoch: 1);
        var badMacResp = await console.ReceiveRawHandshakeAsync();
        Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(badMacResp, out var badMacCode));
        Assert.Equal(HandshakeAbortCode.ResumptionRejected, badMacCode);
        Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);

        // Valid resumption to epoch 1 succeeds!
        await console.CompleteResumptionAsync(epoch: 1);
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 1, "active epoch 1");

        // Drain initial post-resume liveness_challenge
        var postResumeLive = await console.ReadNextSealedJsonAsync();
        Assert.Equal("liveness_challenge", postResumeLive.RootElement.GetProperty("t").GetString());
        Assert.Equal(1u, postResumeLive.RootElement.GetProperty("epoch").GetUInt32());

        // Now test counter skip: seal two frames, drop the first, send the second (counter gap -> freeze!)
        var prevRestHost2 = env.Relay.GetHostConnection(env.Api.LastRidRest!);
        var skippedFrame = console.RestAead!.Seal(AssistControlMessages.SerializeLivenessResponse(1, "skip", "skip"));
        var nextFrame = console.RestAead.Seal(TunnelTestWire.Req(new RelayHttpRequest { Id = 77, Method = "GET", Path = "/e2e/view" }));
        Assert.NotEmpty(skippedFrame);
        await console.RestConn!.SendBinaryAsync(nextFrame, CancellationToken.None);

        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen after counter skip");
        // Assert skipped frame's HTTP request (Id = 77) was NOT executed (weak test #4 fix).
        Assert.Equal(0, env.ViewRouteCallCount);
        await env.WaitForAsync(() =>
            !ReferenceEquals(env.Relay.GetHostConnection(env.Api.LastRidRest!), prevRestHost2) &&
            env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "fresh rid_rest host open epoch 2");

        // Resume to epoch 2 and verify View REST works on epoch 2
        await console.ReconnectRestAsync(env.Relay);
        await console.CompleteResumptionAsync(epoch: 2);
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected && env.Coordinator.CurrentEpoch == 2, "active epoch 2");
        _ = await console.ReadNextSealedJsonAsync(); // post-resume liveness_challenge

        var viewResp = await console.SendRestRequestAsync(new RelayHttpRequest { Id = 88, Method = "GET", Path = "/e2e/view" });
        Assert.Equal(200, viewResp.Status);
        Assert.Equal(1, env.ViewRouteCallCount);
    }

    [Fact]
    public async Task EndToEnd_ResumptionBeyond60SecondWindow_TerminatesSession()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge

        // Drop rid_rest -> FrozenForResumption
        await console.RestConn!.CloseAsync(1001, "network_drop");
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen after network drop");

        // Advance past 60s reconnect window -> terminal Ended
        env.Clock.AdvanceSeconds(61);
        await env.Coordinator.CheckDeadlinesOnceAsync();
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
    }

    [Fact]
    public async Task EndToEnd_LeaseExpiry_TerminatesSessionOnConservativeMonotonicClock()
    {
        await using var env = await TestHarness.CreateAsync();
        var (offerRes, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        // Advance past 180s lease lifetime
        env.Clock.AdvanceSeconds(181);
        await env.Coordinator.CheckDeadlinesOnceAsync();

        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        var receipt = env.AuditStore.LoadSession(offerRes.LocalSessionId!);
        Assert.NotNull(receipt);
        Assert.Equal("lease_expired", receipt!.Entries[^1].RedactedSummary);
    }

    [Fact]
    public async Task EndToEnd_LivenessTimeout_FreezesWithReconnectDeadlineMeasuredFromMissedDeadline()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync(); // initial liveness_challenge (deadline = now + 15)

        var expectedMissedDeadline = env.Coordinator.LivenessDeadlineMonoSeconds;

        // Simulate late timer callback firing at +20s (5s after missed deadline)
        env.Clock.AdvanceSeconds(20);
        await env.Coordinator.CheckDeadlinesOnceAsync();

        Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);
        // Spec Section 7.2 rule 3: reconnect_deadline_mono MUST be liveness_deadline_mono + 60, NOT now + 60!
        Assert.Equal(expectedMissedDeadline + 60, env.Coordinator.ReconnectDeadlineMonoSeconds);
    }

    [Fact]
    public async Task EndToEnd_RevocationNoticeKillSwitchOsLockAndCancelOffer()
    {
        // 1. Revocation notice from relay immediately terminates active session
        await using (var env = await TestHarness.CreateAsync())
        {
            var (offerRes, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            var noticeEnv = env.Api.MintRevocationNotice(offerRes.Code!.SessionId, "supervisor_ended", env.Clock.UtcNowUnixSeconds);
            await env.Relay.PushRevocationToHostAsync(offerRes.Code.SessionId, noticeEnv);
            await env.WaitForEndedAsync();
        }

        // 2. Global kill switch in updated K_dir directory terminates active session
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.ApplyKillSwitchDirectory();
            await env.Coordinator.EvaluateDirectoryPolicyAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        }

        // 3. OS lock trigger immediately terminates active session
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.EnvironmentMonitor.Trigger(SessionEnvironmentEvent.Lock);
            await env.WaitForEndedAsync();
        }

        // 4. Customer cancel wipes PRS and calls DELETE /assist/offers/:id
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded);
            Assert.True(env.Coordinator.IsPrsPresentInMemory);

            await env.Coordinator.CancelOfferAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.False(env.Coordinator.IsPrsPresentInMemory);
            Assert.True(env.Api.CancelOfferCalled);
        }

        // 5. Disallowed relay URL rejected fail-closed before connecting
        await using (var env = await TestHarness.CreateAsync())
        {
            env.Api.OverrideRelayUrl = "wss://evil.example.com:443/ws/support";
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.False(offerRes.Succeeded);
            Assert.Equal(AssistProtocolState.Off, env.Coordinator.State);
        }
    }

    internal static string ExtractPrsFromDisplayCode(string displayCode)
    {
        var parts = displayCode.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, parts.Length);
        return parts[1] + parts[2];
    }

    internal sealed class SignalBus
    {
        private readonly Lock _lock = new();
        private readonly List<Action> _listeners = new();

        public void Notify()
        {
            Action[] snapshot;
            lock (_lock)
            {
                if (_listeners.Count == 0)
                    return;
                snapshot = _listeners.ToArray();
            }
            foreach (var listener in snapshot)
                listener();
        }

        public async Task WaitForAsync(Func<bool> predicate, TimeSpan? timeout = null, string? description = null)
        {
            if (predicate())
                return;

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check()
            {
                if (predicate())
                    tcs.TrySetResult();
            }

            lock (_lock)
            {
                _listeners.Add(Check);
            }

            try
            {
                if (predicate())
                    return;

                await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    description is not null ? $"Timed out waiting for: {description}" : "Condition was not met within timeout.",
                    ex);
            }
            finally
            {
                lock (_lock)
                {
                    _listeners.Remove(Check);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // In-process Test Harness (Fake Clock, Fake API, Fake Relay, Real C# Console)
    // -------------------------------------------------------------------------

    internal sealed class TestHarness : IAsyncDisposable
    {
        private readonly string _tempRoot;
        private readonly WebApplication _app;
        private readonly ECDsa _dirKey;
        private readonly ECDsa _apiKey;
        private readonly ECDsa _devEcdsa;
        private int _viewRouteCalls;

        public FakeAssistClock Clock { get; }
        public BrandDirectoryService DirectoryService { get; }
        public TestDeviceKey DeviceKey { get; }
        public ILocalAuditChainStore AuditStore { get; }
        public FakeAssistApiClient Api { get; }
        public InMemorySupportRelay Relay { get; }
        public MultiplexHub? LiveHub { get; }
        public FakeUiSink UiSink { get; }
        public FakeNativeApprovalService NativeApproval { get; }
        public FakeEnvironmentMonitor EnvironmentMonitor { get; }
        public SupportSessionManager AuthSessionManager { get; }
        public AssistSessionCoordinator Coordinator { get; }
        public SignalBus Signals { get; }
        public int ViewRouteCallCount => Volatile.Read(ref _viewRouteCalls);
        public string TempRoot => _tempRoot;

        public Task WaitForAsync(Func<bool> predicate, string? description = null, TimeSpan? timeout = null) =>
            Signals.WaitForAsync(predicate, timeout, description);

        public Task WaitForEndedAsync(string? expectedReason = null, TimeSpan? timeout = null) =>
            Signals.WaitForAsync(
                () => Coordinator.State == AssistProtocolState.Ended &&
                      (expectedReason is null ? UiSink.LastEndedReason is not null : UiSink.LastEndedReason == expectedReason),
                timeout,
                expectedReason is null ? "session ended" : $"session ended ({expectedReason})");

        public Task WaitForIdentityPromptAsync(Func<bool>? promptPresent = null, TimeSpan? timeout = null) =>
            Signals.WaitForAsync(
                () => Coordinator.State == AssistProtocolState.AwaitingIdentityApproval &&
                      (promptPresent is not null ? promptPresent() : NativeApproval.LastPrompt is not null),
                timeout,
                "identity approval prompt");

        public Task WaitForTopicSubscriberAsync(string topic, TimeSpan? timeout = null) =>
            Signals.WaitForAsync(
                () => LiveHub is not null && LiveHub.TopicHasSubscribers(topic),
                timeout,
                $"topic subscriber '{topic}'");

        private TestHarness(
            string tempRoot,
            WebApplication app,
            ECDsa dirKey,
            ECDsa apiKey,
            ECDsa devEcdsa,
            FakeAssistClock clock,
            BrandDirectoryService directoryService,
            TestDeviceKey deviceKey,
            ILocalAuditChainStore auditStore,
            FakeAssistApiClient api,
            InMemorySupportRelay relay,
            MultiplexHub? liveHub,
            FakeUiSink uiSink,
            FakeNativeApprovalService nativeApproval,
            FakeEnvironmentMonitor envMonitor,
            SupportSessionManager authMgr,
            AssistSessionCoordinator coordinator,
            SignalBus signals)
        {
            _tempRoot = tempRoot;
            _app = app;
            _dirKey = dirKey;
            _apiKey = apiKey;
            _devEcdsa = devEcdsa;
            Clock = clock;
            DirectoryService = directoryService;
            DeviceKey = deviceKey;
            AuditStore = auditStore;
            Api = api;
            Relay = relay;
            LiveHub = liveHub;
            UiSink = uiSink;
            NativeApproval = nativeApproval;
            EnvironmentMonitor = envMonitor;
            AuthSessionManager = authMgr;
            Coordinator = coordinator;
            Signals = signals;
        }

        public static async Task<TestHarness> CreateAsync(
            bool enableLiveHub = false,
            Func<IDeviceIdentityKeyProvider, string, ILocalAuditChainStore>? auditStoreFactory = null,
            int brandMaxDurationMin = 120,
            IAppEligibilityChecker? eligibilityOverride = null,
            INativeApprovalService? nativeApprovalOverride = null,
            ISupportHostUiSink? uiSinkOverride = null,
            ISessionEnvironmentMonitor? environmentMonitorOverride = null,
            FakeAssistClock? clockOverride = null,
            Action<WebApplication>? mapExtraRoutes = null)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "nexus-assist-e2e-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempRoot);

            var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var devEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var devKey = new TestDeviceKey(devEcdsa);
            var keyProvider = new StaticDeviceKeyProvider(devKey);
            var clock = clockOverride ?? new FakeAssistClock(monoStartSec: 1000, utcStartSec: BaseUnixNow);

            var rootKeys = new PinnedKeySet([
                new PinnedKeyEntry("dir-1", dirKey.ExportSubjectPublicKeyInfo(), BaseUnixNow - 3600, BaseUnixNow + 86400, [AssistKeyPurposes.BrandDirectory]),
            ]);
            var dirService = new BrandDirectoryService(rootKeys, pinnedMinVersion: 1, protectedDataRoot: tempRoot);
            ApplyDirectory(dirService, dirKey, apiKey, version: 1, globalKillSwitch: false, BaseUnixNow, brandMaxDurationMin: brandMaxDurationMin);

            var authMgr = new SupportSessionManager();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton<ISupportSessionState>(authMgr);
            builder.Services.AddSingleton<SupportHttpDispatcher>();
            var app = builder.Build();

            var dispatcher = app.Services.GetRequiredService<SupportHttpDispatcher>();
            app.Use(async (ctx, next) =>
            {
                if (!dispatcher.IsReady)
                    dispatcher.SetPipeline(c => next(c));
                await next(ctx);
            });
            app.UseRouting();
            app.UseNexusPathAuth();

            TestHarness? harnessRef = null;
            app.MapGet("/e2e/view", () =>
            {
                if (harnessRef is not null)
                    Interlocked.Increment(ref harnessRef._viewRouteCalls);
                return Results.Text("{\"ok\":true,\"apiKey\":\"acct-secret-e2e\"}", "application/json");
            });
            app.MapPost("/e2e/change", () => Results.Ok());
            app.MapGet("/system/open-path", () => Results.Ok());
            app.MapGet("/e2e/large", () => Results.Text(new string('A', SupportTunnelWire.ChunkMaxRawBytes * 3 + 512), "text/plain"));
            mapExtraRoutes?.Invoke(app);

            await app.StartAsync();
            var primeCtx = new DefaultHttpContext { RequestServices = app.Services };
            primeCtx.Request.Method = "GET";
            primeCtx.Request.Path = "/__prime__";
            primeCtx.Response.Body = Stream.Null;
            SupportSessionContext.AttachPrincipal(primeCtx, new SupportSessionPrincipal("prime", "prime", "prime"));
            await ((IApplicationBuilder)app).Build()(primeCtx);

            var signals = new SignalBus();
            clock.OnDelayRegistered += signals.Notify;

            var smbios = new SmbiosProofChecker(() => ("iBUYPOWER", "Y70-Test"));
            var auditStore = auditStoreFactory?.Invoke(keyProvider, tempRoot) ?? new LocalAuditChainStore(keyProvider, protectedDataRoot: tempRoot);
            var api = new FakeAssistApiClient(apiKey, "api-1", devKey, clock, signals);
            var relay = new InMemorySupportRelay(dirService, clock, signals);
            var liveHub = enableLiveHub ? new MultiplexHub() : null;
            if (liveHub is not null)
                liveHub.OnTopicFirstSubscriber += _ => signals.Notify();
            var uiSink = new FakeUiSink(signals);
            var nativeApproval = new FakeNativeApprovalService(signals);
            var envMonitor = new FakeEnvironmentMonitor();
            var eligibility = eligibilityOverride ?? new AlwaysEligibleChecker();

            ISupportHostUiSink effectiveUiSink = uiSinkOverride is not null
                ? new SignalingUiSinkProxy(uiSinkOverride, signals)
                : uiSink;
            INativeApprovalService effectiveNativeApproval = nativeApprovalOverride is not null
                ? new SignalingNativeApprovalProxy(nativeApprovalOverride, signals)
                : nativeApproval;

            var coordinator = new AssistSessionCoordinator(
                dirService,
                keyProvider,
                smbios,
                auditStore,
                api,
                relay,
                dispatcher,
                authMgr,
                new AssistCoordinatorOptions("2.4.0", ValidWebCommit, "test-build-cred", ReconnectBackoffBaseMs: 15),
                multiplexHub: liveHub,
                uiSink: effectiveUiSink,
                nativeApproval: effectiveNativeApproval,
                environmentMonitor: environmentMonitorOverride ?? envMonitor,
                appEligibility: eligibility,
                clock: clock);
            coordinator.ProgressChangedForTest += signals.Notify;

            harnessRef = new TestHarness(
                tempRoot, app, dirKey, apiKey, devEcdsa, clock, dirService, devKey,
                auditStore, api, relay, liveHub, uiSink, nativeApproval, envMonitor, authMgr, coordinator, signals);
            return harnessRef;
        }

        public void ApplyKillSwitchDirectory() =>
            ApplyDirectory(DirectoryService, _dirKey, _apiKey, version: 2, globalKillSwitch: true, Clock.UtcNowUnixSeconds);

        public void ApplyDirectoryUpdate(
            ulong version,
            bool globalKillSwitch = false,
            string brandStatus = "active",
            string[]? revokedApiKids = null,
            long? expiresAtOffset = null) =>
            ApplyDirectory(DirectoryService, _dirKey, _apiKey, version, globalKillSwitch, Clock.UtcNowUnixSeconds, brandStatus, revokedApiKids, expiresAtOffset);

        public TestAssistConsole CreateConsole(string sessionId, string locator4) =>
            new(sessionId, locator4, Api, Relay, DeviceKey, Clock);

        public async Task<(StartOfferResult Offer, TestAssistConsole Console)> StartActiveSessionAsync()
        {
            var offerRes = await Coordinator.StartOfferAsync("com.ibuypower.control");
            Assert.True(offerRes.Succeeded, offerRes.FailureReason);
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await WaitForIdentityPromptAsync();
            var ok = await Coordinator.SubmitIdentityDecisionAsync(NativeApproval.LastPrompt!.ApprovalId, allowed: true);
            Assert.True(ok);
            var idDec = await console.ReadNextSealedJsonAsync();
            Assert.Equal("identity_decision", idDec.RootElement.GetProperty("t").GetString());
            return (offerRes, console);
        }

        private static void ApplyDirectory(
            BrandDirectoryService svc,
            ECDsa dirKey,
            ECDsa apiKey,
            ulong version,
            bool globalKillSwitch,
            long now,
            string brandStatus = "active",
            string[]? revokedApiKids = null,
            long? expiresAtOffset = null,
            int brandMaxDurationMin = 120)
        {
            var revokedJson = revokedApiKids is { Length: > 0 }
                ? "[" + string.Join(",", revokedApiKids.Select(k => $"\"{k}\"")) + "]"
                : "[]";
            var exp = now + (expiresAtOffset ?? 86400);
            var json = $$"""
            {
              "version": {{version}},
              "issued_at": {{now - 60}},
              "expires_at": {{exp}},
              "global_kill_switch": {{(globalKillSwitch ? "true" : "false")}},
              "relay_allowlist": ["{{ValidRelayUrl}}"],
              "api_keys": [
                {
                  "kid": "api-1",
                  "spki_der": "{{AssistControlMessages.Base64UrlEncode(apiKey.ExportSubjectPublicKeyInfo())}}",
                  "not_before": {{now - 60}},
                  "not_after": {{now + 86400}},
                  "purposes": ["rep_cred", "lease", "host_ticket", "revoke"]
                }
              ],
              "revoked_api_kids": {{revokedJson}},
              "console_bundles": {
                "min_security_version": 1,
                "allowed_bundles": [
                  {
                    "web_commit": "{{ValidWebCommit}}",
                    "security_version": 1,
                    "bundle_integrity_digest": "sha384-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
                  }
                ],
                "revoked_web_commits": []
              },
              "brands": [
                {
                  "brand_id": "ibuypower",
                  "brand_name": "iBUYPOWER",
                  "status": "{{brandStatus}}",
                  "entry_point_app_ids": ["com.ibuypower.control"],
                  "pc_proof": { "min_level": 1, "smbios_manufacturers": ["iBUYPOWER"], "attestation_pubkeys": [] },
                  "session_policy": { "default_duration_min": 60, "max_duration_min": {{brandMaxDurationMin}}, "allowed_change_groups": ["lighting"] }
                }
              ]
            }
            """;
            var env = SignedEnvelope.Create(
                AssistDomainSeparators.BrandDirectory,
                "dir-1",
                Encoding.UTF8.GetBytes(json),
                sigInput => dirKey.SignData(sigInput.Span, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var res = svc.ApplySignedDirectory(env, now);
            Assert.True(res.IsValid, res.Error);
        }

        public async ValueTask DisposeAsync()
        {
            await Coordinator.DisposeAsync();
            AuthSessionManager.Dispose();
            await _app.DisposeAsync();
            _dirKey.Dispose();
            _apiKey.Dispose();
            _devEcdsa.Dispose();
            try
            {
                if (System.IO.Directory.Exists(_tempRoot))
                    System.IO.Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }
    }

    internal sealed class TestAssistConsole
    {
        private readonly string _sessionId;
        private readonly string _locator4;
        private readonly FakeAssistApiClient _api;
        private readonly InMemorySupportRelay _relay;
        private readonly TestDeviceKey _deviceKey;
        private readonly FakeAssistClock _clock;
        private readonly ECDsa _consoleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _consoleSpki;
        private readonly byte[] _consoleFp;

        public string ConsoleKeyFpHex { get; }
        public InMemoryRelayPeerConnection? RestConn { get; private set; }
        public InMemoryRelayPeerConnection? LiveConn { get; private set; }
        public SupportAeadChannel? RestAead { get; private set; }
        public SupportAeadChannel? LiveAead { get; private set; }
        public AssistEpochKeys? EpochKeys => _epochKeys;
        public byte[]? TranscriptHash => _tHash;
        public byte[]? LatestLeaseEnv => _latestLeaseEnv;
        public byte[] ConsoleSpki => _consoleSpki;
        private AssistEpochKeys? _epochKeys;
        private byte[]? _tHash;
        private byte[]? _latestLeaseEnv;

        public TestAssistConsole(
            string sessionId,
            string locator4,
            FakeAssistApiClient api,
            InMemorySupportRelay relay,
            TestDeviceKey deviceKey,
            FakeAssistClock clock)
        {
            _sessionId = sessionId;
            _locator4 = locator4;
            _api = api;
            _relay = relay;
            _deviceKey = deviceKey;
            _clock = clock;
            _consoleSpki = _consoleKey.ExportSubjectPublicKeyInfo();
            _consoleFp = SHA256.HashData(_consoleSpki);
            ConsoleKeyFpHex = Convert.ToHexStringLower(_consoleFp);
        }

        public async Task CompleteInitialHandshakeAsync(string prs, bool sendClientReady = true)
        {
            RestConn = await _relay.ConnectClientAsync(_api.LastRidRest!);
            var (clientInit, serverCPace, cNonce) = await SendClientInitAndReceiveServerCPaceAsync();
            Assert.True(AssistHandshakeWire.TryDecodeServerCPace(serverCPace, out var sc, out _));
            Assert.True(AssistHandshakeWire.TryParseInitiatorAd(sc!.AdA, out var adA, out _));
            Assert.Equal(_sessionId, adA!.SessionId);

            var sid = AssistTranscript.BuildSid(cNonce, sc.ServerNonce);
            var ci = AssistTranscript.BuildChannelIdentifier("ibuypower", _locator4, _deviceKey.Fingerprint.Span, _consoleFp);
            var tInitHash = AssistTranscript.ComputeInitTranscriptHash(ci, sid, sc.Ya, sc.AdA, clientInit);
            Assert.True(_deviceKey.VerifyData(AssistTranscript.BuildServerCPaceSigInput(tInitHash), sc.ServerInitSignature));

            var repCredHash = SHA256.HashData(_api.LastRepCredEnv!);
            var leaseHash = SHA256.HashData(_latestLeaseEnv!);
            var adB = AssistTranscript.BuildResponderAd(_sessionId, "ibuypower", _deviceKey.Fingerprint.Span, _consoleFp, ValidWebCommit, repCredHash, leaseHash);

            using var responder = CPaceX25519Sha512.Party.CreateResponder(Encoding.ASCII.GetBytes(prs), ci, sid, adB);
            var yb = responder.PublicShare.ToArray();
            var isk = responder.Finish(sc.Ya, sc.AdA);
            var tHash = AssistTranscript.ComputeTranscriptHash(ci, sid, sc.Ya, sc.AdA, yb, adB);
            var epoch0 = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
            CryptographicOperations.ZeroMemory(isk);

            var kcB = epoch0.ComputeKcB(tHash);
            var consoleSig = _consoleKey.SignData(
                AssistTranscript.BuildConsoleSigInput(tHash, kcB),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            await RestConn.SendBinaryAsync(AssistHandshakeWire.EncodeClientCPace(yb, adB, kcB, consoleSig), CancellationToken.None);

            var sfBytes = await ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeServerFinish(sfBytes, out var sf, out _));
            Assert.True(epoch0.VerifyKcA(tHash, sf!.KcA));
            Assert.True(_deviceKey.VerifyData(AssistTranscript.BuildDeviceSigInput(tHash), sf.DeviceSignature));

            epoch0.ClearKeyConfirmationKeys();
            _epochKeys = epoch0;
            _tHash = tHash;
            RestAead = epoch0.CreateChannel(_sessionId, SupportLeg.Rest, SupportDirection.ClientToHost);

            if (sendClientReady)
            {
                await SendSealedAsync(AssistControlMessages.SerializeClientReady(0));
            }
        }

        public async Task<HandshakeAbortCode> RunFailingCPaceAttemptAsync(string wrongPrs)
        {
            RestConn ??= await _relay.ConnectClientAsync(_api.LastRidRest!);
            var (clientInit, serverCPace, cNonce) = await SendClientInitAndReceiveServerCPaceAsync();
            return await FinishFailingCPaceAttemptAsync(wrongPrs, cNonce, clientInit, serverCPace);
        }

        public async Task<(byte[] ClientInit, byte[] ServerCPace, byte[] CNonce)> SendClientInitAndReceiveServerCPaceAsync()
        {
            RestConn ??= await _relay.ConnectClientAsync(_api.LastRidRest!);
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var repCredEnv = _api.MintRepCredential(_sessionId, ConsoleKeyFpHex, _clock.UtcNowUnixSeconds);
            _latestLeaseEnv = _api.MintLease(_sessionId, ConsoleKeyFpHex, seq: 1, _clock.UtcNowUnixSeconds);

            var initSigInput = AssistTranscript.BuildClientInitSigInput(cNonce, SHA256.HashData(repCredEnv), SHA256.HashData(_latestLeaseEnv));
            var initSig = _consoleKey.SignData(initSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var clientInit = AssistHandshakeWire.EncodeClientInit(cNonce, repCredEnv, _latestLeaseEnv, _consoleSpki, initSig);

            await RestConn.SendBinaryAsync(clientInit, CancellationToken.None);
            var serverCPace = await ReceiveRawHandshakeAsync();
            return (clientInit, serverCPace, cNonce);
        }

        public async Task<HandshakeAbortCode> FinishFailingCPaceAttemptAsync(string wrongPrs, byte[] cNonce, byte[] clientInit, byte[] serverCPace)
        {
            Assert.True(AssistHandshakeWire.TryDecodeServerCPace(serverCPace, out var sc, out _));
            var sid = AssistTranscript.BuildSid(cNonce, sc!.ServerNonce);
            var ci = AssistTranscript.BuildChannelIdentifier("ibuypower", _locator4, _deviceKey.Fingerprint.Span, _consoleFp);
            var adB = AssistTranscript.BuildResponderAd(
                _sessionId, "ibuypower", _deviceKey.Fingerprint.Span, _consoleFp, ValidWebCommit,
                SHA256.HashData(_api.LastRepCredEnv!), SHA256.HashData(_latestLeaseEnv!));

            using var responder = CPaceX25519Sha512.Party.CreateResponder(Encoding.ASCII.GetBytes(wrongPrs), ci, sid, adB);
            var yb = responder.PublicShare.ToArray();
            var isk = responder.Finish(sc.Ya, sc.AdA);
            var tHash = AssistTranscript.ComputeTranscriptHash(ci, sid, sc.Ya, sc.AdA, yb, adB);
            using var badKeys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
            CryptographicOperations.ZeroMemory(isk);

            var kcB = badKeys.ComputeKcB(tHash);
            var consoleSig = _consoleKey.SignData(
                AssistTranscript.BuildConsoleSigInput(tHash, kcB),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            await RestConn!.SendBinaryAsync(AssistHandshakeWire.EncodeClientCPace(yb, adB, kcB, consoleSig), CancellationToken.None);
            var abortBytes = await ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeHandshakeAbort(abortBytes, out var code));
            return code;
        }

        public async Task ReconnectRestAsync(InMemorySupportRelay relay)
        {
            RestConn = await relay.ConnectClientAsync(_api.LastRidRest!);
        }

        public async Task SendBadMacResumptionInitAsync(uint epoch)
        {
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var badMac = RandomNumberGenerator.GetBytes(32);
            var r1 = AssistHandshakeWire.EncodeResumptionInit(_sessionId, epoch, cNonce, pubC, _latestLeaseEnv!, badMac);
            await RestConn!.SendBinaryAsync(r1, CancellationToken.None);
        }

        public byte[] BuildSignedClientInitWithSameNonce(byte[] cNonce, byte[] leaseEnv, byte[]? repCredEnv = null, byte[]? spkiOverride = null)
        {
            var cred = repCredEnv ?? _api.LastRepCredEnv ?? _api.MintRepCredential(_sessionId, ConsoleKeyFpHex, _clock.UtcNowUnixSeconds);
            var initSigInput = AssistTranscript.BuildClientInitSigInput(cNonce, SHA256.HashData(cred), SHA256.HashData(leaseEnv));
            var initSig = _consoleKey.SignData(initSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return AssistHandshakeWire.EncodeClientInit(cNonce, cred, leaseEnv, spkiOverride ?? _consoleSpki, initSig);
        }

        public byte[] SignConsoleData(ReadOnlySpan<byte> data) =>
            _consoleKey.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public async Task AttachLiveAsync()
        {
            LiveConn = await _relay.ConnectClientLiveAsync(_api.LastRidLive!);
            await _relay.WaitForLiveHostOpenAsync(_api.LastRidLive!);
            LiveAead?.Dispose();
            LiveAead = _epochKeys!.CreateChannel(_sessionId, SupportLeg.Live, SupportDirection.ClientToHost);
        }

        public async Task SendLiveSealedTextAsync(string text)
        {
            var frame = LiveAead!.Seal(Encoding.UTF8.GetBytes(text));
            await LiveConn!.SendBinaryAsync(frame, CancellationToken.None);
        }

        public async Task<string> ReadNextLiveSealedTextAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var incoming = await LiveConn!.ReceiveAsync(cts.Token);
            Assert.Equal(RelayFrameKind.Binary, incoming.Kind);
            var pt = LiveAead!.Open(incoming.Payload);
            return Encoding.UTF8.GetString(pt);
        }

        public async Task CompleteResumptionAsync(uint epoch, byte[]? customLeaseEnv = null)
        {
            var leaseEnv = customLeaseEnv ?? _latestLeaseEnv!;
            var cNonce = RandomNumberGenerator.GetBytes(16);
            var eC = RandomNumberGenerator.GetBytes(32);
            var pubC = X25519.DerivePublicKey(eC);
            var macR1 = _epochKeys!.ComputeResumptionInitMac(_sessionId, epoch, cNonce, pubC, leaseEnv);
            var r1 = AssistHandshakeWire.EncodeResumptionInit(_sessionId, epoch, cNonce, pubC, leaseEnv, macR1);
            await RestConn!.SendBinaryAsync(r1, CancellationToken.None);

            var r2Bytes = await ReceiveRawHandshakeAsync();
            Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2Bytes, out var r2, out _));

            var rHash = AssistTranscript.ComputeResumptionHash(_sessionId, epoch, _tHash!, cNonce, r2!.ServerNonce, pubC, r2.ServerEphemeralPub, leaseEnv);
            var nextKeys = _epochKeys.DeriveNextResumptionKeysWithX25519(epoch, eC, r2.ServerEphemeralPub, rHash);
            Assert.True(nextKeys.VerifyResumeKcA(rHash, r2.KcAN));

            var kcBN = nextKeys.ComputeResumeKcB(rHash);
            nextKeys.ClearKeyConfirmationKeys();
            _epochKeys.Dispose();
            _epochKeys = nextKeys;
            _latestLeaseEnv = leaseEnv;

            await RestConn.SendBinaryAsync(AssistHandshakeWire.EncodeResumptionFinish(kcBN), CancellationToken.None);

            RestAead?.Dispose();
            RestAead = nextKeys.CreateChannel(_sessionId, SupportLeg.Rest, SupportDirection.ClientToHost);

            var resumeAck = await ReadNextSealedJsonAsync();
            Assert.Equal("resume_ack", resumeAck.RootElement.GetProperty("t").GetString());
            Assert.Equal(epoch, resumeAck.RootElement.GetProperty("epoch").GetUInt32());

            await SendSealedAsync(AssistControlMessages.SerializeResumeClientReady(epoch));
        }

        public Task SendRawHandshakeAsync(byte[] frame) => RestConn!.SendBinaryAsync(frame, CancellationToken.None);

        public async Task<byte[]> ReceiveRawHandshakeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var incoming = await RestConn!.ReceiveAsync(cts.Token);
            Assert.Equal(RelayFrameKind.Binary, incoming.Kind);
            return incoming.Payload;
        }

        public async Task SendSealedAsync(byte[] plaintext)
        {
            var frame = RestAead!.Seal(plaintext);
            await RestConn!.SendBinaryAsync(frame, CancellationToken.None);
        }

        public Task SendLivenessResponseAsync(uint epoch, string challengeId, string nonce) =>
            SendSealedAsync(AssistControlMessages.SerializeLivenessResponse(epoch, challengeId, nonce));

        public async Task<byte[]> ReadNextSealedBytesAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var incoming = await RestConn!.ReceiveAsync(cts.Token);
            Assert.Equal(RelayFrameKind.Binary, incoming.Kind);
            return RestAead!.Open(incoming.Payload);
        }

        public async Task<JsonDocument> ReadNextSealedJsonAsync()
        {
            var pt = await ReadNextSealedBytesAsync();
            return JsonDocument.Parse(pt);
        }

        public async Task<RelayHttpResponse> SendRestRequestAsync(RelayHttpRequest req)
        {
            await SendSealedAsync(TunnelTestWire.Req(req));
            var (response, _, _) = await TunnelTestWire.ReadResponseAsync(ReadNextSealedJsonAsync, SendSealedAsync);
            return response;
        }

        /// <summary>Reads only this request's frames, ignoring frames of other streams.</summary>
        public async Task<RelayHttpResponse> SendRestRequestAsyncWhileStalled(RelayHttpRequest req)
        {
            await SendSealedAsync(TunnelTestWire.Req(req));
            while (true)
            {
                using var doc = await ReadNextSealedJsonAsync();
                var root = doc.RootElement;
                if (root.GetProperty("t").GetString() == SupportTunnelTypes.Res && root.GetProperty("id").GetInt32() == req.Id)
                {
                    return new RelayHttpResponse
                    {
                        Id = req.Id,
                        Status = root.GetProperty("status").GetInt32(),
                        Body = root.TryGetProperty("body", out var b) ? Encoding.UTF8.GetString(b.GetBytesFromBase64()) : string.Empty,
                    };
                }
            }
        }
    }

    internal sealed class FakeAssistClock : IAssistClock
    {
        private readonly Lock _delayLock = new();
        private readonly List<TaskCompletionSource> _pendingDelays = new();
        private long _monoSec;
        private long _utcSec;

        public FakeAssistClock(long monoStartSec, long utcStartSec)
        {
            _monoSec = monoStartSec;
            _utcSec = utcStartSec;
        }

        public ulong MonotonicNowMs => (ulong)Volatile.Read(ref _monoSec) * 1000UL;
        public long MonotonicNowSeconds => Volatile.Read(ref _monoSec);
        public long UtcNowUnixSeconds => Volatile.Read(ref _utcSec);
        public ulong UtcNowUnixMs => (ulong)Volatile.Read(ref _utcSec) * 1000UL;

        public void AdvanceSeconds(long seconds)
        {
            Interlocked.Add(ref _monoSec, seconds);
            Interlocked.Add(ref _utcSec, seconds);
        }

        public Func<TimeSpan, CancellationToken, Task>? CustomDelayHandler { get; set; }
        public event Action? OnDelayRegistered;

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            if (CustomDelayHandler is { } handler)
                return handler(delay, ct);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled)
                ct.Register(() => tcs.TrySetCanceled(ct));
            lock (_delayLock)
                _pendingDelays.Add(tcs);
            OnDelayRegistered?.Invoke();
            return tcs.Task;
        }

        public bool HasPendingDelays
        {
            get
            {
                lock (_delayLock)
                    return _pendingDelays.Count > 0;
            }
        }

        public void ReleasePendingDelays()
        {
            List<TaskCompletionSource> toRelease;
            lock (_delayLock)
            {
                toRelease = new List<TaskCompletionSource>(_pendingDelays);
                _pendingDelays.Clear();
            }
            foreach (var tcs in toRelease)
                tcs.TrySetResult();
        }
    }

    internal sealed class FakeAssistApiClient : IAssistApiClient
    {
        private readonly ECDsa _apiKey;
        private readonly string _apiKid;
        private readonly TestDeviceKey _deviceKey;
        private readonly FakeAssistClock _clock;
        private readonly SignalBus? _signals;

        public string? LastRidRest { get; private set; }
        public string? LastRidLive { get; private set; }
        public byte[]? LastRepCredEnv { get; private set; }
        public string? OverrideRelayUrl { get; set; }
        public int SimulatedOfferRttSeconds { get; set; }
        public int? OverrideHostTicketTtlSeconds { get; set; }
        public bool CorruptHostTicketSignature { get; set; }
        public bool MismatchHostTicketSessionId { get; set; }
        public bool FailActivate { get; set; }
        public Func<Task>? OnCreateOfferAsync { get; set; }
        public Func<CancellationToken, Task>? OnCreateOfferCancellableAsync { get; set; }
        public Func<CancellationToken, Task>? OnActivateSessionAsync { get; set; }
        public Func<CancellationToken, Task>? OnRequestDeviceEndChallengeAsync { get; set; }
        public Func<string, byte[], CancellationToken, Task<AssistExtendResponse>>? OnExtendSessionAsync { get; set; }
        public bool ActivateCalled { get; private set; }
        public bool CancelOfferCalled { get; private set; }
        public bool BurnOfferCalled { get; private set; }
        public bool DeviceEndCalled { get; private set; }

        public FakeAssistApiClient(ECDsa apiKey, string apiKid, TestDeviceKey deviceKey, FakeAssistClock clock, SignalBus? signals = null)
        {
            _apiKey = apiKey;
            _apiKid = apiKid;
            _deviceKey = deviceKey;
            _clock = clock;
            _signals = signals;
        }

        public Task<AssistChallengeResponse> RequestOfferChallengeAsync(string brandId, string deviceKeyFp, CancellationToken ct) =>
            Task.FromResult(new AssistChallengeResponse(RandomNumberGenerator.GetBytes(32), _clock.UtcNowUnixSeconds + 60));

        public async Task<AssistCreateOfferResponse> CreateOfferAsync(AssistCreateOfferRequest req, CancellationToken ct)
        {
            var msg = DeviceSignatureContracts.BuildOfferRegistrationMessage(
                req.Challenge, req.BrandId, req.AppId, req.SmbiosManufacturer, req.SmbiosModel,
                req.ServiceVersion, req.WebCommit, _deviceKey.Fingerprint.Span);
            Assert.True(_deviceKey.VerifyData(msg, req.OfferSignature));

            if (OnCreateOfferAsync is not null)
                await OnCreateOfferAsync();
            if (OnCreateOfferCancellableAsync is not null)
                await OnCreateOfferCancellableAsync(ct);

            var now = _clock.UtcNowUnixSeconds;
            if (SimulatedOfferRttSeconds > 0)
                _clock.AdvanceSeconds(SimulatedOfferRttSeconds);

            var sessionId = Guid.NewGuid().ToString("D");
            LastRidRest = AssistControlMessages.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
            LastRidLive = AssistControlMessages.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
            var ticketSessionId = MismatchHostTicketSessionId ? Guid.NewGuid().ToString("D") : sessionId;
            var ticketTtl = OverrideHostTicketTtlSeconds ?? 600;

            var ticketJson = $$"""
            {
              "v": 3,
              "session_id": "{{ticketSessionId}}",
              "brand_id": "{{req.BrandId}}",
              "device_key_fp": "{{req.DeviceKeyFp}}",
              "rid_rest": "{{LastRidRest}}",
              "rid_live": "{{LastRidLive}}",
              "iat": {{now}},
              "exp": {{now + ticketTtl}}
            }
            """;
            var ticketEnv = Sign(AssistDomainSeparators.HostTicket, ticketJson);
            if (CorruptHostTicketSignature)
                ticketEnv[^1] ^= 0xFF;

            return new AssistCreateOfferResponse(
                sessionId, "4829", LastRidRest, LastRidLive, OverrideRelayUrl ?? ValidRelayUrl, ticketEnv, now);
        }

        public Task<AssistChallengeResponse> RequestOfferCancelChallengeAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(new AssistChallengeResponse(RandomNumberGenerator.GetBytes(32), _clock.UtcNowUnixSeconds + 30));

        public Task CancelOfferAsync(string sessionId, byte[] challenge, byte[] cancelSig, CancellationToken ct)
        {
            var msg = DeviceSignatureContracts.BuildOfferCancelMessage(sessionId, _deviceKey.Fingerprint.Span, challenge);
            Assert.True(_deviceKey.VerifyData(msg, cancelSig));
            CancelOfferCalled = true;
            return Task.CompletedTask;
        }

        public Task<AssistChallengeResponse> RequestOfferBurnChallengeAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(new AssistChallengeResponse(RandomNumberGenerator.GetBytes(32), _clock.UtcNowUnixSeconds + 30));

        public Task BurnOfferAsync(string sessionId, byte[] challenge, byte[] burnSig, CancellationToken ct)
        {
            var msg = DeviceSignatureContracts.BuildOfferBurnMessage(sessionId, _deviceKey.Fingerprint.Span, challenge);
            Assert.True(_deviceKey.VerifyData(msg, burnSig));
            BurnOfferCalled = true;
            _signals?.Notify();
            return Task.CompletedTask;
        }

        public Task<AssistChallengeResponse> RequestActivateChallengeAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(new AssistChallengeResponse(RandomNumberGenerator.GetBytes(32), _clock.UtcNowUnixSeconds + 30));

        public async Task<AssistActivateResponse> ActivateSessionAsync(string sessionId, byte[] activateChallenge, byte[] activateSig, CancellationToken ct)
        {
            if (OnActivateSessionAsync is not null)
                await OnActivateSessionAsync(ct);
            if (FailActivate)
                throw new AssistApiException(503, "Simulated nexus-api outage.");
            var msg = DeviceSignatureContracts.BuildSessionActivateMessage(sessionId, _deviceKey.Fingerprint.Span, activateChallenge);
            Assert.True(_deviceKey.VerifyData(msg, activateSig));
            ActivateCalled = true;
            return new AssistActivateResponse("active", sessionId, _clock.UtcNowUnixSeconds);
        }

        public async Task<AssistChallengeResponse> RequestDeviceEndChallengeAsync(string sessionId, CancellationToken ct)
        {
            if (OnRequestDeviceEndChallengeAsync is not null)
                await OnRequestDeviceEndChallengeAsync(ct);
            return new AssistChallengeResponse(RandomNumberGenerator.GetBytes(32), _clock.UtcNowUnixSeconds + 30);
        }

        public Task<AssistExtendResponse> ExtendSessionAsync(string sessionId, byte[] extensionEnvelope, CancellationToken ct)
        {
            if (OnExtendSessionAsync is not null)
                return OnExtendSessionAsync(sessionId, extensionEnvelope, ct);

            var payload = ExtractSignedEnvelopePayload(extensionEnvelope);
            using var doc = JsonDocument.Parse(payload);
            var newMax = doc.RootElement.GetProperty("new_max_session_exp").GetInt64();
            return Task.FromResult(new AssistExtendResponse("extended", newMax));
        }

        internal static ReadOnlyMemory<byte> ExtractSignedEnvelopePayload(byte[] envelopeBytes)
        {
            int kidLen = envelopeBytes[0];
            int payloadLenOffset = 1 + kidLen;
            int payloadLen = (envelopeBytes[payloadLenOffset] << 8) | envelopeBytes[payloadLenOffset + 1];
            return new ReadOnlyMemory<byte>(envelopeBytes, payloadLenOffset + 2, payloadLen);
        }

        public Task EndSessionByDeviceAsync(string sessionId, string endReason, byte[] endChallenge, byte[] deviceEndSig, CancellationToken ct)
        {
            var msg = DeviceSignatureContracts.BuildDeviceEndMessage(sessionId, _deviceKey.Fingerprint.Span, endReason, endChallenge);
            Assert.True(_deviceKey.VerifyData(msg, deviceEndSig));
            DeviceEndCalled = true;
            return Task.CompletedTask;
        }

        public string? RepDisplayNameOverride { get; set; }

        public byte[] MintRepCredential(
            string sessionId,
            string consoleKeyFpHex,
            long now,
            string? brandId = null,
            string? webCommit = null,
            long? expOffset = null)
        {
            var repNameJson = JsonSerializer.Serialize(RepDisplayNameOverride ?? "Jane D.");
            var json = $$"""
            {
              "v": 3,
              "session_id": "{{sessionId}}",
              "brand_id": "{{brandId ?? "ibuypower"}}",
              "brand_name": "iBUYPOWER",
              "rep_id": "rep-100",
              "rep_display_name": {{repNameJson}},
              "device_key_fp": "{{_deviceKey.FingerprintHex}}",
              "console_key_fp": "{{consoleKeyFpHex}}",
              "web_commit": "{{webCommit ?? ValidWebCommit}}",
              "auth_method": "webauthn_passkey",
              "auth_time": {{now - 5}},
              "iat": {{now}},
              "exp": {{now + (expOffset ?? 180)}}
            }
            """;
            LastRepCredEnv = Sign(AssistDomainSeparators.RepCredential, json);
            return LastRepCredEnv;
        }

        public byte[] MintLease(
            string sessionId,
            string consoleKeyFpHex,
            ulong seq,
            long iat,
            long? expOverride = null,
            byte? extraSalt = null,
            long? maxSessionExpOverride = null)
        {
            var maxSessionExp = maxSessionExpOverride ?? (BaseUnixNow + 3600);
            var exp = expOverride ?? Math.Min(iat + 180, maxSessionExp);
            var saltField = extraSalt.HasValue ? $",\"salt\":{extraSalt.Value}" : string.Empty;
            var json = $$"""
            {
              "v": 3,
              "session_id": "{{sessionId}}",
              "brand_id": "ibuypower",
              "rep_id": "rep-100",
              "device_key_fp": "{{_deviceKey.FingerprintHex}}",
              "console_key_fp": "{{consoleKeyFpHex}}",
              "rid_rest": "{{LastRidRest}}",
              "rid_live": "{{LastRidLive}}",
              "seq": {{seq}},
              "iat": {{iat}},
              "exp": {{exp}},
              "max_bytes": 536870912,
              "max_session_exp": {{maxSessionExp}}{{saltField}}
            }
            """;
            return Sign(AssistDomainSeparators.Lease, json);
        }

        public byte[] MintRevocationNotice(string sessionId, string reason, long now)
        {
            var json = $$"""{"v":3,"session_id":"{{sessionId}}","reason":"{{reason}}","iat":{{now}}}""";
            return Sign(AssistDomainSeparators.Revoke, json);
        }

        private byte[] Sign(string domainSep, string payloadJson) =>
            SignedEnvelope.Create(
                domainSep,
                _apiKid,
                Encoding.UTF8.GetBytes(payloadJson),
                sigInput => _apiKey.SignData(sigInput.Span, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    internal sealed class InMemorySupportRelay : ISupportRelayTransport
    {
        private readonly Lock _lock = new();
        private readonly IBrandDirectoryService _dir;
        private readonly FakeAssistClock _clock;
        private readonly SignalBus _signals;
        private readonly Dictionary<string, (InMemoryRelayPeerConnection? Host, InMemoryRelayPeerConnection? Client)> _rooms = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sessionToRestRid = new(StringComparer.Ordinal);
        private int _failNextHostConnects;
        private int _hostConnectAttempts;

        public int FailNextHostConnects
        {
            get => Volatile.Read(ref _failNextHostConnects);
            set => Volatile.Write(ref _failNextHostConnects, value);
        }

        public int HostConnectAttempts => Volatile.Read(ref _hostConnectAttempts);
        public Func<Task>? OnHostRestSendAsync { get; set; }

        public InMemorySupportRelay(IBrandDirectoryService dir, FakeAssistClock clock, SignalBus? signals = null)
        {
            _dir = dir;
            _clock = clock;
            _signals = signals ?? new SignalBus();
        }

        public Task WaitForLiveHostOpenAsync(string ridLive, TimeSpan? timeout = null) =>
            _signals.WaitForAsync(() => IsLiveHostOpen(ridLive), timeout, "rid_live host open");

        public Task<ISupportRelayConnection> ConnectHostAsync(string relayUrl, SupportRelayHostAuth auth, CancellationToken ct)
        {
            if (Interlocked.Decrement(ref _failNextHostConnects) >= 0)
                throw new InvalidOperationException("Simulated transient relay restart failure.");
            Interlocked.CompareExchange(ref _failNextHostConnects, 0, -1);

            var trustedNow = auth.TrustedNowUnixSeconds ?? _clock.UtcNowUnixSeconds;
            if (!_dir.IsAllowedRelayUrl(relayUrl, trustedNow))
                throw new InvalidOperationException("Relay URL not allowlisted.");

            var hostConn = new InMemoryRelayPeerConnection(
                auth.Rid,
                auth.Leg,
                auth.Leg == SupportLeg.Rest ? () => OnHostRestSendAsync : null,
                onClosed: conn => RemoveClosedHost(auth.Rid, conn));
            lock (_lock)
            {
                if (auth.Leg == SupportLeg.Rest)
                    _sessionToRestRid[auth.SessionId] = auth.Rid;

                _rooms.TryGetValue(auth.Rid, out var existing);
                var updated = (hostConn, existing.Client);
                _rooms[auth.Rid] = updated;
                if (existing.Client is { IsOpen: true })
                    InMemoryRelayPeerConnection.Pair(hostConn, existing.Client);
            }
            Interlocked.Increment(ref _hostConnectAttempts);
            _signals.Notify();

            return Task.FromResult<ISupportRelayConnection>(hostConn);
        }

        private void RemoveClosedHost(string rid, InMemoryRelayPeerConnection conn)
        {
            lock (_lock)
            {
                if (_rooms.TryGetValue(rid, out var pair) && ReferenceEquals(pair.Host, conn))
                {
                    _rooms[rid] = (null, pair.Client);
                }
            }
            _signals.Notify();
        }

        public Task<InMemoryRelayPeerConnection> ConnectClientAsync(string rid) =>
            ConnectClientLegAsync(rid, SupportLeg.Rest);

        public Task<InMemoryRelayPeerConnection> ConnectClientLiveAsync(string ridLive) =>
            ConnectClientLegAsync(ridLive, SupportLeg.Live);

        private Task<InMemoryRelayPeerConnection> ConnectClientLegAsync(string rid, SupportLeg leg)
        {
            var clientConn = new InMemoryRelayPeerConnection(rid, leg);
            lock (_lock)
            {
                _rooms.TryGetValue(rid, out var existing);
                var liveHost = existing.Host is { IsOpen: true } ? existing.Host : null;
                var updated = (liveHost, clientConn);
                _rooms[rid] = updated;
                if (liveHost is not null)
                    InMemoryRelayPeerConnection.Pair(liveHost, clientConn);
            }

            return Task.FromResult(clientConn);
        }

        public InMemoryRelayPeerConnection? GetHostConnection(string rid)
        {
            lock (_lock)
            {
                return _rooms.TryGetValue(rid, out var pair) ? pair.Host : null;
            }
        }

        public bool IsLiveHostOpen(string ridLive)
        {
            lock (_lock)
            {
                return _rooms.TryGetValue(ridLive, out var pair) && pair.Host is { IsOpen: true };
            }
        }

        public bool IsRestHostOpen(string ridRest)
        {
            lock (_lock)
            {
                return _rooms.TryGetValue(ridRest, out var pair) && pair.Host is { IsOpen: true };
            }
        }

        public async Task CloseRestHostFromRelayAsync(string ridRest)
        {
            InMemoryRelayPeerConnection? host = null;
            lock (_lock)
            {
                if (_rooms.TryGetValue(ridRest, out var pair))
                    host = pair.Host;
            }
            if (host is not null)
                await host.CloseAsync(1011, "relay_dropped");
        }

        public async Task PushRevocationToHostAsync(string sessionId, byte[] revocationNoticeEnvelope)
        {
            InMemoryRelayPeerConnection? host = null;
            lock (_lock)
            {
                if (_sessionToRestRid.TryGetValue(sessionId, out var rid) && _rooms.TryGetValue(rid, out var pair))
                    host = pair.Host;
            }
            if (host is not null)
            {
                var json = $"{{\"e\":\"revoke\",\"notice\":\"{AssistControlMessages.Base64UrlEncode(revocationNoticeEnvelope)}\"}}";
                await host.InjectTextFromRelayAsync(Encoding.UTF8.GetBytes(json));
            }
        }
    }

    internal sealed class InMemoryRelayPeerConnection : ISupportRelayConnection
    {
        private readonly Channel<RelayIncomingFrame> _inbox = Channel.CreateUnbounded<RelayIncomingFrame>();
        private readonly Func<Func<Task>?>? _onSendHookProvider;
        private readonly CancellationTokenSource _abortCts = new();
        private volatile InMemoryRelayPeerConnection? _peer;
        private int _closed;
        private int _aborted;

        public string Rid { get; }
        public SupportLeg Leg { get; }
        public bool IsOpen => Volatile.Read(ref _closed) == 0 && Volatile.Read(ref _aborted) == 0;
        public bool Aborted => Volatile.Read(ref _aborted) != 0;
        public bool GracefulCloseCalled { get; private set; }
        private readonly Action<InMemoryRelayPeerConnection>? _onClosed;

        public Func<ReadOnlyMemory<byte>, CancellationToken, CancellationToken, Task>? CustomSendHandler { get; set; }

        public InMemoryRelayPeerConnection(
            string rid,
            SupportLeg leg,
            Func<Func<Task>?>? onSendHookProvider = null,
            Action<InMemoryRelayPeerConnection>? onClosed = null)
        {
            Rid = rid;
            Leg = leg;
            _onSendHookProvider = onSendHookProvider;
            _onClosed = onClosed;
        }

        public static void Pair(InMemoryRelayPeerConnection a, InMemoryRelayPeerConnection b)
        {
            a._peer = b;
            b._peer = a;
        }

        public ValueTask InjectTextFromRelayAsync(byte[] utf8Json) =>
            _inbox.Writer.WriteAsync(new RelayIncomingFrame(RelayFrameKind.Text, utf8Json));

        public async Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            var custom = CustomSendHandler;
            if (custom is not null)
            {
                await custom(frame, ct, _abortCts.Token).ConfigureAwait(false);
                return;
            }
            var hook = _onSendHookProvider?.Invoke();
            if (hook is not null)
                await hook().ConfigureAwait(false);
            if (!IsOpen)
                throw new InvalidOperationException("Connection closed.");
            var peer = _peer;
            if (peer is not null && peer.IsOpen)
                peer._inbox.Writer.TryWrite(new RelayIncomingFrame(RelayFrameKind.Binary, frame.ToArray()));
        }

        public async Task<RelayIncomingFrame> ReceiveAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _abortCts.Token);
            if (await _inbox.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false) &&
                _inbox.Reader.TryRead(out var frame))
            {
                return frame;
            }
            return new RelayIncomingFrame(RelayFrameKind.Close, Array.Empty<byte>(), 1000, "closed");
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) == 0)
            {
                Interlocked.Exchange(ref _closed, 1);
                _onClosed?.Invoke(this);
                try { _abortCts.Cancel(); } catch { }
                _inbox.Writer.TryComplete();
            }
        }

        public Task CloseAsync(int closeStatus = 1000, string reason = "closed", CancellationToken ct = default)
        {
            GracefulCloseCalled = true;
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _onClosed?.Invoke(this);
                _inbox.Writer.TryWrite(new RelayIncomingFrame(RelayFrameKind.Close, Array.Empty<byte>(), closeStatus, reason));
                _inbox.Writer.TryComplete();
                var peer = _peer;
                if (peer is not null && peer.IsOpen)
                    peer._inbox.Writer.TryWrite(new RelayIncomingFrame(RelayFrameKind.Close, Array.Empty<byte>(), closeStatus, reason));
            }
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref _aborted) != 0)
                return;
            await CloseAsync();
        }
    }

    internal sealed class FakeUiSink : ISupportHostUiSink
    {
        private readonly SignalBus? _signals;
        public FakeUiSink(SignalBus? signals = null) => _signals = signals;
        public string? BurnMessage { get; private set; }
        public string? LastEndedReason { get; private set; }
        public Action<string?, string>? OnEndedCallback { get; set; }
        public void OnOfferCodeShown(SupportCodeDisplayData code) => _signals?.Notify();
        public void OnOfferBurned(string sessionId, string message)
        {
            BurnMessage = message;
            _signals?.Notify();
        }
        public void OnSessionStateChanged(AssistProtocolState state, string? sessionId) => _signals?.Notify();
        public void OnSessionEnded(string? sessionId, string reason)
        {
            LastEndedReason = reason;
            OnEndedCallback?.Invoke(sessionId, reason);
            _signals?.Notify();
        }
    }

    internal sealed class SignalingUiSinkProxy : ISupportHostUiSink
    {
        private readonly ISupportHostUiSink _inner;
        private readonly SignalBus _signals;
        public SignalingUiSinkProxy(ISupportHostUiSink inner, SignalBus signals)
        {
            _inner = inner;
            _signals = signals;
        }
        public void OnOfferCodeShown(SupportCodeDisplayData code) { _inner.OnOfferCodeShown(code); _signals.Notify(); }
        public void OnOfferBurned(string sessionId, string message) { _inner.OnOfferBurned(sessionId, message); _signals.Notify(); }
        public void OnSessionStateChanged(AssistProtocolState state, string? sessionId) { _inner.OnSessionStateChanged(state, sessionId); _signals.Notify(); }
        public void OnSessionEnded(string? sessionId, string reason) { _inner.OnSessionEnded(sessionId, reason); _signals.Notify(); }
    }

    internal sealed class FakeNativeApprovalService : INativeApprovalService
    {
        private readonly SignalBus? _signals;
        public FakeNativeApprovalService(SignalBus? signals = null) => _signals = signals;
        public NativeIdentityPromptRequest? LastPrompt { get; private set; }
        public NativeExtensionPromptRequest? LastExtensionPrompt { get; private set; }
        public List<(string ApprovalId, string Reason)> CancelledPrompts { get; } = new();
        public void ShowIdentityPrompt(NativeIdentityPromptRequest request)
        {
            LastPrompt = request;
            _signals?.Notify();
        }
        public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
        {
            LastExtensionPrompt = request;
            _signals?.Notify();
            return true;
        }
        public void CancelPrompt(string approvalId, string reason)
        {
            CancelledPrompts.Add((approvalId, reason));
            _signals?.Notify();
        }
    }

    internal sealed class SignalingNativeApprovalProxy : INativeApprovalService
    {
        private readonly INativeApprovalService _inner;
        private readonly SignalBus _signals;
        public SignalingNativeApprovalProxy(INativeApprovalService inner, SignalBus signals)
        {
            _inner = inner;
            _signals = signals;
        }
        public void ShowIdentityPrompt(NativeIdentityPromptRequest request) { _inner.ShowIdentityPrompt(request); _signals.Notify(); }
        public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
        {
            var result = _inner.ShowExtensionPrompt(request);
            _signals.Notify();
            return result;
        }
        public void CancelPrompt(string approvalId, string reason) { _inner.CancelPrompt(approvalId, reason); _signals.Notify(); }
    }

    internal sealed class FakeEnvironmentMonitor : ISessionEnvironmentMonitor
    {
        public event Action<SessionEnvironmentEvent, string?>? EnvironmentTriggered;
        public void Trigger(SessionEnvironmentEvent ev) => EnvironmentTriggered?.Invoke(ev, null);
    }

    internal sealed class AlwaysEligibleChecker : IAppEligibilityChecker
    {
        public bool IsAppEligible(string appId, out string? failureReason)
        {
            failureReason = null;
            return true;
        }
    }

    internal sealed class StaticDeviceKeyProvider : IDeviceIdentityKeyProvider
    {
        private readonly IDeviceIdentityKey _key;
        public StaticDeviceKeyProvider(IDeviceIdentityKey key) => _key = key;
        public IDeviceIdentityKey GetOrCreateKey() => _key;
        public bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status)
        {
            key = _key;
            status = GetCapabilityStatus();
            return true;
        }
        public DeviceKeyCapabilityStatus GetCapabilityStatus() =>
            new(DeviceKeyCapabilityState.Available, DeviceKeyStorageBackend.Ephemeral, "Test", false, false, null);
        public void Dispose() { }
    }

    internal sealed class TestDeviceKey : IDeviceIdentityKey
    {
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spki;
        private readonly byte[] _fp;

        public TestDeviceKey(ECDsa ecdsa)
        {
            _ecdsa = ecdsa;
            _spki = ecdsa.ExportSubjectPublicKeyInfo();
            _fp = SHA256.HashData(_spki);
        }

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spki;
        public ReadOnlyMemory<byte> Fingerprint => _fp;
        public string FingerprintHex => Convert.ToHexStringLower(_fp);
        public DeviceKeyStorageBackend StorageBackend => DeviceKeyStorageBackend.Ephemeral;
        public string ProviderName => "Test";
        public bool IsHardwareBacked => false;
        public bool IsExportable => false;

        public byte[] SignData(ReadOnlySpan<byte> data) =>
            _ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) =>
            _ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
