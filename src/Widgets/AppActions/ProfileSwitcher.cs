using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Sockets;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Runs the profile switches that apps ask for, one at a time. Requests that arrive while a switch is
/// running collapse to the newest, so the last request wins and no switch races another. A failure
/// happens after the app has its reply, so it is kept for the app that asked and announced on the
/// prefs topic; <c>profiles.list</c> returns it. Any later change of the active profile, from an app or
/// from the UI, clears it, so it never outlives the state it described.
/// </summary>
public sealed class ProfileSwitcher
{
    internal const string AssignedToOtherMessage = "that profile belongs to another user";

    private readonly ProfileManager _profiles;
    private readonly MultiplexHub _hub;
    private readonly ProfileSwitchGuard? _guard;
    private readonly object _gate = new();
    private (string AppId, string Id)? _pending;
    private Task _drain = Task.CompletedTask;
    private bool _running;
    private (string AppId, string Message)? _failure;

    public ProfileSwitcher(ProfileManager profiles, MultiplexHub hub, ProfileSwitchGuard? guard = null)
    {
        _profiles = profiles;
        _hub = hub;
        _guard = guard;
        _profiles.ActiveProfileChanged += _ =>
        {
            lock (_gate)
            {
                _failure = null;
            }
        };
    }

    /// <summary>Why the last switch <paramref name="appId"/> asked for failed; null when it worked or another change of profile has happened since.</summary>
    public string? LastErrorFor(string? appId)
    {
        lock (_gate)
        {
            return _failure is { } f && string.Equals(f.AppId, appId, StringComparison.Ordinal) ? f.Message : null;
        }
    }

    /// <summary>Completes when every requested switch has run.</summary>
    public Task Idle
    {
        get
        {
            lock (_gate)
            {
                return _drain;
            }
        }
    }

    /// <summary>Asks for a switch on behalf of an app. Returns the task that completes when the queue is empty; callers on a request thread must not await it.</summary>
    public Task Request(string appId, string id)
    {
        lock (_gate)
        {
            _pending = (appId, id);
            if (!_running)
            {
                _running = true;
                _drain = Task.Run(Drain);
            }
            return _drain;
        }
    }

    private void Drain()
    {
        while (true)
        {
            (string AppId, string Id) request;
            lock (_gate)
            {
                if (_pending is not { } next)
                {
                    _running = false;
                    return;
                }
                request = next;
                _pending = null;
            }
            // This request supersedes the app's earlier failure. Cleared before the switch, because the switch
            // announces itself and subscribers must refetch a list without the old error; switching to the
            // profile that is already active raises no change event to clear it.
            lock (_gate)
            {
                if (_failure is { } f && f.AppId == request.AppId)
                {
                    _failure = null;
                }
            }
            try
            {
                // A profile assigned to another login is theirs to switch to, the same rule the route and the MCP tool apply.
                if (_guard is { } guard && !guard.Authorize(request.Id).Allowed)
                {
                    lock (_gate)
                    {
                        _failure = (request.AppId, AssignedToOtherMessage);
                    }
                    PanelTopics.BroadcastPrefs(_hub);
                    continue;
                }
                Nexus.Service.Routes.ProfileRoutes.SwitchAndAnnounce(_profiles, _hub, request.Id);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[apps] profile switch to {request.Id} failed: {ex.Message}");
                lock (_gate)
                {
                    _failure = (request.AppId, ex is KeyNotFoundException ? "unknown profile" : "the switch failed");
                }
                // The success path announces from inside the switch; a failure announces here so a topic subscriber refetches and sees it.
                PanelTopics.BroadcastPrefs(_hub);
            }
        }
    }
}
