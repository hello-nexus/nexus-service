using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using SkiaSharp;

namespace Nexus.Service.Deck;

/// <summary>What a Media dial screen shows: the song, its artist, whether it plays, and the cover when the player gives one.</summary>
public sealed record DeckNowPlayingTrack(string Title, string Artist, bool Playing, SKImage? Cover, string Key);

/// <summary>
/// The song a Media dial screen shows, read from the media provider only
/// while such a dial is on screen. An event-driven provider (Windows) is read
/// on its change event; any other is read at most every
/// <see cref="PollInterval"/> while asked. Reads and cover fetches run off the
/// caller's thread, so the dial tick only takes the cached track.
/// </summary>
public sealed class DeckNowPlaying
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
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

    /// <summary>Raised after the shown track changes (song, artist, play state or cover).</summary>
    public event Action? Changed;

    /// <summary>The cached track for a dial on screen; null when nothing plays. Starts a read when one is due.</summary>
    public DeckNowPlayingTrack? Request()
    {
        var now = _clock.GetTimestamp();
        bool due;
        lock (_gate)
        {
            var idle = _demandedAt == long.MinValue || _clock.GetElapsedTime(_demandedAt, now) > DemandWindow;
            _demandedAt = now;
            due = _readAt == long.MinValue || (_evented ? idle : _clock.GetElapsedTime(_readAt, now) >= PollInterval);
        }
        if (due)
        {
            StartRead();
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

    private void StartRead()
    {
        if (Interlocked.Exchange(ref _reading, 1) == 1)
        {
            return;
        }
        lock (_gate)
        {
            _readAt = _clock.GetTimestamp();
        }
        void Run()
        {
            try
            {
                Read();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deck-now-playing] read failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _reading, 0);
            }
        }
        if (ReadInline)
        {
            Run();
        }
        else
        {
            _ = Task.Run(Run);
        }
    }

    /// <summary>Reads the provider now, on the calling thread. Tests call it directly.</summary>
    internal void Read()
    {
        var picked = Pick(_media.GetSessions());
        DeckNowPlayingTrack? next = null;
        if (picked is { } found && !found.Session.Playback.Stopped && !string.IsNullOrWhiteSpace(found.Session.Song.Title))
        {
            var song = found.Session.Song;
            var artKey = $"{song.Title}|{song.Artist}|{song.Album}|{song.ArtVersion}";
            SKImage? cover;
            lock (_gate)
            {
                cover = _track is { } prev && prev.Key.StartsWith(artKey + "|", StringComparison.Ordinal) ? prev.Cover : null;
            }
            cover ??= DecodeCover(found.Source);
            var playing = found.Session.Playback.Playing;
            next = new DeckNowPlayingTrack(song.Title.Trim(), song.Artist.Trim(), playing, cover, $"{artKey}|{playing}|{cover is not null}");
        }
        bool changed;
        lock (_gate)
        {
            changed = _track?.Key != next?.Key;
            if (changed)
            {
                _track = next;
            }
        }
        if (changed)
        {
            Changed?.Invoke();
        }
    }

    private SKImage? DecodeCover(string source)
    {
        try
        {
            var bytes = _media.GetAlbumArt(source);
            return bytes.Length == 0 ? null : SKImage.FromEncodedData(bytes);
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
