using System;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// How an uninstall tells the running service that this stop is the last one: the uninstaller writes the file
/// before it stops the service, and the service consumes it when it stops the OpenRGB daemon, which then hands
/// every device back to hardware mode. Any other stop (shutdown, restart, update) finds no file and asks for no release.
/// </summary>
internal static class DaemonReleaseMarker
{
    internal const string FileName = "release-on-stop";

    // A marker left by an uninstall that never reached the stop must not turn a much later plain stop into a release.
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

    internal static string PathFor(string root) => Path.Combine(root, FileName);

    /// <summary>True once for a fresh marker; the file is removed either way.</summary>
    internal static bool TryConsume() => TryConsume(NexusDataPaths.NexusRoot(), DateTime.UtcNow);

    internal static bool TryConsume(string root, DateTime nowUtc)
    {
        var path = PathFor(root);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            var fresh = nowUtc - File.GetLastWriteTimeUtc(path) <= MaxAge;
            File.Delete(path);
            return fresh;
        }
        catch
        {
            return false;
        }
    }
}
