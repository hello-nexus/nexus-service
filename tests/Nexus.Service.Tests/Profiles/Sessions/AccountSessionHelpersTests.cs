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

public class AccountPickerAdminTests
{
    private const string Ann = "S-1-5-21-1-2-3-1001";
    private static readonly HashSet<string> NoDirect = new();

    [Fact]
    public void Direct_member_is_admin_even_when_indirect_lookup_failed()
    {
        Assert.True(AdminGroupMembership.IsAdmin(Ann, new HashSet<string> { Ann }, null));
    }

    [Fact]
    public void Nested_membership_through_a_group_counts()
    {
        Assert.True(AdminGroupMembership.IsAdmin(Ann, NoDirect, new[] { "S-1-5-32-545", "s-1-5-32-544" }));
    }

    [Fact]
    public void Unresolved_indirect_list_falls_back_to_not_admin()
    {
        Assert.False(AdminGroupMembership.IsAdmin(Ann, NoDirect, null));
    }

    [Fact]
    public void Resolved_list_without_administrators_is_not_admin()
    {
        Assert.False(AdminGroupMembership.IsAdmin(Ann, NoDirect, new[] { "S-1-5-32-545" }));
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001", true)]
    [InlineData("S-1-12-1-1-2-3-4", false)]
    public void Only_entra_accounts_skip_the_indirect_lookup(string sid, bool expected)
    {
        Assert.Equal(expected, AdminGroupMembership.CanResolveIndirect(sid));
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

public class SharingOrderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-order-" + Guid.NewGuid().ToString("N")[..8]);

    public SharingOrderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void InAllOrder_sorts_dedupes_and_drops_unknown_ids()
    {
        Assert.Equal(
            new[] { "cooling", "dashboard", "device" },
            Nexus.Service.Persistence.ProfileSharing.InAllOrder(new[] { "device", "Dashboard", "bogus", "cooling", "device" }));
    }

    [Theory]
    [InlineData("dashboard", "cooling")]
    [InlineData("cooling", "dashboard")]
    public void Flush_keeps_the_shared_dashboard_fields_whatever_order_the_categories_were_shared_in(string first, string second)
    {
        var store = new Nexus.Service.Persistence.JsonConfigStore(Path.Combine(_dir, "settings.json"));
        var pm = new Nexus.Service.Persistence.ProfileManager(store);
        try
        {
            pm.Initialize();
            var other = pm.CreateProfile("Other").Id;
            pm.SwitchProfile(pm.GetManifest().Profiles[0].Id);
            store.Update(s => s.SharedCategories = new List<string> { first, second });
            store.Update(s =>
            {
                s.Cooling.PreferredGpuId = "gpu-live";
                s.Cooling.GlobalSpeedModifier = 0.5;
            });

            pm.FlushNow();

            var file = System.Text.Json.JsonSerializer.Deserialize(
                File.ReadAllText(Path.Combine(_dir, $"profile-{other}.json")),
                Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;
            Assert.Equal("gpu-live", file.Cooling.PreferredGpuId);
            Assert.Equal(0.5, file.Cooling.GlobalSpeedModifier);
        }
        finally { pm.Dispose(); store.Dispose(); }
    }
}
