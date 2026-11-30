using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests.Integration;

/// <summary>A Lian Li square LCD's panel Orientation through the real panel and TL screen routes.</summary>
public sealed class FanLcdHardwareRotationRoutesTests : IClassFixture<FanLcdHardwareRotationRoutesTests.Factory>
{
    public sealed class Factory : NexusAppFactory
    {
        public string StreamedPath { get; } = Path.Combine(Path.GetTempPath(), "fan-hw-rotation-" + Guid.NewGuid().ToString("N")[..8] + ".json");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<StreamedPanelStore>();
                services.AddSingleton(new StreamedPanelStore(StreamedPath));
            });
        }
    }

    private const string TlKey = "lianli-tl-lcd:S1";
    private readonly Factory _factory;

    public FanLcdHardwareRotationRoutesTests(Factory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private string SeedTlPanel(bool withStreamedRecord = true, int hardwareRotation = 0)
    {
        var id = _factory.Services.GetRequiredService<PanelDeviceRegistry>().Allocate("TL", new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.LcdRound,
            Family = JpegPanelModel.TlLcd.HandlerId,
            CssWidth = 400,
            CssHeight = 400,
        }).Id;
        var streamed = _factory.Services.GetRequiredService<StreamedPanelStore>();
        streamed.Save(withStreamedRecord
            ? new Dictionary<string, StreamedPanelRecord> { [TlKey] = new StreamedPanelRecord { PanelDeviceId = id, MultiInstance = true } }
            : new Dictionary<string, StreamedPanelRecord>());
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.Devices.TlLcdScreens["S1"] = new LianLiWirelessScreenSettings { NexusPanel = true, Rotation = (byte)hardwareRotation });
        return id;
    }

    private byte StoredRotation() =>
        _factory.Services.GetRequiredService<IConfigStore>().Load().Devices.TlLcdScreens["S1"].Rotation;

    [Fact]
    public async Task A_panel_patch_writes_the_screen_rotation_and_every_read_reports_the_degrees()
    {
        var id = SeedTlPanel();
        var client = Client();

        var res = await client.PostAsJsonAsync($"/panel/devices/{id}", new { rotation = 90 });
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, StoredRotation());
        Assert.Equal(90, body.GetProperty("rotation").GetInt32());
        var read = await client.GetFromJsonAsync<JsonElement>($"/panel/devices/{id}");
        Assert.Equal(90, read.GetProperty("rotation").GetInt32());
        Assert.Null(_factory.Services.GetRequiredService<IConfigStore>().Load().PanelDevices[id].Rotation);

        // Set from the device page side: the panel record reports it with no panel write.
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.Devices.TlLcdScreens["S1"].Rotation = 3);
        var again = await client.GetFromJsonAsync<JsonElement>($"/panel/devices/{id}");
        Assert.Equal(270, again.GetProperty("rotation").GetInt32());
    }

    [Fact]
    public async Task A_panel_patch_for_a_screen_that_is_not_known_is_refused_with_409()
    {
        var id = SeedTlPanel(withStreamedRecord: false);

        var res = await Client().PostAsJsonAsync($"/panel/devices/{id}", new { rotation = 90 });

        Assert.Equal(System.Net.HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(0, StoredRotation());
    }

    [Fact]
    public async Task An_unsupported_rotation_is_still_a_400()
    {
        var id = SeedTlPanel();

        var res = await Client().PostAsJsonAsync($"/panel/devices/{id}", new { rotation = 45 });

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Reset_hardware_sets_the_screen_rotation_to_zero()
    {
        var id = SeedTlPanel(hardwareRotation: 2);

        var res = await Client().PostAsync($"/panel/devices/{id}/reset-hardware", null);

        Assert.True(res.IsSuccessStatusCode);
        Assert.Equal(0, StoredRotation());
    }

    [Fact]
    public async Task A_rotation_write_on_the_tl_screen_route_broadcasts_the_panel_device_change()
    {
        var id = SeedTlPanel();
        var hub = _factory.Services.GetRequiredService<MultiplexHub>();
        using var cts = new CancellationTokenSource();
        var socket = new RecordingSocket("{\"sub\":[\"" + PanelTopics.PanelDevice + "\"]}");
        var loop = hub.HandleClientAsync(socket, null, MultiplexHub.ClientTransport.Lan, cts.Token);
        for (var i = 0; i < 100 && !hub.TopicHasSubscribers(PanelTopics.PanelDevice); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(hub.TopicHasSubscribers(PanelTopics.PanelDevice));

        await Client().PostAsJsonAsync("/devices/lianli-tl/screen/settings", new { serial = "S1", rotation = 2 });

        for (var i = 0; i < 100 && !socket.Sent.Any(m => m.Contains(id, StringComparison.Ordinal)); i++)
        {
            await Task.Delay(50);
        }
        Assert.Contains(socket.Sent, m => m.Contains(id, StringComparison.Ordinal));
        Assert.Equal(2, StoredRotation());

        cts.Cancel();
        socket.Unblock();
        await loop;
    }

    private sealed class RecordingSocket : WebSocket
    {
        private readonly byte[] _message;
        private bool _delivered;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        private readonly List<string> _sent = new();

        public RecordingSocket(string message) => _message = Encoding.UTF8.GetBytes(message);

        public string[] Sent { get { lock (_sent) { return _sent.ToArray(); } } }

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
        {
            lock (_sent) { _sent.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)); }
            return Task.CompletedTask;
        }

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
