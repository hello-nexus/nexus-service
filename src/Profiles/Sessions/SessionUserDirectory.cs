using System;
using System.Collections.Concurrent;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// The login that owns each session id, resolved on first use and cached. A helper's tray belongs to
/// its own session's user, which is not the console user once two users are signed in. A miss is not cached,
/// so a token that lags the logon is read again on the next ask.
/// </summary>
public sealed class SessionUserDirectory
{
    private readonly Func<int, SessionUser?> _resolve;
    private readonly ConcurrentDictionary<int, SessionUser> _bySession = new();

    public SessionUserDirectory(Func<int, SessionUser?> resolve)
    {
        _resolve = resolve;
    }

    public SessionUser? ForSession(int sessionId)
    {
        if (_bySession.TryGetValue(sessionId, out var cached))
        {
            return cached;
        }
        SessionUser? user;
        try { user = _resolve(sessionId); }
        catch { user = null; }
        if (user is not null)
        {
            _bySession[sessionId] = user;
        }
        return user;
    }

    /// <summary>A session id can be reused by another login after a logoff, so the entry goes when the session ends or a logon arrives.</summary>
    public void Invalidate(int sessionId) => _bySession.TryRemove(sessionId, out _);

    public void Clear() => _bySession.Clear();
}
