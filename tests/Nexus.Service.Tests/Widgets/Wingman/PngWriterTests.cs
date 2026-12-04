using System.Buffers.Binary;
using System.IO.Compression;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class PngWriterTests
{
    [Fact]
    public void Encodes_a_decodable_rgb_image()
    {
        const int w = 5;
        const int h = 3;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4] = (byte)(i * 7);
            bgra[i * 4 + 1] = (byte)(i * 13);
            bgra[i * 4 + 2] = (byte)(i * 29);
            bgra[i * 4 + 3] = 255;
        }

        var png = PngWriter.EncodeBgra(w, h, bgra);

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        Assert.Equal(w, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(h, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        Assert.Equal(8, png[24]);
        Assert.Equal(2, png[25]);

        var idat = ReadChunks(png).Single(c => c.Type == "IDAT").Data;
        using var inflated = new ZLibStream(new MemoryStream(idat), CompressionMode.Decompress);
        var raw = new MemoryStream();
        inflated.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal(h * (w * 3 + 1), rows.Length);
        for (var y = 0; y < h; y++)
        {
            var row = rows.AsSpan(y * (w * 3 + 1));
            Assert.Equal(1, row[0]);
            var prev = new byte[3];
            for (var x = 0; x < w; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var value = (byte)(row[1 + x * 3 + c] + prev[c]);
                    prev[c] = value;
                    Assert.Equal(bgra[(y * w + x) * 4 + (2 - c)], value);
                }
            }
        }
    }

    [Fact]
    public void Every_chunk_carries_a_valid_crc()
    {
        var png = PngWriter.EncodeBgra(2, 2, new byte[16]);
        foreach (var chunk in ReadChunks(png))
        {
            Assert.Equal(chunk.Crc, Crc32(System.Text.Encoding.ASCII.GetBytes(chunk.Type).Concat(chunk.Data).ToArray()));
        }
    }

    [Fact]
    public void Rejects_a_buffer_that_does_not_match_the_size()
    {
        Assert.Throws<ArgumentException>(() => PngWriter.EncodeBgra(2, 2, new byte[12]));
    }

    private static List<(string Type, byte[] Data, uint Crc)> ReadChunks(byte[] png)
    {
        var chunks = new List<(string, byte[], uint)>();
        var pos = 8;
        while (pos < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length).ToArray();
            chunks.Add((type, data, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length))));
            pos += 12 + length;
        }
        return chunks;
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
