using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Real macOS autostart via launchd. Writes a plist to ~/Library/LaunchAgents/
/// and loads/unloads via launchctl. The plist runs the service binary at user
/// login with RunAtLoad=true and relaunches it only after a crash, so Quit
/// from the status bar or the app menu stays quit.
/// </summary>
public sealed class MacStartupProvider : IStartupProvider
{
    // internal so FactoryReset can drive the same launchd agent on restart.
    internal const string PlistLabel = "com.hellonexus.panel.service";

    // Relaunch only when the process did not exit with code 0 (a crash or an uncatchable kill).
    private const string KeepAliveCrashOnly =
        "<key>KeepAlive</key>\n    <dict>\n        <key>SuccessfulExit</key>\n        <false/>\n    </dict>";

    private const string KeepAliveKey = "<key>KeepAlive</key>";

    internal static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", $"{PlistLabel}.plist");

    public bool IsEnabled()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return false;
        }

        return File.Exists(PlistPath);
    }

    public bool SetEnabled(bool enabled, string path, string arguments)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return false;
        }

        try
        {
            if (enabled)
            {
                return WritePlistAndLoad(path, arguments);
            }
            else
            {
                return UnloadAndDelete();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mac-startup] failed: {ex.Message}");
            return false;
        }
    }

    private bool WritePlistAndLoad(string execPath, string arguments)
    {
        var dir = Path.GetDirectoryName(PlistPath)!;
        Directory.CreateDirectory(dir);

        var plist = BuildPlist(execPath, arguments);

        File.WriteAllText(PlistPath, plist);

        // Unload first (in case a stale version was loaded), then load.
        ShellOut("/bin/launchctl", "unload", "-w", PlistPath);
        var exitCode = ShellOut("/bin/launchctl", "load", "-w", PlistPath);
        return exitCode == 0;
    }

    internal static string BuildPlist(string execPath, string arguments)
    {
        // Build argument array for the plist ProgramArguments key.
        var args = string.IsNullOrWhiteSpace(arguments)
            ? $"<string>{Escape(execPath)}</string>"
            : $"<string>{Escape(execPath)}</string>\n        <string>{Escape(arguments)}</string>";

        return $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<!DOCTYPE plist PUBLIC ""-//Apple//DTD PLIST 1.0//EN"" ""http://www.apple.com/DTDs/PropertyList-1.0.dtd"">
<plist version=""1.0"">
<dict>
    <key>Label</key>
    <string>{PlistLabel}</string>
    <key>ProgramArguments</key>
    <array>
        {args}
    </array>
    <key>RunAtLoad</key>
    <true/>
    {KeepAliveCrashOnly}
    <key>ThrottleInterval</key>
    <integer>5</integer>
    <key>ExitTimeOut</key>
    <integer>45</integer>
    <key>StandardOutPath</key>
    <string>{Diagnostics.SupportBundleExtras.LaunchdStdoutPath}</string>
    <key>StandardErrorPath</key>
    <string>{Diagnostics.SupportBundleExtras.LaunchdStderrPath}</string>
</dict>
</plist>";
    }

    /// <summary>
    /// Rewrites a plist written before the crash-only change (KeepAlive true) in place, keeping its
    /// ProgramArguments. File only, no launchctl: an unload would kill this process mid-start. The
    /// running job keeps its loaded definition until launchd next loads the file (login or an in-app
    /// restart); a status-bar Quit boots the job out itself meanwhile. Returns whether the file was rewritten.
    /// </summary>
    internal static bool MigrateLegacyKeepAlive(string plistPath)
    {
        try
        {
            if (!File.Exists(plistPath))
            {
                return false;
            }

            var text = File.ReadAllText(plistPath);
            if (!TryReplaceLegacyKeepAlive(text, out var migrated))
            {
                return false;
            }

            var tmp = plistPath + ".tmp";
            File.WriteAllText(tmp, migrated);
            File.Move(tmp, plistPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mac-startup] plist migration failed: {ex.Message}");
            return false;
        }
    }

    // The pre-fix plist: KeepAlive true relaunches on every exit, including a user Quit.
    private static bool TryReplaceLegacyKeepAlive(string text, out string migrated)
    {
        migrated = text;
        var key = text.IndexOf(KeepAliveKey, StringComparison.Ordinal);
        if (key < 0)
        {
            return false;
        }

        var valueStart = key + KeepAliveKey.Length;
        var value = valueStart;
        while (value < text.Length && char.IsWhiteSpace(text[value]))
        {
            value++;
        }

        const string legacyOpen = "<true";
        if (string.CompareOrdinal(text, value, legacyOpen, 0, legacyOpen.Length) != 0)
        {
            return false;
        }

        var close = value + legacyOpen.Length;
        while (close < text.Length && text[close] == ' ')
        {
            close++;
        }

        if (string.CompareOrdinal(text, close, "/>", 0, 2) != 0)
        {
            return false;
        }

        migrated = string.Concat(text.AsSpan(0, key), KeepAliveCrashOnly, text.AsSpan(close + 2));
        return true;
    }

    /// <summary>
    /// Status-bar Quit under the launch agent: boots the job out so launchd does not relaunch it, even
    /// when the loaded definition is still the legacy KeepAlive true (installs updated but not yet
    /// re-bootstrapped). Fire and forget: bootout waits for this process to exit, so it must not block it.
    /// The plist stays on disk, so the next login starts Nexus again.
    /// </summary>
    public static void DetachFromLaunchdForQuit()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("XPC_SERVICE_NAME") != PlistLabel)
            {
                return;
            }

            var psi = new ProcessStartInfo("/bin/launchctl")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("bootout");
            psi.ArgumentList.Add($"gui/{Nexus.Service.Platform.ShellExecutor.Run("/usr/bin/id", "-u").Trim()}/{PlistLabel}");
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mac-startup] quit bootout failed: {ex.Message}");
        }
    }

    /// <summary>Startup reconcile for installs that already have the legacy plist.</summary>
    public static void EnsureCurrentPlist()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && MigrateLegacyKeepAlive(PlistPath))
        {
            Console.WriteLine("[mac-startup] launch agent now relaunches only after a crash");
        }
    }

    private bool UnloadAndDelete()
    {
        if (!File.Exists(PlistPath))
        {
            return true;
        }

        ShellOut("/bin/launchctl", "unload", "-w", PlistPath);
        File.Delete(PlistPath);
        return true;
    }

    private static int ShellOut(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return -1;
            }

            proc.WaitForExit(5000);
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
