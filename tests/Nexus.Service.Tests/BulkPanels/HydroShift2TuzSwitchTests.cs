using System;
using System.Security.Cryptography;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class HydroShift2TuzSwitchTests
{
    private static byte[] Gradient()
    {
        var rng = new Random(42);
        var data = new byte[40 * 288];
        for (var f = 0; f < 40; f++)
        {
            for (var i = 0; i < 288; i++)
            {
                data[(f * 288) + i] = (byte)((i / 3 * 9) + (f * 2) + (rng.Next(16) == 0 ? rng.Next(256) : 0));
            }
        }
        return data;
    }

    private static byte[] FarRepeat()
    {
        var data = new byte[8000];
        new Random(5).NextBytes(data.AsSpan(0, 4000));
        data.AsSpan(0, 4000).CopyTo(data.AsSpan(4000));
        return data;
    }

    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData("A", true, false, false)]
    [InlineData("b,c", false, true, true)]
    [InlineData(" a ; B ,C", true, true, true)]
    [InlineData("x,1", false, false, false)]
    public void The_switch_text_selects_switches(string? value, bool a, bool b, bool c)
    {
        Assert.Equal(new HydroShift2Switches(a, b, c), HydroShift2Switches.Parse(value));
    }

    [Fact]
    public void The_file_selects_switches_and_a_missing_one_leaves_them_off()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, " b ,\r\nC\n");
            Assert.Equal(new HydroShift2Switches(false, true, true), HydroShift2Switches.Load(path));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
        Assert.Equal(default, HydroShift2Switches.Load(path));
        Assert.Equal(default, HydroShift2Switches.Load(System.IO.Path.GetTempPath()));
    }

    [Fact]
    public void A_file_with_a_doubled_extension_is_found_and_ambiguity_or_absence_leaves_every_switch_off()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Equal(default, HydroShift2Switches.LoadFromDirectory(dir, out var none));
            Assert.Null(none);

            foreach (var renamed in new[] { ".bak", ".off", ".old" })
            {
                var path = System.IO.Path.Combine(dir, HydroShift2Switches.FileName + renamed);
                System.IO.File.WriteAllText(path, "A");
                Assert.Equal(default, HydroShift2Switches.LoadFromDirectory(dir, out var renamedSource));
                Assert.Null(renamedSource);
                System.IO.File.Delete(path);
            }

            var doubled = System.IO.Path.Combine(dir, HydroShift2Switches.FileName + ".txt");
            System.IO.File.WriteAllText(doubled, "A");
            Assert.Equal(new HydroShift2Switches(true, false, false), HydroShift2Switches.LoadFromDirectory(dir, out var found));
            Assert.Equal(doubled, found);

            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, HydroShift2Switches.FileName), "B");
            Assert.Equal(default, HydroShift2Switches.LoadFromDirectory(dir, out var ambiguous));
            Assert.Null(ambiguous);
        }
        finally
        {
            System.IO.Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void The_test_decoder_rejects_a_distance_larger_than_the_stream_header_and_accepts_one_equal_to_it()
    {
        var data = new byte[1000];
        new Random(7).NextBytes(data.AsSpan(0, 500));
        data.AsSpan(0, 500).CopyTo(data.AsSpan(500));
        var compressed = HydroShift2Protocol.Compress(data, new HydroShift2Switches(true, false, false), out var stats);
        Assert.True(stats.MaxDistance > 1);
        Assert.Equal(stats.MaxDistance, stats.HeaderDictSize);
        Assert.Equal(data, TinyUz.Decompress(compressed).Data);

        var short_ = (byte[])compressed.Clone();
        var header = stats.HeaderDictSize - 1;
        for (var i = 0; i < 4; i++)
        {
            short_[i] = (byte)(header >> (8 * i));
        }
        Assert.Throws<InvalidOperationException>(() => TinyUz.Decompress(short_));
    }

    [Fact]
    public void The_default_stream_is_byte_identical_to_the_one_the_wireless_path_always_produced()
    {
        var compressed = TinyUz.Compress(Gradient());

        Assert.Equal(3403, compressed.Length);
        Assert.Equal("914FB4536B2435CEB33EA1CE939AA5212CB9C0E3CB5CC8DEA45F6532E4A69D8F", Convert.ToHexString(SHA256.HashData(compressed)));
        Assert.Equal(compressed, HydroShift2Protocol.Compress(Gradient(), default, out var stats));
        Assert.Equal(TinyUz.DictSize, stats.HeaderDictSize);
    }

    [Fact]
    public void The_default_stream_reaches_past_the_plain_length_range_on_far_repeats()
    {
        var compressed = HydroShift2Protocol.Compress(FarRepeat(), default, out var stats);

        Assert.Equal(4000, stats.MaxDistance);
        Assert.Equal(FarRepeat(), TinyUz.Decompress(compressed).Data);
    }

    [Fact]
    public void The_lconnect_stream_declares_the_distance_it_uses_and_stays_in_the_plain_range()
    {
        var data = Gradient();

        var compressed = HydroShift2Protocol.Compress(data, new HydroShift2Switches(true, false, false), out var stats);

        Assert.InRange(stats.MaxDistance, 1, TinyUz.PlainLengthMaxDistance);
        Assert.Equal(stats.MaxDistance, stats.HeaderDictSize);
        Assert.Equal(stats.HeaderDictSize, compressed[0] | (compressed[1] << 8) | (compressed[2] << 16) | (compressed[3] << 24));
        Assert.Equal(data, TinyUz.Decompress(compressed).Data);
    }

    [Fact]
    public void The_lconnect_stream_never_matches_past_the_plain_range()
    {
        var data = FarRepeat();

        var compressed = HydroShift2Protocol.Compress(data, new HydroShift2Switches(true, false, false), out var stats);

        Assert.Equal(new TinyUz.Stats(1, 0), stats);
        Assert.Equal(data, TinyUz.Decompress(compressed).Data);
    }

    [Fact]
    public void A_stream_without_matches_declares_one()
    {
        var data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        var compressed = TinyUz.Compress(data, TinyUz.PlainLengthMaxDistance, true, out var stats);

        Assert.Equal(new TinyUz.Stats(1, 0), stats);
        Assert.Equal(data, TinyUz.Decompress(compressed).Data);
    }
}
