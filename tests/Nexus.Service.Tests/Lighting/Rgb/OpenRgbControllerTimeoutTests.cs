using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>Controller against a daemon that accepts the socket and then goes silent, on real loopback sockets: every request must fail within its bound, drop the socket, and free the lock.</summary>
public class OpenRgbControllerTimeoutTests
{
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Speaks just enough of the SDK protocol to get a client connected, then
    /// either answers or parks on the next request, keeping the socket open.
    /// </summary>
    private sealed class FakeDaemon : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = new();
        private readonly bool _answerHandshake;
        private readonly bool _answerRequests;
        private readonly bool _drainWrites;

        public int Port { get; }
        public int Accepted;
        /// <summary>Packet ids read after the handshake, in arrival order.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<OpenRgbProtocol.PacketId> Received = new();
        /// <summary>While true, frame ACKs are withheld, like a daemon whose controller thread has not taken them yet.</summary>
        public volatile bool HoldFrameAcks;
        /// <summary>Status the daemon ACKs a graceful-exit request with: ok when honored, unsupported like an older daemon. Null leaves it unanswered.</summary>
        public uint? GracefulExitStatus = 0;
        /// <summary>Body of the last graceful-exit request.</summary>
        public volatile byte[]? GracefulExitBody;
        /// <summary>While set and not completed, the daemon reads nothing after the handshake, so the client's writes back up.</summary>
        public volatile TaskCompletionSource? ReadGate;
        /// <summary>Body size of each frame read, in arrival order.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<int> FrameBodySizes = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<OpenRgbProtocol.PacketId> _heldAcks = new();
        private NetworkStream? _stream;

        public async Task ReleaseHeldAcksAsync()
        {
            HoldFrameAcks = false;
            while (_heldAcks.TryDequeue(out var id))
            {
                await AckAsync(_stream!, id);
            }
        }

