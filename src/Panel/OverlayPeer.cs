using System;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Panel;

/// <summary>
/// Which Windows session a loopback caller of the stream ingest lives in. The overlay is started by the
/// service or by a user's tray, so the service cannot rely on having spawned (and tracked) it.
/// </summary>
internal static partial class OverlayPeer
{
    /// <summary>Session of the process behind a loopback connection, null when it cannot be told (not Windows, not loopback, or the table has no row).</summary>
    public static int? SessionOf(HttpContext ctx)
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
            if (Nexus.Service.Activity.Native.IpHlpApi.FindPidByLocalPort(ctx.Connection.RemotePort) is not { } pid)
            {
                return null;
            }
            return ProcessIdToSessionId((uint)pid, out var session) ? (int)session : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Session at the physical console, negative when none.</summary>
    public static int ConsoleSessionId() => OperatingSystem.IsWindows() ? (int)WTSGetActiveConsoleSessionId() : -1;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();
}
