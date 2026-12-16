using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Session;
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Localization;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Assist;

/// <summary>
/// Cross-platform tests for Windows native approval pipe protocol, single-use approval_id,
/// session/SID/own-binary verification, timeout/decline/helper-missing fail-closed rules,
/// always-visible indicator lifecycle driven by AssistSessionCoordinator, and every
/// ISessionEnvironmentMonitor trigger.
/// </summary>
public sealed class AssistNativeApprovalAndMonitorTests
{
    private const string OwnerSid = "S-1-5-21-1000-2000-3000-1001";
    private const int OwnerSessionId = 1;
    private const string OtherUserSid = "S-1-5-21-1000-2000-3000-1002";
    private const int OtherSessionId = 2;

    [Fact]
    public void PipeProtocol_AllFiveAssistPayloads_RoundTripThroughAotAppJsonContext()
    {
        var show = new AssistShowPromptPayload
        {
            Kind = AssistPipeMessages.KindIdentity,
            ApprovalId = "0123456789abcdef0123456789abcdef",
            SessionId = "sess-1",
            BrandName = "iBUYPOWER",
            RepDisplayName = "Jane D.",
            RepId = "rep-42",
            PcProofWording = ServiceText.For("en", "assist.pcProofSelfReported"),
            ScopeSummary = ServiceText.For("en", "assist.identityScope"),
            ExtensionMinutes = 0,
            TimeoutSeconds = 60,
        };
        var showEnv = new HelperEnvelope
        {
            Type = AssistPipeMessages.ShowPromptType,
            Payload = JsonSerializer.SerializeToElement(show, AppJsonContext.Default.AssistShowPromptPayload),
        };
        var showBytes = JsonSerializer.SerializeToUtf8Bytes(showEnv, AppJsonContext.Default.HelperEnvelope);
        var showBack = JsonSerializer.Deserialize(showBytes, AppJsonContext.Default.HelperEnvelope)!;
        Assert.Equal(AssistPipeMessages.ShowPromptType, showBack.Type);
        var showPayloadBack = JsonSerializer.Deserialize(showBack.Payload!.Value, AppJsonContext.Default.AssistShowPromptPayload)!;
        Assert.Equal(show.ApprovalId, showPayloadBack.ApprovalId);
        Assert.Equal(show.BrandName, showPayloadBack.BrandName);
        Assert.Equal(show.PcProofWording, showPayloadBack.PcProofWording);

        var cancel = new AssistCancelPromptPayload { ApprovalId = show.ApprovalId, Reason = "timeout" };
        var cancelJson = JsonSerializer.SerializeToUtf8Bytes(cancel, AppJsonContext.Default.AssistCancelPromptPayload);
        Assert.Equal("timeout", JsonSerializer.Deserialize(cancelJson, AppJsonContext.Default.AssistCancelPromptPayload)!.Reason);

        var indicator = new AssistIndicatorStatePayload
        {
            Active = true,
            State = "active_connected",
            SessionId = "sess-1",
            BrandName = "iBUYPOWER",
            RepDisplayName = "Jane D.",
            Mode = "view_only",
            ElapsedSeconds = 12,
            RemainingSessionSeconds = 3588,
        };
        var indJson = JsonSerializer.SerializeToUtf8Bytes(indicator, AppJsonContext.Default.AssistIndicatorStatePayload);
        var indBack = JsonSerializer.Deserialize(indJson, AppJsonContext.Default.AssistIndicatorStatePayload)!;
        Assert.True(indBack.Active);
        Assert.Equal(3588, indBack.RemainingSessionSeconds);

        var decision = new AssistPromptDecisionPayload
        {
            Kind = AssistPipeMessages.KindIdentity,
            ApprovalId = show.ApprovalId,
            Allowed = true,
        };
        var decJson = JsonSerializer.SerializeToUtf8Bytes(decision, AppJsonContext.Default.AssistPromptDecisionPayload);
        var decBack = JsonSerializer.Deserialize(decJson, AppJsonContext.Default.AssistPromptDecisionPayload)!;
        Assert.True(decBack.Allowed);
        Assert.Equal(show.ApprovalId, decBack.ApprovalId);

        var end = new AssistEndSessionPayload { SessionId = "sess-1", Source = "tray" };
        var endJson = JsonSerializer.SerializeToUtf8Bytes(end, AppJsonContext.Default.AssistEndSessionPayload);
        Assert.Equal("tray", JsonSerializer.Deserialize(endJson, AppJsonContext.Default.AssistEndSessionPayload)!.Source);
    }

