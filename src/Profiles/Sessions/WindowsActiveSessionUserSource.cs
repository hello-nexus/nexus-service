#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Platform;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// The console user, re-resolved on every logon and console change. WTS raises both for a logon in any session
/// (RDP included), so a change is reported only when the SID differs from the last one.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsActiveSessionUserSource : IActiveSessionUserSource, IDisposable
{
    private const int MaxRetries = 3;
    private readonly object _gate = new();
    // Lookups run one at a time, each reading the console fresh, so an older lookup can never overwrite a newer one.
    private readonly object _resolveGate = new();
    private SessionUser? _current;
    private CancellationTokenSource? _retry;
    private bool _warnedMissing;

    public WindowsActiveSessionUserSource()
    {
        Supported = IsLocalSystem();
        if (!Supported)
        {
            return;
        }
        Resolve(applyMissing: true);
        WindowsServiceHost.SessionLogon += Refresh;
        WindowsServiceHost.ConsoleSessionChanged += Refresh;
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
            WindowsServiceHost.SessionLogon -= Refresh;
            WindowsServiceHost.ConsoleSessionChanged -= Refresh;
        }
        lock (_gate)
        {
            _retry?.Cancel();
        }
    }

    private static bool IsLocalSystem()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.User?.Value == "S-1-5-18";
    }

    /// <summary>Re-reads the console user off the calling thread (the SCM control thread must return promptly); a newer call supersedes a pending retry.</summary>
    public void Refresh()
    {
        if (!Supported)
        {
            return;
        }
        CancellationTokenSource cts;
        lock (_gate)
        {
            _retry?.Cancel();
            _retry = cts = new CancellationTokenSource();
        }
        _ = Task.Run(() => ResolveWithRetryAsync(cts.Token));
    }

    // The new session's token can lag the logon notification, so a miss is retried a bounded number of times.
    private async Task ResolveWithRetryAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            if (Resolve(applyMissing: attempt == MaxRetries))
            {
                return;
            }
            if (attempt < MaxRetries)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (!_warnedMissing)
        {
            _warnedMissing = true;
            ServiceLog.Warn("[profiles] no console session token; the next session event or helper connect retries");
        }
    }

    /// <summary>True when a console user was found. A miss leaves the last known user unless <paramref name="applyMissing"/>.</summary>
    private bool Resolve(bool applyMissing)
    {
        lock (_resolveGate)
        {
            var resolved = ConsoleSessionAccount.TryResolveUser();
            if (resolved is null && !applyMissing)
            {
                return false;
            }
            var next = resolved is { } r ? new SessionUser(r.Sid, r.DisplayName, r.IsAdmin) : null;
            SessionUser? changedTo;
            bool same;
            lock (_gate)
            {
                same = string.Equals(_current?.UserId, next?.UserId, StringComparison.OrdinalIgnoreCase);
                _current = next;
                changedTo = next;
            }
            if (next is not null)
            {
                _warnedMissing = false;
            }
            if (!same)
            {
                ServiceLog.Info($"[profiles] console user changed to {(changedTo is null ? "nobody" : ServiceLog.Redactable("user", changedTo.DisplayName))} (admin={changedTo?.IsAdmin == true})");
                try { Changed?.Invoke(changedTo); }
                catch { /* a subscriber must not break the session watch */ }
            }
            return next is not null;
        }
    }
}
#endif
