using System.Threading.Tasks;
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

public class NestedAdminResolverTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    [Fact]
    public void Answers_are_cached_within_the_ttl()
    {
        long now = 0;
        var calls = 0;
        var resolver = new NestedAdminResolver(_ => { calls++; return true; }, Ttl, () => now);
        Assert.True(resolver.Resolve(new[] { "a" })["a"]);
        now += 1000;
        Assert.True(resolver.Resolve(new[] { "a" })["a"]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Failure_and_exception_are_absent_and_not_retried_within_the_ttl()
    {
        long now = 0;
        var calls = 0;
        var resolver = new NestedAdminResolver(sid => { calls++; return sid == "x" ? throw new InvalidOperationException() : null; }, Ttl, () => now);
        Assert.Empty(resolver.Resolve(new[] { "x", "y" }));
        now += 1000;
        Assert.Empty(resolver.Resolve(new[] { "x", "y" }));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Expired_answer_is_served_stale_when_the_refresh_fails()
    {
        long now = 0;
        var fail = false;
        var resolver = new NestedAdminResolver(_ => fail ? null : true, Ttl, () => now);
        Assert.True(resolver.Resolve(new[] { "a" })["a"]);
        fail = true;
        now += (long)Ttl.TotalMilliseconds + 1;
        Assert.True(resolver.Resolve(new[] { "a" })["a"]);
    }

    [Fact]
    public void Expired_answer_is_replaced_when_the_refresh_succeeds()
    {
        long now = 0;
        var answer = true;
        var resolver = new NestedAdminResolver(_ => answer, Ttl, () => now);
        Assert.True(resolver.Resolve(new[] { "a" })["a"]);
        answer = false;
        now += (long)Ttl.TotalMilliseconds + 1;
        Assert.False(resolver.Resolve(new[] { "a" })["a"]);
    }
}

public class BackgroundSnapshotTests
{
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Cold_get_returns_null_while_the_build_is_blocked_then_the_snapshot_once_done()
    {
        using var release = new ManualResetEventSlim();
        var snap = new BackgroundSnapshot<string>(() => { release.Wait(); return "v1"; }, Stale, () => 0);

        Assert.Null(snap.Get(TimeSpan.Zero));

        release.Set();
        await snap.RequestRefresh();
        Assert.Equal("v1", snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task Stale_snapshot_is_served_while_a_rebuild_runs()
    {
        long now = 0;
        var builds = 0;
        var armed = false;
        using var release = new ManualResetEventSlim();
        var snap = new BackgroundSnapshot<string>(() =>
        {
            var n = Interlocked.Increment(ref builds);
            if (Volatile.Read(ref armed)) { release.Wait(); }
            return "v" + n;
        }, Stale, () => Interlocked.Read(ref now));

        await snap.RequestRefresh();
        var before = snap.Get(TimeSpan.Zero);
        Assert.NotNull(before);

        Volatile.Write(ref armed, true);
        Interlocked.Add(ref now, (long)Stale.TotalMilliseconds + 1);
        Assert.Equal(before, snap.Get(TimeSpan.Zero));
        Assert.Equal(before, snap.Get(TimeSpan.Zero));

        release.Set();
        await snap.RequestRefresh();
        Assert.NotEqual(before, snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task Fresh_snapshot_does_not_trigger_a_rebuild()
    {
        var builds = 0;
        var snap = new BackgroundSnapshot<string>(() => "v" + Interlocked.Increment(ref builds), Stale, () => 0);
        await snap.RequestRefresh();
        var settled = Volatile.Read(ref builds);
        for (var i = 0; i < 5; i++)
        {
            snap.Get(TimeSpan.Zero);
        }
        Assert.Equal(settled, Volatile.Read(ref builds));
    }

    [Fact]
    public async Task A_failing_build_keeps_the_previous_snapshot()
    {
        var fail = false;
        var snap = new BackgroundSnapshot<string>(() => Volatile.Read(ref fail) ? throw new InvalidOperationException() : "ok", Stale, () => 0);
        await snap.RequestRefresh();
        Volatile.Write(ref fail, true);
        await snap.RequestRefresh();
        Assert.Equal("ok", snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task A_hung_build_blocks_only_its_own_thread()
    {
        using var hang = new ManualResetEventSlim();
        var snap = new BackgroundSnapshot<string>(() => { hang.Wait(); return "never"; }, Stale, () => 0);
        Assert.Null(snap.Get(TimeSpan.Zero));
        // Unrelated pool work still runs while the snapshot thread is stuck.
        Assert.Equal(3, await Task.Run(() => 1 + 2));
        hang.Set();
        await snap.RequestRefresh();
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