        public FakeDaemon(bool answerHandshake, bool answerRequests, bool drainWrites = true)
        {
            _answerHandshake = answerHandshake;
            _answerRequests = answerRequests;
            _drainWrites = drainWrites;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    lock (_clients) { _clients.Add(client); }
                    Interlocked.Increment(ref Accepted);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                _stream = stream;
                // Protocol 6 handshake: version, client name, client flags; every packet ACKed.
                var (first, _) = await ReadPacketAsync(stream);
                if (!_answerHandshake)
                {
                    await Task.Delay(Timeout.Infinite, _cts.Token);
                    return;
                }
                await WriteReplyAsync(stream, OpenRgbProtocol.PacketId.RequestProtocolVersion, Body(OpenRgbProtocol.CurrentProtocolVersion));
                await AckAsync(stream, first);
                var (name, _) = await ReadPacketAsync(stream);
                await AckAsync(stream, name);
                var (flags, _) = await ReadPacketAsync(stream);
                await WriteReplyAsync(stream, OpenRgbProtocol.PacketId.SetServerFlags, Body(OpenRgbProtocol.ServerFlagLocalClient));
                await AckAsync(stream, flags);

                while (!_cts.IsCancellationRequested)
                {
                    if (!_drainWrites)
                    {
                        // A daemon whose listen thread stopped: nothing is read,
                        // so the client's send buffer eventually fills.
                        await Task.Delay(Timeout.Infinite, _cts.Token);
                        return;
                    }
                    if (ReadGate is { } gate)
                    {
                        await gate.Task;
                    }
                    var (id, requestBody) = await ReadPacketAsync(stream);
                    Received.Enqueue(id);
                    if (id == OpenRgbProtocol.PacketId.RgbControllerUpdateLeds)
                    {
                        FrameBodySizes.Enqueue(requestBody.Length);
                    }
                    if (id == OpenRgbProtocol.PacketId.NexusGracefulExit)
                    {
                        GracefulExitBody = requestBody;
                        if (GracefulExitStatus is { } exitStatus)
                        {
                            await AckAsync(stream, id, exitStatus);
                        }
                        continue;
                    }
                    if (!_answerRequests)
                    {
                        await Task.Delay(Timeout.Infinite, _cts.Token);
                        return;
                    }
                    if (id == OpenRgbProtocol.PacketId.RequestControllerCount)
                    {
                        await WriteReplyAsync(stream, id, Body(0));
                    }
                    if (HoldFrameAcks && id == OpenRgbProtocol.PacketId.RgbControllerUpdateLeds)
                    {
                        _heldAcks.Enqueue(id);
                        continue;
                    }
                    await AckAsync(stream, id);
                }
            }
            catch { }
        }

        private static byte[] Body(uint value)
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, value);
            return b;
        }

        private static async Task<(OpenRgbProtocol.PacketId id, byte[] body)> ReadPacketAsync(NetworkStream stream)
        {
            var header = new byte[OpenRgbProtocol.HeaderSize];
            await stream.ReadExactlyAsync(header);
            var (_, id, size) = OpenRgbProtocol.ReadHeader(header);
            var body = new byte[size];
            if (size > 0)
            {
                await stream.ReadExactlyAsync(body);
            }
            return (id, body);
        }

        private static Task AckAsync(NetworkStream stream, OpenRgbProtocol.PacketId acked, uint status = 0)
        {
            var body = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)acked);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), status);
            return WriteReplyAsync(stream, OpenRgbProtocol.PacketId.Ack, body);
        }

        private static async Task WriteReplyAsync(NetworkStream stream, OpenRgbProtocol.PacketId id, byte[] body)
        {
            var packet = new byte[OpenRgbProtocol.HeaderSize + body.Length];
            OpenRgbProtocol.WriteHeader(packet, 0, id, (uint)body.Length);
            body.CopyTo(packet, OpenRgbProtocol.HeaderSize);
            await stream.WriteAsync(packet);
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            lock (_clients)
            {
                foreach (var c in _clients)
                {
                    try { c.Dispose(); } catch { }
                }
            }
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<TimeSpan> TimeAsync(Func<Task> op)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await op();
        return sw.Elapsed;
    }

    [Fact]
    public async Task Connect_to_a_daemon_that_never_answers_the_handshake_fails_within_the_bound()
    {
        await using var daemon = new FakeDaemon(answerHandshake: false, answerRequests: false);
        await using var controller = new OpenRgbController(port: daemon.Port);

        var connected = false;
        var elapsed = await TimeAsync(async () => connected = await controller.TryConnectAsync());

        Assert.False(connected);
        Assert.False(controller.IsConnected);
        Assert.True(elapsed < OpenRgbController.IoTimeout + Slack, $"handshake wait took {elapsed}");
    }

    [Fact]
    public async Task Settings_checked_for_one_connection_never_go_out_on_the_next()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        Assert.False(await controller.SetSettingsAsync("Detectors", "{}", () => false));
        Assert.False(await controller.SetSettingsAsync("Detectors", "{}", () =>
        {
            // The daemon is replaced right after the check was asked for.
            controller.DisconnectAsync().GetAwaiter().GetResult();
            Assert.True(controller.TryConnectAsync().GetAwaiter().GetResult());
            return true;
        }));
        Assert.DoesNotContain(OpenRgbProtocol.PacketId.SettingsManagerSetSettings, daemon.Received);

        Assert.True(await controller.SetSettingsAsync("Detectors", "{}", () => true));
        Assert.Contains(OpenRgbProtocol.PacketId.SettingsManagerSetSettings, daemon.Received);
    }

    [Fact]
    public async Task Request_to_a_silent_daemon_times_out_drops_the_socket_and_reconnects_cleanly()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: false);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        var elapsed = await TimeAsync(async () =>
            await Assert.ThrowsAsync<IOException>(() => controller.GetDevicesAsync()));

        Assert.True(elapsed < OpenRgbController.IoTimeout + Slack, $"request wait took {elapsed}");
        Assert.False(controller.IsConnected);

        // The lock is free and the socket is gone: a disconnect is immediate
        // and a reconnect opens a fresh session.
        var disconnect = await TimeAsync(controller.DisconnectAsync);
        Assert.True(disconnect < TimeSpan.FromMilliseconds(500), $"disconnect took {disconnect}");
        Assert.True(await controller.TryConnectAsync());
        Assert.Equal(2, daemon.Accepted);
    }

    [Fact]
    public async Task Disconnect_while_a_request_is_parked_completes_within_its_bound_and_faults_the_request()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: false);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        var parked = controller.GetDevicesAsync();
        await Task.Delay(200);
        Assert.False(parked.IsCompleted);

        // Bound checked inside the request's own read timeout, so this proves
        // the disconnect path and not the read bound.
        var elapsed = await TimeAsync(controller.DisconnectAsync);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"disconnect took {elapsed}");
        Assert.False(controller.IsConnected);

        var fault = await Assert.ThrowsAnyAsync<Exception>(() => parked.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.IsNotType<TimeoutException>(fault);
    }

    [Fact]
    public async Task Frame_pushes_to_a_daemon_that_stopped_draining_stay_bounded()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: false, drainWrites: false);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        // Push until the send path blocks: the write bound must then fire,
        // drop the socket, and every later push returns at once.
        var frame = new RgbColor[4096];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 4000 && sw.Elapsed < TimeSpan.FromSeconds(20); i++)
        {
            await controller.PushFrameAsync(0, frame);
            if (!controller.IsConnected)
            {
                break;
            }
        }

        Assert.False(controller.IsConnected);
        Assert.True(sw.Elapsed < OpenRgbController.IoTimeout + TimeSpan.FromSeconds(10), $"pushes ran for {sw.Elapsed}");
    }

    [Fact]
    public async Task A_timed_out_write_leaves_no_unobserved_fault_behind()
    {
        var unobserved = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var inner in e.Exception.Flatten().InnerExceptions)
            {
                unobserved.Enqueue(inner);
            }
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await using (var daemon = new FakeDaemon(answerHandshake: true, answerRequests: false, drainWrites: false))
            await using (var controller = new OpenRgbController(port: daemon.Port))
            {
                Assert.True(await controller.TryConnectAsync());
                var frame = new RgbColor[4096];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (controller.IsConnected && sw.Elapsed < TimeSpan.FromSeconds(20))
                {
                    await controller.PushFrameAsync(0, frame);
                }
                Assert.False(controller.IsConnected);
            }

            // The abandoned write faults when the socket closes; give the finalizer every chance to report it.
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(100);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.DoesNotContain(unobserved, e => e.Message.Contains("transport connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GracefulExit_answered_ok_reports_drained_and_carries_the_drain_budget()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        var result = await controller.RequestGracefulExitAsync(() => TimeSpan.FromMilliseconds(750), new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);

        Assert.Equal(GracefulExitRequest.Drained, result);
        Assert.Equal(750u, BinaryPrimitives.ReadUInt32LittleEndian(daemon.GracefulExitBody!));
    }

    [Fact]
    public async Task GracefulExit_asks_for_a_release_only_when_told_to()
    {
        await using var plain = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var plainController = new OpenRgbController(port: plain.Port);
        Assert.True(await plainController.TryConnectAsync());
        await plainController.RequestGracefulExitAsync(() => TimeSpan.FromMilliseconds(750), new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);

        await using var releasing = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var releasingController = new OpenRgbController(port: releasing.Port);
        Assert.True(await releasingController.TryConnectAsync());
        await releasingController.RequestGracefulExitAsync(() => TimeSpan.FromMilliseconds(750), new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token, release: true);

        Assert.Equal(new byte[] { 0xEE, 0x02, 0x00, 0x00 }, plain.GracefulExitBody!);
        Assert.Equal(new byte[] { 0xEE, 0x02, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 }, releasing.GracefulExitBody!);
    }

    [Fact]
    public async Task Reconnect_for_exit_does_not_announce_a_device_list_change()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var controller = new OpenRgbController(port: daemon.Port);
        var announced = 0;
        var announcedByConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.DeviceListChanged += () =>
        {
            Interlocked.Increment(ref announced);
            announcedByConnect.TrySetResult();
        };

        Assert.True(await controller.ReconnectForExitAsync());
        Assert.True(controller.IsConnected);

        // Events leave in order on one queue: once the announcing connect's event has arrived, a reconnect-for-exit event would already have.
        await controller.DisconnectAsync();
        Assert.True(await controller.TryConnectAsync());
        await announcedByConnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, announced);
    }

    [Fact]
    public async Task GracefulExit_an_older_daemon_answers_unsupported()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true) { GracefulExitStatus = OpenRgbProtocol.StatusUnsupported };
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        var result = await controller.RequestGracefulExitAsync(() => TimeSpan.FromMilliseconds(750), new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);

        Assert.Equal(GracefulExitRequest.Unsupported, result);
    }

    [Fact]
    public async Task GracefulExit_a_daemon_that_never_answers_ends_with_the_caller_deadline()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true) { GracefulExitStatus = null };
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        var deadline = TimeSpan.FromMilliseconds(400);
        using var cts = new CancellationTokenSource(deadline);
        var elapsed = await TimeAsync(async () => Assert.Equal(GracefulExitRequest.Exiting, await controller.RequestGracefulExitAsync(() => deadline, cts.Token)));

        Assert.True(elapsed < deadline + Slack, $"request took {elapsed}");
    }

    [Fact]
    public async Task GracefulExit_without_a_session_sends_nothing()
    {
        await using var controller = new OpenRgbController(port: 1);

        Assert.Equal(GracefulExitRequest.NotSent, await controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task GracefulExit_freezes_frames_sent_after_it()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        await controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1), new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
        await controller.PushFrameAsync(0, new RgbColor[16]);
        await Task.Delay(200);

        Assert.DoesNotContain(OpenRgbProtocol.PacketId.RgbControllerUpdateLeds, daemon.Received);
        Assert.Equal(0, controller.PushFailureBurst);
    }

    [Fact]
    public async Task GracefulExit_waits_for_a_frame_mid_write_which_reaches_the_daemon_whole_and_before_the_request()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true) { ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());

        // Large enough that the socket buffers cannot take it while the daemon reads nothing: the write parks mid-frame.
        var frame = new RgbColor[6_000_000];
        var push = controller.PushFrameAsync(0, frame);
        // The frame is counted inside the send lock, so once it is counted the write holds the lock and, with the
        // daemon reading nothing, cannot finish.
        var counted = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (controller.UnackedFrameCount == 0 && DateTime.UtcNow < counted)
        {
            await Task.Delay(2);
        }
        Assert.Equal(1, controller.UnackedFrameCount);
        Assert.False(push.IsCompleted, "the frame write should be parked mid-write");

        var budgetTakenAfterTheWait = false;
        var budgetEvaluated = false;
        var exit = controller.RequestGracefulExitAsync(() =>
        {
            // Evaluated only once the frame write and the lock waits are behind it.
            budgetEvaluated = true;
            budgetTakenAfterTheWait = daemon.ReadGate!.Task.IsCompleted;
            return TimeSpan.FromSeconds(1);
        }, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        // The budget is taken right before the packet is written, after the send-lock barrier: while the frame still
        // holds the lock the request must not have got that far. Without the barrier it would within milliseconds.
        var barrierDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(300);
        while (!budgetEvaluated && DateTime.UtcNow < barrierDeadline)
        {
            await Task.Delay(5);
        }
        Assert.False(budgetEvaluated, "the request must not pass a frame that is half written");

        daemon.ReadGate!.SetResult();
        Assert.Equal(GracefulExitRequest.Drained, await exit);
        await push;

        Assert.Equal(new[] { OpenRgbProtocol.PacketId.RgbControllerUpdateLeds, OpenRgbProtocol.PacketId.NexusGracefulExit }, daemon.Received.ToArray());
        Assert.Equal(new[] { 4 + 2 + (frame.Length * 4) }, daemon.FrameBodySizes.ToArray());
        Assert.True(budgetTakenAfterTheWait, "the budget must be computed right before the packet is written");
    }

    [Fact]
    public async Task GracefulExit_refuses_every_other_request_afterwards_and_sends_the_request_once()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true);
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());
        var token = new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token;

        Assert.Equal(GracefulExitRequest.Drained, await controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1), token));
        Assert.Equal(GracefulExitRequest.Exiting, await controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1), token));
        Assert.False(await controller.RescanAsync(token));

        Assert.Equal(1, daemon.Received.Count(id => id == OpenRgbProtocol.PacketId.NexusGracefulExit));
        Assert.DoesNotContain(OpenRgbProtocol.PacketId.RequestRescanDevices, daemon.Received);
    }

    [Fact]
    public async Task GracefulExit_to_an_older_daemon_waits_for_the_frame_ACKs_before_reporting_unsupported()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true) { HoldFrameAcks = true, GracefulExitStatus = OpenRgbProtocol.StatusUnsupported };
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());
        await controller.PushFrameAsync(0, new RgbColor[16]);

        var exit = controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1), new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        await Task.Delay(300);
        Assert.False(exit.IsCompleted, "the old guarantee: no kill while a frame is still unacknowledged");

        await daemon.ReleaseHeldAcksAsync();

        Assert.Equal(GracefulExitRequest.Unsupported, await exit.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task GracefulExit_to_an_older_daemon_stops_waiting_for_ACKs_at_the_deadline()
    {
        await using var daemon = new FakeDaemon(answerHandshake: true, answerRequests: true) { HoldFrameAcks = true, GracefulExitStatus = OpenRgbProtocol.StatusUnsupported };
        await using var controller = new OpenRgbController(port: daemon.Port);
        Assert.True(await controller.TryConnectAsync());
        await controller.PushFrameAsync(0, new RgbColor[16]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        var elapsed = await TimeAsync(async () => Assert.Equal(GracefulExitRequest.Unsupported, await controller.RequestGracefulExitAsync(() => TimeSpan.FromSeconds(1), cts.Token)));

        Assert.True(elapsed < TimeSpan.FromMilliseconds(400) + Slack, $"request took {elapsed}");
    }
}
