using System;
using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.Cooling;

/// <summary>Names what is changing the cooling settings on the current async flow. <see cref="CoolingChangeLog"/> writes when the scope ends, so a change this flow makes in several store updates is one line; the innermost scope wins.</summary>
public static class CoolingChangeCause
{
    public const string User = "user";
    public const string UserKey = "user (deck key or hotkey)";
    public const string SupportRep = "support rep (Remote Assist)";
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
        "route" when s_current.Value?.Cause == SupportRep => "support rep (Remote Assist, profile switch)",
        "route" or "tray" or "helper" => "user (profile switch)",
        "mcp" => "AI assistant (profile switch)",
        "follow" => "automation (profile follows the signed-in user)",
        _ => $"profile switch ({source})",
    };

    /// <summary>Hands the change to the scope this flow runs in; false when there is none, or it ended while work it started runs on.</summary>
    internal static bool TryAdd(CoolingChangeLog log, CoolingChangeLog.Change change)
    {
        for (var scope = s_current.Value; scope is not null; scope = scope.Parent)
        {
            if (scope.TryAdd(log, change))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class Scope(string cause, Scope? parent) : IDisposable
    {
        private readonly List<(CoolingChangeLog Log, CoolingChangeLog.Change Change)> _pending = new();
        private bool _ended;

        public string Cause => cause;
        public Scope? Parent => parent;

        public bool TryAdd(CoolingChangeLog log, CoolingChangeLog.Change change)
        {
            lock (_pending)
            {
                if (_ended)
                {
                    return false;
                }
                var last = _pending.FindLastIndex(p => p.Log == log && p.Change.Subject == change.Subject);
                // Another flow's change in between breaks the chain and starts a new line.
                if (last >= 0 && _pending[last].Change.To.Key == change.From.Key)
                {
                    _pending[last] = (log, _pending[last].Change with { To = change.To });
                }
                else
                {
                    _pending.Add((log, change));
                }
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
            foreach (var (log, change) in _pending)
            {
                if (change.IsReal)
                {
                    log.Write(change, cause);
                }
            }
        }
    }
}
