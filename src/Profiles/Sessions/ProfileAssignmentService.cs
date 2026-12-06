using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;

namespace Nexus.Service.Profiles.Sessions;

public enum AssignmentOutcome
{
    Ok,
    ProfileNotFound,
    AccountNotFound,
    UserAlreadyAssigned,
}

/// <summary>Edits profile assignments and builds the session-aware views the routes return.</summary>
public sealed class ProfileAssignmentService
{
    private readonly IConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly IActiveSessionUserSource _source;
    private readonly IAccountDirectory _directory;
    private readonly ProfileSessionFollower _follower;

    public ProfileAssignmentService(
        IConfigStore store,
        ProfileManager profiles,
        IActiveSessionUserSource source,
        IAccountDirectory directory,
        ProfileSessionFollower follower)
    {
        _store = store;
        _profiles = profiles;
        _source = source;
        _directory = directory;
        _follower = follower;
    }

    public event Action? Changed;

    public bool Supported => _source.Supported;
    public SessionUser? Current => _source.Current;

    public AssignmentOutcome Assign(string profileId, string userId, bool move, out string? holderProfileId)
    {
        holderProfileId = null;
        // Before any lookup: whether an id exists in a hidden library is not answered.
        _profiles.EnsureNotHeld();
        var account = _directory.Find(userId);
        if (account is null)
        {
            return _profiles.GetManifest().Profiles.Any(p => p.Id == profileId) ? AssignmentOutcome.AccountNotFound : AssignmentOutcome.ProfileNotFound;
        }

        var outcome = _profiles.AssignProfile(profileId, account.UserId, account.DisplayName, move, out holderProfileId, out var affected);
        if (outcome == AssignmentOutcome.Ok)
        {
            AfterEdit(affected);
        }
        return outcome;
    }

    public AssignmentOutcome Clear(string profileId)
    {
        _profiles.EnsureNotHeld();
        if (!_profiles.ClearAssignment(profileId, out var former))
        {
            return AssignmentOutcome.ProfileNotFound;
        }
        if (former is not null)
        {
            AfterEdit(new List<string> { former });
        }
        return AssignmentOutcome.Ok;
    }

    // Only an edit that concerns the console user may move the active profile; assigning an admin's own profile to someone else must not.
    private void AfterEdit(IReadOnlyCollection<string> affectedUserIds)
    {
        if (_source.Current is { } user && affectedUserIds.Any(id => ProfileAssignmentRules.SameUser(id, user.UserId)))
        {
            _follower.Evaluate();
        }
        _follower.NotifyViewChanged();
        Changed?.Invoke();
    }

    public List<ProfileAssignmentDto> AssignmentDtos()
    {
        var accounts = _directory.ListCached();
        return _store.Load().ProfileAssignments
            .Select(a =>
            {
                var account = accounts.FirstOrDefault(x => ProfileAssignmentRules.SameUser(x.UserId, a.UserId));
                return new ProfileAssignmentDto
                {
                    ProfileId = a.ProfileId,
                    UserId = a.UserId,
                    DisplayName = a.DisplayName,
                    AccountAvailable = account is not null,
                };
            })
            .ToList();
    }

    public SessionUserDto SessionDto()
    {
        if (!_source.Supported || _source.Current is not { } user)
        {
            return new SessionUserDto { Supported = _source.Supported };
        }
        return new SessionUserDto
        {
            Supported = true,
            UserId = user.UserId,
            DisplayName = user.DisplayName,
            IsAdmin = user.IsAdmin,
            // A hidden library names none of its profiles, so the login's assignment is not reported either.
            AssignedProfileId = Nexus.Service.Cloud.CloudLibraryOwnership.IsHidden(_store)
                ? null
                : ProfileAssignmentRules.ForUser(_store.Load().ProfileAssignments, user.UserId)?.ProfileId,
        };
    }

    public List<SessionAccountDto> AccountDtos() =>
        _directory.List().Select(a => new SessionAccountDto { UserId = a.UserId, Name = a.Name, DisplayName = a.DisplayName, IsAdmin = a.IsAdmin }).ToList();
}
