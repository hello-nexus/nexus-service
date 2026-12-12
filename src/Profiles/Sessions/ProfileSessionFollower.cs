using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Monitoring.Events;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// Switches the active profile to the one assigned to whoever is at the console, and remembers the last
/// unassigned profile for logins that have none. Dormant while no profile is assigned.
/// </summary>
/// <summary>Runs <paramref name="callback"/> once after <paramref name="delay"/>; disposing cancels it.</summary>
public delegate IDisposable DebounceScheduler(TimeSpan delay, Action callback);

public sealed class ProfileSessionFollower : IHostedService, IDisposable
{
    private static readonly DebounceScheduler TimerScheduler = (delay, callback) => new Timer(_ => callback(), null, delay, Timeout.InfiniteTimeSpan);

    private readonly IConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly IActiveSessionUserSource _source;
    private readonly Action _onSwitched;
    private readonly Action _onViewChanged;
    private readonly TimeSpan _debounce;
    private readonly DebounceScheduler _scheduler;
    private readonly object _timerLock = new();
    // Evaluate runs from the source event and the debounce timer; one at a time, so the second sees the first's switch.
    private readonly object _evalLock = new();
    private IDisposable? _timer;
    private bool _disposed;
    private bool _warnedAllAssigned;

    /// <param name="onSwitched">Runs after the follower switches the active profile (broadcast the new state).</param>
    /// <param name="onViewChanged">Runs when the console user or an assignment changed, so open dashboards refetch the profile list.</param>
    public ProfileSessionFollower(
        IConfigStore store,
        ProfileManager profiles,
        IActiveSessionUserSource source,
        Action onSwitched,
        Action onViewChanged,
        TimeSpan debounce,
        DebounceScheduler? scheduler = null)
    {
        _store = store;
        _profiles = profiles;
        _source = source;
        _onSwitched = onSwitched;
        _onViewChanged = onViewChanged;
        _debounce = debounce;
        _scheduler = scheduler ?? TimerScheduler;
        _profiles.ConsoleUserId = () => _source.Supported ? _source.Current?.UserId : null;
    }

    public void NotifyViewChanged()
    {
        try { _onViewChanged(); }
        catch (Exception ex) { ServiceLog.Warn($"[profiles] view-change broadcast failed: {ex.GetType().Name}: {ex.Message}"); }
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
        _profiles.ConsoleUserId = null;
        lock (_timerLock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        // Waits out an Evaluate already past the flag check, so no switch follows Dispose.
        lock (_evalLock) { }
    }

    private void OnSessionChanged(SessionUser? user)
    {
        NotifyViewChanged();
        // Switch before the trailing re-check: the unlock fade-in must not light the previous user's profile.
        Evaluate();
        Schedule();
    }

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

    /// <summary>Re-evaluates after the debounce window, so a burst of session events settles on the final user.</summary>
    public void Schedule()
    {
        if (_debounce <= TimeSpan.Zero)
        {
            Evaluate();
            return;
        }
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }
            _timer?.Dispose();
            _timer = _scheduler(_debounce, Evaluate);
        }
    }

    /// <summary>Applies the switching rules now. Calls SwitchProfile directly: the follower is the policy, not a request the guard screens.</summary>
    public void Evaluate()
    {
        lock (_evalLock)
        {
            // A switch that was in flight when shutdown began must not be followed by another.
            if (Volatile.Read(ref _disposed))
            {
                return;
            }
            EvaluateLocked();
        }
    }

    private void EvaluateLocked()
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

            _profiles.SwitchProfile(target, "follow");
            _onSwitched();
            var name = manifest.Profiles.FirstOrDefault(p => string.Equals(p.Id, target, StringComparison.Ordinal))?.Name;
            HandledEvents.Record(HandledEventKinds.ProfileSwitched, "Profile switched for the signed-in user", name);
        }
        catch (KeyNotFoundException) { /* the target vanished; the next event re-evaluates */ }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[profiles] session follow failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
