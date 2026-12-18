using System;
using System.IO;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Security;

/// <summary>
/// Resolves the static web root served by Kestrel.
///
/// Release builds always serve the bundled <c>&lt;exeDir&gt;/wwwroot</c> with no
/// override mechanism compiled in. Dev-tools builds (<c>DEV_TOOLS</c>) allow
/// <c>&lt;dataRoot&gt;/wwwroot-dev</c> on Windows only when both the data root and
/// <c>wwwroot-dev</c> are protected (non-reparse-point, SYSTEM/Administrators-only
/// ACL) so a non-admin local user can never plant a dashboard override.
/// </summary>
internal static class WebRootResolver
{
    public static string Resolve(
        string exeDir,
        string? dataRoot = null,
        Func<string, bool>? isProtectedOverrideDir = null,
        Action<string>? log = null)
    {
        var defaultRoot = Path.Combine(exeDir, "wwwroot");
#if DEV_TOOLS
        if (!OperatingSystem.IsWindows() && isProtectedOverrideDir is null)
            return defaultRoot;

        try
        {
            var root = !string.IsNullOrWhiteSpace(dataRoot)
                ? dataRoot
                : NexusDataPaths.NexusRoot();
            if (string.IsNullOrEmpty(root))
                return defaultRoot;

            var dev = Path.Combine(root, "wwwroot-dev");
            var indexHtml = Path.Combine(dev, "index.html");
            if (!File.Exists(indexHtml))
                return defaultRoot;

            var isProtected = isProtectedOverrideDir is not null
                ? isProtectedOverrideDir(dev)
                : IsProtectedWindowsOverride(root, dev, indexHtml);

            if (!isProtected)
            {
                (log ?? Console.Error.WriteLine)(
                    $"[nexus-service] ignoring wwwroot-dev override (unprotected or reparse point): {dev}");
                return defaultRoot;
            }

            (log ?? Console.Error.WriteLine)($"[nexus-service] wwwroot dev override active: {dev}");
            return dev;
        }
        catch
        {
            return defaultRoot;
        }
#else
        return defaultRoot;
#endif
    }

#if DEV_TOOLS
    private static bool IsProtectedWindowsOverride(string root, string dev, string indexHtml)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        return WindowsDirectorySecurity.IsProtectedPrivate(root)
            && WindowsDirectorySecurity.IsProtectedPrivate(dev)
            && WindowsDirectorySecurity.IsProtectedPrivate(indexHtml);
    }
#endif
}