    [Fact]
    public async Task PipeNativeApproval_IdentityAndExtension_EnforceSingleUseApprovalIdAndSanitizeFields()
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var bridge = new FakeAssistHelperPipeBridge();
        bridge.RegisterHelper(new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true));

        using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
        using var indicator = new AssistIndicatorController(bridge);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: nativeApproval,
            uiSinkOverride: indicator,
            clockOverride: clock);
        nativeApproval.AttachCoordinator(env.Coordinator);
        indicator.AttachCoordinator(env.Coordinator);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        Assert.True(offer.Succeeded, offer.FailureReason);

        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var prompt = await bridge.WaitForPromptAsync();
        Assert.Equal(AssistPipeMessages.KindIdentity, prompt.Kind);
        Assert.Equal("iBUYPOWER", prompt.BrandName);
        Assert.Equal("Jane D.", prompt.RepDisplayName);
        Assert.Equal("rep-100", prompt.RepId);
        Assert.False(string.IsNullOrWhiteSpace(prompt.PcProofWording));
        Assert.False(string.IsNullOrWhiteSpace(prompt.ScopeSummary));
        Assert.Equal(60, prompt.TimeoutSeconds);
        Assert.Equal(OwnerSessionId, bridge.SentPrompts[0].SessionId);
        Assert.Equal(OwnerSid, bridge.SentPrompts[0].UserSid);

        // Owner helper approves -> session becomes ActiveConnected.
        var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        var decisionPayload = new AssistPromptDecisionPayload
        {
            Kind = AssistPipeMessages.KindIdentity,
            ApprovalId = prompt.ApprovalId,
            Allowed = true,
        };
        Assert.True(nativeApproval.TryAcceptPromptDecision(ownerPeer, decisionPayload, out var idTask));
        await idTask!;
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Single-use approval_id: replaying the exact same approval_id is refused.
        Assert.False(nativeApproval.TryAcceptPromptDecision(ownerPeer, decisionPayload, out _));

        // Extension approval over the pipe.
        var extReq = env.Coordinator.RequestSessionExtensionApproval();
        Assert.True(extReq.Succeeded && extReq.Pending);
        Assert.Equal(2, bridge.SentPrompts.Count);
        var extPrompt = bridge.SentPrompts[1].Payload;
        Assert.Equal(AssistPipeMessages.KindExtension, extPrompt.Kind);
        Assert.Equal(30, extPrompt.ExtensionMinutes);
        Assert.Equal("iBUYPOWER", extPrompt.BrandName);

        var extDecision = new AssistPromptDecisionPayload
        {
            Kind = AssistPipeMessages.KindExtension,
            ApprovalId = extPrompt.ApprovalId,
            Allowed = true,
        };
        Assert.True(nativeApproval.TryAcceptPromptDecision(ownerPeer, extDecision, out var extTask));
        await extTask!;
        Assert.True(env.Coordinator.GetHostStatusSnapshot().Extended);

        // Replaying the extension approval_id is also refused.
        Assert.False(nativeApproval.TryAcceptPromptDecision(ownerPeer, extDecision, out _));

        // Sanitizer strips Unicode control and bidi formatting characters.
        Assert.Equal("Jane D.", PipeNativeApprovalService.SanitizeDisplayText("Ja\u202Ene\u200E \r\nD.\u2066"));
    }

    [Fact]
    public async Task PipeNativeApproval_WrongSessionOrUnverifiedHelper_RefusedForPromptAndEnd()
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var bridge = new FakeAssistHelperPipeBridge();
        bridge.RegisterHelper(new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true));
        bridge.RegisterHelper(new AssistHelperPeer(OtherSessionId, OtherUserSid, IsVerifiedOwnBinary: true));

        using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
        using var indicator = new AssistIndicatorController(bridge);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: nativeApproval,
            uiSinkOverride: indicator,
            clockOverride: clock);
        nativeApproval.AttachCoordinator(env.Coordinator);
        indicator.AttachCoordinator(env.Coordinator);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        Assert.True(offer.Succeeded);

        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var approvalId = (await bridge.WaitForPromptAsync()).ApprovalId;
        var approvePayload = new AssistPromptDecisionPayload
        {
            Kind = AssistPipeMessages.KindIdentity,
            ApprovalId = approvalId,
            Allowed = true,
        };

        // 1. Second user's helper (different SID and session) is refused.
        var otherUserPeer = new AssistHelperPeer(OtherSessionId, OtherUserSid, IsVerifiedOwnBinary: true);
        Assert.False(nativeApproval.TryAcceptPromptDecision(otherUserPeer, approvePayload, out _));

        // 2. Same user SID but wrong WTS session is refused.
        var wrongSessionPeer = new AssistHelperPeer(OtherSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        Assert.False(nativeApproval.TryAcceptPromptDecision(wrongSessionPeer, approvePayload, out _));

        // 3. Same session/SID but unverified binary (e.g. arbitrary local process) is refused.
        var unverifiedPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: false);
        Assert.False(nativeApproval.TryAcceptPromptDecision(unverifiedPeer, approvePayload, out _));

        // 4. Wrong prompt kind is refused.
        var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        Assert.False(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = approvalId, Allowed = true },
            out _));

        // Prompt is still pending and the real owner helper can still approve it.
        Assert.Equal(AssistProtocolState.AwaitingIdentityApproval, env.Coordinator.State);
        Assert.True(nativeApproval.TryAcceptPromptDecision(ownerPeer, approvePayload, out var approveTask));
        await approveTask!;
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // 5. Wrong-session helper cannot End the owner's active session.
        Assert.False(indicator.TryAcceptEndSession(otherUserPeer, new AssistEndSessionPayload { SessionId = offer.Code.SessionId, Source = "tray" }, out _));
        Assert.False(indicator.TryAcceptEndSession(unverifiedPeer, new AssistEndSessionPayload { SessionId = offer.Code.SessionId, Source = "indicator" }, out _));
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
    }

    [Fact]
    public async Task PipeNativeApproval_DeclineAndTimeout_EndSessionAndRefuseLateApproval()
    {
        // Part A: Explicit Decline ends session.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var prompt = await bridge.WaitForPromptAsync();

            var decline = new AssistPromptDecisionPayload
            {
                Kind = AssistPipeMessages.KindIdentity,
                ApprovalId = prompt.ApprovalId,
                Allowed = false,
            };
            Assert.True(nativeApproval.TryAcceptPromptDecision(ownerPeer, decline, out var declineTask));
            await declineTask!;
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.DeviceEndCalled);
        }

        // Part B: Timeout expires prompt, cancels it over pipe, and refuses late approval.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var approvalId = (await bridge.WaitForPromptAsync()).ApprovalId;

            // Advance monotonic clock past the 60-second identity prompt timeout.
            clock.AdvanceSeconds(61);

            // Late approval from owner helper is refused immediately.
            Assert.False(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = approvalId, Allowed = true },
                out _));

            // Coordinator deadline check terminates the session and sends cancelPrompt.
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Contains(bridge.SentCancels, c => c.Payload.ApprovalId == approvalId);
        }
    }

    [Fact]
    public async Task PipeNativeApproval_HelperMissingOrDisconnected_FailsClosed()
    {
        // Part A: No verified helper connected in owner session (even if another user has a helper) -> fails closed.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            // Only another user's helper is connected, NOT the owner's.
            bridge.RegisterHelper(new AssistHelperPeer(OtherSessionId, OtherUserSid, IsVerifiedOwnBinary: true));

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            var uiSink = new SignalingUiSink();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                uiSinkOverride: uiSink,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));

            // Identity prompt must NOT be sent to other user's helper, and session must fail closed to Ended.
            await uiSink.WaitForEndedAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Empty(bridge.SentPrompts);
        }

        // Part B: Helper disconnects before extension request -> ShowExtensionPrompt fails closed.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var prompt = await bridge.WaitForPromptAsync();

            Assert.True(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
                out var t));
            await t!;
            Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

            // Disconnect owner helper -> extension must fail closed.
            bridge.DisconnectHelper(ownerPeer);
            var extRes = env.Coordinator.RequestSessionExtensionApproval();
            Assert.False(extRes.Succeeded);
            Assert.True(extRes.IsForbidden);
        }
    }

    [Fact]
    public async Task IndicatorLifecycle_DrivenByCoordinatorState_AndEndFromIndicatorOrTrayEndsSession()
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var bridge = new FakeAssistHelperPipeBridge();
        var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        bridge.RegisterHelper(ownerPeer);

        using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
        using var indicator = new AssistIndicatorController(bridge);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: nativeApproval,
            uiSinkOverride: indicator,
            clockOverride: clock);
        nativeApproval.AttachCoordinator(env.Coordinator);
        indicator.AttachCoordinator(env.Coordinator);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        Assert.True(offer.Succeeded);
        // OfferOpen: indicator must NOT be active.
        Assert.DoesNotContain(bridge.IndicatorPushes, p => p.Payload.Active);

        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var prompt = await bridge.WaitForPromptAsync();
        // AwaitingIdentityApproval: indicator must still NOT be active.
        Assert.DoesNotContain(bridge.IndicatorPushes, p => p.Payload.Active);

        // Approve -> ActiveConnected: indicator becomes active with brand, rep, elapsed, remaining.
        Assert.True(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
            out var approveTask));
        await approveTask!;
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        var activePush = bridge.IndicatorPushes.LastOrDefault(p => p.Payload.Active);
        Assert.NotNull(activePush.Payload);
        Assert.Equal(OwnerSessionId, activePush.SessionId);
        Assert.Equal("iBUYPOWER", activePush.Payload.BrandName);
        Assert.Equal("Jane D.", activePush.Payload.RepDisplayName);
        Assert.True(activePush.Payload.RemainingSessionSeconds > 0);

        // Helper reconnects mid-session -> indicator is re-pushed automatically.
        var countBeforeReconnect = bridge.IndicatorPushes.Count(p => p.Payload.Active);
        bridge.SimulateHelperReconnect(ownerPeer);
        Assert.True(bridge.IndicatorPushes.Count(p => p.Payload.Active) > countBeforeReconnect);

        // Customer clicks End session from indicator/tray -> calls same coordinator path and turns indicator off.
        Assert.True(indicator.TryAcceptEndSession(ownerPeer, new AssistEndSessionPayload { SessionId = offer.Code.SessionId, Source = "indicator" }, out var endTask));
        await endTask!;
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        Assert.True(env.Api.DeviceEndCalled);
        Assert.True(bridge.BroadcastOffCount > 0);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("user_switch_disconnect")]
    [InlineData("user_switch_remote_disconnect")]
    [InlineData("user_switch_console_connect")]
    [InlineData("logoff")]
    [InlineData("sleep")]
    [InlineData("service_stop")]
    [InlineData("service_update")]
    public async Task SessionEnvironmentMonitor_EveryTriggerEndsActiveSession(string trigger)
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var monitor = new SessionEnvironmentMonitorCore();
        var approval = new SignalingNativeApprovalService();
        var uiSink = new SignalingUiSink();
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: approval,
            uiSinkOverride: uiSink,
            environmentMonitorOverride: monitor,
            clockOverride: clock);
        monitor.SetActiveOwnerSessionSource(() =>
            env.Coordinator.TryGetActiveSessionOwner(out _, out var sid) ? sid : null);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        Assert.True(offer.Succeeded);
        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var prompt = await approval.WaitForIdentityPromptAsync();
        Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(prompt.ApprovalId, allowed: true));
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Unrelated session lock must NOT end the owner's session.
        monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsSessionLock, OtherSessionId);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Now fire the real environment trigger.
        switch (trigger)
        {
            case "lock":
                monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsSessionLock, OwnerSessionId);
                break;
            case "user_switch_disconnect":
                monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsConsoleDisconnect, OwnerSessionId);
                break;
            case "user_switch_remote_disconnect":
                monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsRemoteDisconnect, OwnerSessionId);
                break;
            case "user_switch_console_connect":
                monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsConsoleConnect, OtherSessionId);
                break;
            case "logoff":
                monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsSessionLogoff, OwnerSessionId);
                break;
            case "sleep":
                monitor.OnPowerSuspend();
                break;
            case "service_stop":
                monitor.OnServiceStopping();
                break;
            case "service_update":
                monitor.OnUpdateInstalling();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger));
        }

        await uiSink.WaitForEndedAsync();
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
    }

    [Fact]
    public async Task PipeNativeApproval_HelperDisconnectMidPrompt_AndAsyncSendFault_FailClosed()
    {
        // Part A: Helper disconnects while identity prompt is pending -> fails closed immediately.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            var uiSink = new SignalingUiSink();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                uiSinkOverride: uiSink,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var approvalId = (await bridge.WaitForPromptAsync()).ApprovalId;
            bridge.DisconnectHelper(ownerPeer);
            await uiSink.WaitForEndedAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.False(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = approvalId, Allowed = true },
                out _));
        }

        // Part B: Async pipe send fault on identity prompt -> fails closed immediately.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            var uiSink = new SignalingUiSink();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                uiSinkOverride: uiSink,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            _ = await bridge.WaitForPromptAsync();

            bridge.TriggerLastPromptSendFault(new System.IO.IOException("broken pipe"));
            await uiSink.WaitForEndedAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        }

        // Part C: Helper disconnects mid-extension prompt -> extension rejected, session stays ActiveConnected.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var prompt = await bridge.WaitForPromptAsync();
            Assert.True(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
                out var t));
            await t!;

            var extReq = env.Coordinator.RequestSessionExtensionApproval();
            Assert.True(extReq.Succeeded && extReq.Pending);
            var extApprovalId = bridge.SentPrompts[1].Payload.ApprovalId;

            bridge.DisconnectHelper(ownerPeer);
            Assert.False(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = extApprovalId, Allowed = true },
                out _));
            Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);
        }

        // Part D (N7): Async pipe send fault on extension prompt -> fails closed, refuses approval, unextended.
        {
            var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
            var bridge = new FakeAssistHelperPipeBridge();
            var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
            bridge.RegisterHelper(ownerPeer);

            using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval,
                clockOverride: clock);
            nativeApproval.AttachCoordinator(env.Coordinator);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var prompt = await bridge.WaitForPromptAsync();
            Assert.True(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
                out var t));
            await t!;

            var extReq = env.Coordinator.RequestSessionExtensionApproval();
            Assert.True(extReq.Succeeded && extReq.Pending);
            var extApprovalId = bridge.SentPrompts[1].Payload.ApprovalId;

            bridge.TriggerLastPromptSendFault(new System.IO.IOException("broken pipe on extension"));
            Assert.False(nativeApproval.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = extApprovalId, Allowed = true },
                out _));
            Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);
        }
    }

    [Fact]
    public async Task PipeNativeApproval_ExtensionDeclineTimeoutAndCancel_EnforcedAndEmitCancelOverPipe()
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var bridge = new FakeAssistHelperPipeBridge();
        var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        bridge.RegisterHelper(ownerPeer);

        using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: nativeApproval,
            clockOverride: clock);
        nativeApproval.AttachCoordinator(env.Coordinator);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var prompt = await bridge.WaitForPromptAsync();
        Assert.True(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
            out var t));
        await t!;

        // 1. Explicit Decline on extension prompt keeps session active and unextended.
        var extReq1 = env.Coordinator.RequestSessionExtensionApproval();
        Assert.True(extReq1.Succeeded && extReq1.Pending);
        var extId1 = bridge.SentPrompts[1].Payload.ApprovalId;
        Assert.True(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = extId1, Allowed = false },
            out var declineTask));
        await declineTask!;
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        Assert.False(env.Coordinator.GetHostStatusSnapshot().Extended);

        // 2. Explicit CancelPrompt invalidates pending approval so a subsequent decision is rejected.
        var extReq2 = env.Coordinator.RequestSessionExtensionApproval();
        Assert.True(extReq2.Succeeded && extReq2.Pending);
        var extId2 = bridge.SentPrompts[2].Payload.ApprovalId;
        nativeApproval.CancelPrompt(extId2, "manual_cancel");
        Assert.Contains(bridge.SentCancels, c => c.Payload.ApprovalId == extId2 && c.Payload.Reason == "manual_cancel");
        Assert.False(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = extId2, Allowed = true },
            out _));

        // 3. Fresh extension prompt (N4): advance clock past 60s expiry BEFORE coordinator deadline check;
        //    PipeNativeApprovalService must refuse late decision AND emit prompt_timeout cancel over the pipe.
        {
            var clock3 = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 2000, utcStartSec: 1_790_000_000L);
            var bridge3 = new FakeAssistHelperPipeBridge();
            bridge3.RegisterHelper(ownerPeer);

            using var nativeApproval3 = new PipeNativeApprovalService(bridge3, clock3);
            await using var env3 = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: nativeApproval3,
                clockOverride: clock3);
            nativeApproval3.AttachCoordinator(env3.Coordinator);

            var offer3 = await env3.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console3 = env3.CreateConsole(offer3.Code!.SessionId, offer3.Code.Locator4);
            await console3.CompleteInitialHandshakeAsync(ExtractPrs(offer3.Code.DisplayCode));
            var prompt3 = await bridge3.WaitForPromptAsync();
            Assert.True(nativeApproval3.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt3.ApprovalId, Allowed = true },
                out var t3));
            await t3!;

            var extReq3 = env3.Coordinator.RequestSessionExtensionApproval();
            Assert.True(extReq3.Succeeded && extReq3.Pending);
            var extId3 = bridge3.SentPrompts[1].Payload.ApprovalId;
            clock3.AdvanceSeconds(61);
            Assert.False(nativeApproval3.TryAcceptPromptDecision(
                ownerPeer,
                new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindExtension, ApprovalId = extId3, Allowed = true },
                out _));
            Assert.Contains(bridge3.SentCancels, c => c.Payload.ApprovalId == extId3 && c.Payload.Reason == "prompt_timeout");
            Assert.False(env3.Coordinator.GetHostStatusSnapshot().Extended);
        }
    }

    [Fact]
    public async Task SessionEnvironmentMonitor_TriggersDuringOfferOpenAndAwaitingApproval_AndIgnoresNonTriggers()
    {
        // 1. Lock during OfferOpen ends offer immediately.
        {
            var monitor = new SessionEnvironmentMonitorCore();
            var uiSink = new SignalingUiSink();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                uiSinkOverride: uiSink,
                environmentMonitorOverride: monitor);
            monitor.SetActiveOwnerSessionSource(() => env.Coordinator.TryGetActiveSessionOwner(out _, out var sid) ? sid : null);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            Assert.True(offer.Succeeded);
            Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

            monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsSessionLock, OwnerSessionId);
            await uiSink.WaitForEndedAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        }

        // 2. Sleep during AwaitingIdentityApproval ends session immediately.
        {
            var monitor = new SessionEnvironmentMonitorCore();
            var approval = new SignalingNativeApprovalService();
            var uiSink = new SignalingUiSink();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: approval,
                uiSinkOverride: uiSink,
                environmentMonitorOverride: monitor);
            monitor.SetActiveOwnerSessionSource(() => env.Coordinator.TryGetActiveSessionOwner(out _, out var sid) ? sid : null);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            _ = await approval.WaitForIdentityPromptAsync();

            monitor.OnPowerSuspend();
            await uiSink.WaitForEndedAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
        }

        // 3. Negative WTS non-triggers (UNLOCK, LOGON, REMOTE_CONNECT, owner CONSOLE_CONNECT) do NOT end session.
        {
            var monitor = new SessionEnvironmentMonitorCore();
            var approval = new SignalingNativeApprovalService();
            await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
                nativeApprovalOverride: approval,
                environmentMonitorOverride: monitor);
            monitor.SetActiveOwnerSessionSource(() => env.Coordinator.TryGetActiveSessionOwner(out _, out var sid) ? sid : null);

            var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
            var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
            var prompt = await approval.WaitForIdentityPromptAsync();
            Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(prompt.ApprovalId, allowed: true));

            monitor.OnWtsSessionEvent(0x8 /* WTS_SESSION_UNLOCK */, OwnerSessionId);
            monitor.OnWtsSessionEvent(0x5 /* WTS_SESSION_LOGON */, OwnerSessionId);
            monitor.OnWtsSessionEvent(0x3 /* WTS_REMOTE_CONNECT */, OwnerSessionId);
            monitor.OnWtsSessionEvent(SessionEnvironmentMonitorCore.WtsConsoleConnect, OwnerSessionId);
            Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        }
    }

    [Fact]
    public async Task IndicatorController_FrozenKeepsActive_BurnDeactivates_AndTrayEndEndsSession()
    {
        var clock = new AssistSessionEndToEndTests.FakeAssistClock(monoStartSec: 1000, utcStartSec: 1_790_000_000L);
        var bridge = new FakeAssistHelperPipeBridge();
        var ownerPeer = new AssistHelperPeer(OwnerSessionId, OwnerSid, IsVerifiedOwnBinary: true);
        bridge.RegisterHelper(ownerPeer);

        using var nativeApproval = new PipeNativeApprovalService(bridge, clock);
        using var indicator = new AssistIndicatorController(bridge);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            nativeApprovalOverride: nativeApproval,
            uiSinkOverride: indicator,
            clockOverride: clock);
        nativeApproval.AttachCoordinator(env.Coordinator);
        indicator.AttachCoordinator(env.Coordinator);

        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        var prompt = await bridge.WaitForPromptAsync();
        Assert.True(nativeApproval.TryAcceptPromptDecision(
            ownerPeer,
            new AssistPromptDecisionPayload { Kind = AssistPipeMessages.KindIdentity, ApprovalId = prompt.ApprovalId, Allowed = true },
            out var t));
        await t!;

        // FrozenForResumption keeps indicator active and reports frozen_for_resumption.
        indicator.OnSessionStateChanged(AssistProtocolState.FrozenForResumption, offer.Code.SessionId);
        Assert.True(bridge.IndicatorPushes.Last().Payload.Active);

        // OnOfferBurned / OnSessionEnded deactivate indicator.
        var offBefore = bridge.BroadcastOffCount;
        indicator.OnOfferBurned(offer.Code.SessionId, "burned");
        Assert.True(bridge.BroadcastOffCount > offBefore);

        // Restore active state and End from tray menu (Source = "tray").
        indicator.OnSessionStateChanged(AssistProtocolState.ActiveConnected, offer.Code.SessionId);
        Assert.True(indicator.TryAcceptEndSession(ownerPeer, new AssistEndSessionPayload { SessionId = offer.Code.SessionId, Source = "tray" }, out var endTask));
        await endTask!;
        Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
    }

    [Fact]
    public void SanitizeDisplayText_EnforcesMaxLength_AndStripsControlFormatSeparatorsAndPrivateUse()
    {
        // Zero-width space (Cf), line separator (Zl), paragraph separator (Zp), private use (Co), bidi override (Cf), control (Cc).
        var dirty = "Rep\u200B\u200D\u2060\u00AD\u2028\u2029\uE000\u202E\r\nName";
        Assert.Equal("RepName", PipeNativeApprovalService.SanitizeDisplayText(dirty, maxLength: 64));

        // Enforces explicit maxLength cap.
        var longText = new string('A', 200);
        Assert.Equal(64, PipeNativeApprovalService.SanitizeDisplayText(longText, maxLength: 64).Length);
        Assert.Equal(128, PipeNativeApprovalService.SanitizeDisplayText(longText, maxLength: 128).Length);
    }

    [Fact]
    public async Task SubmitIdentityDecision_NullOrEmptyApprovalId_ReturnsFalseWithoutThrowing()
    {
        var approval = new SignalingNativeApprovalService();
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(nativeApprovalOverride: approval);
        var offer = await env.Coordinator.StartOfferAsync("com.ibuypower.control", CancellationToken.None, OwnerSid, OwnerSessionId);
        var console = env.CreateConsole(offer.Code!.SessionId, offer.Code.Locator4);
        await console.CompleteInitialHandshakeAsync(ExtractPrs(offer.Code.DisplayCode));
        _ = await approval.WaitForIdentityPromptAsync();

        Assert.False(await env.Coordinator.SubmitIdentityDecisionAsync(null!, allowed: true));
        Assert.False(await env.Coordinator.SubmitIdentityDecisionAsync("", allowed: true));
        Assert.Equal(AssistProtocolState.AwaitingIdentityApproval, env.Coordinator.State);
    }

    [Fact]
    public void NonWindowsDi_FailClosedStubs_BehaveFailClosed()
    {
        Assert.False(FailClosedNativeApprovalService.Instance.ShowExtensionPrompt(
            new NativeExtensionPromptRequest("a", "s", "b", "r", "id", 30, 1000, 60)));
    }

    private static string ExtractPrs(string displayCode)
    {
        var digits = displayCode.Replace(" ", "", StringComparison.Ordinal);
        return digits[4..];
    }

    private sealed class SignalingNativeApprovalService : INativeApprovalService
    {
        private readonly TaskCompletionSource<NativeIdentityPromptRequest> _identityPromptTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ShowIdentityPrompt(NativeIdentityPromptRequest request) =>
            _identityPromptTcs.TrySetResult(request);

        public void CancelPrompt(string approvalId, string reason) { }

        public Task<NativeIdentityPromptRequest> WaitForIdentityPromptAsync(int timeoutMs = 5000) =>
            _identityPromptTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    private sealed class SignalingUiSink : ISupportHostUiSink
    {
        private readonly TaskCompletionSource<string> _endedTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnOfferCodeShown(SupportCodeDisplayData code) { }
        public void OnOfferBurned(string sessionId, string message) { }
        public void OnSessionStateChanged(AssistProtocolState state, string? sessionId)
        {
            if (state == AssistProtocolState.Ended)
                _endedTcs.TrySetResult("ended");
        }
        public void OnSessionEnded(string? sessionId, string reason) => _endedTcs.TrySetResult(reason);

        public Task<string> WaitForEndedAsync(int timeoutMs = 5000) =>
            _endedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    private sealed class FakeAssistHelperPipeBridge : IAssistHelperPipeBridge
    {
        private readonly object _promptGate = new();
        private readonly List<(int ExpectedCount, TaskCompletionSource<AssistShowPromptPayload> Tcs)> _promptWaiters = new();
        private readonly Dictionary<(string Sid, int SessionId), AssistHelperPeer> _helpers = new();
        public List<(string UserSid, int SessionId, AssistShowPromptPayload Payload)> SentPrompts { get; } = new();
        public List<(string UserSid, int SessionId, AssistCancelPromptPayload Payload)> SentCancels { get; } = new();
        public List<(string UserSid, int SessionId, AssistIndicatorStatePayload Payload)> IndicatorPushes { get; } = new();
        public int BroadcastOffCount { get; private set; }

        public event Action<AssistHelperPeer, AssistPromptDecisionPayload>? PromptDecisionReceived;
        public event Action<AssistHelperPeer, AssistEndSessionPayload>? EndSessionReceived;
        public event Action<AssistHelperPeer>? HelperConnected;
        public event Action<AssistHelperPeer>? HelperDisconnected;

        public Task<AssistShowPromptPayload> WaitForPromptAsync(int expectedCount = 1, int timeoutMs = 5000)
        {
            TaskCompletionSource<AssistShowPromptPayload> tcs;
            lock (_promptGate)
            {
                if (SentPrompts.Count >= expectedCount)
                {
                    return Task.FromResult(SentPrompts[expectedCount - 1].Payload);
                }
                tcs = new TaskCompletionSource<AssistShowPromptPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
                _promptWaiters.Add((expectedCount, tcs));
            }
            return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }

        public void RegisterHelper(AssistHelperPeer peer)
        {
            _helpers[(peer.UserSid, peer.SessionId)] = peer;
            HelperConnected?.Invoke(peer);
        }

        public void SimulateHelperReconnect(AssistHelperPeer peer)
        {
            _helpers[(peer.UserSid, peer.SessionId)] = peer;
            HelperConnected?.Invoke(peer);
        }

        public void DisconnectHelper(AssistHelperPeer peer)
        {
            _helpers.Remove((peer.UserSid, peer.SessionId));
            HelperDisconnected?.Invoke(peer);
        }

        public bool HasVerifiedHelper(string ownerUserSid, int ownerSessionId) =>
            _helpers.TryGetValue((ownerUserSid, ownerSessionId), out var p) && p.IsVerifiedOwnBinary;

        private Action<Exception>? _lastPromptSendFault;

        public bool TrySendShowPrompt(string ownerUserSid, int ownerSessionId, AssistShowPromptPayload payload, Action<Exception>? onSendFault = null)
        {
            if (!HasVerifiedHelper(ownerUserSid, ownerSessionId)) return false;
            _lastPromptSendFault = onSendFault;
            List<TaskCompletionSource<AssistShowPromptPayload>>? ready = null;
            lock (_promptGate)
            {
                SentPrompts.Add((ownerUserSid, ownerSessionId, payload));
                for (var i = _promptWaiters.Count - 1; i >= 0; i--)
                {
                    if (SentPrompts.Count >= _promptWaiters[i].ExpectedCount)
                    {
                        ready ??= new List<TaskCompletionSource<AssistShowPromptPayload>>();
                        ready.Add(_promptWaiters[i].Tcs);
                        _promptWaiters.RemoveAt(i);
                    }
                }
            }
            if (ready is not null)
            {
                foreach (var tcs in ready) tcs.TrySetResult(payload);
            }
            return true;
        }

        public void TriggerLastPromptSendFault(Exception ex) => _lastPromptSendFault?.Invoke(ex);

        public bool TrySendCancelPrompt(string ownerUserSid, int ownerSessionId, AssistCancelPromptPayload payload)
        {
            if (!HasVerifiedHelper(ownerUserSid, ownerSessionId)) return false;
            SentCancels.Add((ownerUserSid, ownerSessionId, payload));
            return true;
        }

        public bool TrySendIndicatorState(string ownerUserSid, int ownerSessionId, AssistIndicatorStatePayload payload)
        {
            if (!HasVerifiedHelper(ownerUserSid, ownerSessionId)) return false;
            IndicatorPushes.Add((ownerUserSid, ownerSessionId, payload));
            return true;
        }

        public void BroadcastIndicatorOff()
        {
            BroadcastOffCount++;
        }

        public void RaiseDecision(AssistHelperPeer peer, AssistPromptDecisionPayload payload) =>
            PromptDecisionReceived?.Invoke(peer, payload);

        public void RaiseEndSession(AssistHelperPeer peer, AssistEndSessionPayload payload) =>
            EndSessionReceived?.Invoke(peer, payload);
    }
}

public sealed class AssistNonWindowsDiWiringTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public AssistNonWindowsDiWiringTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void NonWindowsDi_ResolvesExpectedApprovalAndEnvironmentServices()
    {
        var monitor = _factory.Services.GetService<ISessionEnvironmentMonitor>();
        var approval = _factory.Services.GetService<INativeApprovalService>();
        if (monitor is null && approval is null)
        {
            // Assist services are gated off when neither OFFICIAL_BUILD nor DEV_TOOLS is defined.
            return;
        }

        Assert.IsType<NullSessionEnvironmentMonitor>(monitor);
#if MACOS && DEV_TOOLS
        Assert.IsType<Nexus.Service.Assist.Dev.DevNativeApprovalService>(approval);
#else
        Assert.IsType<FailClosedNativeApprovalService>(approval);
#endif
    }
}
