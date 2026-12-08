using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

public class SessionUserDirectoryTests
{
    [Fact]
    public void Resolves_each_session_to_its_own_user_and_caches()
    {
        var calls = 0;
        var dir = new SessionUserDirectory(id => { calls++; return id == 1 ? FakeSessionSource.Admin() : FakeSessionSource.Std(); });

        Assert.True(dir.ForSession(1)!.IsAdmin);
        Assert.False(dir.ForSession(2)!.IsAdmin);
        dir.ForSession(1);
        dir.ForSession(2);

        Assert.Equal(2, calls);
    }

    [Fact]
    public void A_miss_is_not_cached()
    {
        SessionUser? answer = null;
        var dir = new SessionUserDirectory(_ => answer);

        Assert.Null(dir.ForSession(3));
        answer = FakeSessionSource.Std();
        Assert.NotNull(dir.ForSession(3));
    }

    [Fact]
    public void A_throwing_resolver_reads_as_a_miss()
    {
        var dir = new SessionUserDirectory(_ => throw new InvalidOperationException());
        Assert.Null(dir.ForSession(1));
    }

    [Fact]
    public void Invalidate_re_resolves_a_reused_session_id()
    {
        var user = FakeSessionSource.Std("S-1-5-21-1-1001");
        var dir = new SessionUserDirectory(_ => user);
        Assert.Equal("S-1-5-21-1-1001", dir.ForSession(4)!.UserId);

        user = FakeSessionSource.Std("S-1-5-21-1-1002");
        Assert.Equal("S-1-5-21-1-1001", dir.ForSession(4)!.UserId);
        dir.Invalidate(4);
        Assert.Equal("S-1-5-21-1-1002", dir.ForSession(4)!.UserId);
    }
}
