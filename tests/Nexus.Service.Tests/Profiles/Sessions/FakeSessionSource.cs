using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Tests.Profiles.Sessions;

internal sealed class FakeSessionSource : IActiveSessionUserSource
{
    public bool Supported { get; set; } = true;
    public SessionUser? Current { get; private set; }
    public event Action<SessionUser?>? Changed;

    public void Refresh() { }

    public void SignIn(SessionUser? user)
    {
        Current = user;
        Changed?.Invoke(user);
    }

    public static SessionUser Admin(string id = "S-1-5-21-1-1000") => new(id, "admin", true);
    public static SessionUser Std(string id = "S-1-5-21-1-1001") => new(id, "std", false);
}

internal sealed class FakeAccountDirectory : IAccountDirectory
{
    public List<AccountInfo> Accounts { get; } = new();
    public int ListCalls;
    public int CachedCalls;
    public int FindCalls;
    public IReadOnlyList<AccountInfo> List() { ListCalls++; return Accounts; }
    public IReadOnlyList<AccountInfo> ListCached() { CachedCalls++; return Accounts; }
    public AccountInfo? Find(string userId) => FindAccount(userId);
    private AccountInfo? FindAccount(string userId) { FindCalls++; return Accounts.FirstOrDefault(a => string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase)); }
}

internal sealed class SessionFixture : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "nexus-sessions-" + Guid.NewGuid().ToString("N")[..8]);
    public Nexus.Service.Persistence.JsonConfigStore Store { get; }
    public Nexus.Service.Persistence.ProfileManager Profiles { get; }
    public FakeSessionSource Source { get; } = new();
    public FakeAccountDirectory Directory2 { get; } = new();
    public int Switched;
    public int ViewChanged;
    public ProfileSessionFollower Follower { get; }
    public ProfileSwitchGuard Guard { get; }
    public ProfileAssignmentService Service { get; }

    public SessionFixture()
    {
        System.IO.Directory.CreateDirectory(Dir);
        Store = new Nexus.Service.Persistence.JsonConfigStore(Path.Combine(Dir, "settings.json"));
        Profiles = new Nexus.Service.Persistence.ProfileManager(Store);
        Profiles.Initialize();
        Follower = new ProfileSessionFollower(Store, Profiles, Source, () => Switched++, () => ViewChanged++, TimeSpan.Zero);
        Guard = new ProfileSwitchGuard(Store, Source);
        Service = new ProfileAssignmentService(Store, Profiles, Source, Directory2, Follower);
    }

    public string Active => Profiles.GetManifest().ActiveProfileId;
    public string Add(string name) => Profiles.CreateProfile(name).Id;

    public void Dispose()
    {
        Follower.Dispose();
        Profiles.Dispose();
        Store.Dispose();
        try { System.IO.Directory.Delete(Dir, recursive: true); } catch { }
    }
}
