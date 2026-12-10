using Nexus.Service.Activity.Native;
using Xunit;

namespace Nexus.Service.Tests.Activity;

public sealed class IpHlpApiLoopbackClientTests
{
    // Ports sit in network byte order in the low word of the table's dwords.
    private static uint Net(int port) => (uint)(((port & 0xFF) << 8) | ((port >> 8) & 0xFF));
    private const uint Loopback4 = 0x0100007F;
    private const uint Lan4 = 0x0100A8C0;

    [Theory]
    [InlineData(Loopback4, 50000, 9400, 50000, 9400, true)]
    // The service's own end of the same connection: local port is the service's, not the client's.
    [InlineData(Loopback4, 9400, 50000, 50000, 9400, false)]
    // Same ephemeral port reused toward another remote port.
    [InlineData(Loopback4, 50000, 443, 50000, 9400, false)]
    // Same port numbers from a non-loopback address.
    [InlineData(Lan4, 50000, 9400, 50000, 9400, false)]
    public void V4(uint addr, int local, int remote, int client, int service, bool expected)
        => Assert.Equal(expected, IpHlpApi.IsLoopbackClientV4(addr, Net(local), Net(remote), client, service));

    [Fact]
    public void V6MatchesOnlyTheLoopbackClientRow()
    {
        var loop = System.Net.IPAddress.IPv6Loopback.GetAddressBytes();
        var other = System.Net.IPAddress.Parse("fe80::1").GetAddressBytes();
        Assert.True(IpHlpApi.IsLoopbackClientV6(loop, Net(50000), Net(9400), 50000, 9400));
        Assert.False(IpHlpApi.IsLoopbackClientV6(loop, Net(50000), Net(9401), 50000, 9400));
        Assert.False(IpHlpApi.IsLoopbackClientV6(other, Net(50000), Net(9400), 50000, 9400));
    }
}
