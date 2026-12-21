using Nexus.Service.Peripherals.LianLiWireless;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3LossEventTests
{
    private const string A = "112233445566";
    private const string B = "112233445577";

    private readonly List<string> _log = new();
    private readonly Slv3DeviceWatch _watch = new() { LossContext = now => $"ctx@{now}" };
    private long _now = 100_000;
    private int _idx;

    private List<string> Loss => _log.Where(l => l.Contains("[slv3-loss]", StringComparison.Ordinal)).ToList();

    // One poll period: every chain is sent a live frame, and the listed ones report it back.
    private void Step(params string[] echoing)
    {
        foreach (var mac in new[] { A, B })
        {
            var idx = $"99{++_idx:X6}";
            _watch.NoteSent(mac, idx, _now, _log.Add, live: true);
            if (echoing.Contains(mac)) _watch.NoteReported(mac, idx, _now + 100, _log.Add);
        }
        _now += 360;
        _watch.Check(_now, _ => true, _log.Add);
        _watch.CheckLoss(_now, _ => true, _log.Add);
    }

    private void Run(int ms, params string[] echoing)
    {
        for (var end = _now + ms; _now < end;) Step(echoing);
    }

    [Fact]
    public void A_loss_of_every_chain_logs_its_start_a_bounded_progress_and_its_end_with_the_duration()
    {
        Run(5_000, A, B);
        var lostAt = _now;
        Run(120_000);
        var backAt = _now;
        Run(5_000, A, B);

        var lines = Loss;
        Assert.Contains("start all 2 chains lost", lines[0]);
        Assert.Contains("ctx@", lines[0]);
        Assert.InRange(lines.Count(l => l.Contains("ongoing", StringComparison.Ordinal)), 10, 12);
        Assert.Contains($"end durMs={backAt + 100 - lostAt} ", lines[^1]);
        Assert.Contains("endedBy=echo", lines[^1]);
        Assert.Contains("ctx@", lines[^1]);
        Assert.Contains($"{A} back at +{backAt + 100 - lostAt} ms", lines[^1]);
        Assert.Contains("missedPolls=", lines[^1]);
        Assert.Equal(1, lines.Count(l => l.Contains(" end ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_stray_echo_does_not_end_the_event()
    {
        Run(5_000, A, B);
        Run(20_000);
        Step(A);
        Run(20_000);
        Step(B);
        Run(20_000);

        Assert.Contains(Loss, l => l.Contains(" start ", StringComparison.Ordinal));
        Assert.DoesNotContain(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
    }

    [Fact]
    public void One_lost_chain_of_two_logs_no_event()
    {
        Run(5_000, A, B);
        Run(60_000, A);
        Assert.Empty(Loss);
    }

    [Fact]
    public void A_link_that_goes_down_closes_the_event_and_repeated_events_are_capped()
    {
        Run(5_000, A, B);
        Run(8_000);
        _watch.Clear(_now, _log.Add);
        Assert.Contains("endedBy=link", Loss[^1]);

        for (var i = 0; i < 20; i++)
        {
            Run(5_000, A, B);
            Run(5_000);
        }
        Assert.Equal(10, Loss.Count(l => l.Contains(" start ", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_loss_context_carries_the_transmitter_clock_and_the_time_since_it_was_opened()
    {
        var now = 1_000L;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString(A), MasterMac = net.MasterMac, RxType = 1 });
        Assert.True(hub.DriveTick());
        now += 500;

        var context = hub.DescribeLossContext(now);

        Assert.Contains("ticks read 500 ms ago", context);
        Assert.Contains("tx opened=500 ms ago opens=1", context);
        Assert.Contains("signal=not reported by the receiver", context);
        Assert.NotNull(hub.DeviceWatch.LossContext);
    }

    [Fact]
    public void The_transmitter_clock_is_read_from_its_big_endian_reply_bytes()
    {
        var log = new Slv3TxWriteLog();
        var reply = new byte[64];
        reply[0] = Slv3Protocol.UsbGetMac;
        (reply[7], reply[8], reply[9], reply[10]) = (0x00, 0x02, 0xEE, 0x00);
        log.NoteReply(1_000, reply);
        log.NoteReply(1_100, new byte[4]);
        Assert.StartsWith("tx clock=192000 ticks read 200 ms ago, tx opened=never opens=0", log.DescribeClock(1_200));
    }
}
