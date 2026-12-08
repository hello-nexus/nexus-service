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
    private static (string, string)[] Accts(params string[] sids) => sids.Select(s => (s, "PC\\" + s)).ToArray();

    [Fact]
    public void Answers_are_cached_within_the_ttl_and_get_the_account_name()
    {
        long now = 0;
        var calls = 0;
        string? seenName = null;
        var resolver = new NestedAdminResolver((_, name) => { calls++; seenName = name; return true; }, Ttl, () => now);
        Assert.True(resolver.Resolve(Accts("a"))["a"]);
        now += 1000;
        Assert.True(resolver.Resolve(Accts("a"))["a"]);
        Assert.Equal(1, calls);
        Assert.Equal("PC\\a", seenName);
    }

    [Fact]
    public void Failure_and_exception_are_absent_and_not_retried_within_the_ttl()
    {
        long now = 0;
        var calls = 0;
        var resolver = new NestedAdminResolver((sid, _) => { calls++; return sid == "x" ? throw new InvalidOperationException() : null; }, Ttl, () => now);
        Assert.Empty(resolver.Resolve(Accts("x", "y")));
        now += 1000;
        Assert.Empty(resolver.Resolve(Accts("x", "y")));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Expired_answer_is_served_stale_when_the_refresh_fails()
    {
        long now = 0;
        var fail = false;
        var resolver = new NestedAdminResolver((_, _) => fail ? null : true, Ttl, () => now);
        Assert.True(resolver.Resolve(Accts("a"))["a"]);
        fail = true;
        now += (long)Ttl.TotalMilliseconds + 1;
        Assert.True(resolver.Resolve(Accts("a"))["a"]);
    }

    [Fact]
    public void Expired_answer_is_replaced_when_the_refresh_succeeds()
    {
        long now = 0;
        var answer = true;
        var resolver = new NestedAdminResolver((_, _) => answer, Ttl, () => now);
        Assert.True(resolver.Resolve(Accts("a"))["a"]);
        answer = false;
        now += (long)Ttl.TotalMilliseconds + 1;
        Assert.False(resolver.Resolve(Accts("a"))["a"]);
    }

    [Fact]
    public void Known_returns_cached_answers_without_looking_up()
    {
        var calls = 0;
        var resolver = new NestedAdminResolver((_, _) => { calls++; return true; }, Ttl, () => 0);
        Assert.Empty(resolver.Known(new[] { "a" }));
        resolver.Resolve(Accts("a"));
        Assert.True(resolver.Known(new[] { "a", "b" })["a"]);
        Assert.Equal(1, calls);
    }
}

public class AccountNameCarryOverTests
{
    private const string Local = "S-1-5-21-1-1-1";
    private const string DomainSid = "S-1-5-21-7-7-7-1001";
    private static readonly AccountInfo[] Previous =
    {
        new(DomainSid, "CORP\\ann", "ann", false),
        new(Local + "-1002", "PC\\gone", "gone", false),
        new("S-1-12-1-1-2-3-4", "AzureAD\\bob", "bob", false),
    };

    [Fact]
    public void Fresh_name_wins()
    {
        Assert.Equal("CORP\\ann2", AccountFilter.NameOrPrevious("CORP\\ann2", DomainSid, Previous, Local));
    }

    [Fact]
    public void Failed_domain_lookup_keeps_the_previous_name()
    {
        Assert.Equal("CORP\\ann", AccountFilter.NameOrPrevious(null, DomainSid.ToLowerInvariant(), Previous, Local));
    }

    [Fact]
    public void Failed_local_lookup_is_not_carried_over()
    {
        Assert.Null(AccountFilter.NameOrPrevious(null, Local + "-1002", Previous, Local));
    }

    [Fact]
    public void Unknown_local_domain_carries_nothing_and_other_sid_kinds_never_carry()
    {
        Assert.Null(AccountFilter.NameOrPrevious(null, DomainSid, Previous, null));
        Assert.Null(AccountFilter.NameOrPrevious(null, "S-1-12-1-1-2-3-4", Previous, Local));
    }

