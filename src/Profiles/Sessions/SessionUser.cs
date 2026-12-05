using System;
using System.Collections.Generic;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>The login sitting at the console. <see cref="UserId"/> is platform-neutral (a Windows SID string).</summary>
public sealed record SessionUser(string UserId, string DisplayName, bool IsAdmin);

public interface IActiveSessionUserSource
{
    /// <summary>False when the platform cannot tell who is at the console; everything assignment-related then stays dormant.</summary>
    bool Supported { get; }

    /// <summary>Null: nobody at the console.</summary>
    SessionUser? Current { get; }

    event Action<SessionUser?> Changed;

    /// <summary>Re-reads who is at the console; a no-op where the platform pushes changes itself.</summary>
    void Refresh();
}

public sealed class NullActiveSessionUserSource : IActiveSessionUserSource
{
    public bool Supported => false;
    public SessionUser? Current => null;
    public event Action<SessionUser?> Changed { add { } remove { } }
    public void Refresh() { }
}

public sealed record AccountInfo(string UserId, string Name, string DisplayName, bool IsAdmin);

public interface IAccountDirectory
{
    IReadOnlyList<AccountInfo> List();
    /// <summary>The latest known list, never waiting on a rebuild beyond a cold start.</summary>
    IReadOnlyList<AccountInfo> ListCached();
    AccountInfo? Find(string userId);
}

public sealed class NullAccountDirectory : IAccountDirectory
{
    public IReadOnlyList<AccountInfo> List() => Array.Empty<AccountInfo>();
    public IReadOnlyList<AccountInfo> ListCached() => Array.Empty<AccountInfo>();
    public AccountInfo? Find(string userId) => null;
}
