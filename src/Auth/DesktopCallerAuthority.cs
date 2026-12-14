using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Panel;
using Nexus.Service.QSeries;

namespace Nexus.Service.Auth;

public enum DesktopTokenScope
{
    Desktop,
    PanelOnly,
}

public sealed record DesktopTokenGrant(
    string Token,
    string UserId,
    int SessionId,
    bool IsAdmin,
    DesktopTokenScope Scope);

/// <summary>
/// Issues and validates OS-identity-bound desktop tokens.
///
/// Replaces the old "any loopback process gets the single shared settings.json
/// token" model (audit H3):
///   - <c>GET /pair</c> resolves the TCP peer via <see cref="ILoopbackPeerResolver"/>,
///     verifies the caller is an authorized interactive user (or the service's own
///     adb process on the Q-series tunnel port), and returns a token bound to that
///     caller's OS user identity (SID on Windows, UID on Unix) and session.
///   - Every subsequent request using a desktop token re-verifies the TCP peer's
///     OS identity against the token's bound user, so a stolen token cannot be
///     replayed by another local user.
///   - Existing internal callers that carry <see cref="TokenService.Token"/>
///     (macOS overlay host, Linux kiosk/render hosts, or upgraded clients before
///     re-pairing) are also verified against the OS peer identity on every request,
///     so upgrades keep working seamlessly without breaking any existing client.
/// </summary>
public sealed class DesktopCallerAuthority
{
    private readonly TokenService _tokens;
    private readonly ILoopbackPeerResolver _resolver;
    private readonly IServiceProvider _services;

    // Keyed by token value for O(1) lookup on every request; also indexed by
    // (UserId, SessionId, IsAdmin, Scope) so repeated /pair calls from the same
    // user/session return a stable token rather than growing unboundedly.
    private readonly ConcurrentDictionary<string, DesktopTokenGrant> _byToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DesktopTokenGrant> _byPrincipal = new(StringComparer.Ordinal);
    private readonly object _mintLock = new();

    // Test seams so unit tests can exercise platform policy without real OS state.
    internal Func<string, int, bool>? HasVerifiedHelperOverride { get; set; }
    internal Func<int>? ActiveConsoleSessionOverride { get; set; }
    internal Func<bool>? IsUserInteractiveOverride { get; set; }
    internal Func<bool>? IsWindowsOverride { get; set; }
    internal Func<bool>? IsMacOsOverride { get; set; }
    internal Func<bool>? IsLinuxOverride { get; set; }
    internal Func<bool>? LinuxIsRootDaemonOverride { get; set; }
    internal Func<uint?>? LinuxSessionUidOverride { get; set; }
    internal Func<int?>? QSeriesTunnelPortOverride { get; set; }

    public DesktopCallerAuthority(
        TokenService tokens,
        ILoopbackPeerResolver resolver,
        IServiceProvider services)
    {
        _tokens = tokens;
        _resolver = resolver;
        _services = services;
    }

    public bool TryPair(HttpContext ctx, out string? token, out string error)
    {
        token = null;
        error = "Pairing denied.";

        if (!AuthRequestPolicy.IsLoopbackRemote(ctx) || !AuthRequestPolicy.IsLocalHostHeader(ctx))
        {
            error = "Pairing is only available from the loopback interface.";
            return false;
        }

        if (!_resolver.TryResolve(ctx, out var peer) || peer is null)
        {
            error = "Caller identity could not be verified by the operating system.";
            return false;
        }

        if (!TryAuthorizePeer(ctx, peer, out var scope, out error))
        {
            return false;
        }

        var effectiveAdmin = scope == DesktopTokenScope.Desktop && peer.IsAdmin;
        var grant = GetOrMintGrant(peer.UserId, peer.SessionId, effectiveAdmin, scope);
        token = grant.Token;
        return true;
    }

