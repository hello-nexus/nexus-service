using System.Buffers.Binary;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>Host-kept DPI stages: wire bytes, validation, persistence and the push after detection.</summary>
public class MouseDpiStageTests
{
    private static readonly DpiStage[] Defaults =
    {
        new(1000, 0, 255, 255), new(2000, 0, 255, 255), new(4000, 0, 255, 255),
    };

    private static OpenRgbDpiInfo Info(bool needed = true, int max = 6, int step = 1) =>
        new(needed, false, max, 100, 18000, step, 0, Array.Empty<DpiStage>(), Defaults, Array.Empty<DpiStage>());

    private sealed class FakeTransport : IOpenRgbDpiTransport
    {
        public int ConnectionGeneration { get; set; } = 1;
        public OpenRgbDpiInfoResult InfoResult { get; set; } = new(OpenRgbDpiOutcome.Ok, Info());
        public OpenRgbDpiOutcome SetOutcome { get; set; } = OpenRgbDpiOutcome.Ok;
        public List<(int Address, DpiStage[] Stages)> Sets { get; } = new();
        public int InfoCalls { get; private set; }
        public bool ThrowOnSet { get; set; }

        public Task<OpenRgbDpiInfoResult> GetDpiInfoAsync(int address, CancellationToken ct = default)
        {
            InfoCalls++;
            return Task.FromResult(InfoResult);
        }

        public Task<OpenRgbDpiOutcome> SetDpiStagesAsync(int address, IReadOnlyList<DpiStage> stages, CancellationToken ct = default)
        {
            if (ThrowOnSet)
            {
                throw new OperationCanceledException();
            }
            Sets.Add((address, stages.ToArray()));
            return Task.FromResult(SetOutcome);
        }
    }

    private static RgbDevice Mouse(int address = 3, string serial = "ABC") =>
        new() { Index = address, Address = address, Name = "Dark Core", Type = MouseDpiStageService.MouseType, Serial = serial };

    private static (MouseDpiStageService Service, FakeTransport Transport, InMemoryConfigStore Store, List<RgbDevice> Devices) Make()
    {
        var transport = new FakeTransport();
        var store = new InMemoryConfigStore();
        var devices = new List<RgbDevice> { Mouse() };
        return (new MouseDpiStageService(() => devices, store, transport), transport, store, devices);
    }

    [Fact]
    public void Packet_ids_are_the_agreed_extension_ids()
    {
        Assert.Equal(40004u, (uint)OpenRgbProtocol.PacketId.NexusDpiGetInfo);
        Assert.Equal(40005u, (uint)OpenRgbProtocol.PacketId.NexusDpiSetStages);
    }

