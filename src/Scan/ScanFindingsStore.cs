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

    public ScanFindingsStore() : this(Path.Combine(NexusDataPaths.NexusRoot(), "scan-findings.json"))
    {
    }

    public ScanFindingsStore(string path)
    {
        _path = path;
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
        catch (Exception ex)
        {
            ServiceLog.Warn($"[scan] findings unreadable, starting empty: {ex.GetType().Name}");
        }
        _file ??= new ScanFindingsFile();
        return _file;
    }

    private void Save(ScanFindingsFile file)
    {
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
