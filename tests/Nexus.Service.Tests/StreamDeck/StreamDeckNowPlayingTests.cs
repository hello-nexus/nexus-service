using System;
using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Activity;
using Nexus.Service.Deck;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Activity;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Persistence;
using Nexus.Service.Rendering;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using SkiaSharp;
using Xunit;
using static Nexus.Service.Tests.StreamDeck.DeckTestHelpers;

namespace Nexus.Service.Tests.StreamDeck;

/// <summary>A media provider whose sessions the test sets; counts reads and can raise the change event like the Windows one.</summary>
internal sealed class FakeNowPlayingMedia : IMediaProvider, IMediaChangeSource
{
    public Dictionary<string, MediaSession> Sessions = new();
    public int Reads;
    public int ArtReads;
    public byte[] Art = Array.Empty<byte>();
    public event Action? Changed;

    public void Play(string title, string artist, bool playing = true, string source = "spotify")
    {
        Sessions = new Dictionary<string, MediaSession>
        {
            [source] = new() { IsFocused = true, Song = new MediaSong { Title = title, Artist = artist }, Playback = new MediaPlayback { Playing = playing } },
        };
    }

    public void Raise() => Changed?.Invoke();
    public Action? DuringRead;
    public IReadOnlyDictionary<string, MediaSession> GetSessions()
    {
        Reads++;
        var seen = Sessions;
        var hook = DuringRead;
        DuringRead = null;
        hook?.Invoke();
        return seen;
    }
    public void Control(string source, string action) { }
    public void Seek(string source, long positionMs) { }
    public Action? DuringArt;
    public byte[] GetAlbumArt(string source) { ArtReads++; DuringArt?.Invoke(); return Art; }
}

/// <summary>A clock whose timestamps the test moves, so elapsed-time gates are exact.</summary>
internal sealed class SteppedClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public void Advance(TimeSpan by) => _ticks += by.Ticks;
}

/// <summary>Now playing on the Media dial screen: what the segment shows and when the provider is read or the screen written.</summary>
public sealed class StreamDeckNowPlayingTests : IDisposable
{
    private const string Serial = "sim-0001";
    private const string MediaDial = "{\"action\":{\"type\":\"media\"}}";
    private const string VolumeDial = "{\"action\":{\"type\":\"volume\",\"deviceId\":\"a\"}}";

    private static readonly StreamDeckModel Galleon = StreamDeckModels.ByProductId(0x2b18)!;
    private static readonly StreamDeckModel Studio = StreamDeckModels.ByProductId(0x00aa)!;

    private readonly InMemoryConfigStore _store = new();
    private readonly FakeNowPlayingMedia _media = new();
    private readonly SteppedClock _clock = new();
    private readonly DeckNowPlaying _nowPlaying;
    private StreamDeckConnectionWorker? _worker;
    private SimulatedStreamDeckSurface? _sim;

    public StreamDeckNowPlayingTests()
    {
        _nowPlaying = new DeckNowPlaying(_media, _clock) { ReadInline = true };
    }

    public void Dispose() => _worker?.Dispose();

    private void Build(StreamDeckModel model, params string[] dials)
    {
        _worker?.Dispose();
        _sim = new SimulatedStreamDeckSurface(model, Serial);
        var gate = new DeviceControlGate(_store);
        gate.SetEnabled("streamdeck", true);
        _worker = new StreamDeckConnectionWorker(
            new FakeWorkerHidEnumerator(), new HardwarePresence(new FixedUsbEnumerator()), gate, _store, new FakeDeckActionExecutor(),
            NewTestKeyRenderer(), new MultiplexHub(), new FakeSensorProvider(), _sim, dialValues: new FakeDialValues(), nowPlaying: _nowPlaying);
        var json = "{\"pages\":[{\"slots\":[],\"dials\":[" + string.Join(",", dials) + "]}]}";
        var config = JsonSerializer.Deserialize(json, AppJsonContext.Default.DeckConfig)!;
        _store.Update(s => s.StreamDeck.Decks[Serial] = new PhysicalDeckSettings { LegacyDeck = config });
        _store.Update(s => ActivateLegacyDeck(s, Serial, model.Columns, model.Rows));
        _worker.Tick();
    }

