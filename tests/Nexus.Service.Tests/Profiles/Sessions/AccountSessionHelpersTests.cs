using System.Threading;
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
    public void Direct_member_is_admin_without_a_nested_answer()
    {
        Assert.True(AdminGroupMembership.IsAdmin(Ann, new HashSet<string> { Ann }, null));
    }

    [Fact]
    public void Nested_answer_true_counts()
    {
        Assert.True(AdminGroupMembership.IsAdmin(Ann, NoDirect, new Dictionary<string, bool> { [Ann] = true }));
    }

    [Fact]
    public void Missing_or_false_nested_answer_is_not_admin()
    {
        Assert.False(AdminGroupMembership.IsAdmin(Ann, NoDirect, null));
        Assert.False(AdminGroupMembership.IsAdmin(Ann, NoDirect, new Dictionary<string, bool>()));
        Assert.False(AdminGroupMembership.IsAdmin(Ann, NoDirect, new Dictionary<string, bool> { [Ann] = false }));
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001", true)]
    [InlineData("S-1-12-1-1-2-3-4", false)]
    public void Only_entra_accounts_skip_the_indirect_lookup(string sid, bool expected)
    {
        Assert.Equal(expected, AdminGroupMembership.CanResolveIndirect(sid));
    }
}

public class NestedAdminLookupTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    [Fact]
    public void Resolved_answers_are_returned_and_cached()
    {
        var calls = 0;
        var lookup = new NestedAdminLookup(_ => { Interlocked.Increment(ref calls); return true; }, Ttl);
        Assert.True(lookup.Resolve(new[] { "a" }, TimeSpan.FromSeconds(5))["a"]);
        Assert.True(lookup.Resolve(new[] { "a" }, TimeSpan.FromSeconds(5))["a"]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Failure_and_exception_are_absent_and_not_retried_within_ttl()
    {
        var calls = 0;
        var lookup = new NestedAdminLookup(sid => { Interlocked.Increment(ref calls); return sid == "x" ? throw new InvalidOperationException() : null; }, Ttl);
        Assert.Empty(lookup.Resolve(new[] { "x", "y" }, TimeSpan.FromSeconds(5)));
        Assert.Empty(lookup.Resolve(new[] { "x", "y" }, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Failure_is_retried_after_ttl()
    {
        var now = DateTime.UtcNow;
        var calls = 0;
        var lookup = new NestedAdminLookup(_ => { Interlocked.Increment(ref calls); return null; }, Ttl, () => now);
        lookup.Resolve(new[] { "a" }, TimeSpan.FromSeconds(5));
        now += Ttl + TimeSpan.FromSeconds(1);
        lookup.Resolve(new[] { "a" }, TimeSpan.FromSeconds(5));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void A_slow_lookup_is_cut_off_and_fills_the_cache_in_the_background()
    {
        using var release = new ManualResetEventSlim();
        var lookup = new NestedAdminLookup(sid => { if (sid == "slow") { release.Wait(TimeSpan.FromSeconds(10)); } return true; }, Ttl);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var first = lookup.Resolve(new[] { "fast", "slow" }, TimeSpan.FromMilliseconds(200));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(first["fast"]);
        Assert.False(first.ContainsKey("slow"));

        release.Set();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        IReadOnlyDictionary<string, bool> second;
        do
        {
            second = lookup.Resolve(new[] { "slow" }, TimeSpan.FromMilliseconds(50));
        }
        while (!second.ContainsKey("slow") && DateTime.UtcNow < deadline);
        Assert.True(second["slow"]);
    }

    [Fact]
    public void Accounts_run_in_parallel_under_one_budget()
    {
        using var gate = new Barrier(3);
        var lookup = new NestedAdminLookup(_ => gate.SignalAndWait(TimeSpan.FromSeconds(5)), Ttl);
        var result = lookup.Resolve(new[] { "a", "b", "c" }, TimeSpan.FromSeconds(5));
        Assert.Equal(3, result.Count);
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
