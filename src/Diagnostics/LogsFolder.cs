using System;
using System.Diagnostics;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Diagnostics;

/// <summary>
/// Opens the Nexus data folder (<see cref="NexusDataPaths.NexusRoot"/>: settings.json,
/// logs/, updates/, db/ on Windows) in the OS file manager from macOS/Linux, where
/// the service already runs in the user session. On Windows that folder is locked
/// to SYSTEM and Administrators, so the user gets an unpacked support bundle in
/// their own profile instead (<see cref="ExportForUser"/>).
/// </summary>
internal static class LogsFolder
{
    public static void Open()
    {
        var dir = NexusDataPaths.NexusRoot();
        Directory.CreateDirectory(dir);
        var psi = new ProcessStartInfo { UseShellExecute = true };
        if (OperatingSystem.IsWindows())
        { psi.FileName = "explorer.exe"; psi.Arguments = $"\"{dir}\""; }
        else if (OperatingSystem.IsMacOS())
        { psi.FileName = "open"; psi.Arguments = $"\"{dir}\""; psi.UseShellExecute = false; }
        else
        {
            psi.UseShellExecute = false;
#if LINUX
            // Root daemon: xdg-open must run in the session user's context, not root's.
            var (file, args) = Nexus.Service.Platform.Linux.LinuxSession.WrapSpawnAsSessionUser(
                "xdg-open", new List<string> { dir });
            psi.FileName = file;
            foreach (var a in args)
                psi.ArgumentList.Add(a);
#else
            psi.FileName = "xdg-open";
            psi.Arguments = $"\"{dir}\"";
#endif
        }
        Nexus.Service.Platform.ShellLauncher.Default.Start(psi);
    }

    private const string ExportPrefix = "nexus-logs-";

    /// <summary>
    /// Unpacks the support bundle into the user's own AppData\Local\Nexus\logs-export
    /// and returns the new folder. Every file access runs as that user, so a link
    /// they place there reaches only what they can already reach.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string ExportForUser(byte[] bundle, string userSid, int sessionId)
    {
        // Machine-wide key only administrators can write; LocalApplicationData would resolve to SYSTEM's profile.
        var profile = Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + userSid, "ProfileImagePath", null) as string;
        if (string.IsNullOrWhiteSpace(profile))
            throw new InvalidOperationException("the signed-in user has no profile folder");
        return Nexus.Service.Gallery.GalleryUserAccess.RunAsUser(userSid, sessionId,
            () => Export(bundle, Path.Combine(profile, "AppData", "Local", "Nexus", "logs-export")));
    }

    /// <summary>Unpacks into a new folder under <paramref name="root"/>; only the export before it is kept.</summary>
    internal static string Export(byte[] bundle, string root)
    {
        var dir = Path.Combine(root, ExportPrefix + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        // The date in the name sorts the folders; the first two are the new one and the previous one.
        foreach (var old in Directory.GetDirectories(root, ExportPrefix + "*").OrderByDescending(d => d, StringComparer.Ordinal).Skip(2))
        {
            try { Directory.Delete(old, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still open; the next export removes it */ }
        }
        using var zip = new MemoryStream(bundle, writable: false);
        System.IO.Compression.ZipFile.ExtractToDirectory(zip, dir);
        return dir;
    }
}
