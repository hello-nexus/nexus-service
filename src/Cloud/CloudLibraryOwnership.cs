using Nexus.Service.Persistence;

namespace Nexus.Service.Cloud;

/// <summary>
/// Whose profiles the local library holds. The library is one per machine, so when a different
/// account signs in the previous account's profiles are still on disk; this is the single check
/// every listing and upload goes through so they never reach the new account unasked.
/// </summary>
internal static class CloudLibraryOwnership
{
    public static string? Owner(IConfigStore store) => store.Load().Auth?.LibraryOwnerAccountId;

    public static string? PendingAccount(IConfigStore store) => store.Load().Auth?.PendingLibraryAccountId;

    /// <summary>True when the library belongs to a different account than <paramref name="accountId"/>.</summary>
    public static bool IsForeign(IConfigStore store, string accountId) =>
        Owner(store) is { } owner && !string.Equals(owner, accountId, System.StringComparison.Ordinal);

    /// <summary>Gives an ownerless library to <paramref name="accountId"/>. Returns false, changing nothing, when another account owns it.</summary>
    public static bool AdoptIfUnowned(IConfigStore store, string accountId)
    {
        if (IsForeign(store, accountId))
        {
            return false;
        }
        if (Owner(store) is null)
        {
            Set(store, accountId);
        }
        return true;
    }

    /// <summary>Makes <paramref name="accountId"/> the owner and clears any pending question.</summary>
    public static void Set(IConfigStore store, string accountId) =>
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = accountId;
            s.Auth.PendingLibraryAccountId = null;
        });

    public static void SetPending(IConfigStore store, string? accountId) =>
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PendingLibraryAccountId = accountId;
        });
}
