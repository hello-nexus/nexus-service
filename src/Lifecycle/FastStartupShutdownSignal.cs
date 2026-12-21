using System;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Decides whether a suspend is a Fast Startup shutdown: a session reported WM_ENDSESSION for a shutdown or restart
/// and then logged off, and the suspend followed. A restart never suspends, so the suspend rules it out.
/// </summary>
internal sealed class FastStartupShutdownSignal
{
    /// <summary>Oldest report a suspend still counts as part of; bounds a shutdown abandoned after its sessions ended.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    private const uint EndSessionCloseApp = 0x00000001;
    private const uint EndSessionLogoff = 0x80000000;

    private readonly Func<long> _clockMs;
    private readonly object _gate = new();
    private int? _session;
    private int _helperPid;
    private long _reportedAtMs;
    private bool _loggedOff;

    public FastStartupShutdownSignal(Func<long>? clockMs = null) => _clockMs = clockMs ?? (() => Environment.TickCount64);

    /// <summary>True when a WM_ENDSESSION lParam means shutdown or restart, not a sign-out or a Restart Manager close.</summary>
    internal static bool IsShutdownOrRestart(nint lParam) =>
        (unchecked((uint)lParam) & (EndSessionLogoff | EndSessionCloseApp)) == 0;

    /// <summary>The helper of <paramref name="session"/> received WM_ENDSESSION with the session ending.</summary>
    public void OnSessionEnding(int session, int helperPid, bool shutdown)
    {
        lock (_gate)
        {
            if (shutdown)
            {
                _session = session;
                _helperPid = helperPid;
                _reportedAtMs = _clockMs();
                _loggedOff = false;
            }
            else if (_session == session)
            {
                _session = null;
            }
        }
    }

    public void OnSessionLogoff(int session)
    {
        lock (_gate)
        {
            _loggedOff |= _session == session;
        }
    }

    /// <summary>A new helper in the session that reported a shutdown means that shutdown was cancelled. The registry re-raises a connect for a live helper, so the reporting process itself does not count.</summary>
    public void OnHelperConnected(int session, int helperPid)
    {
        lock (_gate)
        {
            if (_session == session && _helperPid != helperPid)
            {
                _session = null;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _session = null;
        }
    }

    /// <summary>Call as a suspend begins. Any report is spent, whatever the answer.</summary>
    public bool TakeForSuspend()
    {
        lock (_gate)
        {
            var isShutdown = _session is not null && _loggedOff && _clockMs() - _reportedAtMs <= (long)MaxAge.TotalMilliseconds;
            _session = null;
            return isShutdown;
        }
    }
}
