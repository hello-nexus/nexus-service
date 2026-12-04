using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

public class ProfileSessionFollowerTests
{
    private static void Assign(SessionFixture f, string profile, string user, string name = "x") =>
        f.Store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = user, ProfileId = profile, DisplayName = name }));

    [Fact]
    public void Rule1_dormant_without_assignments_never_switches()
    {
        using var f = new SessionFixture();
        var other = f.Add("Other");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        var before = f.Active;

        f.Follower.Evaluate();
        f.Source.SignIn(FakeSessionSource.Std());
        f.Follower.Evaluate();

        Assert.Equal(before, f.Active);
        Assert.Equal(0, f.Switched);
        Assert.NotEqual(other, f.Active);
    }

    [Fact]
    public void Rule2_assigned_login_gets_its_profile_and_the_broadcast_fires()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        f.Source.SignIn(FakeSessionSource.Std());

        f.Follower.Evaluate();

        Assert.Equal(mine, f.Active);
        Assert.Equal(1, f.Switched);
    }

    [Fact]
    public void Already_active_target_is_skipped()
    {
        using var f = new SessionFixture();
        Assign(f, f.Active, "S-1-5-21-1-1001");
        f.Source.SignIn(FakeSessionSource.Std());

        f.Follower.Evaluate();
        f.Follower.Evaluate();

        Assert.Equal(0, f.Switched);
    }

    [Fact]
    public void Rule3_unassigned_login_goes_to_the_last_unassigned_profile()
    {
        using var f = new SessionFixture();
        var first = f.Active;
        var free = f.Add("Free");
        var mine = f.Add("Mine");
        Assign(f, mine, "S-1-5-21-1-1001");
        f.Store.Update(s => s.LastUnassignedProfileId = free);
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));

        f.Follower.Evaluate();

        Assert.Equal(free, f.Active);
        Assert.NotEqual(first, f.Active);
    }

    [Fact]
    public void Rule3_falls_back_to_the_first_unassigned_in_manifest_order()
    {
        using var f = new SessionFixture();
        var first = f.Profiles.GetManifest().Profiles[0].Id;
        var second = f.Add("Second");
        Assign(f, second, "S-1-5-21-1-1001");
        f.Store.Update(s => s.LastUnassignedProfileId = second);
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));

        f.Follower.Evaluate();

        Assert.Equal(first, f.Active);
    }

    [Fact]
    public void Rule3_stays_put_when_every_profile_is_assigned_to_someone_else()
    {
        using var f = new SessionFixture();
        var first = f.Profiles.GetManifest().Profiles[0].Id;
        var second = f.Add("Second");
        Assign(f, first, "S-1-5-21-1-1001");
        Assign(f, second, "S-1-5-21-1-1003");
        var before = f.Active;
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));

        f.Follower.Evaluate();

        Assert.Equal(before, f.Active);
        Assert.Equal(0, f.Switched);
    }

    [Fact]
    public async Task Rule4_any_switch_to_an_unassigned_profile_updates_the_last_unassigned()
    {
        using var f = new SessionFixture();
        var free = f.Add("Free");
        await f.Follower.StartAsync(CancellationToken.None);
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);

        f.Profiles.SwitchProfile(free);

        Assert.Equal(free, f.Store.Load().LastUnassignedProfileId);
    }

    [Fact]
    public async Task Rule4_a_switch_to_an_assigned_profile_leaves_it_alone()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        await f.Follower.StartAsync(CancellationToken.None);
        var before = f.Store.Load().LastUnassignedProfileId;
        Assign(f, mine, "S-1-5-21-1-1001");

        f.Profiles.SwitchProfile(mine);

        Assert.Equal(before, f.Store.Load().LastUnassignedProfileId);
    }

    [Fact]
    public void Rule5_an_assignment_edit_for_the_console_user_switches_at_once()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\std", "std", false));
        f.Source.SignIn(FakeSessionSource.Std());

        var outcome = f.Service.Assign(mine, "S-1-5-21-1-1001", out _);

        Assert.Equal(AssignmentOutcome.Ok, outcome);
        Assert.Equal(mine, f.Active);
    }

    [Fact]
    public void Rule6_nobody_at_the_console_changes_nothing()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        var before = f.Active;
        f.Source.SignIn(null);

        f.Follower.Evaluate();

        Assert.Equal(before, f.Active);
    }

    [Fact]
    public void Unsupported_source_stays_dormant()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        f.Source.Supported = false;
        f.Source.SignIn(FakeSessionSource.Std());
        var before = f.Active;

        f.Follower.Evaluate();

        Assert.Equal(before, f.Active);
    }

    [Fact]
    public async Task A_burst_of_session_events_switches_once_after_the_debounce()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        using var debounced = new ProfileSessionFollower(f.Store, f.Profiles, f.Source, () => f.Switched++, TimeSpan.FromMilliseconds(150));
        await debounced.StartAsync(CancellationToken.None);
        f.Switched = 0;

        f.Source.SignIn(FakeSessionSource.Std());
        f.Source.SignIn(FakeSessionSource.Std());
        f.Source.SignIn(FakeSessionSource.Std());
        Assert.Equal(0, f.Switched);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (f.Switched == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        await Task.Delay(300);

        Assert.Equal(1, f.Switched);
        Assert.Equal(mine, f.Active);
    }
}