    [Fact]
    public void Failed_lookup_without_history_stays_unresolved()
    {
        Assert.Null(AccountFilter.NameOrPrevious(null, "S-1-5-21-9-9-9-1", Previous, Local));
    }
}

public class BackgroundSnapshotTests
{
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Cold_get_returns_null_while_the_build_is_blocked_then_the_snapshot_once_done()
    {
        using var release = new ManualResetEventSlim();
        using var snap = new BackgroundSnapshot<string>(_ => { release.Wait(); return "v1"; }, Stale, () => 0);

        Assert.Null(snap.Get(TimeSpan.Zero));

        release.Set();
        await snap.RequestRefresh().WaitAsync(Limit);
        Assert.Equal("v1", snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task Interim_publish_releases_cold_waiters_before_the_build_ends()
    {
        using var release = new ManualResetEventSlim();
        using var snap = new BackgroundSnapshot<string>(publish => { publish("direct"); release.Wait(); return "full"; }, Stale, () => 0);

        Assert.Equal("direct", snap.Get(Generous));

        release.Set();
        await snap.RequestRefresh().WaitAsync(Limit);
        Assert.Equal("full", snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task Cold_gets_during_a_running_build_queue_no_second_build()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var builds = 0;
        using var snap = new BackgroundSnapshot<string>(_ =>
        {
            Interlocked.Increment(ref builds);
            started.Set();
            release.Wait();
            return "v1";
        }, Stale, () => 0);

        Assert.True(started.Wait(Generous));
        Assert.Null(snap.Get(TimeSpan.Zero));
        Assert.Null(snap.Get(TimeSpan.Zero));

        release.Set();
        Assert.Equal("v1", snap.Get(Generous));
        // Idle means nothing is running or queued, so an extra build queued by the cold gets would have run by now.
        await snap.WhenIdle().WaitAsync(Limit);
        Assert.Equal(1, Volatile.Read(ref builds));
    }

    [Fact]
    public async Task Cold_get_wakes_when_the_running_build_fails()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var parked = new ManualResetEventSlim();
        using var snap = new BackgroundSnapshot<string>(_ => { started.Set(); release.Wait(); throw new InvalidOperationException(); }, Stale, () => 0);

        Assert.True(started.Wait(Generous));
        // The waiter's own limit is far above the outer limit's slack: only a wake-up on build end can finish it in time.
        var waiter = Task.Run(() => { parked.Set(); return snap.Get(TimeSpan.FromMinutes(5)); });
        Assert.True(parked.Wait(Generous));
        release.Set();
        Assert.Null(await waiter.WaitAsync(Limit));
    }

    [Fact]
    public void Failed_first_build_is_not_retried_until_the_retry_interval_passes()
    {
        long now = 0;
        using var attempts = new SemaphoreSlim(0);
        using var snap = new BackgroundSnapshot<string>(_ => { attempts.Release(); throw new InvalidOperationException(); }, Stale, () => Interlocked.Read(ref now));

        Assert.True(attempts.Wait(Generous));
        Assert.Null(snap.Get(Generous));

        Assert.Null(snap.Get(TimeSpan.Zero));
        Assert.False(attempts.Wait(TimeSpan.Zero));

        Interlocked.Add(ref now, 5001);
        snap.Get(TimeSpan.Zero);
        Assert.True(attempts.Wait(Generous));
    }

    [Fact]
    public async Task Stale_snapshot_is_served_while_a_rebuild_runs()
    {
        long now = 0;
        var builds = 0;
        var armed = false;
        using var release = new ManualResetEventSlim();
        using var snap = new BackgroundSnapshot<string>(_ =>
        {
            var n = Interlocked.Increment(ref builds);
            if (Volatile.Read(ref armed)) { release.Wait(); }
            return "v" + n;
        }, Stale, () => Interlocked.Read(ref now));

        await snap.RequestRefresh().WaitAsync(Limit);
        var before = snap.Get(TimeSpan.Zero);
        Assert.NotNull(before);

        Volatile.Write(ref armed, true);
        Interlocked.Add(ref now, (long)Stale.TotalMilliseconds + 1);
        Assert.Equal(before, snap.Get(TimeSpan.Zero));
        Assert.Equal(before, snap.Get(TimeSpan.Zero, TimeSpan.Zero));

        release.Set();
        await snap.RequestRefresh().WaitAsync(Limit);
        Assert.NotEqual(before, snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task Stale_get_with_a_wait_returns_the_rebuilt_snapshot()
    {
        long now = 0;
        var builds = 0;
        using var snap = new BackgroundSnapshot<string>(_ => "v" + Interlocked.Increment(ref builds), Stale, () => Interlocked.Read(ref now));
        await snap.RequestRefresh().WaitAsync(Limit);
        var before = snap.Get(TimeSpan.Zero)!;

        Interlocked.Add(ref now, (long)Stale.TotalMilliseconds + 1);
        Assert.NotEqual(before, snap.Get(TimeSpan.Zero, Generous));
    }

    [Fact]
    public async Task Fresh_snapshot_does_not_trigger_a_rebuild()
    {
        var builds = 0;
        using var snap = new BackgroundSnapshot<string>(_ => "v" + Interlocked.Increment(ref builds), Stale, () => 0);
        await snap.RequestRefresh().WaitAsync(Limit);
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
        using var snap = new BackgroundSnapshot<string>(_ => Volatile.Read(ref fail) ? throw new InvalidOperationException() : "ok", Stale, () => 0);
        await snap.RequestRefresh().WaitAsync(Limit);
        Volatile.Write(ref fail, true);
        await snap.RequestRefresh().WaitAsync(Limit);
        Assert.Equal("ok", snap.Get(TimeSpan.Zero));
    }

    [Fact]
    public async Task A_hung_build_blocks_only_its_own_thread()
    {
        using var hang = new ManualResetEventSlim();
        using var snap = new BackgroundSnapshot<string>(_ => { hang.Wait(); return "never"; }, Stale, () => 0);
        Assert.Null(snap.Get(TimeSpan.Zero));
        Assert.Equal(3, await Task.Run(() => 1 + 2).WaitAsync(Limit));
        hang.Set();
        await snap.RequestRefresh().WaitAsync(Limit);
    }

    [Fact]
    public async Task A_throwing_clock_does_not_strand_waiters()
    {
        var throwClock = false;
        using var snap = new BackgroundSnapshot<string>(_ => "v", Stale, () => Volatile.Read(ref throwClock) ? throw new InvalidOperationException() : 0);
        await snap.RequestRefresh().WaitAsync(Limit);
        Volatile.Write(ref throwClock, true);
        await snap.RequestRefresh().WaitAsync(Limit);
    }
}

public class AssignmentDtosListOnceTests
{
    [Fact]
    public void Assignment_dtos_read_the_directory_once_per_request()
    {
        using var f = new SessionFixture();
        var p = f.Add("p");
        f.Directory2.Accounts.Add(new AccountInfo("S-1-5-21-1-1001", "PC\\a", "a", false));
        f.Store.Update(s =>
        {
            s.ProfileAssignments.Add(new Nexus.Service.Persistence.ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = p, DisplayName = "a" });
            s.ProfileAssignments.Add(new Nexus.Service.Persistence.ProfileAssignment { UserId = "S-1-5-21-1-1002", ProfileId = p, DisplayName = "b" });
            s.ProfileAssignments.Add(new Nexus.Service.Persistence.ProfileAssignment { UserId = "S-1-5-21-1-1003", ProfileId = p, DisplayName = "c" });
        });

        var dtos = f.Service.AssignmentDtos();

        Assert.Equal(3, dtos.Count);
        Assert.Equal(new[] { true, false, false }, dtos.Select(d => d.AccountAvailable).ToArray());
        Assert.Equal(1, f.Directory2.CachedCalls);
        Assert.Equal(0, f.Directory2.ListCalls);
        Assert.Equal(0, f.Directory2.FindCalls);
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
