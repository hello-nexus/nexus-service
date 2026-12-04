using Nexus.Service.PerfOverlay;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayEditingTests
{
    private long _now = 1_000;

    private PerfOverlayEditing Lease(out List<bool> seen)
    {
        var lease = new PerfOverlayEditing(() => _now);
        var log = new List<bool>();
        lease.Changed += () => log.Add(lease.Active);
        seen = log;
        return lease;
    }

    [Fact]
    public void The_lease_starts_inactive_and_opening_it_pushes_once()
    {
        using var lease = Lease(out var seen);
        Assert.False(lease.Active);
        lease.Set(true);
        Assert.True(lease.Active);
        Assert.Equal(new[] { true }, seen);
    }

    [Fact]
    public void Heartbeats_renew_without_raising_and_the_lease_expires_after_fifteen_seconds_without_one()
    {
        using var lease = Lease(out var seen);
        lease.Set(true);
        _now += 10_000;
        lease.Set(true);
        _now += 10_000;
        Assert.True(lease.Active);
        Assert.Equal(new[] { true }, seen);

        _now += 5_000;
        Assert.False(lease.Active);
        lease.CheckExpiry();
        Assert.Equal(new[] { true, false }, seen);
        lease.CheckExpiry();
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void Closing_pushes_once_and_closing_an_idle_lease_pushes_nothing()
    {
        using var lease = Lease(out var seen);
        lease.Set(false);
        Assert.Empty(seen);
        lease.Set(true);
        lease.Set(false);
        Assert.False(lease.Active);
        Assert.Equal(new[] { true, false }, seen);
    }

    [Fact]
    public void A_lease_that_lapsed_before_the_sweep_and_is_renewed_never_reported_off()
    {
        using var lease = Lease(out var seen);
        lease.Set(true);
        _now += 20_000;
        lease.Set(true);
        Assert.True(lease.Active);
        Assert.Equal(new[] { true }, seen);
    }

    [Fact]
    public void Two_open_modals_hold_the_lease_independently()
    {
        using var lease = Lease(out var seen);
        lease.Set(true, "a");
        lease.Set(true, "b");
        Assert.Equal(new[] { true }, seen);
        lease.Set(false, "a");
        Assert.True(lease.Active);
        Assert.Equal(new[] { true }, seen);
        lease.Set(false, "b");
        Assert.False(lease.Active);
        Assert.Equal(new[] { true, false }, seen);
    }

    [Fact]
    public void A_holder_that_stops_heartbeating_expires_while_another_keeps_the_lease()
    {
        using var lease = Lease(out var seen);
        lease.Set(true, "a");
        _now += 10_000;
        lease.Set(true, "b");
        _now += 6_000;
        lease.CheckExpiry();
        Assert.True(lease.Active);
        Assert.Equal(new[] { true }, seen);
        _now += 10_000;
        lease.CheckExpiry();
        Assert.False(lease.Active);
        Assert.Equal(new[] { true, false }, seen);
    }

    [Fact]
    public void A_heartbeat_that_overtakes_its_own_close_is_ignored_but_a_new_client_or_a_later_reopen_is_not()
    {
        using var lease = Lease(out var seen);
        lease.Set(true, "a");
        lease.Set(false, "a");
        _now += 500;
        lease.Set(true, "a");
        Assert.False(lease.Active);
        Assert.Equal(new[] { true, false }, seen);

        lease.Set(true, "a2");
        Assert.True(lease.Active);

        lease.Set(false, "a2");
        _now += (long)PerfOverlayEditing.LateHeartbeatWindow.TotalMilliseconds + 1;
        lease.Set(true, "a2");
        Assert.True(lease.Active);
    }

    [Fact]
    public void A_close_from_an_unknown_client_changes_nothing_and_a_missing_client_is_one_anonymous_holder()
    {
        using var lease = Lease(out var seen);
        lease.Set(true);
        lease.Set(false, "someone-else");
        Assert.True(lease.Active);
        lease.Set(true, null);
        Assert.Single(seen);
        lease.Set(false);
        Assert.False(lease.Active);
    }
}
