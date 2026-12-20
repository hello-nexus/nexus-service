using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Monitoring.History.Binary;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History.Binary;

/// <summary>
/// SegmentedSlotFile with a small geometry (two keyframe segments per block,
/// two blocks per file) so multi-block and multi-file behavior is cheap to build.
/// </summary>
public class SegmentedSlotFileTests : IDisposable
{
    private const string Layout = "qifh";
    private const int BodyLength = 18;
    private const int KeysPerBlock = 120;
    private const int BlocksPerFile = 2;
    private const int KeysPerFile = KeysPerBlock * BlocksPerFile;
    private const int JournalFrameBytes = SlotJournal.FrameOverheadBytes + BodyLength;

    private readonly string _root;
    private readonly string _dir;

    public SegmentedSlotFileTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nexus-segslot-" + Guid.NewGuid().ToString("N")[..8]);
        _dir = Path.Combine(_root, "series");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SegmentedSlotFile Open(long floor = RingFile.UnwrittenStamp, int blocksPerFile = BlocksPerFile) =>
        new(_dir, BodyLength, Layout, KeysPerBlock, blocksPerFile, floor);

    private static byte[] Body(long seed)
    {
        var b = new byte[BodyLength];
        BinaryPrimitives.WriteInt64LittleEndian(b, seed * 1_000_003L);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), unchecked((int)(seed * 7 - 1000)));
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(12), seed * 0.5f);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(16), (short)(seed % 300 - 150));
        return b;
    }

    private static byte[] ReadBody(SegmentedSlotFile f, long key)
    {
        var body = new byte[BodyLength];
        Assert.True(f.TryReadSlot(key, body));
        return body;
    }

    private static void WriteRange(SegmentedSlotFile f, long from, long toExclusive)
    {
        for (var k = from; k < toExclusive; k++)
        {
            f.WriteSlot(k, Body(k));
        }
    }

    private static void AssertRange(SegmentedSlotFile f, long from, long toExclusive)
    {
        var buf = new byte[BodyLength];
        for (var k = from; k < toExclusive; k++)
        {
            Assert.True(f.TryReadSlot(k, buf), $"key {k} missing");
            Assert.Equal(Body(k), buf);
        }
    }

    private string Seg(int index) => Path.Combine(_dir, index + ".seg");

    private string Idx(int index) => Path.Combine(_dir, index + ".idx");

    [Fact]
    public void RoundTripAcrossBlocksAndFiles_SurvivesReopen()
    {
        using (var f = Open())
        {
            WriteRange(f, 1000, 1000 + KeysPerFile * 3 + 17);
            AssertRange(f, 1000, 1000 + KeysPerFile * 3 + 17);
            f.Flush();
        }

        using var again = Open();
        AssertRange(again, 1000, 1000 + KeysPerFile * 3 + 17);
        var all = again.Enumerate(long.MinValue, long.MaxValue);
        Assert.Equal(KeysPerFile * 3 + 17, all.Count);
        Assert.True(Directory.GetFiles(_dir, "*.seg").Length >= 3);
    }

    [Fact]
    public void NegativeKeys_RoundTrip()
    {
        using (var f = Open())
        {
            WriteRange(f, -300, 50);
            f.Flush();
        }

        using var again = Open();
        AssertRange(again, -300, 50);
        Assert.Equal(350, again.Enumerate(long.MinValue, long.MaxValue).Count);
    }

    [Fact]
    public void RepeatedBodies_RunsRoundTripAndCompress()
    {
        var same = Body(42);
        using (var f = Open())
        {
            for (var k = 0; k < KeysPerBlock * 3; k++)
            {
                f.WriteSlot(k, same);
            }
            f.Flush();
        }

        using var again = Open();
        var rows = again.Enumerate(0, KeysPerBlock * 3 - 1);
        Assert.Equal(KeysPerBlock * 3, rows.Count);
        Assert.All(rows, r => Assert.Equal(same, r.Body.ToArray()));
        var sealedBytes = Directory.GetFiles(_dir, "*.seg").Sum(f => new FileInfo(f).Length);
        Assert.InRange(sealedBytes, 1, KeysPerBlock * 2 * BodyLength / 8);
    }

    [Fact]
    public void AllZeroBodiesAndExtremeFieldValues_RoundTrip()
    {
        var zero = new byte[BodyLength];
        var extreme = new byte[BodyLength];
        BinaryPrimitives.WriteInt64LittleEndian(extreme, long.MinValue);
        BinaryPrimitives.WriteInt32LittleEndian(extreme.AsSpan(8), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(extreme.AsSpan(12), unchecked((int)0x7FC00001));
        BinaryPrimitives.WriteInt16LittleEndian(extreme.AsSpan(16), short.MinValue);
        var maxed = new byte[BodyLength];
        BinaryPrimitives.WriteInt64LittleEndian(maxed, long.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(maxed.AsSpan(8), int.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(maxed.AsSpan(16), short.MaxValue);
        using (var f = Open())
        {
            f.WriteSlot(0, zero);
            f.WriteSlot(1, zero);
            f.WriteSlot(2, extreme);
            f.WriteSlot(3, maxed);
            f.WriteSlot(4, zero);
            f.WriteSlot(5, extreme);
            f.WriteSlot(KeysPerBlock + 1, extreme);
            f.Flush();
        }

        using var again = Open();
        var rows = again.Enumerate(0, KeysPerBlock * 2).ToDictionary(r => r.Key, r => r.Body.ToArray());
        Assert.Equal(7, rows.Count);
        Assert.Equal(zero, rows[0]);
        Assert.Equal(zero, rows[1]);
        Assert.Equal(extreme, rows[2]);
        Assert.Equal(maxed, rows[3]);
        Assert.Equal(zero, rows[4]);
        Assert.Equal(extreme, rows[5]);
        Assert.Equal(extreme, rows[KeysPerBlock + 1]);
    }

    [Fact]
    public void KeyframeBoundariesAndSparseGaps_RoundTrip()
    {
        var keys = new long[]
        {
            0, 1, 2, 58, 59, 60, 61, 62, 100, 118, 119,
            120, 121, 179, 180, 181, 239,
            240, 300, 359, 360, 479, 480,
        };
        using (var f = Open())
        {
            for (var i = 0; i < keys.Length; i++)
            {
                // Alternate repeated and distinct bodies so run and delta records both straddle keyframe edges.
                f.WriteSlot(keys[i], Body(i % 3 == 0 ? 7 : keys[i]));
            }
            f.Flush();
        }

        using var again = Open();
        var rows = again.Enumerate(long.MinValue, long.MaxValue);
        Assert.Equal(keys, rows.Select(r => r.Key));
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.Equal(Body(i % 3 == 0 ? 7 : keys[i]), rows[i].Body.ToArray());
        }
    }

    [Fact]
    public void WriteSpanningManyKeyframes_WithRunBetweenChanges_RoundTrips()
    {
        using (var f = Open())
        {
            for (var k = 0; k < KeysPerBlock * 2; k++)
            {
                f.WriteSlot(k, Body(k / 25));
            }
            f.Flush();
        }

        using var again = Open();
        var rows = again.Enumerate(0, KeysPerBlock * 2);
        Assert.Equal(KeysPerBlock * 2, rows.Count);
        foreach (var (key, body) in rows)
        {
            Assert.Equal(Body(key / 25), body.ToArray());
        }
    }

    [Fact]
    public void TryReadSlot_SeeksIntoTheMiddleOfASealedBlock_AfterReopen()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 4);
            f.Flush();
        }

        using var again = Open();
        var buf = new byte[BodyLength];
        Assert.True(again.TryReadSlot(KeysPerBlock + 95, buf));
        Assert.Equal(Body(KeysPerBlock + 95), buf);
        Assert.True(again.TryReadSlot(61, buf));
        Assert.Equal(Body(61), buf);
        Assert.True(again.TryReadSlot(KeysPerBlock * 2 + 60, buf));
        Assert.Equal(Body(KeysPerBlock * 2 + 60), buf);
        Assert.False(again.TryReadSlot(KeysPerBlock * 9, buf));
    }

    [Fact]
    public void ReadsAcrossMoreBlocksThanTheDecodedCacheHolds_StayCorrect()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 6);
            f.Flush();
        }

        using var again = Open();
        var buf = new byte[BodyLength];
        for (var pass = 0; pass < 2; pass++)
        {
            for (var block = 0; block < 6; block++)
            {
                var key = block * KeysPerBlock + 70;
                Assert.True(again.TryReadSlot(key, buf));
                Assert.Equal(Body(key), buf);
            }
        }
    }

    [Fact]
    public void Enumerate_RangeEdges()
    {
        using var f = Open();
        WriteRange(f, 100, 400);
        f.Flush();

        Assert.Equal(300, f.Enumerate(long.MinValue, long.MaxValue).Count);
        Assert.Equal(300, f.Enumerate(long.MinValue, 399).Count);
        Assert.Equal(300, f.Enumerate(100, long.MaxValue).Count);
        Assert.Empty(f.Enumerate(long.MinValue, 99));
        Assert.Empty(f.Enumerate(400, long.MaxValue));
        Assert.Empty(f.Enumerate(10, 5));
        Assert.Equal(new long[] { 250 }, f.Enumerate(250, 250).Select(r => r.Key));
        Assert.Equal(new long[] { 119, 120 }, f.Enumerate(119, 120).Select(r => r.Key));
        Assert.Equal(new long[] { 100, 101 }, f.Enumerate(99, 101).Select(r => r.Key));
        var all = f.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key).ToList();
        Assert.Equal(all.OrderBy(k => k), all);
    }

    [Fact]
    public void Enumerate_IncludesUnsealedAndSealedBlocksInOrder()
    {
        using var f = Open();
        WriteRange(f, 0, KeysPerBlock * 3 + 5);
        f.Flush();

        var keys = f.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key).ToList();
        Assert.Equal(Enumerable.Range(0, KeysPerBlock * 3 + 5).Select(i => (long)i), keys);
    }

    [Fact]
    public void OverwriteInSealedBlock_SurvivesReopen_AfterFlush()
    {
        var replacement = Body(9999);
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 2 + 3);
            f.Flush();
            f.WriteSlot(5, replacement);
            f.Flush();
            var buf = new byte[BodyLength];
            Assert.True(f.TryReadSlot(5, buf));
            Assert.Equal(replacement, buf);
        }

        using var again = Open();
        var read = new byte[BodyLength];
        Assert.True(again.TryReadSlot(5, read));
        Assert.Equal(replacement, read);
        Assert.True(again.TryReadSlot(6, read));
        Assert.Equal(Body(6), read);
        Assert.Equal(KeysPerBlock * 2 + 3, again.Enumerate(long.MinValue, long.MaxValue).Count);
    }

    [Fact]
    public void OverwriteInSealedBlock_SurvivesReopen_WithoutFlushAfterTheWrite()
    {
        var replacement = Body(9999);
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 2 + 3);
            f.Flush();
            f.WriteSlot(5, replacement);
        }

        using var again = Open();
        var read = new byte[BodyLength];
        Assert.True(again.TryReadSlot(5, read));
        Assert.Equal(replacement, read);
        Assert.True(again.TryReadSlot(KeysPerBlock + 1, read));
        Assert.Equal(Body(KeysPerBlock + 1), read);
    }

    [Fact]
    public void JournalCrashRecovery_FlushedWritesSurviveWithoutSealing()
    {
        using (var f = Open())
        {
            WriteRange(f, 10, 50);
            f.Flush();
        }

        Assert.Empty(Directory.GetFiles(_dir, "*.seg"));
        using var again = Open();
        AssertRange(again, 10, 50);
    }

    [Fact]
    public void JournalCrashRecovery_CopyOfLiveFilesAfterFlush_ReopensWithData()
    {
        var copy = Path.Combine(_root, "copy");
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 2 + 20);
            f.Flush();
            Directory.CreateDirectory(copy);
            foreach (var file in Directory.GetFiles(_dir))
            {
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            }
            // Unflushed writes are lost with the process, flushed ones are not.
            f.WriteSlot(KeysPerBlock * 5, Body(1));
        }

        using var crashed = new SegmentedSlotFile(copy, BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp);
        AssertRange(crashed, 0, KeysPerBlock * 2 + 20);
        Assert.False(crashed.TryReadSlot(KeysPerBlock * 5, new byte[BodyLength]));
    }

    private SegmentedSlotFile OpenShared(SlotStoreContext ctx, string root, string name) =>
        new(Path.Combine(root, name), BodyLength, Layout, KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp, ctx);

    private string CopyTree(string source, string name)
    {
        var copy = Path.Combine(_root, name);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories).Prepend(source))
        {
            Directory.CreateDirectory(Path.Combine(copy, Path.GetRelativePath(source, dir)));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(copy, Path.GetRelativePath(source, file)));
        }
        return copy;
    }

    [Fact]
    public void SharedJournal_CrashAfterOneCommit_RecoversEveryFile()
    {
        var live = Path.Combine(_root, "live");
        string copy;
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            var files = new[] { "a", "b", "c" }.Select(n => OpenShared(ctx, live, n)).ToArray();
            for (var i = 0; i < files.Length; i++)
            {
                WriteRange(files[i], i * 1000, i * 1000 + KeysPerBlock + 20);
                files[i].Flush();
            }
            ctx.Journal.Commit();
            Assert.Single(Directory.GetFiles(live, "*.journal"));
            Assert.False(File.Exists(Path.Combine(live, "a", "journal")));
            copy = CopyTree(live, "crashed");
            foreach (var f in files)
            {
                f.Dispose();
            }
        }

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        for (var i = 0; i < 3; i++)
        {
            using var f = OpenShared(ctx2, copy, new[] { "a", "b", "c" }[i]);
            AssertRange(f, i * 1000, i * 1000 + KeysPerBlock + 20);
        }
    }

    [Fact]
    public void SharedJournal_SealRewritesOnceAndKeepsOpenBlocksOfEveryFile()
    {
        var live = Path.Combine(_root, "live");
        string copy;
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var a = OpenShared(ctx, live, "a");
            using var b = OpenShared(ctx, live, "b");
            WriteRange(a, 0, KeysPerBlock * 2 + 5);
            WriteRange(b, 0, 10);
            a.Flush();
            b.Flush();
            ctx.Journal.Commit();
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(live, "a"), "*.seg"));
            copy = CopyTree(live, "crashed");
        }

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var a2 = OpenShared(ctx2, copy, "a");
        using var b2 = OpenShared(ctx2, copy, "b");
        AssertRange(a2, 0, KeysPerBlock * 2 + 5);
        AssertRange(b2, 0, 10);
    }

    [Fact]
    public void FailedAppendCommit_KeepsTheFramesQueued_AndTheNextCommitPersistsThem()
    {
        var live = Path.Combine(_root, "live");
        using var ctx = new SlotStoreContext(live, 1 << 20);
        using var f = OpenShared(ctx, live, "a");
        WriteRange(f, 0, 10);
        ctx.Journal.FaultBeforeSyncForTests = () => throw new IOException("disk full");

        Assert.Throws<IOException>(() => ctx.Journal.Commit());

        ctx.Journal.FaultBeforeSyncForTests = null;
        ctx.Journal.Commit();
        var copy = CopyTree(live, "crashed");
        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var again = OpenShared(ctx2, copy, "a");
        AssertRange(again, 0, 10);
    }

    [Fact]
    public void FailedRewrite_KeepsTheFramesQueued_AndTheNextCommitPersistsThem()
    {
        var live = Path.Combine(_root, "live");
        using var ctx = new SlotStoreContext(live, 1 << 20);
        using var f = OpenShared(ctx, live, "a");
        WriteRange(f, 0, KeysPerBlock + 10);
        f.Flush();
        ctx.Journal.FaultBeforeSyncForTests = () => throw new IOException("sharing violation");

        Assert.Throws<IOException>(() => ctx.Journal.Commit());

        ctx.Journal.FaultBeforeSyncForTests = null;
        ctx.Journal.Commit();
        var copy = CopyTree(live, "crashed");
        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var again = OpenShared(ctx2, copy, "a");
        AssertRange(again, 0, KeysPerBlock + 10);
    }

    [Fact]
    public void RepeatedFailedCommits_KeepThePendingQueueBounded_AndTheFirstSuccessPersistsEverything()
    {
        var live = Path.Combine(_root, "live");
        using var ctx = new SlotStoreContext(live, 1 << 20);
        using var f = OpenShared(ctx, live, "a");
        ctx.Journal.FaultBeforeSyncForTests = () => throw new IOException("disk full");
        const int Rounds = 40;
        const int PerRound = 10;

        for (var i = 0; i < Rounds; i++)
        {
            WriteRange(f, i * PerRound, (i + 1) * PerRound);
            Assert.Throws<IOException>(() => ctx.Journal.Commit());
            Assert.Equal(0, f.PendingBytesForTests);
        }

        ctx.Journal.FaultBeforeSyncForTests = null;
        ctx.Journal.Commit();
        var copy = CopyTree(live, "crashed");
        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var again = OpenShared(ctx2, copy, "a");
        AssertRange(again, 0, Rounds * PerRound);
    }

    [Fact]
    public void DisposeAfterAFailedCommitThatLeftATornFrame_RewritesSoNothingIsLost()
    {
        var live = Path.Combine(_root, "live");
        string copy;
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var f = OpenShared(ctx, live, "a");
            WriteRange(f, 0, 10);
            ctx.Journal.Commit();
            WriteRange(f, 10, 20);
            ctx.Journal.FaultBeforeSyncForTests = () => throw new IOException("torn");
            Assert.Throws<IOException>(() => ctx.Journal.Commit());
            ctx.Journal.FaultBeforeSyncForTests = null;
            using (var torn = new FileStream(Path.Combine(live, SlotJournal.FileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                torn.Write(new byte[] { 1, 2, 3, 4, 5, 6, 7 });
            }
            WriteRange(f, 20, 30);

            ctx.Journal.Dispose();
            copy = CopyTree(live, "crashed");
        }

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var again = OpenShared(ctx2, copy, "a");
        AssertRange(again, 0, 30);
    }

    [Fact]
    public void HasData_FollowsTheOpenBlocksSealedBlocksAndClear()
    {
        using var f = Open();
        Assert.False(f.HasData());

        WriteRange(f, 5, 8);
        Assert.True(f.HasData());
        f.Flush();
        f.PruneFloorSec = 1_000_000;
        Assert.False(f.HasData());

        f.PruneFloorSec = RingFile.UnwrittenStamp;
        WriteRange(f, KeysPerBlock * 3, KeysPerBlock * 3 + 5);
        f.Flush();
        Assert.True(f.HasData());
        f.Clear();
        Assert.False(f.HasData());
    }

    [Fact]
    public void Clear_OnADisposedFile_ThrowsBeforeTouchingDisk()
    {
        var f = Open();
        WriteRange(f, 0, KeysPerBlock + 5);
        f.Flush();
        f.Dispose();
        var before = Directory.GetFiles(_dir).Length;

        Assert.Throws<ObjectDisposedException>(() => f.Clear());

        Assert.Equal(before, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void CrashBetweenASealAndTheRewrite_ReplaysIntoTheSealedBlockWithoutChangingValues()
    {
        var live = Path.Combine(_root, "live");
        string copy;
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var f = OpenShared(ctx, live, "a");
            WriteRange(f, 0, KeysPerBlock - 5);
            ctx.Journal.Commit();
            // Reaching the next block seals the first one; the process dies before the rewrite commits.
            WriteRange(f, KeysPerBlock - 5, KeysPerBlock + 10);
            f.Flush();
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(live, "a"), "*.seg"));
            copy = CopyTree(live, "crashed");
        }

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var again = OpenShared(ctx2, copy, "a");
        AssertRange(again, 0, KeysPerBlock - 5);
        var rows = again.Enumerate(long.MinValue, long.MaxValue);
        Assert.Equal(Enumerable.Range(0, KeysPerBlock - 5).Select(i => (long)i), rows.Select(r => r.Key).Take(KeysPerBlock - 5));
    }

    [Fact]
    public void DiscardUnclaimed_DropsFramesNoFileClaimed_AndTheNextCommitEmptiesTheJournal()
    {
        var live = Path.Combine(_root, "live");
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var f = OpenShared(ctx, live, "gone");
            WriteRange(f, 0, 10);
            ctx.Journal.Commit();
            Assert.True(new FileInfo(Path.Combine(live, "history.journal")).Length > 0);
            File.Copy(Path.Combine(live, "history.journal"), Path.Combine(_root, "saved.journal"));
        }
        var copy = Path.Combine(_root, "reopened");
        Directory.CreateDirectory(copy);
        File.Copy(Path.Combine(_root, "saved.journal"), Path.Combine(copy, "history.journal"));

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        ctx2.Journal.DiscardUnclaimed();
        ctx2.Journal.Commit();

        Assert.Equal(0, new FileInfo(Path.Combine(copy, "history.journal")).Length);
    }

    [Fact]
    public void DetachedFile_LeavesTheJournalAtTheNextCommit()
    {
        var live = Path.Combine(_root, "live");
        using var ctx = new SlotStoreContext(live, 1 << 20);
        var f = OpenShared(ctx, live, "a");
        WriteRange(f, 0, 10);
        ctx.Journal.Commit();
        Assert.True(new FileInfo(Path.Combine(live, "history.journal")).Length > 0);

        f.Dispose();
        ctx.Journal.Commit();

        Assert.Equal(0, new FileInfo(Path.Combine(live, "history.journal")).Length);
    }

    [Fact]
    public void JournalFrameWithAnotherBodyLength_IsSkippedOnReplay()
    {
        var live = Path.Combine(_root, "live");
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var f = OpenShared(ctx, live, "a");
            WriteRange(f, 0, 10);
            ctx.Journal.Commit();
        }

        // Same directory, same hash, but a file whose body is shorter than the frames recorded for it.
        using var ctx2 = new SlotStoreContext(live, 1 << 20);
        using var shorter = new SegmentedSlotFile(Path.Combine(live, "a"), 16, "qif", KeysPerBlock, BlocksPerFile, RingFile.UnwrittenStamp, ctx2);

        Assert.Empty(shorter.Enumerate(long.MinValue, long.MaxValue));
    }

    [Fact]
    public void ClearOnAFileThatOwnsItsJournal_LeavesNoJournalAndStaysUsable()
    {
        using var f = Open();
        WriteRange(f, 0, 10);
        f.Flush();
        Assert.True(new FileInfo(Path.Combine(_dir, "journal")).Length > 0);

        f.Clear();

        Assert.False(File.Exists(Path.Combine(_dir, "journal")));
        WriteRange(f, 0, 5);
        f.Flush();
        AssertRange(f, 0, 5);
    }

    [Fact]
    public void SharedJournal_CorruptedFrameDropsThatFrameAndEveryLaterOne()
    {
        var live = Path.Combine(_root, "live");
        string copy;
        using (var ctx = new SlotStoreContext(live, 1 << 20))
        {
            using var a = OpenShared(ctx, live, "a");
            using var b = OpenShared(ctx, live, "b");
            WriteRange(a, 0, 5);
            WriteRange(b, 0, 5);
            a.Flush();
            b.Flush();
            ctx.Journal.Commit();
            copy = CopyTree(live, "crashed");
        }

        var journal = Path.Combine(copy, SlotJournal.FileName);
        var bytes = File.ReadAllBytes(journal);
        Assert.Equal(10 * JournalFrameBytes, bytes.Length);
        // Frames 0..4 are file a, 5..9 file b; corrupt b's second frame.
        bytes[(7 * JournalFrameBytes) - 3] ^= 0xFF;
        File.WriteAllBytes(journal, bytes);

        using var ctx2 = new SlotStoreContext(copy, 1 << 20);
        using var a2 = OpenShared(ctx2, copy, "a");
        using var b2 = OpenShared(ctx2, copy, "b");
        AssertRange(a2, 0, 5);
        AssertRange(b2, 0, 1);
        Assert.False(b2.TryReadSlot(1, new byte[BodyLength]));
        Assert.False(b2.TryReadSlot(2, new byte[BodyLength]));
        Assert.Equal(6 * JournalFrameBytes, new FileInfo(journal).Length);
    }

    [Fact]
    public void DecodedBlockCache_EvictsLeastRecentlyUsedPastTheByteBudget()
    {
        var owner = new object();
        SegmentedSlotFile.Block Make(long start) => new() { Start = start, Data = new byte[100], Present = new bool[20] };
        var cache = new DecodedBlockCache(250);
        cache.Add(owner, Make(0));
        cache.Add(owner, Make(1));
        Assert.True(cache.TryGet(owner, 0, out _));
        cache.Add(owner, Make(2));
        Assert.True(cache.TryGet(owner, 0, out _));
        Assert.False(cache.TryGet(owner, 1, out _));
        Assert.True(cache.TryGet(owner, 2, out _));
        cache.RemoveOwner(owner);
        Assert.False(cache.TryGet(owner, 0, out _));
    }

    [Fact]
    public void JournalWithCorruptedTailFrame_KeepsFramesBeforeIt()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, 10);
            f.Flush();
        }

        var journal = Path.Combine(_dir, "journal");
        var bytes = File.ReadAllBytes(journal);
        Assert.Equal(10 * JournalFrameBytes, bytes.Length);
        bytes[^3] ^= 0xFF;
        File.WriteAllBytes(journal, bytes);

        using var again = Open();
        AssertRange(again, 0, 9);
        Assert.False(again.TryReadSlot(9, new byte[BodyLength]));
        Assert.Equal(9 * JournalFrameBytes, new FileInfo(journal).Length);
    }

    [Fact]
    public void JournalWithPartialTrailingFrame_IsTruncatedAndWritingContinues()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, 5);
            f.Flush();
        }

        var journal = Path.Combine(_dir, "journal");
        using (var fs = new FileStream(journal, FileMode.Append))
        {
            fs.Write(new byte[] { 1, 2, 3, 4, 5, 6, 7 });
        }

        using (var again = Open())
        {
            AssertRange(again, 0, 5);
            again.WriteSlot(5, Body(5));
            again.Flush();
        }

        using var third = Open();
        AssertRange(third, 0, 6);
    }

    [Fact]
    public void JournalFramesBelowTheFloor_AreNotReplayed()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, 20);
            f.Flush();
        }

        using var again = Open(floor: 10);
        Assert.Equal(Enumerable.Range(10, 10).Select(i => (long)i), again.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key));
    }

    private void WriteThreeSealedBlocksPlusOpenTail()
    {
        using var f = Open(blocksPerFile: 4);
        WriteRange(f, 0, KeysPerBlock * 3 + 5);
        f.Flush();
    }

    private SegmentedSlotFile OpenFourPerFile() => Open(blocksPerFile: 4);

    [Fact]
    public void TornSegmentTail_KeepsEarlierBlocks_AndDoesNotThrow()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        var seg = Seg(0);
        var length = new FileInfo(seg).Length;
        using (var fs = new FileStream(seg, FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(length - 9);
        }

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock * 2);
        Assert.False(again.TryReadSlot(KeysPerBlock * 2 + 1, new byte[BodyLength]));
        // The open tail block still replays from the journal.
        AssertRange(again, KeysPerBlock * 3, KeysPerBlock * 3 + 5);
        Assert.True(new FileInfo(seg).Length < length - 9);
    }

    [Fact]
    public void TornSegmentTail_ThenWriting_ReSealsCleanly()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        var seg = Seg(0);
        using (var fs = new FileStream(seg, FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(fs.Length - 9);
        }

        using (var f = OpenFourPerFile())
        {
            WriteRange(f, KeysPerBlock * 2, KeysPerBlock * 4 + 3);
            f.Flush();
        }

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock * 4 + 3);
    }

    [Fact]
    public void GarbageAppendedToSegment_IsTruncatedOnOpen()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        var seg = Seg(0);
        var clean = new FileInfo(seg).Length;
        using (var fs = new FileStream(seg, FileMode.Append))
        {
            fs.Write(Enumerable.Range(0, 200).Select(i => (byte)(i * 31)).ToArray());
        }

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock * 3);
        Assert.Equal(clean, new FileInfo(seg).Length);
    }

    [Fact]
    public void MissingIdx_BlocksAreRecoveredFromTheSegment()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        File.Delete(Idx(0));

        using (var again = OpenFourPerFile())
        {
            AssertRange(again, 0, KeysPerBlock * 3 + 5);
        }

        Assert.Equal(3 * 24, new FileInfo(Idx(0)).Length);
    }

    [Fact]
    public void TruncatedIdx_BlocksAfterTheLastWholeEntryAreRecovered()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        Assert.Equal(3 * 24, new FileInfo(Idx(0)).Length);
        using (var fs = new FileStream(Idx(0), FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(24 + 11);
        }

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock * 3 + 5);
    }

    [Fact]
    public void IdxWithCorruptedEntry_FallsBackToSegmentScan()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        var bytes = File.ReadAllBytes(Idx(0));
        bytes[24 + 3] ^= 0x55;
        File.WriteAllBytes(Idx(0), bytes);

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock * 3 + 5);
    }

    [Fact]
    public void CorruptedBlockBytes_ThatBlockIsAbsent_OthersAreFine()
    {
        WriteThreeSealedBlocksPlusOpenTail();
        var idx = File.ReadAllBytes(Idx(0));
        var middleOffset = BinaryPrimitives.ReadInt64LittleEndian(idx.AsSpan(24 + 8));
        var middleLength = BinaryPrimitives.ReadInt32LittleEndian(idx.AsSpan(24 + 16));
        var seg = File.ReadAllBytes(Seg(0));
        seg[middleOffset + middleLength / 2] ^= 0xFF;
        File.WriteAllBytes(Seg(0), seg);

        using var again = OpenFourPerFile();
        AssertRange(again, 0, KeysPerBlock);
        AssertRange(again, KeysPerBlock * 2, KeysPerBlock * 3);
        var buf = new byte[BodyLength];
        for (var k = KeysPerBlock; k < KeysPerBlock * 2; k++)
        {
            Assert.False(again.TryReadSlot(k, buf));
        }
        var keys = again.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key).ToList();
        Assert.DoesNotContain(KeysPerBlock + 5L, keys);
        Assert.Contains(5L, keys);
        Assert.Contains(KeysPerBlock * 2 + 5L, keys);
    }

    [Fact]
    public void RaisingThePruneFloor_DeletesWholeExpiredFiles()
    {
        using var f = Open();
        WriteRange(f, 0, KeysPerFile * 3 + 1);
        f.Flush();
        Assert.True(File.Exists(Seg(0)) && File.Exists(Seg(1)) && File.Exists(Seg(2)));

        f.PruneFloorSec = KeysPerFile * 2;
        f.Flush();

        Assert.False(File.Exists(Seg(0)));
        Assert.False(File.Exists(Idx(0)));
        Assert.False(File.Exists(Seg(1)));
        Assert.False(File.Exists(Idx(1)));
        Assert.True(File.Exists(Seg(2)));
        var buf = new byte[BodyLength];
        Assert.False(f.TryReadSlot(5, buf));
        Assert.False(f.TryReadSlot(KeysPerFile * 2 - 1, buf));
        Assert.True(f.TryReadSlot(KeysPerFile * 2, buf));
        Assert.Equal(KeysPerFile + 1, f.Enumerate(long.MinValue, long.MaxValue).Count);
    }

    [Fact]
    public void PruneFloorInsideAFile_KeepsTheFileButReadsBelowTheFloorReturnNothing()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerFile * 2 + 1);
            f.Flush();
            f.PruneFloorSec = 300;
            f.Flush();
            Assert.False(File.Exists(Seg(0)));
            Assert.True(File.Exists(Seg(1)));
            Assert.Empty(f.Enumerate(long.MinValue, 299));
            Assert.Equal(Body(300), f.Enumerate(300, 300).Single().Body.ToArray());
            Assert.False(f.TryReadSlot(250, new byte[BodyLength]));
        }

        using var again = Open(floor: 300);
        Assert.Equal(300, again.Enumerate(long.MinValue, long.MaxValue).First().Key);
    }

    [Fact]
    public void ExpiredFilesRecoveredOnReopen_AreDeletedOnTheNextFlush()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerFile * 3 + 1);
            f.Flush();
        }

        using var again = Open(floor: KeysPerFile * 2);
        again.Flush();
        Assert.False(File.Exists(Seg(0)));
        Assert.False(File.Exists(Seg(1)));
        Assert.True(File.Exists(Seg(2)));
    }

    [Fact]
    public void WritesBelowTheFloor_AreIgnored()
    {
        using var f = Open(floor: 100);
        f.WriteSlot(99, Body(99));
        f.WriteSlot(100, Body(100));
        f.Flush();

        Assert.Equal(new long[] { 100 }, f.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key));
    }

    [Fact]
    public void Clear_RemovesEverythingAndTheFileIsUsableAfterwards()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerFile * 2);
            f.Flush();
            f.Clear();
            Assert.Empty(f.Enumerate(long.MinValue, long.MaxValue));
            Assert.False(f.TryReadSlot(5, new byte[BodyLength]));
            Assert.Equal(RingFile.UnwrittenStamp, f.PruneFloorSec);
            Assert.Empty(Directory.GetFiles(_dir));
            WriteRange(f, 7, 12);
            f.Flush();
        }

        using var again = Open();
        Assert.Equal(new long[] { 7, 8, 9, 10, 11 }, again.Enumerate(long.MinValue, long.MaxValue).Select(r => r.Key));
    }

    [Fact]
    public void Clear_KeepsTheReadyMarker()
    {
        using var f = Open();
        var marker = Path.Combine(_dir, SlotFiles.ReadyMarker);
        File.WriteAllBytes(marker, new byte[] { 1 });
        WriteRange(f, 0, 10);
        f.Flush();

        f.Clear();

        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void NothingIsPreallocated_AndDiskBytesFollowsTheData()
    {
        using var f = Open();
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Equal(0, f.DiskBytes());

        WriteRange(f, 0, 10);
        f.Flush();
        var small = f.DiskBytes();
        Assert.InRange(small, 1, 10 * JournalFrameBytes);

        WriteRange(f, 10, KeysPerFile * 3);
        f.Flush();
        Assert.True(f.DiskBytes() > small);
    }

    [Fact]
    public void BulkImport_SealsEverythingWithoutAJournal()
    {
        using (var f = Open())
        {
            f.BeginBulk();
            WriteRange(f, 0, KeysPerBlock * 2 + 30);
            f.EndBulk();
            Assert.False(File.Exists(Path.Combine(_dir, "journal")));
            Assert.Equal(2, Directory.GetFiles(_dir, "*.seg").Length);
        }

        using var again = Open();
        AssertRange(again, 0, KeysPerBlock * 2 + 30);
    }

    [Fact]
    public void BlockStartOf_FloorsToTheBlockIncludingNegativeKeys()
    {
        using var f = Open();
        Assert.Equal(0, f.BlockStartOf(0));
        Assert.Equal(0, f.BlockStartOf(KeysPerBlock - 1));
        Assert.Equal(KeysPerBlock, f.BlockStartOf(KeysPerBlock));
        Assert.Equal(-KeysPerBlock, f.BlockStartOf(-1));
        Assert.Equal(-KeysPerBlock, f.BlockStartOf(-KeysPerBlock));
        Assert.Equal(-2 * KeysPerBlock, f.BlockStartOf(-KeysPerBlock - 1));
    }

    [Fact]
    public void SealAll_NonBulk_LeavesNoJournalFramesForSealedBlocks()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock + 10);
            f.SealAll();
        }
        var segBytes = Directory.GetFiles(_dir, "*.seg").Select(p => (p, Len: new FileInfo(p).Length)).ToList();
        var idxBytes = Directory.GetFiles(_dir, "*.idx").Select(p => new FileInfo(p).Length).ToList();

        var journal = Path.Combine(_dir, "journal");
        Assert.True(!File.Exists(journal) || new FileInfo(journal).Length == 0);

        using (var again = Open())
        {
            AssertRange(again, 0, KeysPerBlock + 10);
        }

        Assert.True(!File.Exists(journal) || new FileInfo(journal).Length == 0);
        Assert.Equal(segBytes, Directory.GetFiles(_dir, "*.seg").Select(p => (p, Len: new FileInfo(p).Length)).ToList());
        Assert.Equal(idxBytes, Directory.GetFiles(_dir, "*.idx").Select(p => new FileInfo(p).Length).ToList());
    }

    [Fact]
    public void Constructor_RejectsBadGeometry()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentedSlotFile(_dir, BodyLength, Layout, 100, 2, RingFile.UnwrittenStamp));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentedSlotFile(_dir, BodyLength, Layout, 0, 2, RingFile.UnwrittenStamp));
        Assert.Throws<ArgumentException>(() => new SegmentedSlotFile(_dir, 17, Layout, KeysPerBlock, 2, RingFile.UnwrittenStamp));
        Assert.Throws<ArgumentException>(() => new SegmentedSlotFile(_dir, 1, "z", KeysPerBlock, 2, RingFile.UnwrittenStamp));
    }

    [Fact]
    public void WrongBodyLength_Throws()
    {
        using var f = Open();
        Assert.Throws<ArgumentException>(() => f.WriteSlot(0, new byte[BodyLength - 1]));
        Assert.Throws<ArgumentException>(() => f.TryReadSlot(0, new byte[BodyLength + 1]));
    }

    [Fact]
    public void LeftoverTmpFiles_AreDeletedOnOpen()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "journal.tmp"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(_dir, "0.idx.tmp"), new byte[] { 1, 2, 3 });

        using var f = Open();

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void FutureStampedBlock_DoesNotMakeEveryFlushResealTheCurrentBlock()
    {
        long SegBytes() => Directory.EnumerateFiles(_dir, "*.seg").Sum(f => new FileInfo(f).Length);

        using var f = Open();
        f.WriteSlot(50 * KeysPerFile, Body(1));
        f.Flush();
        var sizes = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            f.WriteSlot(1_000 + i, Body(i));
            f.Flush();
            sizes.Add(SegBytes());
        }

        Assert.Equal(sizes[2], sizes[^1]);
        Assert.Equal(Body(5), ReadBody(f, 1_005));
    }

    [Fact]
    public void IdxEntryWithABadCrcOfTheSameLength_IsRewrittenAtOpen()
    {
        using (var f = Open())
        {
            WriteRange(f, 0, KeysPerBlock * 2 + 5);
            f.Flush();
        }
        var idx = Directory.EnumerateFiles(_dir, "0.idx").Single();
        var bytes = File.ReadAllBytes(idx);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(idx, bytes);

        using (var f = Open())
        {
            AssertRange(f, 0, KeysPerBlock * 2 + 5);
        }

        var fixedBytes = File.ReadAllBytes(idx);
        for (var p = 0; p < fixedBytes.Length; p += SegmentedSlotFile.IdxEntryBytes)
        {
            var e = fixedBytes.AsSpan(p, SegmentedSlotFile.IdxEntryBytes);
            Assert.Equal(Crc32.Compute(e[..20]), BinaryPrimitives.ReadUInt32LittleEndian(e[20..]));
        }
    }
}
