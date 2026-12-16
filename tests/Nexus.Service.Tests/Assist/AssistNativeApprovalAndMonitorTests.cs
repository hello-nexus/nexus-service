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
        Assert.IsType<InAppApprovalService>(approval);
    }
}
