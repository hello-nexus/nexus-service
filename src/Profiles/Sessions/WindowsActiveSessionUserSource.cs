#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// The console user, re-resolved on every logon and console change. WTS raises both for a logon in any session
/// (RDP included), so a change is reported only when the SID differs from the last one.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsActiveSessionUserSource : IActiveSessionUserSource, IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private SessionUser? _current;

    public WindowsActiveSessionUserSource()
    {
        Supported = IsLocalSystem();
        if (!Supported)
        {
            return;
        }
        Resolve();
        WindowsServiceHost.SessionLogon += OnEvent;
        WindowsServiceHost.ConsoleSessionChanged += OnEvent;
    }

    public bool Supported { get; }

    public SessionUser? Current
    {
        get { lock (_gate) { return _current; } }
    }

    public event Action<SessionUser?>? Changed;

    public void Dispose()
    {
        if (Supported)
        {
            WindowsServiceHost.SessionLogon -= OnEvent;
            WindowsServiceHost.ConsoleSessionChanged -= OnEvent;
        }
    }

    private static bool IsLocalSystem()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.User?.Value == "S-1-5-18";
    }

    // Runs on the SCM control thread, which must return promptly.
    private void OnEvent() => _ = Task.Run(async () =>
    {
        if (!Resolve())
        {
            // The new session's token can lag the logon notification.
            await Task.Delay(RetryDelay).ConfigureAwait(false);
            Resolve();
        }
    });

    private bool Resolve()
    {
        var resolved = ConsoleSessionAccount.TryResolveUser();
        var next = resolved is { } r ? new SessionUser(r.Sid, r.DisplayName, r.IsAdmin) : null;
        SessionUser? changedTo;
        lock (_gate)
        {
            var same = string.Equals(_current?.UserId, next?.UserId, StringComparison.OrdinalIgnoreCase);
            _current = next;
            changedTo = same ? null : next;
            if (same)
            {
                return next is not null;
            }
        }
        try { Changed?.Invoke(changedTo); }
        catch { /* a subscriber must not break the session watch */ }
        return next is not null;
    }
}
#endif
