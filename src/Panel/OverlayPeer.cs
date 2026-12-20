using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Panel;

/// <summary>
/// Which Windows session a loopback caller of the stream endpoints lives in. The overlay is started by the
/// service or by a user's tray, so the service cannot rely on having spawned (and tracked) it.
/// </summary>
internal static partial class OverlayPeer
{
    /// <summary>
    /// Whether the caller may be handed or own a stream, and its session when it could be told. An overlay
    /// outside the console session stands down (gets nothing to host) rather than being refused after it started one.
    /// </summary>
    public static bool MayOwnStream(HttpContext ctx, out int? callerSession)
    {
        callerSession = SessionOf(ctx);
        return OverlaySessionPolicy.MayOwnStream(callerSession, PanelOverlayHostLauncher.ConsoleSessionId(), SessionUser);
    }

    private static string? SessionUser(int session)
        => OperatingSystem.IsWindows() ? PanelOverlayHostLauncher.ResolveSessionUsername((uint)session) : null;

    /// <summary>Session of the process behind a loopback connection, null when it cannot be told (not Windows, not loopback, or the table has no row).</summary>
    private static int? SessionOf(HttpContext ctx)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote is null || !IPAddress.IsLoopback(remote) || ctx.Connection.RemotePort <= 0)
            {
                return null;
            }
            if (Nexus.Service.Activity.Native.IpHlpApi.FindLoopbackClientPid(remote, ctx.Connection.RemotePort, ctx.Connection.LocalPort) is not { } pid)
            {
                return null;
            }
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.SessionId;
        }
        catch
        {
            return null;
        }
    }
}
