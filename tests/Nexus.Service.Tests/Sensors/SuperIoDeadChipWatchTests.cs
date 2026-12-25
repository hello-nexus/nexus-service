using Nexus.Service.Sensors;

namespace Nexus.Service.Tests.Sensors;

public class SuperIoDeadChipWatchTests
{
    private long _nowMs = 1_000_000;
    private readonly List<string> _info = [];
    private readonly List<string> _warn = [];

    private SuperIoDeadChipWatch NewWatch() => new(() => _nowMs, _info.Add, _warn.Add);

    private void Advance(TimeSpan by) => _nowMs += (long)by.TotalMilliseconds;

    private sealed class FakeChip(string id = "/lpc/nct6701d/0") : ISuperIoChip
    {
        public string Id { get; } = id;
        public int ConsecutiveDeadSweeps { get; set; }
        public bool ControlsNeedReplay { get; set; }
        public bool ReinitSucceeds { get; set; } = true;
        public bool ReapplySucceeds { get; set; } = true;
        public List<string> Calls { get; } = [];

        public bool TryReinitialize(out string detail)
        {
            Calls.Add("reinit");
            detail = ReinitSucceeds ? "registers answer" : "registers still read 0xFF";
            if (ReinitSucceeds)
            {
                ConsecutiveDeadSweeps = 0;
            }
            return ReinitSucceeds;
        }

        public bool ReapplyControls()
        {
            Calls.Add("reapply");
            if (ConsecutiveDeadSweeps > 0)
            {
                return false;
            }
            ControlsNeedReplay = !ReapplySucceeds;
            return ReapplySucceeds;
        }
    }

