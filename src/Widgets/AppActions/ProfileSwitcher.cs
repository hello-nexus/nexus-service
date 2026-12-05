using System;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Runs the profile switches that apps ask for, one at a time. Requests that arrive while a switch is
/// running collapse to the newest, so the last request wins and no switch races another. A failure
/// happens after the app has its reply, so it is kept in <see cref="LastError"/>, which
/// <c>profiles.list</c> returns; the active id there is always what the service actually switched to.
/// </summary>
public sealed class ProfileSwitcher
{
    private readonly ProfileManager _profiles;
    private readonly MultiplexHub _hub;
    private readonly object _gate = new();
    private string? _pending;
    private Task _drain = Task.CompletedTask;
    private bool _running;
    private string? _lastError;

    public ProfileSwitcher(ProfileManager profiles, MultiplexHub hub)
    {
        _profiles = profiles;
        _hub = hub;
    }

    /// <summary>Why the most recent app-requested switch failed; null after a switch that worked.</summary>
    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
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

    /// <summary>Asks for a switch. Returns the task that completes when the queue is empty.</summary>
    public Task Request(string id)
    {
        lock (_gate)
        {
            _pending = id;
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
            string id;
            lock (_gate)
            {
                if (_pending is null)
                {
                    _running = false;
                    return;
                }
                id = _pending;
                _pending = null;
            }
            try
            {
                Nexus.Service.Routes.ProfileRoutes.SwitchAndAnnounce(_profiles, _hub, id);
                lock (_gate)
                {
                    _lastError = null;
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[apps] profile switch to {id} failed: {ex.Message}");
                lock (_gate)
                {
                    _lastError = ex is System.Collections.Generic.KeyNotFoundException ? "unknown profile" : "the switch failed";
                }
            }
        }
    }
}