    private string Key(int dial = 0) => _worker!.DialSegmentKeyForTests(Serial, dial) ?? "";

    [Fact]
    public void MediaDial_ShowsTheSongAndArtist_AndNothingPlayingKeepsTodaysLook()
    {
        Build(Galleon, MediaDial);
        Assert.StartsWith(nameof(DialSegmentKind.Custom) + "|", Key());

        _media.Play("Midnight City", "M83");
        _media.Raise();
        _worker!.Tick();
        Assert.StartsWith(nameof(DialSegmentKind.NowPlaying) + "|", Key());
        Assert.Contains("Midnight City|M83", Key());

        _media.Sessions = new();
        _media.Raise();
        _worker.Tick();
        Assert.StartsWith(nameof(DialSegmentKind.Custom) + "|", Key());
    }

    [Fact]
    public void AChangeDuringARead_IsReadAfterIt()
    {
        Build(Galleon, MediaDial);
        _media.Play("First", "A");
        _media.DuringRead = () => { _media.Play("Second", "B"); _media.Raise(); };
        _media.Raise();
        _worker!.Tick();
        Assert.Contains("Second|B", Key());
    }

    [Fact]
    public void ADialShownAgain_ReadsBeforeItDraws()
    {
        Build(Galleon, MediaDial);
        _media.Play("First", "A");
        _media.Raise();
        _worker!.Tick();
        Assert.Contains("First|A", Key());

        _nowPlaying.ReadInline = false;
        _clock.Advance(TimeSpan.FromSeconds(30));
        _media.Play("Second", "B");
        _media.Raise();
        _worker.Tick();
        Assert.Contains("Second|B", Key());
    }

    [Fact]
    public void ACover_IsDecodedAndDrawnWithTheShippedSkia()
    {
        using (var art = RenderKit.NewImage(300, 200, SKColors.OrangeRed))
        {
            var bgra = art.GetPixelSpan().ToArray();
            using var enc = new Nexus.Service.Peripherals.JpegPanels.BgraJpegEncoder(300, 200);
            _media.Art = enc.Encode(bgra).ToArray();
        }
        Build(Galleon, MediaDial);
        _media.Play("First", "A", playing: false);
        _media.Raise();
        _worker!.Tick();
        Assert.EndsWith("|False|True", Key());
        Assert.Equal(1, _media.ArtReads);
    }

    [Fact]
    public void APlayerWithoutACover_IsAskedForItOncePerSong()
    {
        Build(Galleon, MediaDial);
        _media.Play("First", "A");
        for (var i = 0; i < 4; i++) { _media.Play("First", "A", playing: i % 2 == 0); _media.Raise(); _worker!.Tick(); }
        Assert.Equal(1, _media.ArtReads);

        _media.Play("Second", "B");
        _media.Raise();
        _worker!.Tick();
        Assert.Equal(2, _media.ArtReads);

        _clock.Advance(DeckNowPlaying.NoCoverRetry);
        _worker.Tick();
        Assert.Equal(3, _media.ArtReads);
    }

    [Fact]
    public void AMissingCover_IsAskedForAgain_WhileTheDialStaysOnScreen()
    {
        Build(Galleon, MediaDial);
        _media.Play("First", "A");
        _media.Raise();
        _worker!.Tick();
        Assert.Equal(1, _media.ArtReads);

        for (var i = 0; i <= DeckNowPlaying.NoCoverRetry.TotalSeconds; i++) { _clock.Advance(TimeSpan.FromSeconds(1)); _worker.Tick(); }

        Assert.Equal(2, _media.ArtReads);

        for (var i = 0; i <= 2 * DeckNowPlaying.NoCoverRetry.TotalSeconds; i++) { _clock.Advance(TimeSpan.FromSeconds(1)); _worker.Tick(); }

        Assert.Equal(2, _media.ArtReads);
    }

