using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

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

    /// <summary>Block and file geometry for 1 s keyed series.</summary>
    public const int SecondKeysPerBlock = 3600;
    public const int SecondBlocksPerFile = 24;

    /// <summary>Block and file geometry for minute-keyed rollups.</summary>
    public const int MinuteKeysPerBlock = 1440;
    public const int MinuteBlocksPerFile = 30;

    /// <summary>Block and file geometry for temperature buckets; keys per block stays a multiple of the keyframe interval.</summary>
    public const int BucketKeysPerBlock = 300;
    public const int BucketBlocksPerFile = 30;

    private const int LegacyEnvelopeBytes = 20;
    private const int MoveAttempts = 4;
    private const int MoveRetryDelayMs = 250;

    /// <summary>Opens the segmented store; if the legacy ring cannot be migrated this session (rename refused), serves the ring itself and retries on the next start.</summary>
    public static ISlotFile Open(
        string legacyRingPath, int bodyLength, string layout, int keysPerBlock, int blocksPerFile, long initialPruneFloorSec, SlotStoreContext? context = null)
    {
        if (File.Exists(Path.Combine(legacyRingPath + ".hist", ReadyMarker)))
        {
            return OpenSegmented(legacyRingPath, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec, context);
        }
        try
        {
            return OpenSegmented(legacyRingPath, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec, context);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var legacy = TryOpenLegacy(legacyRingPath, bodyLength, initialPruneFloorSec);
            if (legacy is null)
            {
                throw;
            }
            return legacy;
        }
    }

    private static SegmentedSlotFile OpenSegmented(
        string legacyRingPath, int bodyLength, string layout, int keysPerBlock, int blocksPerFile, long initialPruneFloorSec, SlotStoreContext? context)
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
            if (File.Exists(legacyRingPath))
            {
                Directory.CreateDirectory(tmp);
                using (var imported = new SegmentedSlotFile(tmp, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec))
                {
                    Import(legacyRingPath, bodyLength, initialPruneFloorSec, imported);
                }
                WriteMarker(Path.Combine(tmp, ReadyMarker));
                MoveIntoPlace(tmp, dir);
            }
            else
            {
                // Nothing to import, so nothing a crash could half-publish: a directory without the marker is simply rebuilt.
                Directory.CreateDirectory(dir);
                WriteMarker(ready);
            }
        }
        DeleteLegacy(legacyRingPath);
        if (context is not null)
        {
            // An import or older build may have left a per-file journal beside the segments; the store journal owns durability now.
            TryDeleteStrayJournal(dir);
        }
        return new SegmentedSlotFile(dir, bodyLength, layout, keysPerBlock, blocksPerFile, initialPruneFloorSec, context);
    }

    // Set once a move exhausts its retries, so later rings in the process skip the retry delay.
    private static volatile bool _moveRefused;

    // Counts rename attempts so a test can assert retries were skipped without timing anything.
    private static int _moveAttemptsMade;

    internal static int MoveAttemptsMadeForTests => Volatile.Read(ref _moveAttemptsMade);

    internal static void ResetMoveRefusedForTests()
    {
        _moveRefused = false;
        Volatile.Write(ref _moveAttemptsMade, 0);
    }

    private static void MoveIntoPlace(string tmp, string dir)
    {
        var attempts = _moveRefused ? 1 : MoveAttempts;
        for (var attempt = 1; ; attempt++)
        {
            Interlocked.Increment(ref _moveAttemptsMade);
            try
            {
                Directory.Move(tmp, dir);
                return;
            }
            catch (Exception e) when (attempt < attempts && e is IOException or UnauthorizedAccessException)
            {
                // Windows antivirus or the search indexer can briefly hold handles on the new files.
                Thread.Sleep(MoveRetryDelayMs);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _moveRefused = true;
                throw;
            }
        }
    }

    // The ring as-is when it has the size this layout expects; null when there is nothing safe to serve.
    private static RingFile? TryOpenLegacy(string legacyRingPath, int bodyLength, long pruneFloorSec)
    {
        try
        {
            var stride = bodyLength + LegacyEnvelopeBytes;
            var info = new FileInfo(legacyRingPath);
            if (!info.Exists || info.Length == 0 || info.Length % stride != 0)
            {
                return null;
            }
            return RingFile.CreateOrOpen(legacyRingPath, info.Length / stride, bodyLength, pruneFloorSec);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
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

    private static void TryDeleteStrayJournal(string dir)
    {
        try
        {
            File.Delete(Path.Combine(dir, "journal"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Harmless leftover: nothing reads it once the store journal is in use.
        }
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