    [Fact]
    public void Healthy_chip_is_never_touched_even_while_armed()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 0 };
        watch.Arm("resume");

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        }

        Assert.Empty(chip.Calls);
        Assert.Empty(_info);
        Assert.Empty(_warn);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Unarmed_chip_waits_for_the_consecutive_threshold(int deadSweeps)
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = deadSweeps };

        Assert.True(deadSweeps < SuperIoDeadChipWatch.DeadSweepsToAct);
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Waiting, watch.Observe(chip));
        Assert.Empty(chip.Calls);
    }

    [Fact]
    public void Unarmed_chip_is_repaired_at_the_threshold()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = SuperIoDeadChipWatch.DeadSweepsToAct };

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        Assert.Equal(["reinit", "reapply"], chip.Calls);
    }

    [Fact]
    public void Armed_chip_is_repaired_on_the_first_dead_update()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 1 };
        watch.Arm("resume");

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        Assert.Equal(["reinit", "reapply"], chip.Calls);
    }

    [Fact]
    public void Arming_lapses_after_its_window()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 1 };
        watch.Arm("startup");
        Advance(SuperIoDeadChipWatch.ArmedWindow + TimeSpan.FromSeconds(1));

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Waiting, watch.Observe(chip));
        Assert.Empty(chip.Calls);
    }

    [Fact]
    public void Controls_are_replayed_only_after_a_successful_reinit()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3, ReinitSucceeds = false };

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Equal(["reinit"], chip.Calls);
        Assert.Contains("re-init failed", Assert.Single(_warn));
    }

    [Fact]
    public void Failed_attempts_back_off_up_the_ladder_and_cap_at_the_last_step()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3, ReinitSucceeds = false };

        foreach (var wait in SuperIoDeadChipWatch.Backoff)
        {
            Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
            Advance(wait - TimeSpan.FromMilliseconds(1));
            Assert.Equal(SuperIoDeadChipWatch.Outcome.BackingOff, watch.Observe(chip));
            Advance(TimeSpan.FromMilliseconds(1));
        }

        var last = SuperIoDeadChipWatch.Backoff[^1];
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Advance(last - TimeSpan.FromMilliseconds(1));
        Assert.Equal(SuperIoDeadChipWatch.Outcome.BackingOff, watch.Observe(chip));
        Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Equal(SuperIoDeadChipWatch.Backoff.Length + 2, chip.Calls.Count);
    }

    [Fact]
    public void Armed_attempts_still_honor_the_backoff()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 1, ReinitSucceeds = false };
        watch.Arm("resume");

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Equal(SuperIoDeadChipWatch.Outcome.BackingOff, watch.Observe(chip));
        Assert.Single(chip.Calls);
    }

    [Fact]
    public void Backoff_restarts_only_after_a_sustained_healthy_stretch()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3, ReinitSucceeds = false };
        watch.Observe(chip);

        chip.ConsecutiveDeadSweeps = 0;
        Advance(SuperIoDeadChipWatch.Backoff[0]);
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        Advance(SuperIoDeadChipWatch.HealthyReset);
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));

        chip.ConsecutiveDeadSweeps = 3;
        chip.Calls.Clear();
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Equal(["reinit"], chip.Calls);
        Assert.Contains($"next attempt in {SuperIoDeadChipWatch.Backoff[0].TotalSeconds:F0}s", _warn[^1]);
    }

    [Fact]
    public void A_flapping_chip_does_not_reset_its_backoff()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3 };
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        Advance(SuperIoDeadChipWatch.Backoff[0]);

        chip.ConsecutiveDeadSweeps = 0;
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        Advance(TimeSpan.FromSeconds(30));
        chip.ConsecutiveDeadSweeps = 3;
        chip.ReinitSucceeds = false;

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Contains($"next attempt in {SuperIoDeadChipWatch.Backoff[1].TotalSeconds:F0}s", _warn[^1]);
    }

    [Fact]
    public void A_bus_busy_replay_is_retried_on_the_next_walk_even_though_the_chip_now_reads_healthy()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3, ReapplySucceeds = false };

        Assert.Equal(SuperIoDeadChipWatch.Outcome.ReapplyPending, watch.Observe(chip));
        Assert.Equal(["reinit", "reapply"], chip.Calls);

        Assert.Equal(SuperIoDeadChipWatch.Outcome.ReapplyPending, watch.Observe(chip));
        chip.ReapplySucceeds = true;
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        Assert.Equal(["reinit", "reapply", "reapply", "reapply"], chip.Calls);

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        Assert.Equal(4, chip.Calls.Count);
    }

    [Fact]
    public void A_chip_that_recovers_on_its_own_gets_its_dropped_duty_replayed()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 1 };
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Waiting, watch.Observe(chip));

        chip.ConsecutiveDeadSweeps = 0;
        chip.ControlsNeedReplay = true;

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        Assert.Equal(["reapply"], chip.Calls);
        Assert.False(chip.ControlsNeedReplay);
        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        Assert.Single(chip.Calls);
    }

    [Fact]
    public void A_live_chip_never_loops_the_replay_across_walks()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 0, ControlsNeedReplay = true };

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Recovered, watch.Observe(chip));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(chip));
        }

        Assert.Equal(["reapply"], chip.Calls);
        Assert.Single(_info);
    }

    [Fact]
    public void A_replay_that_wrote_nothing_because_the_chip_died_again_is_not_reported_as_done()
    {
        var watch = NewWatch();

        Assert.Equal(SuperIoDeadChipWatch.Outcome.ReapplyPending, watch.Observe(new DiesAfterReinitChip()));
        Assert.Contains("replay pending", Assert.Single(_info));
    }

    private sealed class DiesAfterReinitChip : ISuperIoChip
    {
        public string Id => "/lpc/nct6701d/0";
        public int ConsecutiveDeadSweeps => 3;
        public bool ControlsNeedReplay => true;
        public bool TryReinitialize(out string detail)
        {
            detail = "registers answer";
            return true;
        }

        public bool ReapplyControls() => false;
    }

    [Fact]
    public void A_throwing_reinit_counts_as_a_failed_attempt()
    {
        var watch = NewWatch();
        var chip = new ThrowingChip();

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Failed, watch.Observe(chip));
        Assert.Contains("InvalidOperationException", Assert.Single(_warn));
    }

    [Fact]
    public void Each_attempt_logs_exactly_one_line_with_its_outcome()
    {
        var watch = NewWatch();
        var chip = new FakeChip { ConsecutiveDeadSweeps = 3 };

        watch.Observe(chip);

        var line = Assert.Single(_info);
        Assert.Contains("/lpc/nct6701d/0", line);
        Assert.Contains("re-init ok", line);
        Assert.Contains("controls re-applied", line);
        Assert.Empty(_warn);
    }

    [Fact]
    public void Chips_are_tracked_independently()
    {
        var watch = NewWatch();
        var dead = new FakeChip("/lpc/nct6701d/0") { ConsecutiveDeadSweeps = 3, ReinitSucceeds = false };
        var other = new FakeChip("/lpc/nct6701d/1") { ConsecutiveDeadSweeps = 0 };

        watch.Observe(dead);

        Assert.Equal(SuperIoDeadChipWatch.Outcome.Healthy, watch.Observe(other));
        Assert.Empty(other.Calls);
    }

    private sealed class ThrowingChip : ISuperIoChip
    {
        public string Id => "/lpc/nct6701d/0";
        public int ConsecutiveDeadSweeps => 3;
        public bool ControlsNeedReplay => false;
        public bool TryReinitialize(out string detail) => throw new InvalidOperationException("port closed");
        public bool ReapplyControls() => true;
    }
}
