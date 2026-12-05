using Nexus.Service.Persistence;

namespace Nexus.Service.Cloud;

/// <summary>Whose profiles the local library holds. Pending is derived from the owner and the active account, never stored.</summary>
public static class CloudLibraryOwnership
{
    public static string? Owner(IConfigStore store) => store.Load().Auth?.LibraryOwnerAccountId;

    /// <summary>The active account when the library belongs to a different one and that account has not answered yet; null otherwise.</summary>
    public static string? PendingAccount(IConfigStore store) => PendingAccount(store.Load().Auth);

    /// <summary>Same as <see cref="PendingAccount(IConfigStore)"/> over one snapshot, for callers that read other fields of the same moment.</summary>
    public static string? PendingAccount(AuthSettings? auth)
    {
        if (auth?.ActiveCloudAccountId is { Length: > 0 } active
            && auth.LibraryOwnerAccountId is { Length: > 0 } owner
            && !string.Equals(owner, active, System.StringComparison.Ordinal))
        {
            return active;
        }
        return null;
    }

    /// <summary>True while local profiles must not be listed, switched, edited, exported or uploaded.</summary>
    public static bool IsHidden(IConfigStore store) => PendingAccount(store) is not null || SwapPending(store);

    /// <summary>True while a library swap whose owner change is stored has not finished: the files and live settings may still be the previous owner's.</summary>
    public static bool SwapPending(IConfigStore store) => store.Load().Auth?.LibrarySwapPending is not null;

    /// <summary>True when the library belongs to a different account than <paramref name="accountId"/>.</summary>
    internal static bool IsForeign(IConfigStore store, string accountId) =>
        SwapPending(store) || (Owner(store) is { Length: > 0 } owner && !string.Equals(owner, accountId, System.StringComparison.Ordinal));

    /// <summary>Gives an ownerless library to <paramref name="accountId"/> in one compare-and-set. Returns false, changing nothing, when another account owns it.</summary>
    internal static bool AdoptIfUnowned(IConfigStore store, string accountId)
    {
        store.TryUpdate(s =>
        {
            if (!string.IsNullOrEmpty(s.Auth?.LibraryOwnerAccountId))
            {
                return false;
            }
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = accountId;
            return true;
        });
        return !IsForeign(store, accountId);
    }

    internal static void Set(IConfigStore store, string accountId) =>
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = accountId;
        });
}
