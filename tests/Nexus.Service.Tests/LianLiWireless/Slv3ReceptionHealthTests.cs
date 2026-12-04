using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3ReceptionHealthTests
{
    [Fact]
    public void Period_with_only_nodata_reports_a_stall_since_the_last_heard_poll()
    {
        var rx = new Slv3ReceptionHealth();
        rx.OnReply(1_000, Slv3ReplyKind.Ok);
        rx.OnChainHeard("AA");
        rx.Take(2_000);

        rx.OnReply(3_000, Slv3ReplyKind.NoData);
        rx.OnReply(4_000, Slv3ReplyKind.NoData);
        rx.OnReply(4_500, Slv3ReplyKind.Empty);
        rx.OnReply(5_000, Slv3ReplyKind.Timeout);
        var s = rx.Take(6_000);

        Assert.Equal(new Slv3ReceptionHealth.Summary(0, 3, 1, 0, 5_000), s);
    }

    [Fact]
    public void Heard_poll_clears_the_stall_and_counts_chains_once()
    {
        var rx = new Slv3ReceptionHealth();
        rx.OnReply(1_000, Slv3ReplyKind.NoData);
        rx.OnReply(2_000, Slv3ReplyKind.Ok);
        rx.OnChainHeard("AA");
        rx.OnChainHeard("aa");
        rx.OnChainHeard("BB");

        Assert.Equal(new Slv3ReceptionHealth.Summary(1, 1, 0, 2, 0), rx.Take(3_000));
        Assert.Equal(new Slv3ReceptionHealth.Summary(0, 0, 0, 0, 0), rx.Take(4_000));
    }
}
