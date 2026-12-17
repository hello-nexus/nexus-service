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
    bool CanControlMachine,
    DesktopTokenScope Scope);

/// <summary>
/// Issues and validates OS-identity-bound desktop tokens.
///
/// Replaces the old "any loopback process gets the single shared settings.json
/// token" model (audit H3):
///   - <c>GET /pair</c> resolves the TCP peer via <see cref="ILoopbackPeerResolver"/>,
///     verifies the caller is a legitimate desktop client process belonging to an
///     authorized interactive user (or the service's own adb process on the Q-series
///     tunnel), and returns a token bound to that caller's OS user identity and session.
///   - Every subsequent request using a desktop token re-verifies the TCP peer's
///     OS identity and verified client process against the token's bound user, so a
///     stolen token cannot be replayed by another local account or an unverified tool.
///   - Machine-level control routes (/service/stop, /service/factory-reset, /update/*,
///     etc.) are allowed for the active interactive console user (whether UAC-filtered
///     admin or standard user) acting through their own verified desktop app, and
///     refused for other local accounts and unverified processes.
/// </summary>
public sealed class DesktopCallerAuthority
{
    private readonly TokenService _tokens;
    private readonly ILoopbackPeerResolver _resolver;
    private readonly IServiceProvider _services;

    // Keyed by token value for O(1) lookup on every request; also indexed by
    // (UserId, SessionId, CanControlMachine, Scope) so repeated /pair calls from
    // the same user/session return a stable token rather than growing unboundedly.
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
    internal Func<string?, bool>? IsOwnBinaryOverride { get; set; }
    internal Func<LoopbackPeerInfo, bool>? IsVerifiedMacOverlayHelperOverride { get; set; }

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

        if (!TryAuthorizePeer(ctx, peer, out var scope, out var canControlMachine, out error))
        {
            return false;
        }

