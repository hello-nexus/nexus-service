using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Activity;
using Nexus.Service.Serialization;

namespace Nexus.Service.Activity;

/// <summary>Resolves lyrics for a now-playing song; null on any miss.</summary>
public interface ILyricsResolver
{
    Task<MediaLyrics?> GetLyricsAsync(MediaSong song, double durationMs);
}

/// <summary>
/// Lyrics from LRCLIB (lrclib.net, free, no key). Only artist, title, album
/// and duration leave the PC, and only while the user's opt-in is on: it is
/// re-read right before each request, so a lookup queued before the user
/// turned it off sends nothing. Hits cache on disk for good, verified misses
/// for <see cref="MissTtl"/>; an upstream failure is remembered in memory only.
/// Requests run one at a time, <see cref="MinRequestSpacing"/> apart, and a
/// 429/503 pauses every request for its Retry-After.
/// </summary>
public sealed class LyricsResolver : ILyricsResolver
{
    private const string DefaultBaseUrl = "https://lrclib.net";
    private const int MaxCacheFiles = 2000;
    private const int MaxResponseBytes = 1_000_000;
    // LRCLIB matches the duration to within 2 s on /api/get; search results get the same window.
    private const double DurationToleranceSec = 2;

    internal static readonly TimeSpan MinRequestSpacing = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan DefaultFailureTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromMinutes(1);

    private readonly IHttpClientFactory _http;
    private readonly string _baseUrl;
    private readonly string _cacheRoot;
    private readonly TimeSpan _failureTtl;
    private readonly TimeSpan _minSpacing;

    private readonly Dictionary<string, Task<MediaLyrics?>> _inFlight = new();
    private readonly Dictionary<string, DateTime> _failures = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _network = new(1, 1);
    private DateTime _nextRequestUtc = DateTime.MinValue;
    private DateTime _blockedUntilUtc = DateTime.MinValue;
    private readonly Func<bool> _allowed;

    public LyricsResolver(IHttpClientFactory http, Persistence.IConfigStore config)
        : this(http, DefaultBaseUrl, Path.Combine(Persistence.NexusDataPaths.NexusRoot(), "lyrics-cache"), DefaultFailureTtl, MinRequestSpacing,
            () => config.Load().MediaLyrics?.Enabled == true)
    {
    }

    // Test-only ctor: loopback base URL, temp cache dir, short timings.
    internal LyricsResolver(IHttpClientFactory http, string baseUrl, string cacheRoot, TimeSpan failureTtl, TimeSpan minSpacing, Func<bool>? allowed = null)
    {
        _allowed = allowed ?? (() => true);
        _http = http;
        _baseUrl = baseUrl;
        _cacheRoot = cacheRoot;
        _failureTtl = failureTtl;
        _minSpacing = minSpacing;
    }

    internal static readonly string UserAgent = BuildUserAgent();

