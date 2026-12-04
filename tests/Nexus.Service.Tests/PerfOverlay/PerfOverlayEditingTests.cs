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
    public void A_lease_that_lapsed_unnoticed_and_is_renewed_counts_as_a_new_transition()
    {
        using var lease = Lease(out var seen);
        lease.Set(true);
        _now += 20_000;
        lease.Set(true);
        Assert.True(lease.Active);
        Assert.Equal(new[] { true, true }, seen);
    }
}
