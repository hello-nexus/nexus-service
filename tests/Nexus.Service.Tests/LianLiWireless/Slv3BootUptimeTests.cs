using System;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3BootUptimeTests
{
    private sealed class BusyRx : ISlv3Transport
    {
        public bool IsOpen => true;
        public Slv3DongleRole Role => Slv3DongleRole.Rx;
        public string PortName => "fake-rx";
        public bool RfSend(ReadOnlySpan<byte> frame) => true;
        public byte[] RfRead(int expectedLen) => new byte[Slv3Protocol.UsbPacketSize];
        public void Dispose() { }
    }

    // The hub clock is OS uptime, so right after a cold boot the busy-spell window reaches before second 0.
    [Theory]
    [InlineData(0L)]
    [InlineData(11_000L)]
    [InlineData(26_000L)]
    [InlineData(31_000L)]
    public void Rx_busy_reply_right_after_boot_does_not_throw(long uptimeMs)
    {
        var net = new Slv3TestHub.FakeSlv3Network();
        var tx = new Slv3TestHub.FakeTxTransport(net);
        var hub = new Slv3Hub(new Slv3TestHub.FakeDiscovery(), p => p.Role == Slv3DongleRole.Tx ? tx : new BusyRx(), () => uptimeMs);
        Assert.True(hub.EnsureConnected());

        var tick = 0;
        var ex = Record.Exception(() => Slv3ConnectionWorker.RunTick(hub, ref tick));

        Assert.Null(ex);
    }

    [Fact]
    public void Payload_sum_near_boot_counts_only_seconds_since_boot()
    {
        var history = new Slv3Hub.TxPayloadHistory();
        history.Add(500);
        history.Add(1_500);
        history.Add(1_900);

        Assert.Equal(3, history.Sum(1_900, 30));
        Assert.Equal(2, history.Sum(1_900, 1));
    }

    private static int InUseCode => OperatingSystem.IsLinux() ? 16 : 5;

    [Fact]
    public void Access_denied_open_names_the_holder_while_busy()
    {
        string? asked = null;
        var hub = new Slv3Hub(
            new Slv3TestHub.FakeDiscovery(),
            _ => throw new Slv3OpenException("open denied", InUseCode),
            holderLookup: id => { asked = id; return "lian-li-l-connect"; });

        Assert.False(hub.EnsureConnected());

        Assert.Equal("lianli-wireless", asked);
        Assert.Equal(Slv3LinkStatus.Busy, hub.State.LinkStatus);
        Assert.Equal("Lian Li L-Connect", hub.State.BusyHolder);
    }

    [Fact]
    public void Other_open_failures_name_no_holder()
    {
        var asked = false;
        var hub = new Slv3Hub(
            new Slv3TestHub.FakeDiscovery(),
            _ => throw new Slv3OpenException("open failed", 2),
            holderLookup: _ => { asked = true; return "lian-li-l-connect"; });

        Assert.False(hub.EnsureConnected());

        Assert.False(asked);
        Assert.Equal(Slv3LinkStatus.OpenFailed, hub.State.LinkStatus);
        Assert.Null(hub.State.BusyHolder);
    }

    [Fact]
    public void A_busy_spell_rechecks_the_holder_only_on_an_interval()
    {
        var now = 1_000L;
        var lookups = 0;
        var hub = new Slv3Hub(
            new Slv3TestHub.FakeDiscovery(),
            _ => throw new Slv3OpenException("open denied", InUseCode),
            () => now,
            holderLookup: _ => { lookups++; return "lian-li-l-connect"; });

        hub.EnsureConnected();
        now += 5_000;
        hub.EnsureConnected();
        Assert.Equal(1, lookups);

        now += 30_000;
        hub.EnsureConnected();
        Assert.Equal(2, lookups);
        Assert.Equal("Lian Li L-Connect", hub.State.BusyHolder);
    }

    [Fact]
    public void Holder_clears_once_the_link_is_no_longer_busy()
    {
        var hub = new Slv3Hub(
            new Slv3TestHub.FakeDiscovery(),
            _ => throw new Slv3OpenException("open denied", InUseCode),
            holderLookup: _ => "lian-li-l-connect");
        Assert.False(hub.EnsureConnected());

        hub.State.LinkStatus = Slv3LinkStatus.Ok;

        Assert.Null(hub.State.BusyHolder);
    }
}