    [Fact]
    public void Set_stages_body_is_version_count_and_eight_byte_entries()
    {
        var body = NexusDpiProtocol.BuildSetStagesBody(new[] { new DpiStage(800, 0x11, 0x22, 0x33), new DpiStage(18000, 0, 255, 0) });

        Assert.Equal(18, body.Length);
        Assert.Equal(new byte[] { 1, 2 }, body[..2]);
        Assert.Equal(800u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(2, 4)));
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0 }, body[6..10]);
        Assert.Equal(18000u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(10, 4)));
        Assert.Equal(new byte[] { 0, 255, 0, 0 }, body[14..18]);
    }

    [Fact]
    public void Info_reply_parses_limits_and_the_three_entry_lists()
    {
        var body = new List<byte> { 1, 0x03, 6, 1 };
        foreach (var v in new uint[] { 100, 18000, 1 })
        {
            body.AddRange(BitConverter.GetBytes(v));
        }
        body.AddRange(BitConverter.GetBytes(2));
        body.AddRange(new byte[] { 1, 1, 0, 0 });
        void Entry(uint dpi, byte r, byte g, byte b)
        {
            body.AddRange(BitConverter.GetBytes(dpi));
            body.AddRange(new[] { r, g, b, (byte)0 });
        }
        Entry(800, 1, 2, 3);
        Entry(1000, 0, 255, 255);
        Entry(1600, 9, 8, 7);

        Assert.True(NexusDpiProtocol.TryParseInfo(body.ToArray(), out var info));
        Assert.True(info.Needed);
        Assert.True(info.Active);
        Assert.Equal((6, 100, 18000, 1, 2), (info.MaxStages, info.MinDpi, info.MaxDpi, info.StepDpi, info.CurrentStage));
        Assert.Equal(new DpiStage(800, 1, 2, 3), Assert.Single(info.HostStages));
        Assert.Equal("#00ffff", Assert.Single(info.Defaults).ColorHex);
        Assert.Equal(1600, Assert.Single(info.OwnStages).Dpi);
    }

    [Fact]
    public void Info_reply_with_a_wrong_length_or_version_is_refused()
    {
        var body = new byte[24];
        body[0] = 1;
        body[3] = 1;
        Assert.False(NexusDpiProtocol.TryParseInfo(body, out _));
        body[3] = 0;
        Assert.True(NexusDpiProtocol.TryParseInfo(body, out _));
        body[0] = 2;
        Assert.False(NexusDpiProtocol.TryParseInfo(body, out _));
    }

    [Theory]
    [InlineData("#00ffff", true)]
    [InlineData("#00FFFF", true)]
    [InlineData("00ffff", false)]
    [InlineData("#00ff", false)]
    [InlineData("#00ffgg", false)]
    [InlineData(null, false)]
    public void Colors_are_hash_rrggbb(string? text, bool ok) =>
        Assert.Equal(ok, DpiStage.TryParseColor(text, out _, out _, out _));

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(18000, true)]
    [InlineData(18001, false)]
    public void Dpi_is_held_to_the_mouse_limits(int dpi, bool valid) =>
        Assert.Equal(valid, MouseDpiStageService.Validate(new[] { new DpiStage(dpi, 0, 0, 0) }, Info()) is null);

    [Fact]
    public void Dpi_off_the_step_grid_is_refused()
    {
        var info = Info(step: 50);

        Assert.NotNull(MouseDpiStageService.Validate(new[] { new DpiStage(125, 0, 0, 0) }, info));
        Assert.Null(MouseDpiStageService.Validate(new[] { new DpiStage(150, 0, 0, 0) }, info));
    }

    [Fact]
    public void Stage_count_is_one_to_the_maximum()
    {
        var seven = Enumerable.Range(0, 7).Select(_ => new DpiStage(800, 0, 0, 0)).ToArray();

        Assert.Equal("at least one stage is required", MouseDpiStageService.Validate(Array.Empty<DpiStage>(), Info()));
        Assert.Equal("at most 6 stages", MouseDpiStageService.Validate(seven, Info()));
        Assert.Null(MouseDpiStageService.Validate(seven.Take(6).ToArray(), Info()));
    }

    [Fact]
    public async Task Detection_pushes_the_defaults_when_nothing_is_stored()
    {
        var (service, transport, _, _) = Make();

        await service.SyncAsync(default);

        var set = Assert.Single(transport.Sets);
        Assert.Equal(3, set.Address);
        Assert.Equal(Defaults, set.Stages);
    }

    [Fact]
    public async Task Stored_stages_are_pushed_instead_of_the_defaults_and_survive_a_new_service()
    {
        var (service, transport, store, devices) = Make();
        var mine = new[] { new DpiStage(800, 255, 0, 0), new DpiStage(3200, 0, 0, 255) };

        var result = await service.SetAsync("openrgb-s-ABC", mine, default);
        Assert.Equal(MouseDpiOutcome.Ok, result.Outcome);
        Assert.True(result.State!.Custom);
        Assert.True(result.State.Applied);

        var restarted = new MouseDpiStageService(() => devices, store, transport);
        transport.Sets.Clear();
        await restarted.SyncAsync(default);

        Assert.Equal(mine, Assert.Single(transport.Sets).Stages);
    }

    [Fact]
    public async Task A_settled_mouse_is_not_probed_or_pushed_again_until_the_daemon_restarts()
    {
        var (service, transport, _, _) = Make();

        await service.SyncAsync(default);
        await service.SyncAsync(default);
        Assert.Single(transport.Sets);

        transport.ConnectionGeneration = 2;
        await service.SyncAsync(default);
        Assert.Equal(2, transport.Sets.Count);
    }

    [Fact]
    public async Task A_failed_push_is_retried_on_the_next_pass()
    {
        var (service, transport, _, _) = Make();
        transport.SetOutcome = OpenRgbDpiOutcome.Failed;

        await service.SyncAsync(default);
        transport.SetOutcome = OpenRgbDpiOutcome.Ok;
        await service.SyncAsync(default);
        await service.SyncAsync(default);

        Assert.Equal(2, transport.Sets.Count);
    }

    [Fact]
    public async Task A_mouse_with_stages_of_its_own_or_an_upstream_daemon_is_left_alone()
    {
        var (service, transport, _, _) = Make();
        transport.InfoResult = new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Ok, Info(needed: false));
        await service.SyncAsync(default);
        await service.SyncAsync(default);
        Assert.Empty(transport.Sets);
        Assert.Equal(1, transport.InfoCalls);

        var (service2, transport2, _, _) = Make();
        transport2.InfoResult = new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Unsupported, null);
        await service2.SyncAsync(default);
        Assert.Empty(transport2.Sets);

        var edit = await service.SetAsync("openrgb-s-ABC", Defaults, default);
        Assert.Equal(MouseDpiOutcome.NotEditable, edit.Outcome);
    }

    [Fact]
    public async Task Devices_that_are_not_mice_are_never_probed()
    {
        var (service, transport, _, devices) = Make();
        devices[0].Type = 5;

        await service.SyncAsync(default);

        Assert.Equal(0, transport.InfoCalls);
        Assert.Equal(MouseDpiOutcome.NotFound, (await service.GetAsync("openrgb-s-ABC", default)).Outcome);
    }

    [Fact]
    public async Task Set_rejects_an_invalid_list_without_storing_or_pushing()
    {
        var (service, transport, store, _) = Make();

        var result = await service.SetAsync("openrgb-s-ABC", new[] { new DpiStage(50, 0, 0, 0) }, default);

        Assert.Equal(MouseDpiOutcome.Invalid, result.Outcome);
        Assert.Contains("stage 1", result.Message);
        Assert.Empty(store.Load().Devices.OpenRgbMouseDpiStages);
        Assert.Empty(transport.Sets);
    }

    [Fact]
    public async Task Reset_removes_the_stored_list_and_pushes_the_defaults()
    {
        var (service, transport, store, _) = Make();
        await service.SetAsync("openrgb-s-ABC", new[] { new DpiStage(800, 255, 0, 0) }, default);

        var result = await service.SetAsync("openrgb-s-ABC", null, default);

        Assert.False(result.State!.Custom);
        Assert.Empty(store.Load().Devices.OpenRgbMouseDpiStages);
        Assert.Equal(Defaults, transport.Sets[^1].Stages);
    }

    [Fact]
    public async Task A_refused_push_is_saved_and_reported_as_not_applied()
    {
        var (service, transport, store, _) = Make();
        transport.SetOutcome = OpenRgbDpiOutcome.Failed;

        var result = await service.SetAsync("openrgb-s-ABC", new[] { new DpiStage(800, 255, 0, 0) }, default);

        Assert.Equal(MouseDpiOutcome.Ok, result.Outcome);
        Assert.False(result.State!.Applied);
        Assert.Single(store.Load().Devices.OpenRgbMouseDpiStages["openrgb-s-ABC"]);
    }

    [Fact]
    public async Task A_stored_list_the_limits_no_longer_accept_falls_back_to_the_defaults()
    {
        var (service, transport, store, _) = Make();
        store.Update(s => s.Devices.OpenRgbMouseDpiStages["openrgb-s-ABC"] = new() { new() { Dpi = 99999, Color = "#ffffff" } });

        await service.SyncAsync(default);

        Assert.Equal(Defaults, Assert.Single(transport.Sets).Stages);
    }

    [Fact]
    public async Task Get_on_a_mouse_without_host_dpi_is_ok_and_not_editable_while_put_is_refused()
    {
        var (service, transport, _, _) = Make();
        transport.InfoResult = new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Unsupported, null);

        var get = await service.GetAsync("openrgb-s-ABC", default);

        Assert.Equal(MouseDpiOutcome.Ok, get.Outcome);
        Assert.False(get.State!.Info.Needed);
        Assert.Empty(get.State.Stages);
        Assert.Empty(get.State.Info.Defaults);
        Assert.Equal(MouseDpiOutcome.NotEditable, (await service.SetAsync("openrgb-s-ABC", Defaults, default)).Outcome);
    }

    [Fact]
    public async Task A_cancelled_push_leaves_the_mouse_unsettled_so_the_worker_pushes_again()
    {
        var (service, transport, _, _) = Make();
        await service.SyncAsync(default);
        Assert.Single(transport.Sets);
        transport.ThrowOnSet = true;

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.SetAsync("openrgb-s-ABC", new[] { new DpiStage(800, 1, 2, 3) }, default));
        transport.ThrowOnSet = false;
        var pending = await service.SyncAsync(default);

        Assert.False(pending);
        Assert.Equal(new DpiStage(800, 1, 2, 3), transport.Sets[^1].Stages[0]);
    }

    [Fact]
    public async Task Sync_reports_a_mouse_it_could_not_push()
    {
        var (service, transport, _, _) = Make();
        transport.SetOutcome = OpenRgbDpiOutcome.Failed;

        Assert.True(await service.SyncAsync(default));
        transport.SetOutcome = OpenRgbDpiOutcome.Ok;
        Assert.False(await service.SyncAsync(default));
    }

    [Fact]
    public async Task An_invalidated_service_pushes_a_recreated_controller_again()
    {
        var (service, transport, _, _) = Make();
        await service.SyncAsync(default);
        await service.SyncAsync(default);
        Assert.Single(transport.Sets);

        service.Invalidate();
        await service.SyncAsync(default);

        Assert.Equal(2, transport.Sets.Count);
    }

    [Fact]
    public async Task A_different_device_at_the_same_address_is_pushed()
    {
        var (service, transport, _, devices) = Make();
        await service.SyncAsync(default);

        devices[0] = Mouse(address: 3, serial: "OTHER");
        await service.SyncAsync(default);

        Assert.Equal(2, transport.Sets.Count);
    }

    [Fact]
    public async Task A_failed_put_push_raises_the_retry_signal()
    {
        var (service, transport, _, _) = Make();
        var raised = 0;
        service.RetryNeeded += () => raised++;
        transport.SetOutcome = OpenRgbDpiOutcome.Failed;

        await service.SetAsync("openrgb-s-ABC", new[] { new DpiStage(800, 1, 2, 3) }, default);

        Assert.Equal(1, raised);
    }

    [Fact]
    public void Null_entries_and_bad_colors_inside_a_stored_list_are_dropped_on_load()
    {
        var json = "{\"devices\":{\"openRgbMouseDpiStages\":{\"a\":[null,{\"dpi\":800,\"color\":\"red\"}],\"b\":[null,{\"dpi\":900,\"color\":\"#ffffff\"}]}}}";
        var settings = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;

        Assert.False(settings.Devices.OpenRgbMouseDpiStages.ContainsKey("a"));
        Assert.Equal(900, Assert.Single(settings.Devices.OpenRgbMouseDpiStages["b"]).Dpi);
    }

    [Fact]
    public void Null_stage_collections_in_settings_are_normalized_on_load()
    {
        var json = "{\"devices\":{\"openRgbMouseDpiStages\":{\"a\":null,\"b\":[{\"dpi\":800,\"color\":\"#ffffff\"}]}}}";
        var settings = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;

        Assert.False(settings.Devices.OpenRgbMouseDpiStages.ContainsKey("a"));
        Assert.Single(settings.Devices.OpenRgbMouseDpiStages["b"]);
    }

    [Fact]
    public void ParseStages_rejects_null_stage_element_as_bad_request_error()
    {
        var body = System.Text.Json.JsonSerializer.Deserialize(
            "{\"stages\":[null]}",
            Nexus.Service.Serialization.AppJsonContext.Default.SetDpiStagesBody);

        var (stages, error) = Nexus.Service.Routes.DevicesRoutes.ParseStages(body);

        Assert.Null(stages);
        Assert.Equal("stage 1: stage is required", error);
    }
}
