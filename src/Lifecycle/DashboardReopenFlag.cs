using System;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Windows-only signal file at <c>%ProgramData%\Nexus\reopen-dashboard.flag</c>
/// telling the service to instruct the next connecting <c>Nexus.exe --helper</c>
/// to reopen the dashboard window over the helper pipe. Written and consumed by
/// the LocalSystem service (OTA self-update install and factory reset), so the
/// user-session helper never needs filesystem read/delete access to
/// <c>%ProgramData%\Nexus</c>.
/// </summary>
internal static class DashboardReopenFlag
{
    private static readonly object s_consumeLock = new();
    // Set when THIS service process wrote the default reopen flag (e.g. right
    // before launching an OTA installer or factory reset). Prevents the dying
    // old service from consuming its own flag if a helper connects/reconnects
    // before the installer stops it; only the restarted service consumes it.
    private static volatile bool s_writtenByCurrentProcess;

    public static string Path => System.IO.Path.Combine(
        NexusDataPaths.NexusRoot(),
        "reopen-dashboard.flag");

    /// <summary>The route the flag carries, or null when it has none, it is stale or invalid. Does not delete the flag.</summary>
    public static string? ReadRoute(string? path = null)
    {
        path ??= Path;
        try
        {
            return ReopenRoute.Parse(File.ReadAllText(path), File.GetLastWriteTimeUtc(path), DateTime.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Atomically checks for the flag, reads any validated route, and deletes it.
    /// Returns true if the flag existed and should trigger a dashboard reopen.
    /// </summary>
    public static bool TryConsume(out string? route, string? path = null)
    {
        var isDefaultPath = path is null;
        path ??= Path;
        lock (s_consumeLock)
        {
            route = null;
            if (isDefaultPath && s_writtenByCurrentProcess)
                return false;
            try
            {
                if (!File.Exists(path))
                    return false;
                route = ReadRoute(path);
                try { File.Delete(path); } catch { /* best-effort */ }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <param name="route">Validated dashboard route for the reopened window; empty opens the default page.</param>
    public static void Write(string? route = null, string? path = null)
    {
        var isDefaultPath = path is null;
        path ??= Path;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            NexusDataPaths.CreateRestricted(path);
            File.WriteAllText(path, ReopenRoute.Validate(route) ?? "");
            if (isDefaultPath)
                s_writtenByCurrentProcess = true;
        }
        catch { /* best-effort */ }
    }
}