    public bool TryAuthenticate(
        HttpContext ctx,
        string? requestToken,
        out LoopbackPeerInfo? caller,
        out DesktopTokenScope scope)
    {
        caller = null;
        scope = DesktopTokenScope.Desktop;

        if (string.IsNullOrEmpty(requestToken))
            return false;

        if (!AuthRequestPolicy.IsLoopbackRemote(ctx) || !AuthRequestPolicy.IsLocalHostHeader(ctx))
            return false;

        if (!_resolver.TryResolve(ctx, out var peer) || peer is null)
            return false;

        // 1. Caller-bound token issued by /pair.
        if (_byToken.TryGetValue(requestToken, out var grant))
        {
            if (!string.Equals(grant.UserId, peer.UserId, StringComparison.OrdinalIgnoreCase))
                return false;
            if (grant.SessionId > 0 && peer.SessionId != grant.SessionId)
                return false;

            // Recompute admin bit conservatively: both the grant and live peer must agree.
            var effectiveAdmin = grant.Scope == DesktopTokenScope.Desktop && grant.IsAdmin && peer.IsAdmin;
            caller = peer with { IsAdmin = effectiveAdmin };
            scope = grant.Scope;
            return true;
        }

        // 2. Internal service token (TokenService.Token) used by service-spawned
        //    macOS overlay host, Linux kiosk/stream hosts, and pre-upgrade cached
        //    clients. Still requires OS-verified caller authorization!
        if (_tokens.Validate(requestToken))
        {
            if (!TryAuthorizePeer(ctx, peer, out scope, out _))
                return false;

            var effectiveAdmin = scope == DesktopTokenScope.Desktop && peer.IsAdmin;
            caller = peer with { IsAdmin = effectiveAdmin };
            return true;
        }

        return false;
    }

    private bool TryAuthorizePeer(
        HttpContext ctx,
        LoopbackPeerInfo peer,
        out DesktopTokenScope scope,
        out string error)
    {
        scope = DesktopTokenScope.Desktop;
        error = "Caller is not authorized for desktop access.";

        if (string.IsNullOrWhiteSpace(peer.UserId))
            return false;

        // adb (used by Q-series reverse tunnels) must NEVER receive Desktop or Admin
        // privileges on any port, even if the dedicated tunnel port fell back to 9400.
        if (IsAdbExecutable(peer.ExecutablePath))
        {
            if (!peer.IsServiceUser)
            {
                error = "Only the service-owned adb host may pair.";
                return false;
            }
            scope = DesktopTokenScope.PanelOnly;
            return true;
        }

        // Q-series hardware panels arrive via adb reverse onto PanelTunnelMonitor.TunnelPort.
        // Only the service's own adb/Nexus process may pair there, and it gets a PanelOnly token.
        var qseriesPort = ResolveQSeriesTunnelPort();
        if (qseriesPort is int qp && qp > 0 && ctx.Connection.LocalPort == qp)
        {
            if (!peer.IsServiceUser || !IsAdbOrOwnExecutable(peer.ExecutablePath))
            {
                error = "Only the Q-series tunnel host may pair on the panel tunnel port.";
                return false;
            }
            scope = DesktopTokenScope.PanelOnly;
            return true;
        }

        if (IsWindows())
        {
            // Non-interactive Session 0 callers are rejected unless they are the service
            // user itself (e.g. LocalSystem or an interactive dev/test host).
            if (peer.SessionId <= 0)
            {
                if (peer.IsServiceUser)
                {
                    return true;
                }
                error = "Non-interactive sessions cannot pair with Nexus.";
                return false;
            }

            // Interactive user session: allow if a verified helper for this exact (UserSid, SessionId)
            // is connected on the named pipe, OR this is the active physical console session (e.g.
            // before the helper finishes connecting on boot/upgrade), OR an interactive dev run.
            if (HasVerifiedHelper(peer.UserId, peer.SessionId))
                return true;

            var activeConsole = ActiveConsoleSession();
            if (activeConsole > 0 && peer.SessionId == activeConsole)
                return true;

            if (IsUserInteractive() && peer.IsServiceUser)
                return true;

            error = "Caller session is not an active verified interactive Nexus session.";
            return false;
        }

        if (IsMacOs())
        {
            // macOS Nexus runs as the logged-in user; only processes owned by that same UID may pair.
            if (peer.IsServiceUser)
                return true;
            error = "Only processes belonging to the Nexus user may pair.";
            return false;
        }

        if (IsLinux())
        {
            if (LinuxIsRootDaemon())
            {
                // Root daemon: only root itself or the adopted graphical session user may pair.
                if (peer.UserId == "0")
                    return true;
                var sessionUid = LinuxSessionUid();
                if (sessionUid is uint su && string.Equals(peer.UserId, su.ToString(), StringComparison.Ordinal))
                    return true;
                error = "No matching graphical session for this Linux user.";
                return false;
            }

            if (peer.IsServiceUser)
                return true;
            error = "Only processes belonging to the Nexus user may pair.";
            return false;
        }

        return false;
    }

