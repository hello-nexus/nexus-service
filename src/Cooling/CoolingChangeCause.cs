using System;
using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.Cooling;

/// <summary>Names what is changing the cooling settings on the current async flow. <see cref="CoolingChangeLog"/> compares once when the scope ends, so a change made in several store updates is one log entry; the innermost scope wins.</summary>
public static class CoolingChangeCause
{
    public const string User = "user";
    public const string UserKey = "user (deck key or hotkey)";
    public const string Assistant = "AI assistant";
    public const string InstallDefault = "install default";
    public const string StartupRestore = "startup restore";
    public const string ThermalGuard = "automation (thermal guard)";
    public const string CloudSync = "automation (cloud sync)";
    public const string FanIdUpdate = "automation (fan ids updated for this cooler)";
    public const string Unknown = "unknown";

    private static readonly AsyncLocal<Scope?> s_current = new();

    public static IDisposable Begin(string cause) => s_current.Value = new Scope(cause, s_current.Value);

    /// <summary>The cause of a profile switch, from the source <see cref="Persistence.ProfileManager.SwitchProfile"/> is given.</summary>
    public static string ForProfileSwitch(string source) => source switch
    {
        "route" or "tray" or "helper" => "user (profile switch)",
        "mcp" => "AI assistant (profile switch)",
        "follow" => "automation (profile follows the signed-in user)",
        _ => $"profile switch ({source})",
    };

    /// <summary>Hands the comparison to the scope this flow runs in; false when there is none, or it ended while work it started runs on.</summary>
    internal static bool TryDefer(CoolingChangeLog log)
    {
        for (var scope = s_current.Value; scope is not null; scope = scope.Parent)
        {
            if (scope.TryAdd(log))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class Scope(string cause, Scope? parent) : IDisposable
    {
        private readonly HashSet<CoolingChangeLog> _pending = new();
        private bool _ended;

        public Scope? Parent => parent;

        public bool TryAdd(CoolingChangeLog log)
        {
            lock (_pending)
            {
                if (_ended)
                {
                    return false;
                }
                _pending.Add(log);
                return true;
            }
        }

        public void Dispose()
        {
            lock (_pending)
            {
                if (_ended)
                {
                    return;
                }
                _ended = true;
            }
            s_current.Value = parent;
            foreach (var log in _pending)
            {
                log.LogChanges(cause);
            }
        }
    }
}
