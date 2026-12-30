using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Devices;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// Unplugging one bulk panel changes its own GET /panel/devices entry and no other: not a
/// kiosk, a tablet panel, a display-bound panel, another bulk panel or a non-bulk stream.
/// </summary>
public sealed class StreamedPanelListIsolationTests : IDisposable
{
    private readonly NexusAppFactory _factory = new();
    private readonly string _storePath = Path.Combine(
        Path.GetTempPath(), "nexus-isolation-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose()
    {
        _factory.Dispose();
        try { File.Delete(_storePath); } catch { }
    }

    [Fact]
    public async Task Removing_one_bulk_panel_leaves_every_other_list_entry_as_it_was()
    {
        using var lmk100 = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        using var coolerLcd = new BulkPanelHub(new SquareCoolerDriver());
        Assert.True(lmk100.Attach(new IdlePipe(), null));
        Assert.True(coolerLcd.Attach(new IdlePipe(), null));
        var cooler = new SessionOnlyDiscovery();

        using var app = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<StreamedPanelStore>();
            services.AddSingleton(new StreamedPanelStore(_storePath));
            services.RemoveAll<IStreamedPanelDiscovery>();
            services.AddSingleton<IStreamedPanelDiscovery>(new BulkPanelDiscovery(lmk100));
            services.AddSingleton<IStreamedPanelDiscovery>(new BulkPanelDiscovery(coolerLcd));
            services.AddSingleton<IStreamedPanelDiscovery>(cooler);
        }));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", app.Services.GetRequiredService<TokenService>().Token);
        var gate = app.Services.GetRequiredService<DeviceControlGate>();
        foreach (var id in new[] { lmk100.Driver.HandlerId, coolerLcd.Driver.HandlerId, cooler.HandlerId })
        {
            gate.SetEnabled(id, true);
        }

        var registry = app.Services.GetRequiredService<PanelDeviceRegistry>();
        var y70 = registry.Allocate("Y70", new PanelDeviceCapabilities { Surface = PanelSurfaces.Y70, CssWidth = 1100, CssHeight = 3840 }).Id;
        var q60 = registry.Allocate("Q60", new PanelDeviceCapabilities { Surface = PanelSurfaces.Q60, CssWidth = 1280, CssHeight = 480 }).Id;
        var meridian = registry.AllocateForDisplay("meridian-display", "Meridian",
            new PanelDeviceCapabilities { Family = KnownPanelDisplays.MeridianFamily, Surface = PanelSurfaces.LcdWide, CssWidth = 1920, CssHeight = 480 }).Record.Id;

        var coordinator = app.Services.GetRequiredService<StreamedPanelCoordinator>();
        coordinator.TickOnce();
        try
        {
            var streams = coordinator.GetAssignments().Assignments
                .ToDictionary(a => registry.Get(a.PanelDeviceId)!.Capabilities!.Family!, a => a.PanelDeviceId);
            var lmkId = streams[lmk100.Driver.HandlerId];
            var others = new[] { y70, q60, meridian, streams[coolerLcd.Driver.HandlerId], streams[cooler.HandlerId] };

            var before = await ListAsync(client);
            Assert.True(Streamed(before[lmkId]));
            Assert.True(Streamed(before[streams[coolerLcd.Driver.HandlerId]]));
            Assert.True(Streamed(before[streams[cooler.HandlerId]]));
            Assert.False(Streamed(before[y70]));
            Assert.False(Streamed(before[q60]));
            Assert.False(Streamed(before[meridian]));

            lmk100.SetRemoved(true);
            lmk100.Detach();
            coordinator.TickOnce();

            var unplugged = await ListAsync(client);
            Assert.False(Streamed(unplugged[lmkId]));
            Assert.Equal(before.Keys.Order(), unplugged.Keys.Order());
            foreach (var id in others)
            {
                Assert.Equal(before[id], unplugged[id]);
            }

            Assert.True(lmk100.Attach(new IdlePipe(), null));
            coordinator.TickOnce();

            var replugged = await ListAsync(client);
            Assert.True(Streamed(replugged[lmkId]));
            foreach (var id in others)
            {
                Assert.Equal(before[id], replugged[id]);
            }
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Only_bulk_panels_can_be_unlisted_while_their_session_is_open()
    {
        var aware = typeof(IStreamedPanelDiscovery).Assembly.GetTypes()
            .Where(t => !t.IsInterface && typeof(IConnectionAwareDiscovery).IsAssignableFrom(t));

        Assert.Equal(new[] { typeof(BulkPanelDiscovery) }, aware);
    }

    [Fact]
    public void No_zmatrices_model_claims_the_meridian_digitizer_id()
    {
        var models = new[] { ZMatricesModel.GlacierMatrix, ZMatricesModel.MaxE87, ZMatricesModel.Lmk100, ZMatricesModel.Arc };

        Assert.DoesNotContain(models, m => m.VendorId == 0x3402 && m.ProductId == 0x0C09);
    }

    private static async Task<Dictionary<string, string>> ListAsync(System.Net.Http.HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/panel/devices"));
        return document.RootElement.GetProperty("devices").EnumerateArray()
            .ToDictionary(d => d.GetProperty("id").GetString()!, d => d.GetRawText());
    }

    private static bool Streamed(string entry)
    {
        using var document = JsonDocument.Parse(entry);
        return document.RootElement.TryGetProperty("streamed", out var value) && value.ValueKind == JsonValueKind.True;
    }

    private sealed class IdlePipe : IBulkUsbPipe
    {
        public bool Write(ReadOnlySpan<byte> data) => true;
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => true;
        public int Read(Span<byte> buffer, int timeoutMs)
        {
            Thread.Sleep(Math.Min(timeoutMs, 5));
            return 0;
        }
        public void Dispose() { }
    }

    /// <summary>A bulk cooler LCD on another surface, so it holds its own panel record.</summary>
    private sealed class SquareCoolerDriver : IBulkPanelDriver
    {
        public string HandlerId => "square-cooler";
        public string Name => "Square cooler LCD";
        public int VendorId => 0x1234;
        public IReadOnlyList<int> ProductIds { get; } = new[] { 0x5678 };
        public string Surface => PanelSurfaces.LcdSquare;
        public int Fps => 30;
        public byte WritePipeId => 0x01;
        public byte ReadPipeId => 0x81;
        public bool NeedsHidChannel => false;
        public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid) => (480, 480);
        public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra) => true;
        public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid) { }
    }

    /// <summary>A cooler LCD transport that reports no connection state, as Kraken, D213 and the rest do.</summary>
    private sealed class SessionOnlyDiscovery : IStreamedPanelDiscovery
    {
        public string HandlerId => "session-only-lcd";

        public IReadOnlyList<StreamedPanelDeviceInfo> Discover() => new[]
        {
            new StreamedPanelDeviceInfo
            {
                Serial = "session-only",
                Profile = new StreamedPanelProfile
                {
                    Kind = HandlerId,
                    Family = HandlerId,
                    DisplayName = "Cooler LCD",
                    Surface = PanelSurfaces.LcdRound,
                    CssWidth = 640,
                    CssHeight = 640,
                },
            },
        };

        public IStreamedPanelTransport CreateTransport(StreamedPanelDeviceInfo info) => new Transport(info.Serial);

        private sealed class Transport : IStreamedPanelTransport
        {
            public Transport(string serial) => Serial = serial;
            public bool IsOpen { get; private set; }
            public string Serial { get; }
            public void Open() => IsOpen = true;
            public void StartPlayer() { }
            public void Write(ReadOnlySpan<byte> annexBAccessUnit) { }
            public void Dispose() => IsOpen = false;
        }
    }
}
