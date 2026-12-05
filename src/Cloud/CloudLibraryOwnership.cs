using Nexus.Service.Persistence;

namespace Nexus.Service.Cloud;

/// <summary>
/// Whose profiles the local library holds. The library is one per machine, so when a different
/// account becomes active the previous account's profiles are still on disk. One invariant
/// covers every case (sign-in after a logout, a switch between signed-in accounts, a restart, a
/// failed switch): whenever the library has an owner and the active account is someone else, the
/// library is pending for the active account. Pending is derived from those two values, never
/// stored, so no code path can leave it unset. While pending, every surface that lists or
/// changes local profiles refuses, and nothing uploads.
/// </summary>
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
    public static bool IsHidden(IConfigStore store) => PendingAccount(store) is not null;

    /// <summary>True when the library belongs to a different account than <paramref name="accountId"/>.</summary>
    internal static bool IsForeign(IConfigStore store, string accountId) =>
        Owner(store) is { Length: > 0 } owner && !string.Equals(owner, accountId, System.StringComparison.Ordinal);

    /// <summary>Gives an ownerless library to <paramref name="accountId"/>. Returns false, changing nothing, when another account owns it.</summary>
    internal static bool AdoptIfUnowned(IConfigStore store, string accountId)
    {
        if (IsForeign(store, accountId))
        {
            return false;
        }
        if (string.IsNullOrEmpty(Owner(store)))
        {
            Set(store, accountId);
        }
        return true;
    }

    internal static void Set(IConfigStore store, string accountId) =>
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = accountId;
        });
}
