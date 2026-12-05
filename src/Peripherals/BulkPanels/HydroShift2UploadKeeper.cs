using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// The last ring uploads as hex of their TinyUZ stream, one fingerprint line above each, in a text file the support bundle
/// collects, so a bad upload seen in a video can be decoded offline. The file is written by one background worker that always
/// writes the newest state, so keeping an upload never waits on the disk.
/// </summary>
internal sealed class HydroShift2UploadKeeper
{
    internal const string FileName = "hs2-uploads.txt";
    internal const int Capacity = 32;

    private readonly Func<string?> _directory;
    private readonly Queue<(string Line, byte[] Compressed)> _kept = new();
    private readonly object _lock = new();
    private (string Line, byte[] Compressed)[]? _latest;
    private bool _writing;

    public HydroShift2UploadKeeper(Func<string?> directory) => _directory = directory;

    /// <summary>Runs the writer; tests replace it to run the write at a moment they choose.</summary>
    internal Action<Action> Schedule { get; set; } = work => ThreadPool.QueueUserWorkItem(_ => work());

    internal int Count { get { lock (_lock) { return _kept.Count; } } }

    public void Keep(string line, byte[] compressed)
    {
        bool start;
        lock (_lock)
        {
            _kept.Enqueue((line, compressed));
            while (_kept.Count > Capacity)
            {
                _kept.Dequeue();
            }
            _latest = _kept.ToArray();
            start = !_writing;
            _writing = true;
        }
        if (start)
        {
            Schedule(WriteLatest);
        }
    }

    private void WriteLatest()
    {
        while (true)
        {
            (string Line, byte[] Compressed)[] snapshot;
            lock (_lock)
            {
                if (_latest is null)
                {
                    _writing = false;
                    return;
                }
                snapshot = _latest;
                _latest = null;
            }
            Write(snapshot);
        }
    }

    private void Write((string Line, byte[] Compressed)[] snapshot)
    {
        try
        {
            var directory = _directory();
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }
            Directory.CreateDirectory(directory);
            var text = new StringBuilder();
            foreach (var (kept, bytes) in snapshot)
            {
                text.Append(kept).Append('\n').Append(Convert.ToHexString(bytes)).Append('\n');
            }
            var path = Path.Combine(directory, FileName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString());
            File.Move(temp, path, true);
        }
        catch (Exception)
        {
            // Diagnostics only: a locked or unwritable logs folder must never disturb an upload, and this runs on a pool thread where an escape would end the process.
        }
    }
}
