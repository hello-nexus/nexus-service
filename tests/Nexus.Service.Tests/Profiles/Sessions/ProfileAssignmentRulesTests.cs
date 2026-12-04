using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

public class ProfileAssignmentRulesTests
{
    [Fact]
    public void Assign_binds_a_profile_to_a_login()
    {
        var list = new List<ProfileAssignment>();

        var result = ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out var holder);

        Assert.Equal(AssignResult.Ok, result);
        Assert.Null(holder);
        Assert.Equal("S-1", Assert.Single(list).UserId);
    }

    [Fact]
    public void One_profile_per_login_refuses_a_second_profile_and_names_the_holder()
    {
        var list = new List<ProfileAssignment>();
        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out _);

        var result = ProfileAssignmentRules.Assign(list, "p2", "s-1", "Ann", false, out var holder);

        Assert.Equal(AssignResult.UserAlreadyAssigned, result);
        Assert.Equal("p1", holder);
        Assert.Single(list);
    }

    [Fact]
    public void Move_drops_the_logins_old_assignment_and_sets_the_new_one()
    {
        var list = new List<ProfileAssignment>();
        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out _);

        var result = ProfileAssignmentRules.Assign(list, "p2", "S-1", "Ann", true, out var holder);

        Assert.Equal(AssignResult.Ok, result);
        Assert.Equal("p1", holder);
        Assert.Equal("p2", Assert.Single(list).ProfileId);
    }

    [Fact]
    public void One_login_per_profile_replaces_the_previous_login()
    {
        var list = new List<ProfileAssignment>();
        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out _);

        var result = ProfileAssignmentRules.Assign(list, "p1", "S-2", "Bob", false, out _);

        Assert.Equal(AssignResult.Ok, result);
        Assert.Equal("S-2", Assert.Single(list).UserId);
    }

    [Fact]
    public void Reassigning_the_same_pair_is_idempotent_and_refreshes_the_label()
    {
        var list = new List<ProfileAssignment>();
        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out _);

        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Anna", false, out _);

        Assert.Equal("Anna", Assert.Single(list).DisplayName);
    }

    [Fact]
    public void Clear_is_idempotent()
    {
        var list = new List<ProfileAssignment>();
        ProfileAssignmentRules.Assign(list, "p1", "S-1", "Ann", false, out _);

        Assert.True(ProfileAssignmentRules.Clear(list, "p1"));
        Assert.False(ProfileAssignmentRules.Clear(list, "p1"));
        Assert.Empty(list);
    }

    [Fact]
    public void Deleting_a_profile_removes_its_assignment_and_the_last_unassigned_pointer()
    {
        using var f = new SessionFixture();
        var other = f.Add("Other");
        f.Store.Update(s =>
        {
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1", ProfileId = other, DisplayName = "Ann" });
            s.LastUnassignedProfileId = other;
        });
        f.Profiles.SwitchProfile(f.Profiles.GetManifest().Profiles[0].Id);

        f.Profiles.DeleteProfile(other);

        Assert.Empty(f.Store.Load().ProfileAssignments);
        Assert.Null(f.Store.Load().LastUnassignedProfileId);
    }

    [Fact]
    public void ReplaceLibrary_clears_every_assignment()
    {
        using var f = new SessionFixture();
        f.Store.Update(s =>
        {
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1", ProfileId = f.Active, DisplayName = "Ann" });
            s.LastUnassignedProfileId = f.Active;
        });

        f.Profiles.ReplaceLibrary(new List<(string, string, NexusSettings)> { ("cloud-1", "From Cloud", new NexusSettings()) });

        Assert.Empty(f.Store.Load().ProfileAssignments);
        Assert.Null(f.Store.Load().LastUnassignedProfileId);
    }

    [Fact]
    public void Assignments_never_reach_the_shareable_extract_or_a_profile_export()
    {
        using var f = new SessionFixture();
        f.Store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1", ProfileId = f.Active, DisplayName = "Ann" }));

        Assert.Empty(ProfileSharing.ExtractShareable(f.Store.Load()).ProfileAssignments);
        Assert.Empty(f.Profiles.ExportProfile(f.Active)!.ProfileAssignments);
        Assert.Empty(f.Profiles.ExportProfileForSync(f.Active)!.Settings!.ProfileAssignments);
    }

    [Fact]
    public void Assignments_round_trip_through_the_settings_file_format()
    {
        var settings = new NexusSettings { LastUnassignedProfileId = "p9" };
        settings.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1", ProfileId = "p1", DisplayName = "Ann" });

        var json = JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings);
        var back = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;

        var a = Assert.Single(back.ProfileAssignments);
        Assert.Equal(("S-1", "p1", "Ann"), (a.UserId, a.ProfileId, a.DisplayName));
        Assert.Equal("p9", back.LastUnassignedProfileId);
    }
}
