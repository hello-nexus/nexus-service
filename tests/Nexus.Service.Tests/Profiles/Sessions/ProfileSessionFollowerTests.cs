using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Tests.Monitoring.Events;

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

        var outcome = f.Service.Assign(mine, "S-1-5-21-1-1001", false, out _);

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

    private sealed class ManualScheduler
    {
        public readonly List<Action> Pending = new();
        public int Cancelled;

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            Pending.Add(callback);
            return new Handle(this, callback);
        }

        private sealed class Handle : IDisposable
        {
            private readonly ManualScheduler _owner;
            private readonly Action _callback;
            public Handle(ManualScheduler owner, Action callback) { _owner = owner; _callback = callback; }
            public void Dispose()
            {
                if (_owner.Pending.Remove(_callback))
                {
                    _owner.Cancelled++;
                }
            }
        }
    }

    [Fact]
    public async Task A_burst_of_session_events_switches_at_once_and_leaves_one_trailing_check()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        var scheduler = new ManualScheduler();
        using var debounced = new ProfileSessionFollower(f.Store, f.Profiles, f.Source, () => f.Switched++, () => f.ViewChanged++, TimeSpan.FromSeconds(1), scheduler.Schedule);
        await debounced.StartAsync(CancellationToken.None);
        f.Switched = 0;
        scheduler.Pending.Clear();

        f.Source.SignIn(FakeSessionSource.Std());
        f.Source.SignIn(FakeSessionSource.Std());
        f.Source.SignIn(FakeSessionSource.Std());

        Assert.Equal(1, f.Switched);
        Assert.Single(scheduler.Pending);
        Assert.Equal(2, scheduler.Cancelled);

        scheduler.Pending[0]();

        Assert.Equal(1, f.Switched);
        Assert.Equal(mine, f.Active);
    }

    [Fact]
    public async Task After_dispose_a_session_change_neither_switches_nor_schedules()
    {
        using var f = new SessionFixture();
        var mine = f.Add("Mine");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        var before = f.Active;
        Assign(f, mine, "S-1-5-21-1-1001");
        var scheduler = new ManualScheduler();
        var debounced = new ProfileSessionFollower(f.Store, f.Profiles, f.Source, () => f.Switched++, () => f.ViewChanged++, TimeSpan.FromSeconds(1), scheduler.Schedule);
        await debounced.StartAsync(CancellationToken.None);
        scheduler.Pending.Clear();
        debounced.Dispose();
        f.Source.SignIn(FakeSessionSource.Std());

        debounced.Schedule();
        debounced.Evaluate();

        Assert.Equal(before, f.Active);
        Assert.Equal(0, f.Switched);
        Assert.Empty(scheduler.Pending);
    }

    [Fact]
    public async Task Every_console_user_change_publishes_a_view_change()
    {
        using var f = new SessionFixture();
        await f.Follower.StartAsync(CancellationToken.None);
        f.Source.SignIn(FakeSessionSource.Std());
        f.Source.SignIn(null);
        Assert.Equal(2, f.ViewChanged);
    }

    [Fact]
    public void An_edit_for_someone_else_never_moves_the_console_user_but_still_publishes()
    {
        using var f = new SessionFixture();
        var other = f.Add("Other");
        var adminProfile = f.Profiles.GetManifest().Profiles[0].Id;
        f.Profiles.SwitchProfile(adminProfile);
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\std", "std", false));
        f.Source.SignIn(FakeSessionSource.Admin());
        var before = f.ViewChanged;

        Assert.Equal(AssignmentOutcome.Ok, f.Service.Assign(adminProfile, "S-1-5-21-1-1001", false, out _));

        Assert.Equal(adminProfile, f.Active);
        Assert.Equal(before + 1, f.ViewChanged);
        Assert.NotEqual(other, f.Active);
    }

    [Fact]
    public void Move_sets_the_new_profile_and_clears_the_old_in_one_step()
    {
        using var f = new SessionFixture();
        var a = f.Profiles.GetManifest().Profiles[0].Id;
        var b = f.Add("B");
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\std", "std", false));
        Assert.Equal(AssignmentOutcome.Ok, f.Service.Assign(a, "S-1-5-21-1-1001", false, out _));

        Assert.Equal(AssignmentOutcome.UserAlreadyAssigned, f.Service.Assign(b, "S-1-5-21-1-1001", false, out var holder));
        Assert.Equal(a, holder);
        Assert.Equal(AssignmentOutcome.Ok, f.Service.Assign(b, "S-1-5-21-1-1001", true, out _));

        var only = Assert.Single(f.Store.Load().ProfileAssignments);
        Assert.Equal(b, only.ProfileId);
    }

    [Fact]
    public void Clearing_an_orphaned_assignment_works_after_its_profile_is_gone()
    {
        using var f = new SessionFixture();
        f.Store.Update(s => s.ProfileAssignments = new List<ProfileAssignment> { new() { UserId = "S-9", ProfileId = "ghost", DisplayName = "x" } });

        Assert.Equal(AssignmentOutcome.Ok, f.Service.Clear("ghost"));

        Assert.Empty(f.Store.Load().ProfileAssignments);
        Assert.Equal(AssignmentOutcome.ProfileNotFound, f.Service.Clear("ghost"));
    }

    [Fact]
    public void Assign_drops_orphaned_assignments()
    {
        using var f = new SessionFixture();
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\std", "std", false));
        f.Store.Update(s => s.ProfileAssignments = new List<ProfileAssignment> { new() { UserId = "S-9", ProfileId = "ghost", DisplayName = "x" } });

        f.Service.Assign(f.Active, "S-1-5-21-1-1001", false, out _);

        Assert.DoesNotContain(f.Store.Load().ProfileAssignments, a => a.ProfileId == "ghost");
    }

    [Fact]
    public async Task Deleting_the_active_profile_never_lands_on_someone_elses_assigned_profile()
    {
        using var f = new SessionFixture();
        var first = f.Profiles.GetManifest().Profiles[0].Id;
        var doomed = f.Add("Doomed");
        var free = f.Add("Free");
        f.Store.Update(s => s.ProfileAssignments = new List<ProfileAssignment>
        {
            new() { UserId = "S-1-5-21-1-1003", ProfileId = first, DisplayName = "z" },
            new() { UserId = "S-1-5-21-1-1000", ProfileId = doomed, DisplayName = "admin" },
        });
        f.Store.Update(s => s.PrimaryProfileId = first);
        f.Profiles.SwitchProfile(doomed);
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));
        await f.Follower.StartAsync(CancellationToken.None);

        f.Profiles.DeleteProfile(doomed);

        Assert.Equal(free, f.Active);
    }

    [Fact]
    public async Task Readers_never_see_a_list_mutated_under_them()
    {
        using var f = new SessionFixture();
        var other = f.Add("Other");
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\std", "std", false));
        f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));
        using var stop = new CancellationTokenSource();
        var readers = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                f.Guard.Authorize(other);
                foreach (var _ in f.Store.Load().ProfileAssignments) { }
            }
        });

        for (var i = 0; i < 500; i++)
        {
            f.Service.Assign(other, "S-1-5-21-1-1001", false, out _);
            f.Service.Clear(other);
        }
        stop.Cancel();

        await readers;
    }

    private static void HideLibrary(SessionFixture f) =>
        f.Store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = "acct-b";
            s.Auth.ActiveCloudAccountId = "acct-a";
        });

    [Fact]
    public void A_hidden_library_reports_no_assigned_profile_for_the_session_and_refuses_assignment_edits_before_looking_anything_up()
    {
        using var f = new SessionFixture();
        f.Store.Update(s => s.ProfileAssignments = new List<ProfileAssignment> { new() { UserId = FakeSessionSource.Admin().UserId, ProfileId = f.Active, DisplayName = "x" } });
        f.Source.SignIn(FakeSessionSource.Admin());
        Assert.Equal(f.Active, f.Service.SessionDto().AssignedProfileId);

        HideLibrary(f);

        Assert.Null(f.Service.SessionDto().AssignedProfileId);
        var hiddenList = Nexus.Service.Routes.ProfileRoutes.BuildList(f.Profiles, f.Service, isDesktop: true, f.Store);
        Assert.Null(hiddenList.Session!.AssignedProfileId);
        Assert.Throws<Nexus.Service.Persistence.LibraryDecisionPendingException>(() => f.Service.Assign("no-such-profile", "S-9", false, out _));
        Assert.Throws<Nexus.Service.Persistence.LibraryDecisionPendingException>(() => f.Service.Clear("no-such-profile"));
    }

    [Fact]
    public void The_profile_list_omits_assignments_and_session_for_non_desktop_callers()
    {
        using var f = new SessionFixture();
        f.Store.Update(s => s.ProfileAssignments = new List<ProfileAssignment> { new() { UserId = "S-9", ProfileId = f.Active, DisplayName = "x" } });
        f.Source.SignIn(FakeSessionSource.Admin());

        var relayed = Nexus.Service.Routes.ProfileRoutes.BuildList(f.Profiles, f.Service, isDesktop: false, f.Store);
        var desktop = Nexus.Service.Routes.ProfileRoutes.BuildList(f.Profiles, f.Service, isDesktop: true, f.Store);

        Assert.Null(relayed.Assignments);
        Assert.Null(relayed.Session);
        var json = System.Text.Json.JsonSerializer.Serialize(relayed, Nexus.Service.Serialization.AppJsonContext.Default.ListProfilesResponse);
        Assert.DoesNotContain("assignments", json);
        Assert.DoesNotContain("session", json);
        Assert.Single(desktop.Assignments!);
        Assert.NotNull(desktop.Session);
    }

    private static (ProfileSessionFollower follower, ManualScheduler sched, SessionFixture f) Debounced()
    {
        var f = new SessionFixture();
        var sched = new ManualScheduler();
        var follower = new ProfileSessionFollower(f.Store, f.Profiles, f.Source, () => f.Switched++, () => f.ViewChanged++, TimeSpan.FromMilliseconds(750), sched.Schedule);
        follower.StartAsync(default).GetAwaiter().GetResult();
        return (follower, sched, f);
    }

    [Fact]
    public void A_console_user_change_switches_before_the_debounce_fires()
    {
        var (follower, sched, f) = Debounced();
        using (f)
        using (follower)
        {
            var mine = f.Add("Mine");
            f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
            Assign(f, mine, "S-1-5-21-1-1001");

            f.Source.SignIn(FakeSessionSource.Std());

            Assert.Equal(mine, f.Active);
            Assert.Equal(1, f.Switched);
            Assert.Single(sched.Pending);
        }
    }

    [Fact]
    public void A_burst_of_console_changes_settles_on_the_final_user_and_the_trailing_check_does_not_switch_again()
    {
        var (follower, sched, f) = Debounced();
        using (f)
        using (follower)
        {
            var a = f.Add("A");
            var b = f.Add("B");
            Assign(f, a, "S-1-5-21-1-1001");
            Assign(f, b, "S-1-5-21-1-1002");

            f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1001"));
            f.Source.SignIn(FakeSessionSource.Std("S-1-5-21-1-1002"));

            Assert.Equal(b, f.Active);
            var switches = f.Switched;
            Assert.Single(sched.Pending);

            sched.Pending[0]();

            Assert.Equal(b, f.Active);
            Assert.Equal(switches, f.Switched);
        }
    }

    [Fact]
    public void A_follow_switch_records_the_profile_name()
    {
        using var capture = new HandledEventsCapture();
        using var f = new SessionFixture();
        var mine = f.Add("Handled Test Profile");
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);
        Assign(f, mine, "S-1-5-21-1-1001");
        f.Source.SignIn(FakeSessionSource.Std());

        f.Follower.Evaluate();

        var e = Assert.Single(capture.Of("auto.profile-switched"));
        Assert.Equal("Handled Test Profile", e.Detail);
    }

    [Fact]
    public void A_skipped_follow_records_nothing()
    {
        using var capture = new HandledEventsCapture();
        using var f = new SessionFixture();
        f.Add("Handled Skip Profile");
        Assign(f, f.Active, "S-1-5-21-1-1001");
        f.Source.SignIn(FakeSessionSource.Std());

        f.Follower.Evaluate();

        Assert.DoesNotContain(capture.Of("auto.profile-switched"), e => e.Detail == "Handled Skip Profile");
    }
}
