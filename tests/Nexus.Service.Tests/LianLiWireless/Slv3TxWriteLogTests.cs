using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3TxWriteLogTests
{
    [Fact]
    public void Fresh_log_reports_nothing_seen()
    {
        Assert.Equal("tx writes 10s ok=0 fail=0 lastError=none, tx reply=none, tx reset=never resets=0", new Slv3TxWriteLog().Describe(5_000));
    }

    [Fact]
    public void Writes_count_only_over_the_last_ten_seconds_and_the_last_error_is_kept()
    {
        var log = new Slv3TxWriteLog();
        log.NoteWrite(1_000, true, 0);
        log.NoteWrite(20_000, true, 0);
        log.NoteWrite(20_100, true, 0);
        log.NoteWrite(22_000, false, 121);
        log.NoteWrite(23_000, false, 31);
        Assert.Equal("tx writes 10s ok=2 fail=2 lastError=31 2000 ms ago, tx reply=none, tx reset=never resets=0", log.Describe(25_000));
        Assert.StartsWith("tx writes 10s ok=0 fail=0 lastError=31 ", log.Describe(40_000));
    }

    [Fact]
    public void Reply_bytes_are_truncated_and_resets_are_counted_with_their_age()
    {
        var log = new Slv3TxWriteLog();
        var reply = new byte[64];
        reply[0] = 0x10;
        reply[15] = 0xAB;
        reply[16] = 0xFF;
        log.NoteReply(1_000, reply);
        log.NoteReset(2_000);
        log.NoteReset(4_000);
        var line = log.Describe(6_000);
        Assert.Contains($"tx reply=10{new string('0', 28)}AB 5000 ms ago", line);
        Assert.EndsWith("tx reset=2000 ms ago resets=2", line);
    }
}
