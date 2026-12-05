using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

public class ProfileSwitchGuardTests
{
    private static SessionFixture Fixture(out string owned)
    {
        var f = new SessionFixture();
        var id = f.Add("Owned");
        owned = id;
        f.Store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = id, DisplayName = "std" }));
        return f;
    }

    [Fact]
    public void Owner_is_allowed()
    {
        using var f = Fixture(out var owned);
        f.Source.SignIn(FakeSessionSource.Std());
        Assert.True(f.Guard.Authorize(owned).Allowed);
    }

    [Fact]
    public void Admin_is_allowed_on_anyones_profile()
    {
        using var f = Fixture(out var owned);
        f.Source.SignIn(FakeSessionSource.Admin());
        Assert.True(f.Guard.Authorize(owned).Allowed);
    }

    [Fact]
    public void Other_standard_user_is_denied_with_the_owner()
    {
        using var f = Fixture(out var owned);
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));

        var d = f.Guard.Authorize(owned);

        Assert.False(d.Allowed);
        Assert.Equal("std", d.Owner!.DisplayName);
        Assert.Contains(owned, f.Guard.LockedProfiles().Keys);
    }

    [Fact]
    public void An_explicit_actor_overrides_the_console_user()
    {
        using var f = Fixture(out var owned);
        // An admin holds the console; the clicking helper's own user is a different standard user.
        f.Source.SignIn(FakeSessionSource.Admin());
        var other = FakeSessionSource.Std("S-1-5-21-1-1002");

        Assert.False(f.Guard.Authorize(owned, other).Allowed);
        Assert.Contains(owned, f.Guard.LockedProfiles(other).Keys);
        Assert.Empty(f.Guard.LockedProfiles(FakeSessionSource.Std()));
        Assert.True(f.Guard.Authorize(owned, FakeSessionSource.Std()).Allowed);
    }

    [Fact]
    public void An_unresolved_actor_stays_locked_out()
    {
        using var f = Fixture(out var owned);
        f.Source.SignIn(FakeSessionSource.Admin());
        Assert.False(f.Guard.Authorize(owned, null).Allowed);
    }

    [Fact]
    public void Unassigned_profile_is_allowed_for_anyone()
    {
        using var f = Fixture(out _);
        var free = f.Add("Free");
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));
        Assert.True(f.Guard.Authorize(free).Allowed);
    }

    [Fact]
    public void Dormant_without_assignments_allows()
    {
        using var f = new SessionFixture();
        f.Source.SignIn(FakeSessionSource.Std());
        Assert.True(f.Guard.Authorize(f.Active).Allowed);
    }

    [Fact]
    public void Unsupported_source_allows()
    {
        using var f = Fixture(out var owned);
        f.Source.Supported = false;
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));
        Assert.True(f.Guard.Authorize(owned).Allowed);
    }

    [Fact]
    public void Nobody_at_the_console_is_denied_an_assigned_profile_but_not_an_unassigned_one()
    {
        using var f = Fixture(out var owned);
        var free = f.Add("Free");
        f.Source.SignIn(null);

        Assert.False(f.Guard.Authorize(owned).Allowed);
        Assert.True(f.Guard.Authorize(free).Allowed);
    }
}
