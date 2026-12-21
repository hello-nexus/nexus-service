using System;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Decides whether a suspend is a Fast Startup shutdown: a session reported WM_ENDSESSION for a shutdown or restart,
/// logged off, and the suspend followed at once. A restart never suspends, so the suspend rules it out.
/// </summary>
internal sealed class FastStartupShutdownSignal
{
    /// <summary>
    /// Longest gap from the session's logoff to the suspend. Fast Startup shutdowns measured about half a second;
    /// the rest is room for work queued ahead of the suspend handler.
    /// </summary>
    internal static readonly TimeSpan MaxLogoffToSuspend = TimeSpan.FromSeconds(5);

    /// <summary>Longest life of a report with no logoff: apps blocking a shutdown hold the logoff until the user answers.</summary>
    internal static readonly TimeSpan MaxReportAge = TimeSpan.FromMinutes(5);

    private const uint EndSessionCloseApp = 0x00000001;
    private const uint EndSessionLogoff = 0x80000000;

    private readonly Func<long> _clockMs;
    private readonly object _gate = new();
    private int? _session;
    private int _helperPid;
    private long _reportedAtMs;
    private long? _loggedOffAtMs;

    public FastStartupShutdownSignal(Func<long>? clockMs = null) => _clockMs = clockMs ?? (() => Environment.TickCount64);

    /// <summary>True when the WM_ENDSESSION flags mean shutdown or restart, not a sign-out or a Restart Manager close.</summary>
    internal static bool IsShutdownOrRestart(uint flags) => (flags & (EndSessionLogoff | EndSessionCloseApp)) == 0;

    /// <summary>What the WM_ENDSESSION flags mean, for the log.</summary>
    internal static string Describe(uint flags) =>
        (flags & EndSessionLogoff) != 0 ? "a sign-out"
        : (flags & EndSessionCloseApp) != 0 ? "a Restart Manager close"
        : "a shutdown or restart";

    /// <summary>The helper of <paramref name="session"/> received WM_ENDSESSION with the session ending.</summary>
    public void OnSessionEnding(int session, int helperPid, uint flags)
    {
        lock (_gate)
        {
            if (IsShutdownOrRestart(flags))
            {
                _session = session;
                _helperPid = helperPid;
                _reportedAtMs = _clockMs();
                _loggedOffAtMs = null;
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
            if (_session == session)
            {
                _loggedOffAtMs = _clockMs();
            }
        }
    }

    /// <summary>
    /// A new helper in the session that reported a shutdown means that shutdown was cancelled, unless Windows still
    /// reports the session shutting down. The registry re-raises a connect for a live helper, so the reporting
    /// process itself does not count.
    /// </summary>
    public void OnHelperConnected(int session, int helperPid, bool sessionShuttingDown)
    {
        lock (_gate)
        {
            if (_session == session && _helperPid != helperPid && !sessionShuttingDown)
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
            var reported = _session is not null;
            _session = null;
            return reported
                && _loggedOffAtMs is { } loggedOffAt
                && loggedOffAt - _reportedAtMs <= (long)MaxReportAge.TotalMilliseconds
                && _clockMs() - loggedOffAt <= (long)MaxLogoffToSuspend.TotalMilliseconds;
        }
    }
}