    [Fact]
    public void ASongPlayedAgain_GetsItsCoverRetryAgain()
    {
        Build(Galleon, MediaDial);
        void PlayFor(string title, TimeSpan time)
        {
            _media.Play(title, "A");
            _media.Raise();
            for (var i = 0; i <= time.TotalSeconds; i++) { _worker!.Tick(); _clock.Advance(TimeSpan.FromSeconds(1)); }
        }
        PlayFor("First", DeckNowPlaying.NoCoverRetry);
        Assert.Equal(2, _media.ArtReads);
        using (var art = RenderKit.NewImage(100, 100, SKColors.OrangeRed))
        {
            using var enc = new Nexus.Service.Peripherals.JpegPanels.BgraJpegEncoder(100, 100);
            _media.Art = enc.Encode(art.GetPixelSpan().ToArray()).ToArray();
        }
        PlayFor("Second", TimeSpan.Zero);
        Assert.Equal(3, _media.ArtReads);
        _media.Art = Array.Empty<byte>();

        PlayFor("First", DeckNowPlaying.NoCoverRetry);

        Assert.Equal(4, _media.ArtReads);
    }

    [Fact]
    public void ANewSong_ShowsBeforeItsCoverArrives()
    {
        _media.Play("First", "A");
        _nowPlaying.Request();
        _media.Play("Second", "B");
        string? during = null;
        _media.DuringArt = () => during = _nowPlaying.Request()?.Title;
        _media.Raise();

        Assert.Equal("Second", during);
    }

    [Fact]
    public void MediaDial_WithNowPlayingOff_KeepsTodaysLook()
    {
        _media.Play("Midnight City", "M83");
        Build(Galleon, "{\"action\":{\"type\":\"media\",\"nowPlaying\":false}}");
        _worker!.Tick();

        Assert.StartsWith(nameof(DialSegmentKind.Custom) + "|", Key());
        Assert.Equal(0, _media.Reads);
    }

    [Fact]
    public void WithoutAMediaDialOnAScreen_TheProviderIsNeverRead()
    {
        _media.Play("Midnight City", "M83");
        Build(Galleon, VolumeDial);
        for (var i = 0; i < 5; i++) { _clock.Advance(TimeSpan.FromSeconds(10)); _media.Raise(); _worker!.Tick(); }
        Build(Studio, MediaDial);
        for (var i = 0; i < 5; i++) { _clock.Advance(TimeSpan.FromSeconds(10)); _media.Raise(); _worker!.Tick(); }

        Assert.Equal(0, _media.Reads);
        Assert.Equal(0, _media.ArtReads);
    }

    [Fact]
    public void PausedMusic_OnAnIdlePc_GetsNoFurtherScreenWrites()
    {
        _media.Play("Midnight City", "M83", playing: false);
        Build(Galleon, MediaDial);
        _worker!.Tick();
        Assert.Contains("|False|", Key());
        var writes = _sim!.ScreenRegions.Count;
        var reads = _media.Reads;

        for (var i = 0; i < 120; i++) { _clock.Advance(TimeSpan.FromSeconds(1)); _worker.Tick(); }

        Assert.Equal(writes, _sim.ScreenRegions.Count);
        // The one timed retry of the missing cover.
        Assert.Equal(reads + 1, _media.Reads);
    }

    [Fact]
    public void PlayAndPause_RepaintTheSegmentOnce_EachChange()
    {
        _media.Play("Midnight City", "M83", playing: false);
        Build(Galleon, MediaDial);
        _worker!.Tick();
        var writes = _sim!.ScreenRegions.Count;

        _media.Play("Midnight City", "M83", playing: true);
        _media.Raise();
        _worker.Tick();
        _worker.Tick();
        Assert.Equal(writes + 1, _sim.ScreenRegions.Count);

        _media.Play("Wait", "M83", playing: true);
        _media.Raise();
        _worker.Tick();
        Assert.Equal(writes + 2, _sim.ScreenRegions.Count);
    }

