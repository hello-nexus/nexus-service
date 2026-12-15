using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests;

public sealed class SupportTopicAllowlistTests
{
    [Theory]
    [InlineData("summary")]
    [InlineData("cpu")]
    [InlineData("gpu")]
    [InlineData("memory")]
    [InlineData("storage")]
    [InlineData("motherboard")]
    [InlineData("extras")]
    [InlineData("cooling-curves")]
    [InlineData("cooling-realtime")]
    [InlineData(PanelTopics.Cooling)]
    [InlineData(PanelTopics.CoolingWarnings)]
    [InlineData(PanelTopics.Lighting)]
    [InlineData(PanelTopics.Displays)]
    [InlineData(PanelTopics.SensorAlerts)]
    [InlineData(PanelTopics.MonitoringHistoryTail)]
    [InlineData("devices")]
    public void Allowlist_permits_view_safe_topics(string topic)
    {
        Assert.True(SupportTopicAllowlist.IsAllowed(topic));
        Assert.True(SupportTopicAllowlist.IsAllowed(topic.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("monitoring")]
    [InlineData("processes")]
    [InlineData("gpu-processes")]
    [InlineData("network")]
    [InlineData("screentime")]
    [InlineData("fps")]
    [InlineData(PanelTopics.Volume)]
    [InlineData(PanelTopics.Media)]
    [InlineData(PanelTopics.AudioMixer)]
    [InlineData(PanelTopics.Audio)]
    [InlineData(PanelTopics.Gallery)]
    [InlineData(PanelTopics.MediaLibrary)]
    [InlineData(PanelTopics.DesktopWallpaper)]
    [InlineData(PanelTopics.Calendar)]
    [InlineData(PanelTopics.Reminders)]
    [InlineData(PanelTopics.Focus)]
    [InlineData(PanelTopics.Transfer)]
    [InlineData(PanelTopics.PairCodeRequest)]
    [InlineData(PanelTopics.PairQrRefresh)]
    [InlineData(PanelTopics.CloudAccounts)]
    [InlineData(PanelTopics.Update)]
    [InlineData(PanelTopics.Hotkeys)]
    [InlineData(PanelTopics.Deck)]
    [InlineData(PanelTopics.StreamDeck)]
    [InlineData(PanelTopics.HomeAssistant)]
    [InlineData(PanelTopics.AiAssistant)]
    [InlineData(PanelTopics.MonitoringPrivacy)]
    [InlineData(PanelTopics.MonitoringEvents)]
    [InlineData(PanelTopics.LoadProblems)]
    [InlineData("conflicts")]
    [InlineData("app-data:com.test.app:save")]
    [InlineData("twitch/chat/somechannel")]
    [InlineData("unknown-future-topic")]
    [InlineData("")]
    public void Allowlist_denies_sensitive_and_unknown_topics_by_default(string topic)
    {
        Assert.False(SupportTopicAllowlist.IsAllowed(topic));
    }

    [Fact]
    public async Task Support_socket_subscribes_only_to_allowlisted_topics_and_is_isolated_from_phone_sessions()
    {
        var hub = new MultiplexHub();
        using var cts = new CancellationTokenSource();
        var subPayload = "{\"sub\":[\"cpu\",\"cooling-realtime\",\"monitoring\",\"processes\",\"gpu-processes\",\"network\",\"screentime\",\""
            + PanelTopics.PairCodeRequest + "\",\"" + PanelTopics.Hotkeys + "\",\"unknown-topic\"]}";
        var supportSocket = new ScriptedWebSocket(subPayload);

        var loop = hub.HandleSupportClientAsync(supportSocket, "support-sess-1", cts.Token);
        await WaitUntilAsync(() => hub.TopicHasSubscribers("cpu") && hub.TopicHasSubscribers("cooling-realtime"),
            TimeSpan.FromSeconds(5),
            "allowlisted support subscriptions never registered");

        Assert.False(hub.TopicHasSubscribers("monitoring"));
        Assert.False(hub.TopicHasSubscribers("processes"));
        Assert.False(hub.TopicHasSubscribers("gpu-processes"));
        Assert.False(hub.TopicHasSubscribers("network"));
        Assert.False(hub.TopicHasSubscribers("screentime"));
        Assert.False(hub.TopicHasSubscribers(PanelTopics.PairCodeRequest));
        Assert.False(hub.TopicHasSubscribers(PanelTopics.Hotkeys));
        Assert.False(hub.TopicHasSubscribers("unknown-topic"));

        // Support client must not appear as a phone session or be closed by phone killswitch.
        Assert.Null(hub.GetConnectedTransport("support-sess-1"));
        await hub.KickAllPhoneAsync();
        Assert.True(hub.TopicHasSubscribers("cpu"));

        // Kicking the support session closes it cleanly.
        await hub.KickSupportSessionAsync("support-sess-1");
        supportSocket.Unblock();
        await loop;
        Assert.False(hub.TopicHasSubscribers("cpu"));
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
            _release.TrySetResult();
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
        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _release.TrySetResult();
        }
        public override void Dispose() { }
    }
}
