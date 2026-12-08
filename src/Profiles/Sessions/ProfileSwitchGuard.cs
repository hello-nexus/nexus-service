using Nexus.Service.Persistence;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>Outcome of a switch request. <see cref="Owner"/> is set only on a denial.</summary>
public readonly record struct SwitchDecision(bool Allowed, ProfileAssignment? Owner)
{
    public static SwitchDecision Allow { get; } = new(true, null);
}

/// <summary>
/// Stops a login from switching to a profile assigned to someone else. UI-level protection, not a security
/// boundary: the local API cannot identify a caller per request, so REST and MCP act as the console user, while a tray
/// switch passes the sending helper's own session user.
/// </summary>
public sealed class ProfileSwitchGuard
{
    private readonly IConfigStore _store;
    private readonly IActiveSessionUserSource _source;

    public ProfileSwitchGuard(IConfigStore store, IActiveSessionUserSource source)
    {
        _store = store;
        _source = source;
    }

    public SwitchDecision Authorize(string profileId) => Authorize(profileId, _source.Current);

    /// <summary>Decides for an explicit actor: a tray click comes from the clicking helper's own user, not the console user.</summary>
    public SwitchDecision Authorize(string profileId, SessionUser? actor)
    {
        if (!_source.Supported)
        {
            return SwitchDecision.Allow;
        }
        var assignments = _store.Load().ProfileAssignments;
        if (assignments.Count == 0)
        {
            return SwitchDecision.Allow;
        }
        var owner = ProfileAssignmentRules.ForProfile(assignments, profileId);
        if (owner is null)
        {
            return SwitchDecision.Allow;
        }
        // Nobody at the console is not an admin: an assigned profile stays locked.
        if (actor is not null && (actor.IsAdmin || ProfileAssignmentRules.SameUser(owner.UserId, actor.UserId)))
        {
            return SwitchDecision.Allow;
        }
        return new SwitchDecision(false, owner);
    }

    /// <summary>Profile ids the current console user may not switch to, mapped to the owner's display name.</summary>
    public System.Collections.Generic.Dictionary<string, string> LockedProfiles() => LockedProfiles(_source.Current);

    /// <summary>Profile ids <paramref name="actor"/> may not switch to, mapped to the owner's display name.</summary>
    public System.Collections.Generic.Dictionary<string, string> LockedProfiles(SessionUser? actor)
    {
        var locked = new System.Collections.Generic.Dictionary<string, string>();
        foreach (var a in _store.Load().ProfileAssignments)
        {
            var d = Authorize(a.ProfileId, actor);
            if (!d.Allowed && d.Owner is not null)
            {
                locked[a.ProfileId] = d.Owner.DisplayName;
            }
        }
        return locked;
    }
}