    [Fact]
    public void ProviderWithoutEvents_IsReadAtMostOnceAPollInterval_WhileTheDialIsShown()
    {
        var media = new PollOnlyMedia();
        var nowPlaying = new DeckNowPlaying(media, _clock) { ReadInline = true };
        for (var i = 0; i < 20; i++)
        {
            nowPlaying.Request();
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(4, media.Reads);
    }

    [Theory]
    [InlineData("(140) Chipi chipi chapa chapa cat - YouTube", "Chipi chipi chapa chapa cat")]
    [InlineData("(1) Lofi hip hop radio - beats to relax/study to - YouTube", "Lofi hip hop radio - beats to relax/study to")]
    [InlineData("Darude - Sandstorm - YouTube", "Darude - Sandstorm")]
    [InlineData("(Official Video) Heroes - YouTube", "(Official Video) Heroes")]
    [InlineData("(500) Miles", "(500) Miles")]
    [InlineData("(140) Chipi chipi chapa chapa cat", "(140) Chipi chipi chapa chapa cat")]
    [InlineData("Chill Mix - YouTube Music", "Chill Mix - YouTube Music")]
    [InlineData("YouTube - The Documentary", "YouTube - The Documentary")]
    public void AYouTubeTabTitle_LosesItsNotificationCountAndSiteName(string reported, string shown)
    {
        _media.Play(reported, "A", source: "chrome");
        _nowPlaying.Read();

        Assert.Equal(shown, _nowPlaying.Request()!.Title);
    }

    [Fact]
    public void AChangedNotificationCount_IsTheSameSong()
    {
        _media.Play("(1) Heroes - YouTube", "Bowie", source: "chrome");
        _nowPlaying.Read();
        var key = _nowPlaying.Request()!.Key;

        _media.Play("(2) Heroes - YouTube", "Bowie", source: "chrome");
        _nowPlaying.Read();

        Assert.Equal(key, _nowPlaying.Request()!.Key);
        Assert.Equal(1, _media.ArtReads);
    }

    [Fact]
    public void AStoppedPlayer_ShowsNothingPlaying()
    {
        _media.Play("Midnight City", "M83");
        _media.Sessions["spotify"].Playback.Stopped = true;
        _nowPlaying.Read();

        Assert.Null(_nowPlaying.Request());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "img")]
    public void ALongTitle_RendersInOneOrTwoActionsAndOverAPicture(bool split, string? image)
    {
        var renderer = new DeckStripRenderer(NewTestKeyRenderer());
        var input = new DialSegmentInput
        {
            Kind = DialSegmentKind.NowPlaying,
            Title = "Media",
            IconName = "Music",
            Song = "A Very Long Song Title That Cannot Possibly Fit On One Dial Segment",
            ValueText = "An Artist With An Equally Long Name",
            Playing = true,
        }.WithBackground("#101418", image);
        if (split)
        {
            input = input.WithSplit(new DialSegmentInput { Kind = DialSegmentKind.Custom, Title = "Volume", IconName = "Volume2" }, false, 0, 0);
        }

        using var bitmap = renderer.RenderSegment(input, 200, 100);

        Assert.Equal(200, bitmap.Width);
    }

    private sealed class PollOnlyMedia : IMediaProvider
    {
        public int Reads;
        public IReadOnlyDictionary<string, MediaSession> GetSessions() { Reads++; return new Dictionary<string, MediaSession>(); }
        public void Control(string source, string action) { }
        public void Seek(string source, long positionMs) { }
        public byte[] GetAlbumArt(string source) => Array.Empty<byte>();
    }
}