    private static string BuildUserAgent()
    {
        var version = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(LyricsResolver).Assembly)
            ?.InformationalVersion ?? "";
        var plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        return version.Length > 0 ? $"Nexus/{version} (+https://hellonexus.com)" : "Nexus (+https://hellonexus.com)";
    }

    public Task<MediaLyrics?> GetLyricsAsync(MediaSong song, double durationMs)
    {
        var artist = song.Artist.Trim();
        var title = song.Title.Trim();
        if (artist.Length == 0 || title.Length == 0)
        {
            return Task.FromResult<MediaLyrics?>(null);
        }
        var album = song.Album.Trim();
        var durationSec = durationMs > 0 ? Math.Round(durationMs / 1000) : 0;
        var key = CacheKey(artist, title, album, durationSec);

        lock (_lock)
        {
            if (_failures.TryGetValue(key, out var until))
            {
                if (DateTime.UtcNow < until) return Task.FromResult<MediaLyrics?>(null);
                _failures.Remove(key);
            }
            if (_inFlight.TryGetValue(key, out var pending)) return pending;
            var task = ResolveAndCacheAsync(key, artist, title, album, durationSec);
            _inFlight[key] = task;
            return task;
        }
    }

    private async Task<MediaLyrics?> ResolveAndCacheAsync(string key, string artist, string title, string album, double durationSec)
    {
        // Off the caller's lock before any disk I/O; the in-flight entry is set before this resumes.
        await Task.Yield();
        try
        {
            var cached = ReadCache(key);
            if (cached is not null)
            {
                return cached.Found ? cached.Lyrics : null;
            }

            var (lyrics, definitive) = await FetchAsync(artist, title, album, durationSec).ConfigureAwait(false);
            if (definitive)
            {
                WriteCache(key, new LyricsCacheEntry { Found = lyrics is not null, FetchedUtc = DateTime.UtcNow, Lyrics = lyrics });
            }
            else
            {
                RecordFailure(key);
            }
            return lyrics;
        }
        catch (OptOutException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[lyrics] resolve failed: {ex.Message}");
            RecordFailure(key);
            return null;
        }
        finally
        {
            lock (_lock) _inFlight.Remove(key);
        }
    }

    private void RecordFailure(string key)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_failures.Count >= 256)
            {
                foreach (var stale in _failures.Where(f => f.Value <= now).Select(f => f.Key).ToList()) _failures.Remove(stale);
            }
            _failures[key] = now + _failureTtl;
        }
    }

    /// <summary>Thrown inside the network gate when the user turned lyrics off while the lookup waited.</summary>
    private sealed class OptOutException : Exception;

    /// <summary>Definitive = LRCLIB answered (found or a verified miss); false on any upstream or network failure.</summary>
    private async Task<(MediaLyrics? Lyrics, bool Definitive)> FetchAsync(string artist, string title, string album, double durationSec)
    {
        using var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        client.MaxResponseContentBufferSize = MaxResponseBytes;
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

        if (durationSec > 0)
        {
            var getUrl = $"{_baseUrl}/api/get?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}"
                + (album.Length > 0 ? $"&album_name={Uri.EscapeDataString(album)}" : "")
                + $"&duration={durationSec.ToString(CultureInfo.InvariantCulture)}";
            var (status, body) = await SendAsync(client, getUrl).ConfigureAwait(false);
            if (status == HttpStatusCode.OK && Deserialize<LrclibRecord>(body, AppJsonContext.Default.LrclibRecord) is { } record)
            {
                if (ToLyrics(record) is { } found) return (found, true);
            }
            else if (status != HttpStatusCode.NotFound)
            {
                return (null, false);
            }
        }

        // Player titles carry edition noise ("Song - 2011 Remaster") the catalog entry lacks.
        var searchTitle = AlbumArtHdResolver.StripDecorations(title);
        if (searchTitle.Length == 0) searchTitle = title;
        var searchUrl = $"{_baseUrl}/api/search?track_name={Uri.EscapeDataString(searchTitle)}&artist_name={Uri.EscapeDataString(artist)}";
        var (searchStatus, searchBody) = await SendAsync(client, searchUrl).ConfigureAwait(false);
        if (searchStatus != HttpStatusCode.OK)
        {
            return (null, searchStatus == HttpStatusCode.NotFound);
        }
        var results = Deserialize<LrclibRecord[]>(searchBody, AppJsonContext.Default.LrclibRecordArray);
        return (PickSearchResult(results, durationSec) is { } pick ? ToLyrics(pick) : null, true);
    }

    /// <summary>Closest duration within tolerance, synced lyrics preferred; with no known duration, the first synced result, else the first.</summary>
    internal static LrclibRecord? PickSearchResult(LrclibRecord[]? results, double durationSec)
    {
        if (results is null || results.Length == 0) return null;
        LrclibRecord? best = null;
        var bestScore = double.MaxValue;
        foreach (var r in results)
        {
            if (ToLyrics(r) is null) continue;
            var diff = durationSec > 0 ? Math.Abs(r.Duration - durationSec) : 0;
            if (durationSec > 0 && diff > DurationToleranceSec) continue;
            // A synced match beats a plain one regardless of a sub-tolerance duration gap.
            var score = diff + (string.IsNullOrWhiteSpace(r.SyncedLyrics) ? 10 : 0);
            if (score < bestScore)
            {
                best = r;
                bestScore = score;
            }
        }
        return best;
    }

    private async Task<(HttpStatusCode? Status, string Body)> SendAsync(HttpClient client, string url)
    {
        await _network.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_allowed()) throw new OptOutException();
            var now = DateTime.UtcNow;
            if (now < _blockedUntilUtc) return (null, "");
            if (now < _nextRequestUtc)
            {
                await Task.Delay(_nextRequestUtc - now).ConfigureAwait(false);
                if (!_allowed()) throw new OptOutException();
            }
            try
            {
                using var resp = await client.GetAsync(url).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    var wait = RetryAfter(resp) ?? MinBackoff;
                    _blockedUntilUtc = DateTime.UtcNow + (wait < MinBackoff ? MinBackoff : wait);
                    Console.Error.WriteLine($"[lyrics] upstream returned {(int)resp.StatusCode}; pausing {(int)(_blockedUntilUtc - DateTime.UtcNow).TotalSeconds}s");
                    return (null, "");
                }
                var body = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync().ConfigureAwait(false) : "";
                return (resp.StatusCode, body);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[lyrics] request failed: {ex.Message}");
                return (null, "");
            }
            finally
            {
                _nextRequestUtc = DateTime.UtcNow + _minSpacing;
            }
        }
        finally
        {
            _network.Release();
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage resp)
    {
        var header = resp.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    private static T? Deserialize<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try { return JsonSerializer.Deserialize(json, info); }
        catch (JsonException) { return default; }
    }

    internal static MediaLyrics? ToLyrics(LrclibRecord record)
    {
        if (record.Instrumental)
        {
            return new MediaLyrics { Instrumental = true };
        }
        var lines = ParseLrc(record.SyncedLyrics);
        var plain = record.PlainLyrics?.Trim() ?? "";
        if (lines.Count == 0 && plain.Length == 0) return null;
        return new MediaLyrics { Lines = lines, Plain = plain };
    }

    /// <summary>
    /// LRC to sorted lines: <c>[mm:ss.xx]text</c>, several stamps per line
    /// allowed; metadata tags (<c>[ar:...]</c>) and malformed stamps are skipped.
    /// </summary>
    internal static List<MediaLyricLine> ParseLrc(string? lrc)
    {
        var lines = new List<MediaLyricLine>();
        if (string.IsNullOrWhiteSpace(lrc)) return lines;
        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var stamps = new List<long>();
            var i = 0;
            while (i < line.Length && line[i] == '[')
            {
                var close = line.IndexOf(']', i);
                if (close < 0) break;
                if (TryParseStamp(line.AsSpan(i + 1, close - i - 1), out var ms)) stamps.Add(ms);
                i = close + 1;
            }
            if (stamps.Count == 0) continue;
            var text = line[i..].Trim();
            foreach (var ms in stamps) lines.Add(new MediaLyricLine { TimeMs = ms, Text = text });
        }
        lines.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        return lines;
    }

    private static bool TryParseStamp(ReadOnlySpan<char> s, out long ms)
    {
        ms = 0;
        var colon = s.IndexOf(':');
        if (colon <= 0) return false;
        if (!int.TryParse(s[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)) return false;
        var rest = s[(colon + 1)..];
        if (!double.TryParse(rest, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)) return false;
        if (seconds >= 60) return false;
        ms = minutes * 60_000L + (long)Math.Round(seconds * 1000);
        return true;
    }

    internal static string CacheKey(string artist, string title, string album, double durationSec)
    {
        var raw = $"{AlbumArtHdResolver.NormalizeForCompare(artist)}\u001f{AlbumArtHdResolver.NormalizeForCompare(title)}\u001f{AlbumArtHdResolver.NormalizeForCompare(album)}\u001f{durationSec.ToString(CultureInfo.InvariantCulture)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    private string CachePath(string key) => Path.Combine(_cacheRoot, key + ".json");

    private LyricsCacheEntry? ReadCache(string key)
    {
        var path = CachePath(key);
        try
        {
            if (!File.Exists(path)) return null;
            var entry = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.LyricsCacheEntry);
            if (entry is null) return null;
            if (!entry.Found && DateTime.UtcNow - entry.FetchedUtc > MissTtl) return null;
            // Last access drives eviction.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteCache(string key, LyricsCacheEntry entry)
    {
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            var path = CachePath(key);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry, AppJsonContext.Default.LyricsCacheEntry));
            File.Move(tmp, path, overwrite: true);
            Evict();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[lyrics] cache write failed: {ex.Message}");
        }
    }

    private void Evict()
    {
        var files = new DirectoryInfo(_cacheRoot).GetFiles("*.json");
        if (files.Length <= MaxCacheFiles) return;
        Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
        for (var i = 0; i < files.Length - MaxCacheFiles; i++)
        {
            try { files[i].Delete(); }
            catch (IOException) { }
        }
    }
}

public sealed class LrclibRecord
{
    [JsonPropertyName("trackName")] public string? TrackName { get; set; }
    [JsonPropertyName("artistName")] public string? ArtistName { get; set; }
    [JsonPropertyName("albumName")] public string? AlbumName { get; set; }
    [JsonPropertyName("duration")] public double Duration { get; set; }
    [JsonPropertyName("instrumental")] public bool Instrumental { get; set; }
    [JsonPropertyName("plainLyrics")] public string? PlainLyrics { get; set; }
    [JsonPropertyName("syncedLyrics")] public string? SyncedLyrics { get; set; }
}

public sealed class LyricsCacheEntry
{
    public bool Found { get; set; }
    public DateTime FetchedUtc { get; set; }
    public MediaLyrics? Lyrics { get; set; }
}
