using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Rendering;
using SkiaSharp;

namespace Nexus.Service.Deck;

/// <summary>What a Media dial screen shows: the song, its artist, whether it plays, and the cover when the player gives one.</summary>
public sealed record DeckNowPlayingTrack(string Title, string Artist, bool Playing, SKBitmap? Cover, string Key);

/// <summary>
/// The song a Media dial screen shows, read from the media provider only
/// while such a dial is on screen. An event-driven provider (Windows) is read
/// on its change event; any other is read at most every
/// <see cref="PollInterval"/> while asked. Reads and cover fetches run off the
/// caller's thread, so the dial tick only takes the cached track.
/// </summary>
public sealed class DeckNowPlaying
{
    /// <summary>Covers are kept square at most this many pixels a side; a dial draws one well under it.</summary>
    private const int CoverPixels = 160;
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    /// <summary>An empty cover answer may be a helper timeout or reconnect, so it is asked again after this.</summary>
    internal static readonly TimeSpan NoCoverRetry = TimeSpan.FromSeconds(60);
    /// <summary>A dial on screen asks every tick; past this without a request the event no longer reads.</summary>
    private static readonly TimeSpan DemandWindow = TimeSpan.FromSeconds(5);

    private readonly IMediaProvider _media;
    private readonly TimeProvider _clock;
    private readonly bool _evented;
    private readonly object _gate = new();
    private DeckNowPlayingTrack? _track;
    private long _demandedAt = long.MinValue;
    private long _readAt = long.MinValue;
    private int _reading;
    private int _dirty;
    private string? _artKey;
    private string? _noCoverKey;
    private long _noCoverAt;
    private string? _retriedKey;

    /// <summary>Tests read on the calling thread instead of the thread pool.</summary>
    internal bool ReadInline { get; set; }

    public DeckNowPlaying(IMediaProvider media, TimeProvider? clock = null)
    {
        _media = media;
        _clock = clock ?? TimeProvider.System;
        if (media is IMediaChangeSource source)
        {
            _evented = true;
            source.Changed += OnChanged;
        }
    }

    /// <summary>The cached track for a dial on screen; null when nothing plays. Starts a read when one is due.</summary>
    public DeckNowPlayingTrack? Request()
    {
        var now = _clock.GetTimestamp();
        bool due;
        bool idle;
        lock (_gate)
        {
            idle = _demandedAt == long.MinValue || _clock.GetElapsedTime(_demandedAt, now) > DemandWindow;
            _demandedAt = now;
            // No change event need follow a failed cover fetch, so each play of a song gets one timed retry.
            var coverDue = _evented && _track is { Cover: null } && _noCoverKey == _artKey && _retriedKey != _artKey
                && _clock.GetElapsedTime(_noCoverAt, now) >= NoCoverRetry;
            if (coverDue)
            {
                _retriedKey = _artKey;
            }
            due = _readAt == long.MinValue || coverDue || (_evented ? idle : _clock.GetElapsedTime(_readAt, now) >= PollInterval);
        }
        if (due)
        {
            // An event provider read nothing while no dial asked, so the cache is stale. Its sessions
            // are a cached snapshot, so they are read inline and a dial shown again never draws the
            // old song; a new cover is a helper round trip and follows from the thread pool.
            StartRead(onTickThread: _evented && idle && !ReadInline);
        }
        lock (_gate)
        {
            return _track;
        }
    }

    private void OnChanged()
    {
        bool wanted;
        lock (_gate)
        {
            wanted = _demandedAt != long.MinValue && _clock.GetElapsedTime(_demandedAt) <= DemandWindow;
        }
        if (wanted)
        {
            StartRead();
        }
    }

    private void StartRead(bool onTickThread = false)
    {
        // Set before the claim, so a runner releasing the claim always sees a change that lost it.
        Volatile.Write(ref _dirty, 1);
        if (Interlocked.Exchange(ref _reading, 1) == 1)
        {
            return;
        }
        lock (_gate)
        {
            _readAt = _clock.GetTimestamp();
        }
        if (ReadInline || onTickThread)
        {
            Run(onTickThread);
        }
        else
        {
            _ = Task.Run(() => Run(false));
        }
    }

