using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Diagnostics.Storage;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics.Storage;

public class StorageSpaceLayoutTests
{
    private static SmartDriveInfo Drive(string id) => new() { Id = id, Name = id };

    [Fact]
    public void WqlKey_escapes_backslashes_and_quotes_of_a_storage_object_id()
    {
        const string objectId = "{1}\\\\HOST\\root/Microsoft/Windows/Storage/Providers_v2\\SPACES_StoragePool.ObjectId=\"{a4}:SP:{45}\"";

        Assert.Equal(
            "\"{1}\\\\\\\\HOST\\\\root/Microsoft/Windows/Storage/Providers_v2\\\\SPACES_StoragePool.ObjectId=\\\"{a4}:SP:{45}\\\"\"",
            StorageSpaceLayout.WqlKey(objectId));
    }

    [Fact]
    public void Hidden_members_are_returned_under_the_space_entry()
    {
        var drives = new List<SmartDriveInfo> { Drive("storage:os"), Drive("storage:space") };
        var numbers = new List<uint?> { 0, 3 };

        var unlisted = StorageSpaceLayout.Assign(drives, numbers, new[] { new StorageSpaceMembers(3, new uint[] { 2, 1 }) });

        Assert.Equal(new[] { new UnlistedSpaceMember(1, "storage:space"), new UnlistedSpaceMember(2, "storage:space") }, unlisted);
        Assert.All(drives, d => Assert.Null(d.MemberOf));
    }

    [Fact]
    public void A_listed_member_is_marked_rather_than_read_again()
    {
        var drives = new List<SmartDriveInfo> { Drive("storage:space"), Drive("storage:member") };
        var numbers = new List<uint?> { 3, 1 };

        var unlisted = StorageSpaceLayout.Assign(drives, numbers, new[] { new StorageSpaceMembers(3, new uint[] { 1, 2 }) });

        Assert.Equal("storage:space", drives[1].MemberOf);
        Assert.Null(drives[0].MemberOf);
        Assert.Equal(new[] { new UnlistedSpaceMember(2, "storage:space") }, unlisted);
    }

    [Fact]
    public void Members_of_a_pool_with_two_spaces_appear_once_under_the_lower_space()
    {
        var drives = new List<SmartDriveInfo> { Drive("storage:space5"), Drive("storage:space4") };
        var numbers = new List<uint?> { 5, 4 };
        var members = new uint[] { 1, 2 };

        var unlisted = StorageSpaceLayout.Assign(drives, numbers, new[] { new StorageSpaceMembers(5, members), new StorageSpaceMembers(4, members) });

        Assert.Equal(new[] { new UnlistedSpaceMember(1, "storage:space4"), new UnlistedSpaceMember(2, "storage:space4") }, unlisted);
    }

    [Fact]
    public void A_space_that_is_not_listed_places_no_members()
    {
        var drives = new List<SmartDriveInfo> { Drive("storage:os") };
        var numbers = new List<uint?> { 0 };

        var unlisted = StorageSpaceLayout.Assign(drives, numbers, new[] { new StorageSpaceMembers(3, new uint[] { 1 }) });

        Assert.Empty(unlisted);
    }

    [Fact]
    public void MemberOf_is_on_the_wire_only_for_a_member()
    {
        var member = JsonSerializer.Serialize(Drive("m") with { MemberOf = "storage:space" }, AppJsonContext.Default.SmartDriveInfo);
        var standalone = JsonSerializer.Serialize(Drive("s"), AppJsonContext.Default.SmartDriveInfo);

        Assert.Contains("\"memberOf\":\"storage:space\"", member);
        Assert.DoesNotContain("memberOf", standalone);
    }
}
