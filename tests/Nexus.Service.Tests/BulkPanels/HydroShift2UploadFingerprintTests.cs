using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class HydroShift2UploadFingerprintTests
{
    private static byte[] Frames(int count)
    {
        var frames = new byte[count * 24 * 3];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = (byte)(i % 24 * 5);
        }
        return frames;
    }

    [Fact]
    public void An_encoded_upload_reports_the_stream_it_carries_and_hashes_of_both_forms()
    {
        var frames = Frames(10);

        var packet = HydroShift2Protocol.EncodeRing(frames, 10, 80, 1, out HydroShift2Protocol.RingUpload upload);

        Assert.Equal(TinyUz.DictSize, upload.Stats.HeaderDictSize);
        Assert.Equal(frames, TinyUz.Decompress(upload.Compressed).Data);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frames))[..8], upload.RawHash);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(upload.Compressed))[..8], upload.CompressedHash);
        Assert.Equal(upload.Compressed, packet.AsSpan(512, upload.Compressed.Length).ToArray());
    }

    [Fact]
    public void The_fingerprint_names_every_field_and_the_switch_state()
    {
        var upload = new HydroShift2Protocol.RingUpload(new byte[300], new TinyUz.Stats(288, 288), "aaaaaaaa", "bbbbbbbb");

        Assert.Equal(
            "uz 300 B hdr 288 maxdist 288 frames 80 interval 160 raw aaaaaaaa stream bbbbbbbb switches A=on B=off C=on D=off E=off F=off",
            HydroShift2Aio.Fingerprint(upload, 80, 160, new HydroShift2Switches(true, false, true)));
    }

    [Fact]
    public void The_keeper_holds_the_last_thirty_two_uploads_in_a_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hs2-keeper-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keeper = new HydroShift2UploadKeeper(() => dir) { Schedule = work => work() };
            for (var i = 0; i < 35; i++)
            {
                keeper.Keep("upload " + i, new byte[] { (byte)i, 0xAB });
            }

            var lines = File.ReadAllLines(Path.Combine(dir, HydroShift2UploadKeeper.FileName));

            Assert.Equal(64, lines.Length);
            Assert.Equal("upload 3", lines[0]);
            Assert.Equal("03AB", lines[1]);
            Assert.Equal("upload 34", lines[^2]);
            Assert.Equal("22AB", lines[^1]);
            Assert.False(File.Exists(Path.Combine(dir, HydroShift2UploadKeeper.FileName + ".tmp")));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void The_keeper_never_throws_when_the_folder_is_unusable()
    {
        var file = Path.GetTempFileName();
        try
        {
            new HydroShift2UploadKeeper(() => file) { Schedule = work => work() }.Keep("x", new byte[] { 1 });
            new HydroShift2UploadKeeper(() => null) { Schedule = work => work() }.Keep("x", new byte[] { 1 });
            new HydroShift2UploadKeeper(() => throw new InvalidOperationException()) { Schedule = work => work() }.Keep("x", new byte[] { 1 });
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Keeping_an_upload_only_queues_the_write_and_the_worker_writes_the_newest_state_once_at_a_time()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hs2-keeper-" + Guid.NewGuid().ToString("N"));
        try
        {
            var queued = new List<Action>();
            var keeper = new HydroShift2UploadKeeper(() => dir) { Schedule = queued.Add };

            keeper.Keep("first", new byte[] { 1 });
            keeper.Keep("second", new byte[] { 2 });
            keeper.Keep("third", new byte[] { 3 });

            Assert.False(Directory.Exists(dir));
            Assert.Single(queued);
            Assert.Equal(3, keeper.Count);

            queued[0]();

            Assert.Equal(new[] { "first", "01", "second", "02", "third", "03" }, File.ReadAllLines(Path.Combine(dir, HydroShift2UploadKeeper.FileName)));

            keeper.Keep("fourth", new byte[] { 4 });

            Assert.Equal(2, queued.Count);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