    private void Run(bool onTickThread)
    {
        var coverPending = false;
        do
        {
            Volatile.Write(ref _dirty, 0);
            try
            {
                coverPending = Read(fetchCover: !onTickThread);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deck-now-playing] read failed: {ex.Message}");
            }
        }
        while (!onTickThread && Volatile.Read(ref _dirty) == 1);
        Volatile.Write(ref _reading, 0);
        if (coverPending || Volatile.Read(ref _dirty) == 1)
        {
            StartRead();
        }
    }

    /// <summary>Reads the provider now, on the calling thread; true when a cover is still to fetch.</summary>
    internal bool Read(bool fetchCover = true)
    {
        var coverPending = false;
        var picked = Pick(_media.GetSessions());
        DeckNowPlayingTrack? next = null;
        string? nextArtKey = null;
        if (picked is { } found && !found.Session.Playback.Stopped && !string.IsNullOrWhiteSpace(found.Session.Song.Title))
        {
            var song = found.Session.Song;
            var title = CleanTitle(song.Title.Trim());
            var artKey = $"{title}|{song.Artist}|{song.Album}|{song.ArtVersion}";
            nextArtKey = artKey;
            SKBitmap? cover;
            bool fetch;
            lock (_gate)
            {
                var same = _artKey == artKey;
                cover = same ? _track?.Cover : null;
                // A player without a cover is asked again only after NoCoverRetry, not on every read.
                fetch = cover is null && (_noCoverKey != artKey || _clock.GetElapsedTime(_noCoverAt) >= NoCoverRetry);
            }
            if (fetch && !fetchCover)
            {
                coverPending = true;
            }
            else if (fetch)
            {
                // The song shows before the cover fetch, which can be a slow helper round trip.
                Publish(Track(null), artKey);
                cover = DecodeCover(found.Source);
                if (cover is null)
                {
                    lock (_gate)
                    {
                        _noCoverKey = artKey;
                        _noCoverAt = _clock.GetTimestamp();
                    }
                }
            }
            next = Track(cover);

            DeckNowPlayingTrack Track(SKBitmap? art)
            {
                var playing = found.Session.Playback.Playing;
                return new DeckNowPlayingTrack(title, song.Artist.Trim(), playing, art, $"{artKey}|{playing}|{art is not null}");
            }
        }
        Publish(next, nextArtKey);
        return coverPending;
    }

    private void Publish(DeckNowPlayingTrack? next, string? artKey)
    {
        lock (_gate)
        {
            if (_track?.Key != next?.Key)
            {
                // A replaced cover is left to its finalizer: a render may still be resizing it.
                _track = next;
                if (_artKey != artKey)
                {
                    _retriedKey = null;
                }
                _artKey = artKey;
            }
        }
    }

    private const string YouTubeSuffix = " - YouTube";

    /// <summary>A browser reports a YouTube video by its tab title: a notification count, the video title, the site name.</summary>
    private static string CleanTitle(string title)
    {
        if (!title.EndsWith(YouTubeSuffix, StringComparison.Ordinal))
        {
            return title;
        }
        var video = title[..^YouTubeSuffix.Length];
        var close = video.IndexOf(") ", StringComparison.Ordinal);
        if (close > 1 && video[0] == '(' && !video.AsSpan(1, close - 1).ContainsAnyExceptInRange('0', '9'))
        {
            video = video[(close + 2)..];
        }
        return video.Trim();
    }

    private SKBitmap? DecodeCover(string source)
    {
        try
        {
            var bytes = _media.GetAlbumArt(source);
            using var decoded = bytes.Length == 0 ? null : RenderKit.Decode(bytes);
            if (decoded is null)
            {
                return null;
            }
            var side = Math.Min(decoded.Width, decoded.Height);
            var square = RenderKit.Crop(decoded, SKRectI.Create((decoded.Width - side) / 2, (decoded.Height - side) / 2, side, side));
            var cover = square;
            if (side > CoverPixels)
            {
                cover = RenderKit.Resize(square, CoverPixels, CoverPixels);
                square.Dispose();
            }
            cover.SetImmutable();
            return cover;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[deck-now-playing] cover failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>The focused session, else the first, as the Media dial's own press and turn pick it.</summary>
    private static (string Source, MediaSession Session)? Pick(System.Collections.Generic.IReadOnlyDictionary<string, MediaSession> sessions)
    {
        (string, MediaSession)? first = null;
        foreach (var (source, session) in sessions)
        {
            if (session.IsFocused)
            {
                return (source, session);
            }
            first ??= (source, session);
        }
        return first;
    }
}
