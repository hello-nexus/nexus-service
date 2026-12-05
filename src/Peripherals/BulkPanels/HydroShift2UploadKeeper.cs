using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// The last few ring uploads as hex of their TinyUZ stream, one fingerprint line above each, in a text file the support bundle
/// collects, so a bad upload seen in a video can be decoded offline.
/// </summary>
internal sealed class HydroShift2UploadKeeper
{
    internal const string FileName = "hs2-uploads.txt";
    internal const int Capacity = 8;

    private readonly Func<string?> _directory;
    private readonly Queue<(string Line, byte[] Compressed)> _kept = new();

    public HydroShift2UploadKeeper(Func<string?> directory) => _directory = directory;

    internal int Count => _kept.Count;

    public void Keep(string line, byte[] compressed)
    {
        _kept.Enqueue((line, compressed));
        while (_kept.Count > Capacity)
        {
            _kept.Dequeue();
        }
        try
        {
            var directory = _directory();
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }
            Directory.CreateDirectory(directory);
            var text = new StringBuilder();
            foreach (var (kept, bytes) in _kept)
            {
                text.Append(kept).Append('\n').Append(Convert.ToHexString(bytes)).Append('\n');
            }
            var path = Path.Combine(directory, FileName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString());
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics only: a locked or unwritable logs folder must never disturb an upload.
        }
    }
}
