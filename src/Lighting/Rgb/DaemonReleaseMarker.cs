using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// How an uninstall tells the running service that this stop is the last one: the uninstaller writes the file
/// before it stops the service, and the service consumes it when it stops the OpenRGB daemon, which then hands
/// every device back to hardware mode. Any other stop (shutdown, restart, update) finds no file and asks for no release.
/// The service deletes any marker at startup, so one left behind by an uninstall that kept the data never
/// reaches a later stop.
/// </summary>
internal static class DaemonReleaseMarker
{
    internal const string FileName = "release-on-stop";

    // A marker left by an uninstall that never reached the stop must not turn a much later plain stop into a release.
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

    // Clock skew tolerated before a timestamp counts as planted in the future.
    internal static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(1);

    internal static string PathFor(string root) => Path.Combine(root, FileName);

    /// <summary>Removes a marker no stop has consumed; called once at service start.</summary>
    internal static void Discard() => Discard(NexusDataPaths.NexusRoot());

    internal static void Discard(string root)
    {
        try
        { File.Delete(PathFor(root)); }
        catch { }
    }

    /// <summary>True once for a fresh marker written by a privileged principal; the file is removed either way.</summary>
    internal static bool TryConsume() => TryConsume(NexusDataPaths.NexusRoot(), DateTime.UtcNow, IsOwnerTrusted);

    internal static bool TryConsume(string root, DateTime nowUtc, Func<string, bool> ownerTrusted)
    {
        var path = PathFor(root);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            var age = nowUtc - File.GetLastWriteTimeUtc(path);
            var trusted = age >= -FutureSlack && age <= MaxAge && ownerTrusted(path);
            File.Delete(path);
            return trusted;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// A non-admin can create files in the data root, so only a file owned by a privileged principal counts: SYSTEM or
    /// Administrators on Windows, root on Linux. Fails closed on any read error and on platforms with no writer.
    /// </summary>
    internal static bool IsOwnerTrusted(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return IsWindowsOwnerTrusted(path);
        }
        return OperatingSystem.IsLinux() && IsRootOwned(path);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsOwnerTrusted(string path)
    {
        try
        {
            var owner = new FileSecurity(path, AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner is not null
                && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRootOwned(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("stat", "-c %u -- " + path) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }
            var output = p.StandardOutput.ReadToEnd().Trim();
            return p.WaitForExit(2000) && p.ExitCode == 0 && output == "0";
        }
        catch
        {
            return false;
        }
    }
}
