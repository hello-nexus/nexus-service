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
        public Dictionary<string, MediaSession> Sessions = new()
        {
            ["Player"] = new MediaSession { SourceAppName = "Player", IsFocused = true, Song = new MediaSong { Title = "T" } },
        };
        public byte[] Art = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        public (string Source, long Ms)? Sought;
        public IReadOnlyDictionary<string, MediaSession> GetSessions() => Sessions;
        public void Control(string source, string action) { }
        public void Seek(string source, long positionMs) => Sought = (source, positionMs);
        public byte[] GetAlbumArt(string source) => Art;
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

        Assert.Equal("Player", result!.Value.GetProperty("sourceAppName").GetString());
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(_media.Art), result.Value.GetProperty("albumArt").GetString());
    }

    [Fact]
    public async Task Now_playing_art_is_null_when_the_player_has_none_or_it_is_oversized()
    {
        _media.Art = Array.Empty<byte>();
        var none = await Call(_registry, _services, "media.nowPlaying");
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

    [Fact]
    public async Task Seek_goes_to_the_focused_session_by_default()
    {
        var result = await Call(_registry, _services, "media.seek", "{\"positionMs\":42000}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(("Player", 42000L), _media.Sought);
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
