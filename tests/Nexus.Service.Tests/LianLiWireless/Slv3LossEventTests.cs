using Nexus.Service.Peripherals.LianLiWireless;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3LossEventTests
{
    private const string A = "112233445566";
    private const string B = "112233445577";

    private readonly List<string> _log = new();
    private readonly Slv3DeviceWatch _watch = new() { LossContext = now => $"ctx@{now}", LossClock = now => $"clock@{now}" };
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
    public void A_loss_with_a_silent_receiver_stays_one_event_until_the_chains_echo()
    {
        Run(5_000, A, B);
        var lostAt = _now;
        // B has nothing unechoed and nothing is sent after the start, as while uploads are held for a silent receiver.
        _watch.NoteSent(A, "99ABCDEF", _now, _log.Add, live: true);
        for (var end = _now + 120_000; _now < end;)
        {
            _now += 360;
            _watch.Check(_now, _ => true, _log.Add);
            _watch.CheckLoss(_now, _ => true, _log.Add);
        }
        var start = Assert.Single(Loss, l => l.Contains(" start ", StringComparison.Ordinal));
        Assert.Contains("start all 2 chains lost", start);
        Assert.InRange(int.Parse(start.Split(" ms ago")[0].Split(' ')[^1]), 3_000, 11_000);
        Assert.DoesNotContain(Loss, l => l.Contains(" end ", StringComparison.Ordinal));

        var backAt = _now;
        Run(5_000, A, B);

        var ending = Assert.Single(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
        Assert.Contains("endedBy=echo", ending);
        Assert.Contains("ctx@", ending);
        Assert.InRange(int.Parse(ending.Split("durMs=")[1].Split(' ')[0]), backAt - lostAt, backAt - lostAt + 1_000);
    }

    // The receiver answers but omits the chains, so they expire from the list.
    private void LoseAndDrop(int unlistedMs)
    {
        Run(5_000, A, B);
        Run(30_000);
        _watch.Remove(A, _now, _log.Add);
        _watch.Remove(B, _now, _log.Add);
        for (var end = _now + unlistedMs; _now < end;)
        {
            _now += 360;
            _watch.CheckLoss(_now, _ => false, _log.Add);
        }
        Assert.DoesNotContain(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
    }

    [Fact]
    public void Chains_that_leave_the_list_during_a_loss_keep_the_event_open_until_they_echo()
    {
        LoseAndDrop(90_000);
        Run(5_000, A, B);

        var ending = Assert.Single(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
        Assert.Contains("endedBy=echo", ending);
        Assert.Contains("ctx@", ending);
        Assert.InRange(int.Parse(ending.Split("durMs=")[1].Split(' ')[0]), 120_000, 121_500);
        Assert.Contains($"| {A} back at +", ending);
        Assert.Contains($"| {B} back at +", ending);
        Assert.Single(Loss, l => l.Contains(" start ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_link_that_closes_while_the_chains_are_not_listed_ends_the_event_with_its_full_duration()
    {
        LoseAndDrop(90_000);
        _watch.Clear(_now, _log.Add);

        var ending = Assert.Single(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
        Assert.Contains("endedBy=link", ending);
        Assert.Contains($"| {A} not listed, lost ", ending);
        Assert.InRange(int.Parse(ending.Split("durMs=")[1].Split(' ')[0]), 120_000, 121_500);
    }

    [Fact]
    public void A_chain_that_never_returns_does_not_hold_the_event_open_for_good()
    {
        LoseAndDrop(10_000);
        for (var end = _now + 70_000; _now < end;)
        {
            var idx = $"99{++_idx:X6}";
            _watch.NoteSent(A, idx, _now, _log.Add, live: true);
            _watch.NoteReported(A, idx, _now + 100, _log.Add);
            _now += 360;
            _watch.CheckLoss(_now, mac => mac == A, _log.Add);
        }

        var ending = Assert.Single(Loss, l => l.Contains(" end ", StringComparison.Ordinal));
        Assert.Contains($"| {B} not listed, lost ", ending);
        Assert.InRange(int.Parse(ending.Split("durMs=")[1].Split(' ')[0]), 40_000, 42_000);
    }

    [Fact]
    public void A_chain_no_longer_sent_to_does_not_hold_the_event_open_or_hide_the_next_loss()
    {
        const string C = "112233445588";
        void Poll(string[] sent, string[] echoing)
        {
            foreach (var mac in sent)
            {
                var idx = $"99{++_idx:X6}";
                _watch.NoteSent(mac, idx, _now, _log.Add, live: true);
                if (echoing.Contains(mac)) _watch.NoteReported(mac, idx, _now + 100, _log.Add);
            }
            foreach (var mac in new[] { A, B, C }.Except(sent)) _watch.NoteReported(mac, "99FFFFFF", _now + 50, _log.Add);
            _now += 360;
            _watch.Check(_now, _ => true, _log.Add);
            _watch.CheckLoss(_now, _ => true, _log.Add);
        }
        void For(int ms, string[] sent, string[] echoing)
        {
            for (var end = _now + ms; _now < end;) Poll(sent, echoing);
        }
        string[] all = { A, B, C }, two = { A, B };

        For(5_000, all, all);
        For(10_000, all, []);
        // C is handed to a hardware preset or left uncontrolled: still listed and bound, never sent to again.
        For(180_000, two, two);
        Assert.Contains(" end ", Loss[^1]);

        For(20_000, two, []);
        For(5_000, two, two);
        Assert.Equal(2, Loss.Count(l => l.Contains(" start ", StringComparison.Ordinal)));
        Assert.Contains("start all 2 chains lost", Loss.Last(l => l.Contains(" start ", StringComparison.Ordinal)));
        Assert.Equal(2, Loss.Count(l => l.Contains(" end ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_link_that_goes_down_closes_the_event()
    {
        Run(5_000, A, B);
        Run(8_000);
        _watch.Clear(_now, _log.Add);
        Assert.Contains("endedBy=link", Loss[^1]);
    }

    [Fact]
    public void Every_event_keeps_its_start_and_end_with_the_transmitter_clock_when_the_detail_is_spent()
    {
        for (var i = 0; i < 40; i++)
        {
            Run(5_000, A, B);
            Run(5_000);
        }
        Run(5_000, A, B);

        var starts = Loss.Where(l => l.Contains(" start ", StringComparison.Ordinal)).ToList();
        var ends = Loss.Where(l => l.Contains(" end ", StringComparison.Ordinal)).ToList();
        Assert.Equal((40, 40), (starts.Count, ends.Count));
        Assert.All(starts.Concat(ends), l => Assert.True(l.Contains("ctx@", StringComparison.Ordinal) || l.Contains(": clock@", StringComparison.Ordinal), l));
        Assert.Equal(15, Loss.Count(l => l.Contains("ctx@", StringComparison.Ordinal)));
    }

    [Fact]
    public void Eight_chains_dropping_all_the_time_stay_within_the_log_limit()
    {
        const int Hours = 2;
        const long MaxBytesPerDay = 14_000_000;
        var macs = Enumerable.Range(0, 8).Select(i => $"1122334455{0x60 + i:X2}").ToArray();
        var context = new string('x', 520);
        var watch = new Slv3DeviceWatch { LossContext = _ => context, LossClock = _ => context[..70], WedgeContext = _ => context[..260] };
        var bytes = new Dictionary<string, long>();
        var counts = new Dictionary<string, int>();
        void Log(string l)
        {
            var tag = l[..(l.IndexOf(']', StringComparison.Ordinal) + 1)] + (l.Contains(" start ", StringComparison.Ordinal) ? " start" : l.Contains(" end ", StringComparison.Ordinal) ? " end" : "");
            // The log adds a time and level prefix.
            bytes[tag] = bytes.GetValueOrDefault(tag) + l.Length + 35;
            counts[tag] = counts.GetValueOrDefault(tag) + 1;
        }
        var id = 0;
        long now = 100_000;
        // The shortest cycle that opens and closes an event: a loss just past the stuck threshold, a revert, then three echoes.
        for (var end = now + Hours * 3_600_000L; now < end;)
        {
            for (var step = 0; step < 14; step++, now += 360)
            {
                foreach (var mac in macs)
                {
                    var idx = $"99{++id:X6}";
                    watch.NoteSent(mac, idx, now, Log, live: true);
                    if (step < 4) watch.NoteReported(mac, idx, now + 100, Log);
                    if (step == 8)
                    {
                        watch.NoteRescueStart(mac, idx, now);
                        watch.NoteRescueUpload(mac, idx, now, Log);
                    }
                    if (step == 11) watch.NoteReported(mac, "00000000", now + 100, Log);
                }
                watch.Check(now + 200, _ => true, Log);
                watch.CheckLoss(now + 200, _ => true, Log);
            }
        }

        Assert.True(counts["[slv3-loss] start"] > Hours * 600, $"only {counts["[slv3-loss] start"]} events");
        Assert.InRange(counts["[slv3-loss] start"] - counts["[slv3-loss] end"], 0, 1);
        var perDay = bytes.Where(b => b.Key.StartsWith("[slv3-loss]", StringComparison.Ordinal) || b.Key.StartsWith("[slv3-rescue]", StringComparison.Ordinal) || b.Key.StartsWith("[slv3-wedge]", StringComparison.Ordinal)).Sum(b => b.Value) * 24 / Hours;
        Assert.True(perDay < MaxBytesPerDay, $"{perDay} bytes a day");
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
