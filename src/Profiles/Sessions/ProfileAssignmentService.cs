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

    private bool ProfileExists(string id) => _profiles.GetManifest().Profiles.Any(p => p.Id == id);

    public AssignmentOutcome Assign(string profileId, string userId, out string? holderProfileId)
    {
        holderProfileId = null;
        if (!ProfileExists(profileId))
        {
            return AssignmentOutcome.ProfileNotFound;
        }
        var account = _directory.Find(userId);
        if (account is null)
        {
            return AssignmentOutcome.AccountNotFound;
        }

        string? holder = null;
        var result = AssignResult.Ok;
        _store.Update(s => result = ProfileAssignmentRules.Assign(s.ProfileAssignments, profileId, account.UserId, account.DisplayName, out holder));
        holderProfileId = holder;
        if (result != AssignResult.Ok)
        {
            return AssignmentOutcome.UserAlreadyAssigned;
        }
        AfterEdit();
        return AssignmentOutcome.Ok;
    }

    public AssignmentOutcome Clear(string profileId)
    {
        if (!ProfileExists(profileId))
        {
            return AssignmentOutcome.ProfileNotFound;
        }
        var removed = false;
        _store.Update(s => removed = ProfileAssignmentRules.Clear(s.ProfileAssignments, profileId));
        if (removed)
        {
            AfterEdit();
        }
        return AssignmentOutcome.Ok;
    }

    private void AfterEdit()
    {
        _follower.Evaluate();
        Changed?.Invoke();
    }

    public List<ProfileAssignmentDto> AssignmentDtos()
    {
        return _store.Load().ProfileAssignments
            .Select(a =>
            {
                var account = _directory.Find(a.UserId);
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
            AssignedProfileId = ProfileAssignmentRules.ForUser(_store.Load().ProfileAssignments, user.UserId)?.ProfileId,
        };
    }

    public List<SessionAccountDto> AccountDtos() =>
        _directory.List().Select(a => new SessionAccountDto { UserId = a.UserId, Name = a.Name, DisplayName = a.DisplayName, IsAdmin = a.IsAdmin }).ToList();
}
