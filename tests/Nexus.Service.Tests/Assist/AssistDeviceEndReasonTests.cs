using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Session;
using Xunit;
using static Nexus.Service.Tests.Assist.AssistSessionEndToEndTests;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistDeviceEndReasonTests
{
    private static async Task<JsonDocument?> TryReadSealedAsync(TestAssistConsole console, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var incoming = await console.RestConn!.ReceiveAsync(cts.Token);
            if (incoming.Kind != RelayFrameKind.Binary)
                return null;
            return JsonDocument.Parse(console.RestAead!.Open(incoming.Payload));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task AnswerLivenessAsync(TestAssistConsole console)
    {
        while (await TryReadSealedAsync(console, TimeSpan.FromMilliseconds(150)) is { } frame)
        {
            using (frame)
            {
                if (frame.RootElement.GetProperty("t").GetString() != "liveness_challenge")
                    continue;
                await console.SendLivenessResponseAsync(
                    frame.RootElement.GetProperty("epoch").GetUInt32(),
                    frame.RootElement.GetProperty("challenge_id").GetString()!,
                    frame.RootElement.GetProperty("nonce").GetString()!);
            }
        }
    }

    [Fact]
    public async Task Idle_timeout_notifies_api_with_idle_timeout_reason()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();

        ulong leaseSeq = 2;
        for (var i = 0; i < 45; i++)
        {
            env.Clock.AdvanceSeconds(14);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            if (env.Coordinator.State != AssistProtocolState.ActiveConnected)
                break;

            await AnswerLivenessAsync(console);

            if (i % 6 == 5)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                var lease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: leaseSeq++, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(lease));
                await env.WaitForAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline, $"lease renewal at step {i}");
            }
        }

        await env.WaitForEndedAsync("idle_timeout");
        Assert.Equal("idle_timeout", env.UiSink.LastEndedReason);
        Assert.True(env.Api.DeviceEndCalled);
        Assert.Equal("idle_timeout", env.Api.LastDeviceEndReason);
    }

    [Fact]
    public async Task Idle_timeout_on_late_rep_cobrowse_frame_notifies_api_with_idle_timeout_reason()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();

        // Advance to 588 s while renewing leases so the lease stays valid past the 600 s idle deadline.
        ulong leaseSeq = 2;
        for (var i = 0; i < 42; i++)
        {
            env.Clock.AdvanceSeconds(14);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            await AnswerLivenessAsync(console);

            if (i % 6 == 5)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                var lease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: leaseSeq++, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(lease));
                await env.WaitForAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline, $"lease renewal at step {i}");
            }
        }

        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Step past 600 s idle without running CheckDeadlinesOnceAsync so HandleRepCobrowseFrameAsync detects it.
        env.Clock.AdvanceSeconds(15);
        await console.SendCobrowseAsync(new byte[] { 6, 1 });

        await env.WaitForEndedAsync("idle_timeout");
        Assert.Equal("idle_timeout", env.UiSink.LastEndedReason);
        Assert.True(env.Api.DeviceEndCalled);
        Assert.Equal("idle_timeout", env.Api.LastDeviceEndReason);
    }

    [Fact]
    public async Task Customer_end_and_identity_declined_notify_api_with_exact_reasons()
    {
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();
            await env.Coordinator.EndSessionByCustomerAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("customer_end", env.Api.LastDeviceEndReason);
        }

        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await env.WaitForIdentityPromptAsync();

            Assert.True(await env.Coordinator.SubmitIdentityDecisionAsync(env.Approval.LastPrompt!.ApprovalId, allowed: false));
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("identity_declined", env.Api.LastDeviceEndReason);
        }
    }

    [Fact]
    public async Task Identity_timeout_notifies_api_while_lease_expiry_leaves_api_expiry_classification_intact()
    {
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
            var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
            await console.CompleteInitialHandshakeAsync(prs);
            await env.WaitForIdentityPromptAsync();

            env.Clock.AdvanceSeconds(AssistSessionCoordinator.IdentityPromptTimeoutSeconds + 1);
            await env.Coordinator.CheckDeadlinesOnceAsync();

            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("identity_timeout", env.Api.LastDeviceEndReason);
        }

        // Lease expiry is not a device end_reason in nexus-api; sending local_error would misclassify
        // it as customer_ended instead of expired, so the service leaves API expiry intact.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.Clock.AdvanceSeconds(181);
            await env.Coordinator.CheckDeadlinesOnceAsync();

            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("lease_expired", env.UiSink.LastEndedReason);
            Assert.False(env.Api.DeviceEndCalled);
        }
    }

    [Fact]
    public async Task Reconnect_timeout_and_transient_device_key_failure_notify_api_with_local_error()
    {
        // 1. Connection failure: liveness timeout freezes, then the 60 s reconnect window expires.
        await using (var env = await TestHarness.CreateAsync())
        {
            var (_, console) = await env.StartActiveSessionAsync();
            _ = await console.ReadNextSealedJsonAsync();

            env.Clock.AdvanceSeconds(31);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);

            env.Clock.AdvanceSeconds(61);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            Assert.Equal(AssistProtocolState.Ended, env.Coordinator.State);
            Assert.Equal("reconnect_timeout", env.UiSink.LastEndedReason);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("local_error", env.Api.LastDeviceEndReason);
        }

        // 2. Key failure: transient K_dev signing error during handshake ends the session and notifies API with local_error.
        await using (var env = await TestHarness.CreateAsync())
        {
            var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
            var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
            await console.ReconnectRestAsync(env.Relay);

            // Fail the single ServerCPace signing call; subsequent audit finalization and device end signing succeed.
            env.DeviceKey.FailNextSignings = 1;
            var lease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
            await console.SendRawHandshakeAsync(console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), lease));

            await env.WaitForEndedAsync("device_key_error");
            Assert.Equal("device_key_error", env.UiSink.LastEndedReason);
            Assert.True(env.Api.DeviceEndCalled);
            Assert.Equal("local_error", env.Api.LastDeviceEndReason);
        }
    }
}
