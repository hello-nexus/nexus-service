using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

public class AdminGroupMembershipTests
{
    private const uint Enabled = 0x7;
    private const uint DenyOnly = 0x10;

    [Theory]
    [InlineData(Enabled)]
    [InlineData(DenyOnly)]
    public void Administrators_counts_with_any_attributes(uint attributes)
    {
        var groups = new[] { new TokenGroup("S-1-1-0", Enabled), new TokenGroup(AdminGroupMembership.AdministratorsSid, attributes) };
        Assert.True(AdminGroupMembership.IsAdmin(groups));
    }

    [Fact]
    public void Absent_administrators_is_not_admin()
    {
        var groups = new[] { new TokenGroup("S-1-1-0", Enabled), new TokenGroup("S-1-5-32-545", Enabled) };
        Assert.False(AdminGroupMembership.IsAdmin(groups));
    }
}

public class AccountFilterTests
{
    [Theory]
    [InlineData("S-1-5-21-111-222-333-1001", "PC\\ann", false, true)]
    [InlineData("S-1-12-1-1-2-3-4", "AzureAD\\Bob", false, true)]
    [InlineData("S-1-5-21-111-222-333-1001", "PC\\ann", true, false)]
    [InlineData("S-1-5-21-111-222-333-501", "PC\\Guest", false, false)]
    [InlineData("S-1-5-21-111-222-333-503", "PC\\DefaultAccount", false, false)]
    [InlineData("S-1-5-21-111-222-333-504", "PC\\WDAGUtilityAccount", false, false)]
    [InlineData("S-1-5-21-111-222-333-1007", "WDAGUtilityAccount", false, false)]
    [InlineData("S-1-5-18", "NT AUTHORITY\\SYSTEM", false, false)]
    [InlineData("S-1-5-19", "NT AUTHORITY\\LOCAL SERVICE", false, false)]
    [InlineData("S-1-5-20", "NT AUTHORITY\\NETWORK SERVICE", false, false)]
    [InlineData("S-1-5-80-1-2-3-4-5", "NT SERVICE\\SomeSvc", false, false)]
    [InlineData("S-1-5-90-0-1", "Window Manager\\DWM-1", false, false)]
    public void Only_real_enabled_logins_are_listable(string sid, string name, bool disabled, bool expected)
    {
        Assert.Equal(expected, AccountFilter.IsListable(sid, name, disabled));
    }
}