        var grant = GetOrMintGrant(peer.UserId, peer.SessionId, canControlMachine, scope);
        token = grant.Token;
        return true;
    }

    public bool TryAuthenticate(
        HttpContext ctx,
        string? requestToken,
        out LoopbackPeerInfo? caller,
        out DesktopTokenScope scope,
        out bool canControlMachine)
    {
        caller = null;
        scope = DesktopTokenScope.Desktop;
        canControlMachine = false;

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

            // Re-verify that the live peer is still an authorized verified client.
            if (!TryAuthorizePeer(ctx, peer, out var liveScope, out var liveControl, out _))
                return false;
            if (liveScope != grant.Scope)
                return false;

            canControlMachine = grant.Scope == DesktopTokenScope.Desktop && grant.CanControlMachine && liveControl;
            caller = grant.Scope == DesktopTokenScope.PanelOnly ? peer with { IsAdmin = false } : peer;
            scope = grant.Scope;
            return true;
        }

        // 2. Internal service token (TokenService.Token) used by service-spawned
        //    macOS overlay host, Linux kiosk/stream hosts, and pre-upgrade cached
        //    clients. Still requires OS-verified caller and client authorization!
        if (_tokens.Validate(requestToken))
        {
            if (!TryAuthorizePeer(ctx, peer, out scope, out canControlMachine, out _))
                return false;

            caller = scope == DesktopTokenScope.PanelOnly ? peer with { IsAdmin = false } : peer;
            return true;
        }

        return false;
    }

    public bool TryAuthenticate(
        HttpContext ctx,
        string? requestToken,
        out LoopbackPeerInfo? caller,
        out DesktopTokenScope scope)
        => TryAuthenticate(ctx, requestToken, out caller, out scope, out _);

    private bool TryAuthorizePeer(
        HttpContext ctx,
        LoopbackPeerInfo peer,
        out DesktopTokenScope scope,
        out bool canControlMachine,
        out string error)
    {
        scope = DesktopTokenScope.Desktop;
        canControlMachine = false;
        error = "Caller is not authorized for desktop access.";

        if (string.IsNullOrWhiteSpace(peer.UserId))
            return false;

        // adb (used by Q-series reverse tunnels) must NEVER receive Desktop or machine-control
        // privileges on any port, even if the dedicated tunnel port fell back to 9400.
        if (IsAdbExecutable(peer.ExecutablePath))
        {
            if (!peer.IsServiceUser)
            {
                error = "Only the service-owned adb host may pair.";
                return false;
            }
            scope = DesktopTokenScope.PanelOnly;
            canControlMachine = false;
            return true;
        }

        // Q-series hardware panels arrive via adb reverse onto PanelTunnelMonitor.Port.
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
            canControlMachine = false;
            return true;
        }

        // Reject unverified local processes (e.g. curl, python, powershell, arbitrary scripts).
        // Only our own binaries, WebView2/WKWebView, and standard desktop browsers may pair.
        if (!IsVerifiedDesktopClient(peer))
        {
            error = "Caller process is not a verified Nexus desktop client.";
            return false;
        }

        if (IsWindows())
        {
            var activeConsole = ActiveConsoleSession();

            // Non-interactive Session 0 callers are rejected unless they are the service
            // user itself (e.g. LocalSystem / own process in dev or test).
            if (peer.SessionId <= 0)
            {
                if (peer.IsServiceUser)
                {
                    canControlMachine = true;
                    return true;
                }
                error = "Non-interactive sessions cannot pair with Nexus.";
                return false;
            }

            // Active physical console session: both UAC-filtered admins and standard
            // users sitting at the PC keep full desktop and machine-control actions
            // through their own verified desktop app or tray, with no UAC prompt.
            if (activeConsole > 0 && peer.SessionId == activeConsole)
            {
                canControlMachine = true;
                return true;
            }

            // Interactive dev/test run as the service's own user.
            if (IsUserInteractive() && peer.IsServiceUser)
            {
                canControlMachine = true;
                return true;
            }

            // Secondary interactive session (e.g. RDP or Fast User Switching) that has its
            // own verified helper: allow per-user desktop actions in its own session, but
            // refuse machine-level control (stop, factory reset, update, channel switch)
            // unless it is an administrator.
            if (HasVerifiedHelper(peer.UserId, peer.SessionId))
            {
                canControlMachine = peer.IsAdmin;
                return true;
            }

            error = "Caller session is not an active verified interactive Nexus session.";
            return false;
        }

        if (IsMacOs())
        {
            // macOS Nexus runs as the logged-in user; only verified desktop clients owned
            // by that same UID may pair and control the service.
            if (peer.IsServiceUser)
            {
                canControlMachine = true;
                return true;
            }
            error = "Only processes belonging to the Nexus user may pair.";
            return false;
        }

        if (IsLinux())
        {
            if (LinuxIsRootDaemon())
            {
                // Root daemon: root itself or the adopted graphical session user (whether
                // standard or sudo) may pair and control the service through their browser/app.
                if (peer.UserId == "0")
                {
                    canControlMachine = true;
                    return true;
                }
                var sessionUid = LinuxSessionUid();
                if (sessionUid is uint su && string.Equals(peer.UserId, su.ToString(), StringComparison.Ordinal))
                {
                    canControlMachine = true;
                    return true;
                }
                error = "No matching graphical session for this Linux user.";
                return false;
            }

            if (peer.IsServiceUser)
            {
                canControlMachine = true;
                return true;
            }
            error = "Only processes belonging to the Nexus user may pair.";
            return false;
        }

        return false;
    }

    private DesktopTokenGrant GetOrMintGrant(string userId, int sessionId, bool canControlMachine, DesktopTokenScope scope)
    {
        var key = $"{userId}|{sessionId}|{(canControlMachine ? "1" : "0")}|{(int)scope}";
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

            var grant = new DesktopTokenGrant(token, userId, sessionId, canControlMachine, scope);
            _byToken[token] = grant;
            _byPrincipal[key] = grant;
            return grant;
        }
    }

    /// <summary>
    /// Verifies that the loopback peer executable is a legitimate Nexus desktop client:
    /// our own installed binary (Nexus / nexus-overlay), the current process itself,
    /// WebView2 / WKWebView, or a standard desktop web browser (not from a temp folder).
    /// Refuses arbitrary local tools such as curl, python, powershell, or custom scripts.
    /// </summary>
    internal bool IsVerifiedDesktopClient(LoopbackPeerInfo peer)
    {
        if (peer.Pid == Environment.ProcessId && peer.Pid > 0)
            return true;

        var exe = peer.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe))
            return false;

        if (IsOwnBinary(exe))
            return true;

        if (IsMacOs() && IsVerifiedMacOverlayHelper(peer))
            return true;

        // Refuse executables running out of temp/scratch directories so a rogue tool
        // cannot spoof a browser binary name from /tmp or %TEMP%.
        if (IsTempOrUntrustedDirectory(exe))
            return false;

        var name = ExtractFileName(exe);
        return name.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("brave.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vivaldi.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("opera.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("com.apple.WebKit.Networking", StringComparison.Ordinal)
            || name.Equals("Safari", StringComparison.Ordinal)
            || name.Equals("Google Chrome", StringComparison.Ordinal)
            || name.Equals("Google Chrome Helper", StringComparison.Ordinal)
            || name.Equals("Microsoft Edge", StringComparison.Ordinal)
            || name.Equals("Microsoft Edge Helper", StringComparison.Ordinal)
            || name.Equals("Brave Browser", StringComparison.Ordinal)
            || name.Equals("Brave Browser Helper", StringComparison.Ordinal)
            || name.Equals("Arc", StringComparison.Ordinal)
            || name.Equals("Arc Helper", StringComparison.Ordinal)
            || name.Equals("firefox", StringComparison.OrdinalIgnoreCase)
            || name.Equals("firefox-bin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("chrome", StringComparison.Ordinal)
            || name.Equals("chromium", StringComparison.Ordinal)
            || name.Equals("chromium-browser", StringComparison.Ordinal)
            || name.Equals("google-chrome", StringComparison.Ordinal)
            || name.Equals("microsoft-edge", StringComparison.Ordinal)
            || name.Equals("msedge", StringComparison.Ordinal)
            || name.Equals("brave", StringComparison.Ordinal)
            || name.Equals("brave-browser", StringComparison.Ordinal)
            || name.Equals("vivaldi-bin", StringComparison.Ordinal)
            || name.Equals("opera", StringComparison.Ordinal);
    }

    internal bool IsOwnBinary(string? executablePath)
    {
        if (IsOwnBinaryOverride is not null)
            return IsOwnBinaryOverride(executablePath);

        return IsInstalledNexusBinary(executablePath);
    }

    internal bool IsVerifiedMacOverlayHelper(LoopbackPeerInfo peer)
    {
        if (IsVerifiedMacOverlayHelperOverride is not null)
            return IsVerifiedMacOverlayHelperOverride(peer);

        return MacCodeSignatureVerifier.IsVerifiedOverlayHelper(peer);
    }

    /// <summary>
    /// True when <paramref name="executablePath"/> is our own Nexus or nexus-overlay binary
    /// inside <see cref="AppContext.BaseDirectory"/> (or matches <see cref="Environment.ProcessPath"/>).
    /// </summary>
    public static bool IsInstalledNexusBinary(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        var name = ExtractFileName(executablePath);
        if (!name.Equals("Nexus.exe", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Nexus", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("nexus-overlay.exe", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("nexus-overlay", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            var full = Path.GetFullPath(executablePath);
            var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            if (full.StartsWith(baseDir + Path.DirectorySeparatorChar, cmp))
                return true;
            if (!string.IsNullOrEmpty(Environment.ProcessPath)
                && string.Equals(full, Path.GetFullPath(Environment.ProcessPath), cmp))
            {
                return true;
            }
        }
        catch { }

        return false;
    }

    private static bool IsTempOrUntrustedDirectory(string executablePath)
    {
        var normalized = executablePath.Replace('\\', '/');
        return normalized.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/private/tmp/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/var/tmp/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/dev/shm/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/AppData/Local/Temp/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/Windows/Temp/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/Users/Public/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractFileName(string path)
    {
        var sep = path.LastIndexOfAny(new[] { '/', '\\' });
        return sep >= 0 ? path[(sep + 1)..] : path;
    }

    internal static bool IsAdbExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;
        var name = ExtractFileName(executablePath);
        return name.Equals("adb.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("adb", StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsAdbOrOwnExecutable(string? executablePath)
    {
        if (IsAdbExecutable(executablePath))
            return true;
        return IsOwnBinary(executablePath);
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
