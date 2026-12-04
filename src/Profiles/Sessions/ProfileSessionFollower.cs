using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// Switches the active profile to the one assigned to whoever is at the console, and remembers the last
/// unassigned profile for logins that have none. Dormant while no profile is assigned.
/// </summary>
public sealed class ProfileSessionFollower : IHostedService, IDisposable
{
    private readonly IConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly IActiveSessionUserSource _source;
    private readonly Action _onSwitched;
    private readonly TimeSpan _debounce;
    private readonly object _timerLock = new();
    private Timer? _timer;
    private bool _warnedAllAssigned;

    public ProfileSessionFollower(IConfigStore store, ProfileManager profiles, IActiveSessionUserSource source, Action onSwitched, TimeSpan debounce)
    {
        _store = store;
        _profiles = profiles;
        _source = source;
        _onSwitched = onSwitched;
        _debounce = debounce;
    }

    /// <summary>
    /// The profile a login should be on, or null to stay put. An assigned login gets its profile; an
    /// unassigned one gets the last unassigned profile if it still exists and is unassigned, else the first
    /// unassigned profile in manifest order.
    /// </summary>
    public static string? ChooseTarget(
        IReadOnlyList<ProfileAssignment> assignments,
        IReadOnlyList<ProfileEntry> manifestOrder,
        string? lastUnassignedId,
        SessionUser? user)
    {
        if (assignments.Count == 0 || user is null)
        {
            return null;
        }

        var own = ProfileAssignmentRules.ForUser(assignments, user.UserId);
        if (own is not null && manifestOrder.Any(p => p.Id == own.ProfileId))
        {
            return own.ProfileId;
        }

        bool Unassigned(string id) => ProfileAssignmentRules.ForProfile(assignments, id) is null;
        if (lastUnassignedId is not null && manifestOrder.Any(p => p.Id == lastUnassignedId) && Unassigned(lastUnassignedId))
        {
            return lastUnassignedId;
        }
        return manifestOrder.FirstOrDefault(p => Unassigned(p.Id))?.Id;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _profiles.ActiveProfileChanged += OnActiveProfileChanged;
        _source.Changed += OnSessionChanged;
        TrackLastUnassigned(_profiles.GetManifest().ActiveProfileId);
        Schedule();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _profiles.ActiveProfileChanged -= OnActiveProfileChanged;
        _source.Changed -= OnSessionChanged;
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void OnSessionChanged(SessionUser? user) => Schedule();

    private void OnActiveProfileChanged(string profileId) => TrackLastUnassigned(profileId);

    private void TrackLastUnassigned(string profileId)
    {
        if (string.IsNullOrEmpty(profileId))
        {
            return;
        }
        var s = _store.Load();
        if (ProfileAssignmentRules.ForProfile(s.ProfileAssignments, profileId) is null
            && !string.Equals(s.LastUnassignedProfileId, profileId, StringComparison.Ordinal))
        {
            _store.Update(x => x.LastUnassignedProfileId = profileId);
        }
    }

    /// <summary>Re-evaluates after the debounce window, so a burst of session events switches once.</summary>
    public void Schedule()
    {
        if (_debounce <= TimeSpan.Zero)
        {
            Evaluate();
            return;
        }
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = new Timer(_ => Evaluate(), null, _debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Applies the switching rules now. Calls SwitchProfile directly: the follower is the policy, not a request the guard screens.</summary>
    public void Evaluate()
    {
        try
        {
            var s = _store.Load();
            if (s.ProfileAssignments.Count == 0 || !_source.Supported)
            {
                return;
            }

            var user = _source.Current;
            var manifest = _profiles.GetManifest();
            var target = ChooseTarget(s.ProfileAssignments, manifest.Profiles, s.LastUnassignedProfileId, user);
            if (target is null)
            {
                if (user is not null && ProfileAssignmentRules.ForUser(s.ProfileAssignments, user.UserId) is null && !_warnedAllAssigned)
                {
                    _warnedAllAssigned = true;
                    ServiceLog.Warn("[profiles] every profile is assigned to someone else; staying on the active one");
                }
                return;
            }
            _warnedAllAssigned = false;
            if (string.Equals(target, manifest.ActiveProfileId, StringComparison.Ordinal))
            {
                return;
            }

            _profiles.SwitchProfile(target);
            _onSwitched();
        }
        catch (KeyNotFoundException) { /* the target vanished; the next event re-evaluates */ }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[profiles] session follow failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
