using System.Runtime.InteropServices;
using Nexus.Service.Auth;

namespace Nexus.Service.Tests.Security;

/// <summary>The TCP table read behind the local caller check, against a table that changes size between calls.</summary>
public sealed class TcpTableBufferTests
{
    private const int Marker = 0x5AFE;

    // Behaves as GetExtendedTcpTable: too small a buffer returns 122 and the size needed now.
    private sealed class Table(params int[] sizes)
    {
        public int Calls;

        public uint Fetch(IntPtr buffer, ref int size)
        {
            var needed = sizes[Math.Min(Calls++, sizes.Length - 1)];
            if (buffer == IntPtr.Zero || size < needed)
            {
                size = needed;
                return TcpTableBuffer.ErrorInsufficientBuffer;
            }
            size = needed;
            Marshal.WriteInt32(buffer, Marker);
            return 0;
        }
    }

    private static void AssertRead(Table table, int expectedCalls, int expectedSize)
    {
        var buffer = TcpTableBuffer.Read(table.Fetch, out var size);
        Assert.NotEqual(IntPtr.Zero, buffer);
        try
        {
            Assert.Equal(Marker, Marshal.ReadInt32(buffer));
            Assert.Equal(expectedSize, size);
            Assert.Equal(expectedCalls, table.Calls);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void UnchangedTable_IsReadOnce() => AssertRead(new Table(1000), 2, 1000);

    [Fact]
    public void TableThatGrowsByAFewConnections_FitsTheFirstRead() => AssertRead(new Table(1000, 1000 + 3 * 56), 2, 1168);

    [Fact]
    public void TableThatOutgrowsTheSlack_IsReadAgainAtItsNewSize() => AssertRead(new Table(1000, 20_000), 3, 20_000);

    [Fact]
    public void TableThatKeepsOutgrowingEveryRead_FailsClosedAfterABoundedNumberOfReads()
    {
        var table = new Table(1_000, 20_000, 40_000, 60_000, 80_000, 100_000, 120_000);
        Assert.Equal(IntPtr.Zero, TcpTableBuffer.Read(table.Fetch, out _));
        Assert.Equal(1 + TcpTableBuffer.MaxReads, table.Calls);
    }

    [Theory]
    [InlineData(5u, 1000)] // access denied
    [InlineData(TcpTableBuffer.ErrorInsufficientBuffer, 0)]
    [InlineData(0u, 0)]
    public void SizeQueryWithoutAUsableSize_FailsClosed(uint error, int reported)
    {
        var calls = 0;
        uint Fetch(IntPtr buffer, ref int size)
        {
            calls++;
            size = reported;
            return error;
        }
        Assert.Equal(IntPtr.Zero, TcpTableBuffer.Read(Fetch, out _));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void AnyOtherReadError_FailsClosedWithoutARetry()
    {
        var calls = 0;
        uint Fetch(IntPtr buffer, ref int size)
        {
            calls++;
            size = 1000;
            return buffer == IntPtr.Zero ? TcpTableBuffer.ErrorInsufficientBuffer : 87u;
        }
        Assert.Equal(IntPtr.Zero, TcpTableBuffer.Read(Fetch, out _));
        Assert.Equal(2, calls);
    }
}
