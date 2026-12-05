using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public class MediaActionsTests
{
    private sealed class FakeMedia : IMediaProvider
    {
        // The art cache is process-wide and keyed by source, so each test gets its own source name.
        public readonly string Source = "Player-" + Guid.NewGuid().ToString("N")[..8];
        public Dictionary<string, MediaSession> Sessions = new();
        public int ArtReads;
        public byte[] Art = PngBytes();

        public FakeMedia()
        {
            Sessions[Source] = new MediaSession { SourceAppName = Source, IsFocused = true, Song = new MediaSong { Title = "T" } };
        }

        public static byte[] PngBytes() => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        public (string Source, long Ms)? Sought;
        public IReadOnlyDictionary<string, MediaSession> GetSessions() => Sessions;
        public void Control(string source, string action) { }
        public void Seek(string source, long positionMs) => Sought = (source, positionMs);
        public byte[] GetAlbumArt(string source) { ArtReads++; return Art; }
    }

    private readonly FakeMedia _media = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public MediaActionsTests()
    {
        MediaActions.RegisterAll(_registry);
        _services = new ServiceCollection().AddSingleton<IMediaProvider>(_media).BuildServiceProvider();
    }

    [Fact]
    public async Task Now_playing_carries_the_art_as_a_data_url_beside_the_session_fields()
    {
        var result = await Call(_registry, _services, "media.nowPlaying");

        Assert.Equal(_media.Source, result!.Value.GetProperty("sourceAppName").GetString());
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(_media.Art), result.Value.GetProperty("albumArt").GetString());
    }

    [Fact]
    public async Task Now_playing_art_is_null_when_the_player_has_none_or_it_is_oversized()
    {
        _media.Art = Array.Empty<byte>();
        var none = await Call(_registry, _services, "media.nowPlaying");
        _media.Sessions[_media.Source].Song.Title = "Other";
        _media.Art = new byte[1024 * 1024 + 1];
        var big = await Call(_registry, _services, "media.nowPlaying");

        Assert.Equal(System.Text.Json.JsonValueKind.Null, none!.Value.GetProperty("albumArt").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, big!.Value.GetProperty("albumArt").ValueKind);
    }

    [Fact]
    public async Task Now_playing_labels_jpeg_art_by_its_magic_bytes()
    {
        _media.Art = new byte[] { 0xFF, 0xD8, 0xFF, 1 };

        var result = await Call(_registry, _services, "media.nowPlaying");

        Assert.StartsWith("data:image/jpeg;base64,", result!.Value.GetProperty("albumArt").GetString());
    }

    [Theory]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1 }, "image/gif")]
    [InlineData(new byte[] { 0x42, 0x4D, 1, 2 }, "image/bmp")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50, 9 }, "image/webp")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x41, 0x56, 0x45, 9 }, null)]
    [InlineData(new byte[] { 0x3C, 0x73, 0x76, 0x67 }, null)]
    [InlineData(new byte[] { 0x89, 0x50, 1 }, null)]
    public void Image_type_comes_from_the_magic_bytes(byte[] bytes, string? mime)
    {
        Assert.Equal(mime, MediaActions.ImageMime(bytes));
    }

    [Fact]
    public async Task Now_playing_art_is_null_when_the_bytes_are_not_a_known_image()
    {
        _media.Art = new byte[] { 1, 2, 3, 4 };

        var result = await Call(_registry, _services, "media.nowPlaying");

        Assert.Equal(System.Text.Json.JsonValueKind.Null, result!.Value.GetProperty("albumArt").ValueKind);
    }

    [Fact]
    public async Task Art_is_fetched_once_per_track_however_often_now_playing_is_read()
    {
        for (var i = 0; i < 5; i++)
        {
            await Call(_registry, _services, "media.nowPlaying");
        }

        Assert.Equal(1, _media.ArtReads);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("artVersion")]
    public async Task A_new_track_or_a_new_art_version_fetches_the_art_again(string change)
    {
        await Call(_registry, _services, "media.nowPlaying");
        var session = _media.Sessions[_media.Source];
        if (change == "title")
        {
            session.Song.Title = "Other";
        }
        else
        {
            session.Song.ArtVersion = 7;
        }
        _media.Art = new byte[] { 0xFF, 0xD8, 0xFF, 2 };

        var result = await Call(_registry, _services, "media.nowPlaying");

        Assert.Equal(2, _media.ArtReads);
        Assert.StartsWith("data:image/jpeg;base64,", result!.Value.GetProperty("albumArt").GetString());
    }

    [Fact]
    public async Task A_track_with_no_art_yet_is_not_asked_again_on_every_read()
    {
        _media.Art = Array.Empty<byte>();

        await Call(_registry, _services, "media.nowPlaying");
        await Call(_registry, _services, "media.nowPlaying");

        Assert.Equal(1, _media.ArtReads);
    }

    [Fact]
    public async Task Seek_goes_to_the_focused_session_by_default()
    {
        var result = await Call(_registry, _services, "media.seek", "{\"positionMs\":42000}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal((_media.Source, 42000L), _media.Sought);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"positionMs\":-1}")]
    [InlineData("{\"positionMs\":\"5\"}")]
    [InlineData("{\"positionMs\":1000000001}")]
    public async Task Seek_rejects_a_position_outside_the_route_limits(string args)
    {
        var result = await Call(_registry, _services, "media.seek", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Null(_media.Sought);
    }

    [Fact]
    public async Task Seek_with_an_unknown_source_or_no_media_is_an_error()
    {
        var unknown = await Call(_registry, _services, "media.seek", "{\"positionMs\":1,\"source\":\"Nope\"}");
        _media.Sessions.Clear();
        var none = await Call(_registry, _services, "media.seek", "{\"positionMs\":1}");

        Assert.Equal("unknown source", unknown!.Value.GetProperty("message").GetString());
        Assert.Equal("no active media", none!.Value.GetProperty("message").GetString());
        Assert.Null(_media.Sought);
    }
}
