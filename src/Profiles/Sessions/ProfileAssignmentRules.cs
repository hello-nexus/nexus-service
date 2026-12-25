using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;

namespace Nexus.Service.Profiles.Sessions;

public enum AssignResult
{
    Ok,
    UserAlreadyAssigned,
}

/// <summary>The two uniqueness rules for profile assignments, in one pure place: one login per profile, one profile per login.</summary>
public static class ProfileAssignmentRules
{
    public static bool SameUser(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static ProfileAssignment? ForUser(IEnumerable<ProfileAssignment> list, string? userId) =>
        userId is null ? null : list.FirstOrDefault(a => SameUser(a.UserId, userId));

    public static ProfileAssignment? ForProfile(IEnumerable<ProfileAssignment> list, string profileId) =>
        list.FirstOrDefault(a => string.Equals(a.ProfileId, profileId, StringComparison.Ordinal));

    /// <summary>
    /// Binds <paramref name="profileId"/> to the login. A login that already holds a different profile is refused
    /// unless <paramref name="move"/> is set, which drops the old assignment; a profile held by another login is taken over.
    /// </summary>
    public static AssignResult Assign(List<ProfileAssignment> list, string profileId, string userId, string displayName, bool move, out string? holderProfileId)
    {
        holderProfileId = null;
        var held = ForUser(list, userId);
        if (held is not null && !string.Equals(held.ProfileId, profileId, StringComparison.Ordinal))
        {
            holderProfileId = held.ProfileId;
            if (!move)
            {
                return AssignResult.UserAlreadyAssigned;
            }
            list.Remove(held);
        }

        list.RemoveAll(a => string.Equals(a.ProfileId, profileId, StringComparison.Ordinal));
        list.Add(new ProfileAssignment { UserId = userId, ProfileId = profileId, DisplayName = displayName });
        return AssignResult.Ok;
    }

    /// <summary>Removes the profile's assignment; true when one existed. Idempotent.</summary>
    public static bool Clear(List<ProfileAssignment> list, string profileId) =>
        list.RemoveAll(a => string.Equals(a.ProfileId, profileId, StringComparison.Ordinal)) > 0;
}
