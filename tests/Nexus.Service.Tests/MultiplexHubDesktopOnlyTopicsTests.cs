using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests;

/// <summary>
/// The pending pair-request frame carries the request id and SAS the host uses
/// to approve a NEW device. A phone-session socket (LAN, relay, or direct) must
/// never receive it; a desktop socket must.
/// </summary>
[Collection("SmartLiveConsumers")]
public sealed class MultiplexHubDesktopOnlyTopicsTests
{
    [Fact]
    public async Task Phone_session_socket_cannot_subscribe_to_the_pair_request_topic()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var phone = new ScriptedWebSocket("{\"sub\":[\"" + PanelTopics.PairCodeRequest + "\",\"volume\"]}");

        var loop = hub.HandleClientAsync(phone, "sess-phone", MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers("volume"), TimeSpan.FromSeconds(5),
            "the phone's ordinary subscription never registered");

        Assert.False(hub.TopicHasSubscribers(PanelTopics.PairCodeRequest));

        cts.Cancel();
        phone.Unblock();
        await loop;
    }

    [Fact]
    public async Task Phone_session_socket_cannot_subscribe_to_the_clipboard_history_topic()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var phone = new ScriptedWebSocket("{\"sub\":[\"" + PanelTopics.ClipboardHistory + "\",\"volume\"]}");

        var loop = hub.HandleClientAsync(phone, "sess-phone", MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers("volume"), TimeSpan.FromSeconds(5),
            "the phone's ordinary subscription never registered");

        Assert.False(hub.TopicHasSubscribers(PanelTopics.ClipboardHistory));

        cts.Cancel();
        phone.Unblock();
        await loop;
    }

    [Fact]
    public async Task Desktop_socket_can_subscribe_to_the_clipboard_history_topic()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var desktop = new ScriptedWebSocket("{\"sub\":[\"" + PanelTopics.ClipboardHistory + "\"]}");

        var loop = hub.HandleClientAsync(desktop, phoneSessionId: null, MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers(PanelTopics.ClipboardHistory), TimeSpan.FromSeconds(5),
            "the desktop subscription never registered");

        cts.Cancel();
        desktop.Unblock();
        await loop;
    }

    [Fact]
    public async Task Phone_session_socket_can_subscribe_to_the_app_data_topics_including_reset()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var phone = new ScriptedWebSocket("{\"sub\":[\"" + AppDataTopics.ResetTopic + "\",\"" + AppDataTopics.TopicFor("com.test.app", "save") + "\"]}");

        var loop = hub.HandleClientAsync(phone, "sess-phone", MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers(AppDataTopics.ResetTopic), TimeSpan.FromSeconds(5),
            "the reset subscription never registered");

        Assert.True(hub.TopicHasSubscribers(AppDataTopics.TopicFor("com.test.app", "save")));

        cts.Cancel();
        phone.Unblock();
        await loop;
    }

    [Fact]
    public async Task A_monitoring_subscriber_is_a_live_smart_consumer_until_it_leaves()
    {
        Nexus.Service.Sensors.SmartLiveConsumers.Forget();
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var dash = new ScriptedWebSocket("{\"sub\":[\"monitoring\"]}");
        Assert.False(Nexus.Service.Sensors.SmartLiveConsumers.Any(hub));

        var loop = hub.HandleClientAsync(dash, "sess-dash", MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers("monitoring"), TimeSpan.FromSeconds(5), "the subscription never registered");
        Assert.True(Nexus.Service.Sensors.SmartLiveConsumers.Any(hub));

        dash.Unblock();
        await loop;
        Assert.False(Nexus.Service.Sensors.SmartLiveConsumers.Any(hub));
    }

    [Fact]
    public async Task A_smart_poll_ping_subscriber_is_not_a_live_smart_consumer()
    {
        Nexus.Service.Sensors.SmartLiveConsumers.Forget();
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var settings = new ScriptedWebSocket("{\"sub\":[\"" + PanelTopics.SmartPoll + "\"]}");

        var loop = hub.HandleClientAsync(settings, "sess-settings", MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers(PanelTopics.SmartPoll), TimeSpan.FromSeconds(5), "the subscription never registered");

        Assert.False(Nexus.Service.Sensors.SmartLiveConsumers.Any(hub));

        settings.Unblock();
        await loop;
    }

    [Fact]
    public async Task Desktop_socket_can_subscribe_to_the_pair_request_topic()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var desktop = new ScriptedWebSocket("{\"sub\":[\"" + PanelTopics.PairCodeRequest + "\"]}");

        var loop = hub.HandleClientAsync(desktop, phoneSessionId: null, MultiplexHub.ClientTransport.Lan, cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers(PanelTopics.PairCodeRequest), TimeSpan.FromSeconds(5),
            "the desktop subscription never registered");

        cts.Cancel();
        desktop.Unblock();
        await loop;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string failure)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new Xunit.Sdk.XunitException(failure);
            await Task.Delay(10);
        }
    }

    /// <summary>Delivers one text message, then blocks in ReceiveAsync until cancelled or unblocked.</summary>
    private sealed class ScriptedWebSocket : WebSocket
    {
        private readonly byte[] _message;
        private bool _delivered;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;

        public ScriptedWebSocket(string message) => _message = Encoding.UTF8.GetBytes(message);

        public void Unblock() => _release.TrySetResult();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_delivered)
            {
                _delivered = true;
                _message.CopyTo(buffer.Array!, buffer.Offset);
                return new WebSocketReceiveResult(_message.Length, WebSocketMessageType.Text, endOfMessage: true);
            }
            using var reg = cancellationToken.Register(() => _release.TrySetResult());
            await _release.Task;
            _state = WebSocketState.Closed;
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true, WebSocketCloseStatus.NormalClosure, "done");
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
    }
}
