using System;
using System.IO;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Scan;

/// <summary>The single findings file, updated in place; every access runs under one lock.</summary>
public sealed class ScanFindingsStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private ScanFindingsFile? _file;
    private bool _keepOnDisk;
    private readonly Action<string, string> _move;

    public ScanFindingsStore() : this(Path.Combine(NexusDataPaths.NexusRoot(), "scan-findings.json"))
    {
    }

    public ScanFindingsStore(string path)
        : this(path, File.Move)
    {
    }

    internal ScanFindingsStore(string path, Action<string, string> move)
    {
        _path = path;
        _move = move;
    }

    /// <summary>True when the unreadable file could not be set aside: nothing can be saved, so changes that rely on saved undo records must not run.</summary>
    public bool Unavailable
    {
        get
        {
            lock (_lock)
            {
                Load();
                return _keepOnDisk;
            }
        }
    }

    public T Read<T>(Func<ScanFindingsFile, T> reader)
    {
        lock (_lock)
        {
            return reader(Load());
        }
    }

    public void Update(Action<ScanFindingsFile> mutate)
    {
        lock (_lock)
        {
            var file = Load();
            mutate(file);
            Save(file);
        }
    }

    public T Update<T>(Func<ScanFindingsFile, T> mutate)
    {
        lock (_lock)
        {
            var file = Load();
            var result = mutate(file);
            Save(file);
            return result;
        }
    }

    private ScanFindingsFile Load()
    {
        if (_file is not null)
        {
            return _file;
        }
        try
        {
            if (File.Exists(_path))
            {
                _file = JsonSerializer.Deserialize(File.ReadAllText(_path), PersistenceJsonContext.Default.ScanFindingsFile);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[scan] findings unreadable: {ex.GetType().Name}");
            SetAside();
        }
        _file ??= new ScanFindingsFile();
        return _file;
    }

    // The unreadable file holds the only record of the start types and marks a user may want back: it is renamed, never overwritten.
    private void SetAside()
    {
        try
        {
            _move(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _keepOnDisk = true;
            ServiceLog.Warn($"[scan] could not set the unreadable findings aside, not writing over it: {ex.GetType().Name}");
        }
    }

    private void Save(ScanFindingsFile file)
    {
        if (_keepOnDisk)
        {
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            AtomicJsonFile.Write(_path, JsonSerializer.Serialize(file, PersistenceJsonContext.Default.ScanFindingsFile));
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[scan] findings save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
