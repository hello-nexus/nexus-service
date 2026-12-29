using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Xunit;

namespace Nexus.Service.Tests.Activity;

/// <summary>LyricsResolver against a loopback raw TCP stub, so no live LRCLIB request runs.</summary>
public sealed class LyricsResolverTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "nexus-lyrics-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_cacheDir, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static byte[] Http(int code, string reason, string body = "", string extraHeaders = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var header = Encoding.UTF8.GetBytes(
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\n{extraHeaders}Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        return header.Concat(bytes).ToArray();
    }

    private const string Synced = "[00:01.50]First line\\n[00:04.00]Second line\\n[ar:Someone]\\n";

    private static string Record(string synced = Synced, string plain = "First line\\nSecond line", bool instrumental = false, double duration = 200)
        => $"{{\"trackName\":\"Song\",\"artistName\":\"Artist\",\"albumName\":\"Album\",\"duration\":{duration},\"instrumental\":{(instrumental ? "true" : "false")},\"plainLyrics\":\"{plain}\",\"syncedLyrics\":\"{synced}\"}}";

    private sealed class Stub : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<string> _requests = new();
        public Func<string, byte[]> Respond { get; set; } = _ => Http(404, "Not Found", "{\"code\":404}");

        public Stub()
        {
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public IReadOnlyList<string> Requests { get { lock (_requests) return _requests.ToArray(); } }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buffer = new byte[8192];
                        var text = new StringBuilder();
                        while (!text.ToString().Contains("\r\n\r\n"))
                        {
                            var read = await stream.ReadAsync(buffer);
                            if (read == 0) break;
                            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
                        }
                        var request = text.ToString();
                        lock (_requests) _requests.Add(request);
                        await stream.WriteAsync(Respond(request.Split("\r\n")[0]));
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    private LyricsResolver NewResolver(Stub stub, TimeSpan? failureTtl = null, Func<bool>? allowed = null)
        => new(new SingleClientFactory(), stub.BaseUrl, _cacheDir, failureTtl ?? TimeSpan.FromMinutes(5), TimeSpan.Zero, allowed);

    private static MediaSong Song(string title = "Song", string artist = "Artist", string album = "Album")
        => new() { Title = title, Artist = artist, Album = album };

    [Fact]
    public void Parse_lrc_sorts_lines_and_skips_tags()
    {
        var lines = LyricsResolver.ParseLrc("[ar:Someone]\n[00:04.00]Second\r\n[00:01.5]First\n[01:02.25][00:10.00]Twice\nno stamp\n[xx:yy]bad");
        Assert.Equal(new long[] { 1500, 4000, 10_000, 62_250 }, lines.Select(l => l.TimeMs).ToArray());
        Assert.Equal(new[] { "First", "Second", "Twice", "Twice" }, lines.Select(l => l.Text).ToArray());
    }

    [Fact]
    public void Search_pick_prefers_synced_within_duration_tolerance()
    {
        var plainOnly = new LrclibRecord { Duration = 200, PlainLyrics = "a" };
        var syncedFar = new LrclibRecord { Duration = 210, SyncedLyrics = "[00:01.00]x" };
        var syncedNear = new LrclibRecord { Duration = 201.5, SyncedLyrics = "[00:01.00]y" };
        Assert.Same(syncedNear, LyricsResolver.PickSearchResult(new[] { plainOnly, syncedFar, syncedNear }, 200));
        Assert.Same(plainOnly, LyricsResolver.PickSearchResult(new[] { plainOnly, syncedFar }, 200));
        Assert.Null(LyricsResolver.PickSearchResult(new[] { syncedFar }, 200));
    }

    [Fact]
    public async Task Get_hit_returns_synced_lines_sends_only_song_fields_and_caches_on_disk()
    {
        using var stub = new Stub { Respond = line => line.Contains("/api/get?") ? Http(200, "OK", Record()) : Http(404, "Not Found") };

        var lyrics = await NewResolver(stub).GetLyricsAsync(Song(), 200_400);

        Assert.NotNull(lyrics);
        Assert.Equal(new long[] { 1500, 4000 }, lyrics!.Lines.Select(l => l.TimeMs).ToArray());
        var request = Assert.Single(stub.Requests);
        var line = request.Split("\r\n")[0];
        Assert.Equal("GET /api/get?artist_name=Artist&track_name=Song&album_name=Album&duration=200 HTTP/1.1", line);
        Assert.Contains("User-Agent: Nexus", request);

        // A fresh resolver (service restart) reads the disk cache without a request.
        var again = await NewResolver(stub).GetLyricsAsync(Song(), 200_400);
        Assert.Equal("Second line", again!.Lines[1].Text);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Get_miss_falls_back_to_search_then_negative_caches()
    {
        using var stub = new Stub
        {
            Respond = line => line.Contains("/api/search?") ? Http(200, "OK", $"[{Record(duration: 250)}]") : Http(404, "Not Found", "{\"code\":404}"),
        };
        var resolver = NewResolver(stub);

        Assert.Null(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Equal(2, stub.Requests.Count);
        Assert.StartsWith("GET /api/search?track_name=Song&artist_name=Artist ", stub.Requests[1]);

        Assert.Null(await NewResolver(stub).GetLyricsAsync(Song(), 200_000));
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task Search_fallback_drops_edition_decorations_from_the_title()
    {
        using var stub = new Stub
        {
            Respond = line => line.Contains("/api/search?track_name=Song&") ? Http(200, "OK", $"[{Record()}]") : Http(404, "Not Found", "{\"code\":404}"),
        };

        var lyrics = await NewResolver(stub).GetLyricsAsync(Song(title: "Song - 2011 Remaster", album: "Best Of"), 200_000);

        Assert.NotNull(lyrics);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task Instrumental_is_returned_as_such()
    {
        using var stub = new Stub { Respond = _ => Http(200, "OK", Record(synced: "", plain: "", instrumental: true)) };
        var lyrics = await NewResolver(stub).GetLyricsAsync(Song(), 200_000);
        Assert.True(lyrics!.Instrumental);
        Assert.Empty(lyrics.Lines);
    }

    [Fact]
    public async Task Upstream_failure_is_not_cached_on_disk_and_backs_off_in_memory()
    {
        using var stub = new Stub { Respond = _ => Http(500, "Server Error") };
        var resolver = NewResolver(stub);

        Assert.Null(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Null(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Single(stub.Requests);
        Assert.False(Directory.Exists(_cacheDir) && Directory.EnumerateFiles(_cacheDir).Any());
    }

    [Fact]
    public async Task Rate_limited_response_pauses_every_request()
    {
        using var stub = new Stub { Respond = _ => Http(429, "Too Many Requests", "", "Retry-After: 120\r\n") };
        var resolver = NewResolver(stub, failureTtl: TimeSpan.Zero);

        Assert.Null(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Null(await resolver.GetLyricsAsync(Song(title: "Other"), 200_000));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Turning_lyrics_off_before_the_request_runs_sends_nothing_and_leaves_no_backoff()
    {
        using var stub = new Stub { Respond = _ => Http(200, "OK", Record()) };
        var allowed = false;
        var resolver = NewResolver(stub, allowed: () => allowed);

        Assert.Null(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Empty(stub.Requests);

        allowed = true;
        Assert.NotNull(await resolver.GetLyricsAsync(Song(), 200_000));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Missing_artist_or_title_sends_nothing()
    {
        using var stub = new Stub();
        Assert.Null(await NewResolver(stub).GetLyricsAsync(Song(artist: " "), 200_000));
        Assert.Null(await NewResolver(stub).GetLyricsAsync(Song(title: ""), 200_000));
        Assert.Empty(stub.Requests);
    }
}