    private DesktopTokenGrant GetOrMintGrant(string userId, int sessionId, bool isAdmin, DesktopTokenScope scope)
    {
        var key = $"{userId}|{sessionId}|{(isAdmin ? "1" : "0")}|{(int)scope}";
        if (_byPrincipal.TryGetValue(key, out var existing))
            return existing;

        lock (_mintLock)
        {
            if (_byPrincipal.TryGetValue(key, out existing))
                return existing;

            var bytes = RandomNumberGenerator.GetBytes(32);
            var token = Convert.ToBase64String(bytes)
                .Replace("+", "-")
                .Replace("/", "_")
                .TrimEnd('=');

            var grant = new DesktopTokenGrant(token, userId, sessionId, isAdmin, scope);
            _byToken[token] = grant;
            _byPrincipal[key] = grant;
            return grant;
        }
    }

    internal static bool IsAdbExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;
        var sep = executablePath.LastIndexOfAny(new[] { '/', '\\' });
        var name = sep >= 0 ? executablePath[(sep + 1)..] : executablePath;
        return name.Equals("adb.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("adb", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAdbOrOwnExecutable(string? executablePath)
    {
        if (IsAdbExecutable(executablePath))
            return true;
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;
        var sep = executablePath.LastIndexOfAny(new[] { '/', '\\' });
        var name = sep >= 0 ? executablePath[(sep + 1)..] : executablePath;
        return name.Equals("Nexus.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Nexus", StringComparison.OrdinalIgnoreCase);
    }

    private int? ResolveQSeriesTunnelPort()
    {
        if (QSeriesTunnelPortOverride is not null)
            return QSeriesTunnelPortOverride();
        var monitor = _services.GetService<PanelTunnelMonitor>();
        return monitor is { IsActive: true } ? monitor.Port : null;
    }

    private bool HasVerifiedHelper(string userSid, int sessionId)
    {
        if (HasVerifiedHelperOverride is not null)
            return HasVerifiedHelperOverride(userSid, sessionId);
#if WINDOWS
        var registry = _services.GetService<Nexus.Service.Helper.HelperRegistry>();
        return registry is not null && registry.HasVerifiedUser(userSid, sessionId);
#else
        return false;
#endif
    }

    private int ActiveConsoleSession()
    {
        if (ActiveConsoleSessionOverride is not null)
            return ActiveConsoleSessionOverride();
#if WINDOWS
        return Nexus.Service.Helper.HelperRegistry.ActiveConsoleSessionId();
#else
        return -1;
#endif
    }

    private bool IsUserInteractive()
        => IsUserInteractiveOverride is not null ? IsUserInteractiveOverride() : Environment.UserInteractive;

    private bool IsWindows()
        => IsWindowsOverride is not null ? IsWindowsOverride() : OperatingSystem.IsWindows();

    private bool IsMacOs()
        => IsMacOsOverride is not null ? IsMacOsOverride() : OperatingSystem.IsMacOS();

    private bool IsLinux()
        => IsLinuxOverride is not null ? IsLinuxOverride() : OperatingSystem.IsLinux();

    private bool LinuxIsRootDaemon()
    {
        if (LinuxIsRootDaemonOverride is not null)
            return LinuxIsRootDaemonOverride();
#if LINUX
        return Nexus.Service.Platform.Linux.LinuxSession.IsRootDaemon;
#else
        return false;
#endif
    }

    private uint? LinuxSessionUid()
    {
        if (LinuxSessionUidOverride is not null)
            return LinuxSessionUidOverride();
#if LINUX
        return Nexus.Service.Platform.Linux.LinuxSession.SessionUid;
#else
        return null;
#endif
    }
}
