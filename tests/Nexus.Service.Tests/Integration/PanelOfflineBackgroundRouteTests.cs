using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// The route a Q-series panel polls to learn which background to keep for
/// when it cannot reach the service: the selected media's hash and file path,
/// or nothing, which makes the panel drop its copy.
/// </summary>
public sealed class PanelOfflineBackgroundRouteTests : IDisposable
{
    private const string AssetId = "test-asset";

    private static readonly byte[] MediaBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

    private readonly NexusAppFactory _baseFactory;
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _tempDir;
    private readonly PanelBgLibrary _library;
    private readonly PanelDeviceRegistry _registry;
    private readonly string _deviceId;

    public PanelOfflineBackgroundRouteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-offlinebg-itest-" + Guid.NewGuid().ToString("N")[..8]);
        _library = new PanelBgLibrary(Path.Combine(_tempDir, "panel-bg"));

        _baseFactory = new NexusAppFactory();
        _factory = _baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<PanelBgLibrary>();
                services.AddSingleton(_library);
            }));
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);

        _registry = _factory.Services.GetRequiredService<PanelDeviceRegistry>();
        _deviceId = _registry.Allocate("Q-series LCD", new PanelDeviceCapabilities { Surface = "q60" }).Id;
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _baseFactory.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private string Url => $"/panel/devices/{_deviceId}/offline-background";

    private void AddAsset(string id, string ext, PanelBgItem item)
    {
        Directory.CreateDirectory(_library.GetItemDir(_deviceId, id));
        File.WriteAllBytes(_library.GetMediaPath(_deviceId, id, ext), MediaBytes);
        item.Id = id;
        _library.SaveMeta(_deviceId, item);
    }

    private void SelectMedia(string mode, string? mediaId) =>
        _registry.Patch(_deviceId, new PanelDevicePatch { BackgroundMode = mode, BackgroundMediaId = mediaId ?? "" });

    private async Task<PanelOfflineBackgroundResponse> GetAsync()
    {
        var res = await _client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync(AppJsonContext.Default.PanelOfflineBackgroundResponse);
        Assert.NotNull(body);
        return body!;
    }

    [Fact]
    public async Task Selected_video_is_described_with_its_hash_and_file_route()
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("media", AssetId);

        var body = await GetAsync();

        Assert.Equal(AssetId, body.MediaId);
        Assert.Equal("video", body.MediaKind);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(MediaBytes)), body.Sha256);
        Assert.Equal(MediaBytes.Length, body.Size);
        Assert.Equal($"/panel/devices/{_deviceId}/background-media/{AssetId}/file", body.Url);

        // The advertised route serves exactly the hashed bytes.
        Assert.Equal(MediaBytes, await _client.GetByteArrayAsync(body.Url));
    }

    [Theory]
    [InlineData("static", false, "image")]
    [InlineData("animated", true, "gif")]
    public async Task Image_kinds_follow_the_baked_file(string type, bool alpha, string kind)
    {
        var ext = type == "static" ? ".jpg" : ".gif";
        AddAsset(AssetId, ext, new PanelBgItem { Name = "pic", Type = type, Alpha = alpha });
        SelectMedia("media", AssetId);

        Assert.Equal(kind, (await GetAsync()).MediaKind);
    }

    [Fact]
    public async Task Nothing_when_the_background_is_not_media()
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("shader", AssetId);

        Assert.Null((await GetAsync()).MediaId);
    }

    [Fact]
    public async Task Nothing_when_the_selected_asset_is_gone()
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("media", AssetId);
        File.Delete(_library.GetMediaPath(_deviceId, AssetId, ".mp4"));

        Assert.Null((await GetAsync()).MediaId);
    }

    [Fact]
    public async Task Nothing_for_an_unknown_device()
    {
        var res = await _client.GetFromJsonAsync("/panel/devices/no-such-panel/offline-background",
            AppJsonContext.Default.PanelOfflineBackgroundResponse);

        Assert.Null(res!.MediaId);
    }

    [Fact]
    public async Task An_invalid_device_id_is_rejected()
    {
        var res = await _client.GetAsync("/panel/devices/bad%20id/offline-background");

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Nothing_when_the_setting_is_off()
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("media", AssetId);
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.QSeries.OfflineBackground = false);

        Assert.Null((await GetAsync()).MediaId);
    }

    [Fact]
    public async Task A_new_file_under_the_same_path_gets_a_new_hash()
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("media", AssetId);
        var first = (await GetAsync()).Sha256;

        var path = _library.GetMediaPath(_deviceId, AssetId, ".mp4");
        File.WriteAllBytes(path, MediaBytes.Reverse().Concat(new byte[] { 1 }).ToArray());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        Assert.NotEqual(first, (await GetAsync()).Sha256);
    }

    private static int HostOffsetMinutes() =>
        (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes;

    [Theory]
    [InlineData("12h", true)]
    [InlineData("24h", false)]
    public async Task Clock_format_and_host_offset_come_with_a_selected_background(string timeFormat, bool hour12)
    {
        AddAsset(AssetId, ".mp4", new PanelBgItem { Name = "clip.mp4", Type = "animated" });
        SelectMedia("media", AssetId);
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.Units.TimeFormat = timeFormat);

        var body = await GetAsync();

        Assert.Equal(AssetId, body.MediaId);
        Assert.Equal(hour12, body.Hour12);
        Assert.Equal(HostOffsetMinutes(), body.UtcOffsetMinutes);
    }

    [Fact]
    public async Task System_time_format_follows_the_host_pattern_or_is_left_to_the_panel()
    {
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.Units.TimeFormat = "system");

        var body = await GetAsync();

        if (OperatingSystem.IsWindows())
        {
            // The host pattern is read off-thread, so the answer is null until a read lands, then its value.
            Assert.True(body.Hour12 is null || body.Hour12 == TryxUserClockFormat.SystemUses12Hour());
        }
        else
        {
            Assert.Null(body.Hour12);
        }
        Assert.Equal(HostOffsetMinutes(), body.UtcOffsetMinutes);
    }

    [Fact]
    public async Task Clock_format_and_host_offset_come_without_a_media_background()
    {
        SelectMedia("shader", null);
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.Units.TimeFormat = "24h");

        var body = await GetAsync();

        Assert.Null(body.MediaId);
        Assert.False(body.Hour12);
        Assert.Equal(HostOffsetMinutes(), body.UtcOffsetMinutes);
    }

    [Fact]
    public async Task Clock_format_and_host_offset_come_with_the_setting_off()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s =>
        {
            s.QSeries.OfflineBackground = false;
            s.Units.TimeFormat = "12h";
        });

        var body = await GetAsync();

        Assert.Null(body.MediaId);
        Assert.True(body.Hour12);
        Assert.Equal(HostOffsetMinutes(), body.UtcOffsetMinutes);
    }

    [Fact]
    public async Task Display_settings_round_trip_the_offline_background_switch()
    {
        var get = await _client.GetFromJsonAsync("/qseries/display", AppJsonContext.Default.QSeriesDisplayParams);
        Assert.True(get!.OfflineBackground);

        var post = await _client.PostAsJsonAsync("/qseries/display",
            new Models.Peripherals.QSeries.QSeriesDisplayParams { OfflineBackground = false },
            AppJsonContext.Default.QSeriesDisplayParams);
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        get = await _client.GetFromJsonAsync("/qseries/display", AppJsonContext.Default.QSeriesDisplayParams);
        Assert.False(get!.OfflineBackground);
    }
}
