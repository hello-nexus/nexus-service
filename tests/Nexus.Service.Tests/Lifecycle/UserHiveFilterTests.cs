using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class UserHiveFilterTests
{
    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001", true)]
    [InlineData("S-1-12-1-111-222-333-444", true)]
    [InlineData("S-1-5-21-1-2-3-1001_Classes", false)]
    [InlineData("S-1-5-18", false)]
    [InlineData("S-1-5-19", false)]
    [InlineData("S-1-5-20", false)]
    [InlineData(".DEFAULT", false)]
    [InlineData("S-1-5-80-123-456", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsUserSid(string? name, bool expected) => Assert.Equal(expected, UserHiveFilter.IsUserSid(name));

    [Fact]
    public void LoadedUserSids_drops_classes_and_service_hives()
    {
        var hku = new[] { ".DEFAULT", "S-1-5-18", "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1001_Classes", "S-1-5-21-1-2-3-1002" };
        Assert.Equal(new[] { "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002" }, UserHiveFilter.LoadedUserSids(hku));
    }

    [Fact]
    public void UnloadedUserSids_is_profile_list_minus_loaded_ignoring_case()
    {
        var profiles = new[] { "S-1-5-18", "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002", "S-1-12-1-9-9-9-9", "S-1-5-21-1-2-3-1002" };
        var hku = new[] { "s-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1001_Classes" };
        Assert.Equal(new[] { "S-1-5-21-1-2-3-1002", "S-1-12-1-9-9-9-9" }, UserHiveFilter.UnloadedUserSids(profiles, hku));
    }

    [Fact]
    public void UnloadedUserSids_is_empty_when_everything_is_loaded()
    {
        Assert.Empty(UserHiveFilter.UnloadedUserSids(new[] { "S-1-5-21-1-2-3-1001" }, new[] { "S-1-5-21-1-2-3-1001" }));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(32, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(1314, false)]
    public void IsHiveBusy_retries_only_for_an_open_handle(int error, bool expected)
        => Assert.Equal(expected, UserHiveFilter.IsHiveBusy(error));
}
