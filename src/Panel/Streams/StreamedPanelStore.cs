using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// Disk-backed map of <c>(USB serial -&gt; StreamedPanelRecord)</c>. Keeps a
/// streamed panel's device record identity and headless config overrides
/// stable across service restarts and device re-attaches.
///
/// File layout: <c>&lt;data-root&gt;/Nexus/devices/transports/streamed-panels.json</c>. Written
/// atomically via <see cref="AtomicJsonFile"/> - a power loss mid-write
/// leaves either the previous file or the new file intact, never a
/// half-written one.
/// </summary>
public sealed class StreamedPanelStore
{
    private readonly string _path;

    public StreamedPanelStore() : this(DefaultPath()) { }

    /// <summary>
    /// Test seam: lets tests point the store at a tmp file under
    /// <c>Path.GetTempPath()</c> without touching real ProgramData.
    /// </summary>
    public StreamedPanelStore(string path)
    {
        _path = path;
    }

    private static string DefaultPath()
        => Path.Combine(Nexus.Service.Media.MediaLibrary.DeviceStoreDir("transports"), "streamed-panels.json");

    /// <summary>
    /// Read the store from disk. Missing file, empty file, or unparseable
    /// JSON all return an empty dictionary - the discovery loop treats "no
    /// records" identically to "fresh install", re-minting profiles/records
    /// on the next attach.
    /// </summary>
    public Dictionary<string, StreamedPanelRecord> Load()
    {
        lock (_cacheLock)
        {
            var copy = new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal);
            foreach (var (key, record) in Cached())
            {
                copy[key] = CopyOf(record);
            }
            return copy;
        }
    }

    private static StreamedPanelRecord CopyOf(StreamedPanelRecord r) => new()
    {
        PanelDeviceId = r.PanelDeviceId,
        MultiInstance = r.MultiInstance,
        ProfileKind = r.ProfileKind,
        Fps = r.Fps,
        BitrateKbps = r.BitrateKbps,
        WriteBatchFrames = r.WriteBatchFrames,
    };

    private readonly object _cacheLock = new();
    private Dictionary<string, StreamedPanelRecord>? _cache;
    private Dictionary<string, string>? _firmwareKeyByPanelId;
    private (long Ticks, long Length) _stamp;
    private long _nextCheckMs;

    /// <summary>How often the file is stat'd for a hand edit; the cache serves every call in between.</summary>
    internal int RecheckMs { get; set; } = 1000;

    private (long Ticks, long Length) StampOfFile()
    {
        try
        {
            var info = new FileInfo(_path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0, -1);
        }
        catch (IOException)
        {
            return (0, -1);
        }
    }

    // The file is also edited by hand (fps and bitrate overrides), so a changed write time or length drops the cache.
    private Dictionary<string, StreamedPanelRecord> Cached()
    {
        var now = Environment.TickCount64;
        if (_cache is not null && now >= _nextCheckMs)
        {
            _nextCheckMs = now + RecheckMs;
            if (StampOfFile() != _stamp)
            {
                _cache = null;
            }
        }
        if (_cache is null)
        {
            _stamp = StampOfFile();
            _cache = LoadFromDisk();
            _firmwareKeyByPanelId = FanLcdPanelRotation.IndexFirmwareKeys(_cache);
            _nextCheckMs = now + RecheckMs;
        }
        return _cache;
    }

    /// <summary>The streamed key of a firmware-rotated screen's panel record, from memory.</summary>
    public bool TryFindFirmwareKey(string panelDeviceId, out string key)
    {
        lock (_cacheLock)
        {
            Cached();
            return _firmwareKeyByPanelId!.TryGetValue(panelDeviceId, out key!);
        }
    }

    /// <summary>The panel record id stored under a streamed key.</summary>
    public bool TryGetPanelId(string key, out string panelDeviceId)
    {
        lock (_cacheLock)
        {
            if (Cached().TryGetValue(key, out var record) && !string.IsNullOrEmpty(record.PanelDeviceId))
            {
                panelDeviceId = record.PanelDeviceId;
                return true;
            }
        }
        panelDeviceId = "";
        return false;
    }

    private Dictionary<string, StreamedPanelRecord> LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal);
            }
            var json = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal);
            }
            var parsed = JsonSerializer.Deserialize(
                json,
                PersistenceJsonContext.Default.DictionaryStringStreamedPanelRecord);
            return parsed is null
                ? new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal)
                : new Dictionary<string, StreamedPanelRecord>(parsed, StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[streamed-panel-store] load failed: {ex.GetType().Name}: {ex.Message}");
            return new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Persist the full map atomically. Creates the parent directory if
    /// missing so dev builds (no installer-provisioned ProgramData) still work.
    /// </summary>
    public void Save(IReadOnlyDictionary<string, StreamedPanelRecord> records)
    {
        var snapshot = new Dictionary<string, StreamedPanelRecord>(StringComparer.Ordinal);
        foreach (var (key, record) in records)
        {
            snapshot[key] = CopyOf(record);
        }
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(
                snapshot,
                PersistenceJsonContext.Default.DictionaryStringStreamedPanelRecord);
            AtomicJsonFile.Write(_path, json);
            lock (_cacheLock)
            {
                _cache = snapshot;
                _firmwareKeyByPanelId = FanLcdPanelRotation.IndexFirmwareKeys(snapshot);
                _stamp = StampOfFile();
                _nextCheckMs = Environment.TickCount64 + RecheckMs;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[streamed-panel-store] save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
