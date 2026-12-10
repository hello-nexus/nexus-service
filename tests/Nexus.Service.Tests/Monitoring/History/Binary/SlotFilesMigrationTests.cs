using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Monitoring.History.Binary;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History.Binary;

[CollectionDefinition("SlotFilesMoveState", DisableParallelization = true)]
public sealed class SlotFilesMoveStateCollection;

/// <summary>Legacy RingFile to segmented directory migration and the crash states between its steps. Serial: SlotFiles keeps process-wide rename-retry state.</summary>
[Collection("SlotFilesMoveState")]
public class SlotFilesMigrationTests : IDisposable
{
    private const string Layout = "qifh";
    private const int BodyLength = 18;
    private const int KeysPerBlock = 120;
    private const int BlocksPerFile = 2;

    private readonly string _root;
    private readonly string _ring;

    public SlotFilesMigrationTests()
    {
        SlotFiles.ResetMoveRefusedForTests();
        _root = Path.Combine(Path.GetTempPath(), "nexus-slotmig-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _ring = Path.Combine(_root, "series.ring");
    }

    public void Dispose()
    {
        SlotFiles.ResetMoveRefusedForTests();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Hist => _ring + ".hist";

    private string HistTmp => _ring + ".hist.tmp";

    private static byte[] Body(long seed, int salt = 0)
    {
        var b = new byte[BodyLength];
        BinaryPrimitives.WriteInt64LittleEndian(b, seed * 1_000_003L + salt);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), unchecked((int)(seed * 7 - 1000 + salt)));
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(12), seed * 0.5f + salt);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(16), (short)(seed % 300 - 150));
        return b;
    }

    /// <summary>Writes the ring and returns every slot the ring itself reports valid.</summary>
    private Dictionary<long, byte[]> BuildLegacy(long capacity, long from, long toExclusive, int salt = 0)
    {
        var expected = new Dictionary<long, byte[]>();
        using var ring = RingFile.CreateOrOpen(_ring, capacity, BodyLength);
        for (var k = from; k < toExclusive; k++)
        {
            ring.WriteSlot(k, Body(k, salt));
        }
        ring.Flush();
        var buf = new byte[BodyLength];
        for (var k = from; k < toExclusive; k++)
        {
            if (ring.TryReadSlot(k, buf))
            {
                expected[k] = buf.ToArray();
            }
        }
        return expected;
    }

    private SegmentedSlotFile OpenSeg(long floor = RingFile.UnwrittenStamp) =>
        (SegmentedSlotFile)SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, floor);

    private static void AssertMatches(Dictionary<long, byte[]> expected, SegmentedSlotFile seg, long floor = long.MinValue)
    {
        var rows = seg.Enumerate(long.MinValue, long.MaxValue);
        var want = expected.Where(e => e.Key >= floor).OrderBy(e => e.Key).ToList();
        Assert.Equal(want.Select(w => w.Key), rows.Select(r => r.Key));
        for (var i = 0; i < want.Count; i++)
        {
            Assert.Equal(want[i].Value, rows[i].Body.ToArray());
        }
    }

    [Fact]
    public void LegacyRing_IsImportedByteForByte_AndDeleted()
    {
        var expected = BuildLegacy(capacity: 500, from: 10_000, toExclusive: 10_400);
        Assert.Equal(400, expected.Count);

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
        Assert.False(File.Exists(_ring));
        Assert.True(File.Exists(Path.Combine(Hist, SlotFiles.ReadyMarker)));
        Assert.False(Directory.Exists(HistTmp));
    }

    [Fact]
    public void WrappedLegacyRing_ImportsOnlyTheSurvivingSlots()
    {
        var expected = BuildLegacy(capacity: 100, from: 5_000, toExclusive: 5_250);
        Assert.Equal(100, expected.Count);
        Assert.Equal(5_150, expected.Keys.Min());

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
    }

    [Fact]
    public void SparseLegacyRing_KeepsGapsAbsent()
    {
        var expected = new Dictionary<long, byte[]>();
        using (var ring = RingFile.CreateOrOpen(_ring, 1000, BodyLength))
        {
            for (var k = 100L; k < 900; k += 7)
            {
                ring.WriteSlot(k, Body(k));
                expected[k] = Body(k);
            }
            ring.Flush();
        }

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
    }

    [Fact]
    public void SlotsBelowThePruneFloor_AreNotImported()
    {
        BuildLegacy(capacity: 300, from: 1_000, toExclusive: 1_200);

        using (var seg = OpenSeg(floor: 1_100))
        {
            Assert.Equal(1_100, seg.Enumerate(long.MinValue, long.MaxValue).First().Key);
        }

        // Reopening without a floor shows what physically landed in the segments.
        using var raw = OpenSeg();
        var keys = raw.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key).ToList();
        Assert.Equal(Enumerable.Range(1_100, 100).Select(i => (long)i), keys);
    }

    [Fact]
    public void NoLegacyAndNoHist_CreatesAnEmptyReadyDirectory()
    {
        using var seg = OpenSeg();

        Assert.Empty(seg.Enumerate(long.MinValue, long.MaxValue));
        Assert.True(File.Exists(Path.Combine(Hist, SlotFiles.ReadyMarker)));
    }

    [Fact]
    public void LegacyFileOfUnexpectedSize_IsDroppedWithoutAnImport()
    {
        File.WriteAllBytes(_ring, new byte[BodyLength + 20 + 3]);

        using var seg = OpenSeg();

        Assert.Empty(seg.Enumerate(long.MinValue, long.MaxValue));
        Assert.False(File.Exists(_ring));
    }

    [Fact]
    public void CrashDuringImport_LeftoverTmpWithoutReady_ReimportsLosslessly()
    {
        var expected = BuildLegacy(capacity: 500, from: 0, toExclusive: 400);
        var legacyCopy = Path.Combine(_root, "legacy.copy");
        File.Copy(_ring, legacyCopy);
        OpenSeg().Dispose();

        // State before the rename: partial tmp directory without a marker, legacy still on disk.
        Directory.Move(Hist, HistTmp);
        File.Delete(Path.Combine(HistTmp, SlotFiles.ReadyMarker));
        var firstSeg = Directory.GetFiles(HistTmp, "*.seg").OrderBy(f => f).First();
        using (var fs = new FileStream(firstSeg, FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(fs.Length / 2);
        }
        File.Copy(legacyCopy, _ring);

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
        Assert.False(File.Exists(_ring));
        Assert.False(Directory.Exists(HistTmp));
        Assert.True(File.Exists(Path.Combine(Hist, SlotFiles.ReadyMarker)));
    }

    [Fact]
    public void CrashDuringImport_GarbageInTmp_IsDiscarded()
    {
        var expected = BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        Directory.CreateDirectory(HistTmp);
        File.WriteAllBytes(Path.Combine(HistTmp, "0.seg"), new byte[] { 9, 9, 9, 9 });
        File.WriteAllBytes(Path.Combine(HistTmp, "journal"), new byte[] { 1, 2, 3 });

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
        Assert.False(Directory.Exists(HistTmp));
    }

    [Fact]
    public void HistWithoutReadyAndLegacyPresent_IsRebuiltFromTheLegacy()
    {
        var expected = BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        Directory.CreateDirectory(Hist);
        File.WriteAllBytes(Path.Combine(Hist, "0.seg"), new byte[] { 1, 2, 3 });

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
        Assert.True(File.Exists(Path.Combine(Hist, SlotFiles.ReadyMarker)));
    }

    [Fact]
    public void ReadyHistWithLegacyStillPresent_DeletesLegacyAndKeepsTheImportedData()
    {
        var expected = BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        OpenSeg().Dispose();

        // Crash after the rename, before the legacy delete; the stale ring holds different values.
        BuildLegacy(capacity: 300, from: 0, toExclusive: 250, salt: 5);
        Assert.True(File.Exists(_ring));

        using var seg = OpenSeg();

        AssertMatches(expected, seg);
        Assert.False(File.Exists(_ring));
    }

    [Fact]
    public void ReopeningAfterMigration_KeepsTheDataAndAcceptsNewWrites()
    {
        var expected = BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        using (var seg = OpenSeg())
        {
            seg.WriteSlot(250, Body(250));
            seg.Flush();
        }

        expected[250] = Body(250);
        using var again = OpenSeg();
        AssertMatches(expected, again);
    }

    [Fact]
    public void Delete_RemovesHistTmpAndLegacy()
    {
        BuildLegacy(capacity: 100, from: 0, toExclusive: 50);
        OpenSeg().Dispose();
        Directory.CreateDirectory(HistTmp);
        File.WriteAllBytes(Path.Combine(HistTmp, "x"), new byte[] { 1 });
        File.WriteAllBytes(_ring, new byte[] { 1 });

        Assert.True(SlotFiles.Delete(_ring));

        Assert.False(Directory.Exists(Hist));
        Assert.False(Directory.Exists(HistTmp));
        Assert.False(File.Exists(_ring));
    }

    [Fact]
    public void Delete_WithNothingOnDisk_Succeeds()
    {
        Assert.True(SlotFiles.Delete(_ring));
    }

    [Fact]
    public void FailedPublish_KeepsServingTheLegacyRing_AndMigratesOnTheNextOpen()
    {
        var expected = BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        // A file squatting on the target name makes the rename fail on every attempt.
        File.WriteAllText(Hist, "x");

        using (var ring = SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp))
        {
            foreach (var (key, body) in expected)
            {
                var read = new byte[BodyLength];
                Assert.True(ring.TryReadSlot(key, read));
                Assert.Equal(body, read);
            }
            ring.WriteSlot(250, Body(250));
            ring.Flush();
        }
        Assert.True(File.Exists(_ring));

        File.Delete(Hist);
        using var migrated = SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp);
        Assert.False(File.Exists(_ring));
        Assert.Equal(Body(250), Read(migrated, 250));
        Assert.Equal(expected[100], Read(migrated, 100));
    }

    [Fact]
    public void MigratedDirectory_HasNoPerFileJournal()
    {
        BuildLegacy(capacity: 300, from: 0, toExclusive: 250);

        OpenSeg().Dispose();

        Assert.False(File.Exists(Path.Combine(Hist, "journal")));
    }

    [Fact]
    public void OpeningUnderAStoreJournal_DeletesAStrayPerFileJournal()
    {
        BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        OpenSeg().Dispose();
        File.WriteAllBytes(Path.Combine(Hist, "journal"), Array.Empty<byte>());

        using var context = new SlotStoreContext(_root, 1 << 20);
        using var seg = SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp, context);

        Assert.False(File.Exists(Path.Combine(Hist, "journal")));
    }

    [Fact]
    public void ReadySegmentedDir_WithStaleLegacyRing_NeverServesTheRing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        BuildLegacy(capacity: 300, from: 0, toExclusive: 250);
        OpenSeg().Dispose();
        BuildLegacy(capacity: 300, from: 0, toExclusive: 10);
        // The ready marker stays readable and the stale ring cannot be deleted (read-only parent), so the only thing keeping it
        // from being served is the guard once the segmented open fails: LoadIndex cannot read the index file.
        Assert.True(File.Exists(Path.Combine(Hist, SlotFiles.ReadyMarker)));
        var segment = Directory.EnumerateFiles(Hist, "*.idx").First();
        var mode = File.GetUnixFileMode(segment);
        var rootMode = File.GetUnixFileMode(_root);
        File.SetUnixFileMode(segment, UnixFileMode.None);
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        ISlotFile? served = null;
        Exception? thrown;
        try
        {
            thrown = Record.Exception(() => served = SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp));
        }
        finally
        {
            File.SetUnixFileMode(_root, rootMode);
            File.SetUnixFileMode(segment, mode);
            served?.Dispose();
        }

        Assert.IsNotType<RingFile>(served);
        Assert.NotNull(thrown);
        Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString());
    }

    [Fact]
    public void ExhaustedMoveRetries_SkipRetriesForLaterRings()
    {
        SlotFiles.ResetMoveRefusedForTests();
        BuildLegacy(capacity: 300, from: 0, toExclusive: 50);
        File.WriteAllText(Hist, "x");

        SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp).Dispose();
        var firstRing = SlotFiles.MoveAttemptsMadeForTests;
        SlotFiles.Open(_ring, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp).Dispose();
        var secondRing = SlotFiles.MoveAttemptsMadeForTests - firstRing;

        Assert.True(firstRing > 1);
        Assert.Equal(1, secondRing);
    }

    private static byte[] Read(ISlotFile f, long key)
    {
        var body = new byte[BodyLength];
        Assert.True(f.TryReadSlot(key, body));
        return body;
    }
}
