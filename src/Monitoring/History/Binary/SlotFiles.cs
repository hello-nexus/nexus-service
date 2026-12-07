using System;
using System.Collections.Generic;
using System.IO;

namespace Nexus.Service.Monitoring.History.Binary;

/// <summary>
/// Opens the segmented store that replaces a legacy preallocated ring at the
/// same path: <c>&lt;ring path&gt;.hist/</c>. A legacy ring still on disk is
/// imported slot by slot into <c>.hist.tmp/</c>, which is renamed into place
/// only after the ready marker is fsynced, and the ring file is deleted last,
/// so a crash at any step either redoes the import or just finishes the delete.
/// </summary>
internal static class SlotFiles
{
    public const string ReadyMarker = "ready";

    /// <summary>Keys per sealed block and blocks per segment file for a 1 s series: hourly blocks, daily files.</summary>
    public const int SecondKeysPerBlock = 3600;
    public const int SecondBlocksPerFile = 24;

    /// <summary>Minute-keyed rollups: daily blocks, 30-day files.</summary>
    public const int MinuteKeysPerBlock = 1440;
    public const int MinuteBlocksPerFile = 30;

    /// <summary>Temperature buckets: 300 buckets per block (a multiple of the keyframe interval), 30 blocks per file.</summary>
    public const int BucketKeysPerBlock = 300;
    public const int BucketBlocksPerFile = 30;

    private const int LegacyEnvelopeBytes = 20;

    public static SegmentedSlotFile Open(
        string legacyRingPath, int bodyLength, string layout, int keysPerBlock, int blocksPerFile, long initialPruneFloorSec)
    {
        var dir = legacyRingPath + ".hist";
        var ready = Path.Combine(dir, ReadyMarker);
        if (!File.Exists(ready))
        {
            var tmp = dir + ".tmp";
            if (Directory.Exists(tmp))
            {
                Directory.Delete(tmp, recursive: true);
            }
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
            Directory.CreateDirectory(tmp);
            if (File.Exists(legacyRingPath))
            {
                using var imported = new SegmentedSlotFile(tmp, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec);
                Import(legacyRingPath, bodyLength, initialPruneFloorSec, imported);
            }
            WriteMarker(Path.Combine(tmp, ReadyMarker));
            Directory.Move(tmp, dir);
        }
        DeleteLegacy(legacyRingPath);
        return new SegmentedSlotFile(dir, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec);
    }

    /// <summary>Deletes a series' segmented directory and any legacy ring left beside it.</summary>
    public static bool Delete(string legacyRingPath)
    {
        var ok = true;
        foreach (var dir in new[] { legacyRingPath + ".hist", legacyRingPath + ".hist.tmp" })
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }
        }
        return DeleteLegacy(legacyRingPath) && ok;
    }

    // Reads every valid legacy slot at or above the prune floor and writes it in key order; the ring's own CRC/stamp checks drop torn slots.
    private static void Import(string legacyRingPath, int bodyLength, long pruneFloorSec, SegmentedSlotFile target)
    {
        var stride = bodyLength + LegacyEnvelopeBytes;
        var length = new FileInfo(legacyRingPath).Length;
        if (length == 0 || length % stride != 0)
        {
            return;
        }
        var capacity = length / stride;
        using var ring = RingFile.CreateOrOpen(legacyRingPath, capacity, bodyLength, pruneFloorSec);
        var body = new byte[bodyLength];
        var keys = new List<(long Key, long Index)>();
        for (long index = 0; index < capacity; index++)
        {
            if (ring.TryReadSlotAtIndex(index, body, out var key))
            {
                keys.Add((key, index));
            }
        }
        keys.Sort((a, b) => a.Key.CompareTo(b.Key));
        target.BeginBulk();
        long? lastBlock = null;
        foreach (var (key, index) in keys)
        {
            if (!ring.TryReadSlotAtIndex(index, body, out var stored) || stored != key)
            {
                continue;
            }
            var block = target.BlockStartOf(key);
            if (lastBlock is { } previous && previous != block)
            {
                target.SealAll();
            }
            lastBlock = block;
            target.WriteSlot(key, body);
        }
        target.EndBulk();
    }

    private static void WriteMarker(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.WriteByte(1);
        fs.Flush(flushToDisk: true);
    }

    private static bool DeleteLegacy(string legacyRingPath)
    {
        try
        {
            File.Delete(legacyRingPath);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
