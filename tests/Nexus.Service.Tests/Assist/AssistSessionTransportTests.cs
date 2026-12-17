using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Assist.Session;
using Xunit;
using static Nexus.Service.Tests.Assist.AssistSessionEndToEndTests;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistSessionTransportTests
{
    [Fact]
    public async Task Customer_to_rep_frames_arrive_in_order_under_a_jittery_relay()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        var jitter = new Random(7);
        env.Relay.OnHostRestSendAsync = async () => await Task.Delay(jitter.Next(0, 4));

        const int count = 120;
        for (var i = 0; i < count; i++)
        {
            // The page's read loop awaits each call before reading the next message.
            var result = await env.Coordinator.SendCobrowseToRepAsync(new[] { (byte)(i >> 8), (byte)i }, CancellationToken.None);
            Assert.Equal(CobrowseSendResult.Sent, result);
        }

        var received = new System.Collections.Generic.List<int>();
        while (received.Count < count)
        {
            var doc = await console.ReadNextSealedJsonAsync();
            if (doc.RootElement.GetProperty("t").GetString() != "cb")
                continue;
            var bytes = Convert.FromBase64String(doc.RootElement.GetProperty("d").GetString()!);
            received.Add(bytes[0] << 8 | bytes[1]);
        }

        Assert.Equal(Enumerable.Range(0, count), received);
    }

    [Fact]
    public async Task Frames_pending_when_the_rest_writer_dies_complete_and_the_next_epoch_gets_full_credits()
    {
        await using var env = await TestHarness.CreateAsync();
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        var failedOnce = 0;
        env.Relay.OnHostRestSendAsync = () =>
            Interlocked.Exchange(ref failedOnce, 1) == 0
                ? throw new InvalidOperationException("relay write failed")
                : Task.CompletedTask;

        // More frames than credits: with a leak the later sends would wait forever.
        var sends = Enumerable.Range(0, 20)
            .Select(i => env.Coordinator.SendCobrowseToRepAsync(new byte[] { 1, (byte)i }, CancellationToken.None))
            .ToList();
        await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(10));

        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen after the writer died");
        await env.WaitForAsync(() => env.Coordinator.CobrowseCreditsAvailableForTest == 8, "credit window reset");
    }

    [Fact]
    public async Task A_completed_outbox_refuses_writes_and_fails_whatever_it_still_holds()
    {
        var outbox = new AssistSessionCoordinator.RestOutbox();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(outbox.TryWrite(new AssistSessionCoordinator.OutboundRestRecord(new byte[] { 1 }, SentCompletion: pending, IsBulk: true)));

        outbox.CompleteAndFailPending();

        Assert.False(await pending.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(outbox.TryWrite(new AssistSessionCoordinator.OutboundRestRecord(new byte[] { 2 }, SentCompletion: late, IsBulk: true)));
    }

    [Fact]
    public async Task A_device_key_signing_failure_during_the_handshake_ends_the_session_while_the_attempt_is_current()
    {
        await using var env = await TestHarness.CreateAsync();
        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var console = env.CreateConsole(offerRes.Code!.SessionId, offerRes.Code.Locator4);
        await console.ReconnectRestAsync(env.Relay);
        env.DeviceKey.FailSigning = true;

        var lease = env.Api.MintLease(offerRes.Code.SessionId, console.ConsoleKeyFpHex, seq: 1, env.Clock.UtcNowUnixSeconds);
        await console.SendRawHandshakeAsync(console.BuildSignedClientInitWithSameNonce(RandomNumberGenerator.GetBytes(16), lease));

        await env.WaitForEndedAsync();
        Assert.Equal("device_key_error", env.UiSink.LastEndedReason);
    }

    [Fact]
    public async Task Unauthenticated_junk_client_cpace_frames_do_not_burn_the_offer()
    {
        await using var env = await TestHarness.CreateAsync();
        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        var prs = ExtractPrsFromDisplayCode(offerRes.Code!.DisplayCode);
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);
        var (clientInit, serverCPace, cNonce) = await console.SendClientInitAndReceiveServerCPaceAsync();

        for (var i = 0; i < 5; i++)
        {
            await console.SendRawHandshakeAsync(new byte[] { 0x02, 0xFF, (byte)i });
            _ = await console.ReceiveRawHandshakeAsync();
        }

        Assert.Equal(1, env.Coordinator.CPaceAttempts);
        Assert.False(env.Api.BurnOfferCalled);
        Assert.Equal(AssistProtocolState.OfferOpen, env.Coordinator.State);

        // The real rep still completes on the same attempt.
        await console.CompleteHandshakeFromServerCPaceAsync(prs, clientInit, serverCPace, cNonce);
        await env.WaitForIdentityPromptAsync();
    }

    private static async Task AnswerLivenessAsync(TestAssistConsole console)
    {
        while (await TryReadSealedAsync(console, TimeSpan.FromMilliseconds(150)) is { } frame)
        {
            if (frame.RootElement.GetProperty("t").GetString() != "liveness_challenge")
                continue;
            await console.SendLivenessResponseAsync(
                frame.RootElement.GetProperty("epoch").GetUInt32(),
                frame.RootElement.GetProperty("challenge_id").GetString()!,
                frame.RootElement.GetProperty("nonce").GetString()!);
        }
    }

    [Fact]
    public async Task Co_browse_traffic_toward_the_rep_does_not_keep_an_abandoned_session_from_idling_out()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();

        // 45 x 14 s is past the idle timeout. The rep only answers liveness and renews the lease (neither is
        // interactive activity); the page keeps streaming toward the rep, which is not activity either.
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

            await env.Coordinator.SendCobrowseToRepAsync(new byte[] { 1, (byte)i }, CancellationToken.None);
        }

        await env.WaitForEndedAsync();
        Assert.Equal("idle_timeout", env.UiSink.LastEndedReason);
    }

    [Fact]
    public async Task Rep_co_browse_input_keeps_a_session_from_idling_out()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();
        env.AttachCobrowseHost();

        // 70 x 9 s is past the idle timeout; one rep frame every step restarts it.
        ulong leaseSeq = 2;
        for (var i = 0; i < 70; i++)
        {
            env.Clock.AdvanceSeconds(9);
            if (i % 15 == 14)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                var lease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: leaseSeq++, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(lease));
                await env.WaitForAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline, $"lease renewal at step {i}");
            }
            await AnswerLivenessAsync(console);
            await console.SendCobrowseAsync(new byte[] { 6, (byte)i });
            await env.WaitForAsync(() => env.CobrowseToPage.Count == i + 1, $"cb frame {i}");
            await env.Coordinator.CheckDeadlinesOnceAsync();
        }

        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
        Assert.Null(env.UiSink.LastEndedReason);
    }

    [Fact]
    public async Task Rep_resync_frames_after_customer_page_closes_do_not_reset_the_idle_timer()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (offerRes, console) = await env.StartActiveSessionAsync();
        var socket = env.AttachCobrowseHost();

        // While the customer page is attached, a rep frame resets idle and is delivered.
        env.Clock.AdvanceSeconds(9);
        await AnswerLivenessAsync(console);
        await console.SendCobrowseAsync(new byte[] { 6, 1 });
        await env.WaitForAsync(() => env.CobrowseToPage.Count == 1, "first rep frame delivered while attached");
        await env.Coordinator.CheckDeadlinesOnceAsync();

        // Customer closes the dashboard page.
        socket.ClosePage();
        await env.CobrowseHostRun!.WaitAsync(TimeSpan.FromSeconds(5));

        // Rep viewer keeps sending resync frames every 9 s while keeping liveness and leases fresh;
        // without an attached customer page, the 10-minute idle timer must still expire.
        ulong leaseSeq = 2;
        var handledCount = env.Coordinator.RepCobrowseFramesHandledForTest;
        for (var i = 0; i < 70; i++)
        {
            env.Clock.AdvanceSeconds(9);
            await env.Coordinator.CheckDeadlinesOnceAsync();
            if (env.Coordinator.State != AssistProtocolState.ActiveConnected)
                break;

            await AnswerLivenessAsync(console);

            if (i % 15 == 14)
            {
                var prevDeadline = env.Coordinator.LeaseDeadlineMonoSeconds;
                var lease = env.Api.MintLease(offerRes.Code!.SessionId, console.ConsoleKeyFpHex, seq: leaseSeq++, env.Clock.UtcNowUnixSeconds);
                await console.SendSealedAsync(AssistControlMessages.SerializeLeaseUpdate(lease));
                await env.WaitForAsync(() => env.Coordinator.LeaseDeadlineMonoSeconds > prevDeadline, $"lease renewal at step {i}");
            }

            // Inner cobrowse resync frame (type 8, zero-length payload).
            await console.SendCobrowseAsync(new byte[] { 8, 0 });
            var expectedHandled = handledCount + 1;
            await env.WaitForAsync(
                () => env.Coordinator.RepCobrowseFramesHandledForTest >= expectedHandled || env.Coordinator.State == AssistProtocolState.Ended,
                $"detached rep resync frame {i}");
            handledCount = env.Coordinator.RepCobrowseFramesHandledForTest;
        }

        await env.WaitForEndedAsync("idle_timeout");
        Assert.Equal("idle_timeout", env.UiSink.LastEndedReason);
        Assert.Single(env.CobrowseToPage);
    }

    [Fact]
    public async Task An_oversized_rep_message_ends_the_co_browse_stream_but_not_the_session()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();
        var socket = env.AttachCobrowseHost();

        await console.SendCobrowseAsync(new byte[AssistSessionCoordinator.MaxRepCobrowseMessageBytes + 1]);

        await WaitUntilAsync(() => socket.CloseCode == AssistSessionCoordinator.CobrowseCloseRepOverflow);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
    }

    [Fact]
    public async Task A_page_that_falls_behind_ends_the_co_browse_stream_instead_of_losing_input()
    {
        await using var env = await TestHarness.CreateAsync(enableLiveHub: true);
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();
        var socket = env.AttachCobrowseHost();
        socket.SendGate = new TaskCompletionSource().Task;

        var message = new byte[AssistSessionCoordinator.MaxRepCobrowseMessageBytes];
        var queued = AssistSessionCoordinator.MaxRepCobrowseQueuedBytes / message.Length + 8;
        for (var i = 0; i < queued && socket.CloseCode is null; i++)
            await console.SendCobrowseAsync(message);

        await WaitUntilAsync(() => socket.CloseCode == AssistSessionCoordinator.CobrowseCloseRepOverflow);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);
    }

    [Fact]
    public void The_web_commit_comes_from_the_shipped_bundles_build_info()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-webinfo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logs = new System.Collections.Generic.List<string>();
            Assert.Equal(WebBuildInfo.MissingCommit, WebBuildInfo.ResolveWebCommit(root, logs.Add));
            Assert.Single(logs);

            var sha = "0123456789abcdef0123456789abcdef01234567";
            File.WriteAllText(Path.Combine(root, WebBuildInfo.FileName), $"{{\"webCommit\":\"{sha}\"}}");
            Assert.Equal(sha, WebBuildInfo.ResolveWebCommit(root, logs.Add));

            File.WriteAllText(Path.Combine(root, WebBuildInfo.FileName), "{\"webCommit\":\"NOT-A-SHA\"}");
            Assert.Equal(WebBuildInfo.MissingCommit, WebBuildInfo.ResolveWebCommit(root, logs.Add));
            File.WriteAllText(Path.Combine(root, WebBuildInfo.FileName), "{not json");
            Assert.Equal(WebBuildInfo.MissingCommit, WebBuildInfo.ResolveWebCommit(root, logs.Add));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Mac_sleep_is_detected_from_slept_time_growth_and_ignores_wall_clock_steps()
    {
        long slept = 5_000_000_000;
        using var monitor = new PosixSessionEnvironmentMonitor(
            new StubLifetime(),
            updateService: null,
            isLocked: null,
            pollWake: true,
            sleepNanoseconds: () => slept);
        monitor.SetSessionActiveProbe(() => true);
        var events = new System.Collections.Generic.List<SessionEnvironmentEvent>();
        monitor.EnvironmentTriggered += (e, _) => events.Add(e);

        // No change in slept time (even if the wall clock stepped by hours): not a sleep.
        monitor.Poll(pollWake: true);
        Assert.Empty(events);

        // A short growth under the threshold is jitter, a real sleep is far above it.
        slept += 200_000_000;
        monitor.Poll(pollWake: true);
        Assert.Empty(events);

        slept += 30_000_000_000;
        monitor.Poll(pollWake: true);
        Assert.Equal(new[] { SessionEnvironmentEvent.Sleep }, events);

        // The baseline moved, so the next quiet poll is not a second sleep.
        monitor.Poll(pollWake: true);
        Assert.Single(events);
    }

    private static async Task<JsonDocument?> TryReadSealedAsync(TestAssistConsole console, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var incoming = await console.RestConn!.ReceiveAsync(cts.Token);
            return JsonDocument.Parse(console.RestAead!.Open(incoming.Payload));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, cts.Token);
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
    }
}
