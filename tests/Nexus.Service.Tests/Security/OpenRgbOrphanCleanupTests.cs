using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for OpenRGB orphan cleanup across macOS (bundle symlinks and
/// ownership), Linux (15-char /proc/pid/comm truncation and deleted binaries),
/// and ownership protection (never stopping a user's separate OpenRGB install).
/// </summary>
public sealed class OpenRgbOrphanCleanupTests
{
    [Theory]
    [InlineData("/Applications/Nexus.app/Contents/Resources/openrgb/OpenRGB-headless", true)]
    [InlineData("/opt/nexus/openrgb/openrgb-headless", true)]
    [InlineData("/opt/nexus/openrgb/openrgb-headless (deleted)", true)]
    [InlineData(@"C:\Program Files\Nexus\openrgb\OpenRGB-headless.exe", true)]
    [InlineData("/Applications/OpenRGB.app/Contents/MacOS/OpenRGB", false)]
    [InlineData("/usr/bin/openrgb", false)]
    [InlineData(@"C:\Program Files\OpenRGB\OpenRGB.exe", false)]
    [InlineData("/bin/sleep", false)]
    public void IsOpenRgbHeadlessFileName_MatchesHeadlessOnly(string path, bool expected)
    {
        Assert.Equal(expected, OpenRgbOrphanCleanup.IsOpenRgbHeadlessFileName(path));
    }

    [Fact]
    public void IsNexusOwnedOpenRgbProcess_DistinguishesNexusFromUserInstall()
    {
        const string nexusExe = "/opt/nexus/openrgb/openrgb-headless";
        const string nexusConfig = "/var/lib/nexus/openrgb-config";

        // Matching Nexus bundled path -> owned.
        Assert.True(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            nexusExe, null, nexusExe, nexusConfig, ignoreCase: false));

        // Deleted Nexus binary after upgrade -> owned.
        Assert.True(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            nexusExe + " (deleted)", null, nexusExe, nexusConfig, ignoreCase: false));

        // Relocated/previous Nexus bundle using Nexus's config dir -> owned.
        Assert.True(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            "/Applications/.Nexus-old-123.app/Contents/Resources/openrgb/OpenRGB-headless",
            new[] { "OpenRGB-headless", "--server", "--config", nexusConfig },
            "/Applications/Nexus.app/Contents/Resources/openrgb/OpenRGB-headless",
            nexusConfig,
            ignoreCase: true));

        // User's separate OpenRGB-headless install with their own config -> NOT owned.
        Assert.False(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            "/usr/local/bin/openrgb-headless",
            new[] { "openrgb-headless", "--server", "--config", "/home/alice/.config/OpenRGB" },
            nexusExe,
            nexusConfig,
            ignoreCase: false));

        // User's standard OpenRGB GUI/CLI even if pointed at any path -> NOT owned.
        Assert.False(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            "/usr/bin/openrgb",
            new[] { "openrgb", "--config", nexusConfig },
            nexusExe,
            nexusConfig,
            ignoreCase: false));

        // Windows: Nexus install owned, user's separate OpenRGB-headless.exe NOT owned.
        const string winNexusExe = @"C:\Program Files\Nexus\openrgb\OpenRGB-headless.exe";
        const string winNexusCfg = @"C:\ProgramData\Nexus\openrgb-config";
        Assert.True(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            @"c:\program files\nexus\openrgb\openrgb-headless.exe", null, winNexusExe, winNexusCfg, ignoreCase: true));
        Assert.False(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            @"D:\Tools\OpenRGB\OpenRGB-headless.exe", null, winNexusExe, winNexusCfg, ignoreCase: true));
    }

    [Fact]
    public void LinuxProcScanner_FindsTruncatedCommAndDeletedOrphans_SkipsUserInstall()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), $"nexus-proc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var procRoot = Path.Combine(root, "proc");
            var nexusDir = Path.Combine(root, "opt", "nexus", "openrgb");
            var userDir = Path.Combine(root, "usr", "local", "bin");
            var nexusConfig = Path.Combine(root, "var", "lib", "nexus", "openrgb-config");
            var userConfig = Path.Combine(root, "home", "alice", ".config", "OpenRGB");
            Directory.CreateDirectory(procRoot);
            Directory.CreateDirectory(nexusDir);
            Directory.CreateDirectory(userDir);
            Directory.CreateDirectory(nexusConfig);
            Directory.CreateDirectory(userConfig);

            var nexusExe = Path.Combine(nexusDir, "openrgb-headless");
            var userHeadlessExe = Path.Combine(userDir, "openrgb-headless");
            var userGuiExe = Path.Combine(userDir, "openrgb");
            File.WriteAllText(nexusExe, "");
            File.WriteAllText(userHeadlessExe, "");
            File.WriteAllText(userGuiExe, "");

            void AddFakeProc(int pid, string comm15, string exeTarget, params string[] argv)
            {
                var dir = Path.Combine(procRoot, pid.ToString());
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "comm"), comm15 + "\n");
                File.CreateSymbolicLink(Path.Combine(dir, "exe"), exeTarget);
                var cmdBytes = Encoding.UTF8.GetBytes(string.Join('\0', argv) + "\0");
                File.WriteAllBytes(Path.Combine(dir, "cmdline"), cmdBytes);
            }

            // PID 1001: Nexus orphan with Linux 15-char truncated comm ("openrgb-headles").
            AddFakeProc(1001, "openrgb-headles", nexusExe, nexusExe, "--server", "--config", nexusConfig);
            // PID 1002: Nexus orphan whose binary was replaced on disk (" (deleted)").
            AddFakeProc(1002, "openrgb-headles", nexusExe + " (deleted)", nexusExe, "--server", "--config", nexusConfig);
            // PID 1003: User's separate openrgb-headless install (must NOT be killed).
            AddFakeProc(1003, "openrgb-headles", userHeadlessExe, userHeadlessExe, "--server", "--config", userConfig);
            // PID 1004: User's standard OpenRGB install (must NOT be killed).
            AddFakeProc(1004, "openrgb", userGuiExe, userGuiExe, "--server");
            // PID 9999: Self PID (must never be killed).
            AddFakeProc(9999, "openrgb-headles", nexusExe, nexusExe, "--config", nexusConfig);

            var pids = OpenRgbOrphanCleanup.FindLinuxOrphanPids(procRoot, nexusExe, nexusConfig, selfPid: 9999);
            pids.Sort();
            Assert.Equal(new List<int> { 1001, 1002 }, pids);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ForeignPortHolder_IsReportedWhileAnotherProgramListens()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.True(OpenRgbProcessManager.LogForeignPortHolder(port));
        }
        finally
        {
            listener.Stop();
        }
        Assert.False(OpenRgbProcessManager.LogForeignPortHolder(port));
    }

    [Fact]
    public void ParseMacProcArgs2_ExtractsArgvIncludingConfigDir()
    {
        var ms = new MemoryStream();
        var argcBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(argcBuf, 4);
        ms.Write(argcBuf);
        ms.Write(Encoding.UTF8.GetBytes("/Applications/Nexus.app/Contents/Resources/openrgb/OpenRGB-headless\0\0\0"));
        ms.Write(Encoding.UTF8.GetBytes("OpenRGB-headless\0--server\0--config\0/Users/test/Library/Application Support/Nexus/openrgb-config\0"));
        ms.Write(Encoding.UTF8.GetBytes("HOME=/Users/test\0"));

        var args = OpenRgbOrphanCleanup.ParseMacProcArgs2(ms.ToArray());
        Assert.NotNull(args);
        Assert.Equal(4, args!.Count);
        Assert.Equal("/Users/test/Library/Application Support/Nexus/openrgb-config", OpenRgbOrphanCleanup.TryGetConfigArg(args));
    }

#if MACOS
    [Fact]
    public void MacCleanupOrphans_KillsNexusCaseSensitiveSymlinkedOrphan_PreservesUserSeparateInstall()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        // Verify KERN_PROCARGS2 live read works against our own process.
        var selfArgs = OpenRgbOrphanCleanup.TryReadMacProcessArgs(Environment.ProcessId);
        Assert.NotNull(selfArgs);
        Assert.NotEmpty(selfArgs!);

        var root = Path.Combine(Path.GetTempPath(), $"nexus-openrgb-mac-{Guid.NewGuid():N}");
        var resourcesOpenRgb = Path.Combine(root, "Nexus.app", "Contents", "Resources", "openrgb");
        var macOsDir = Path.Combine(root, "Nexus.app", "Contents", "MacOS");
        var userOpenRgbDir = Path.Combine(root, "UserOpenRGB");
        var nexusConfigDir = Path.Combine(root, "nexus-openrgb-config");
        Directory.CreateDirectory(resourcesOpenRgb);
        Directory.CreateDirectory(macOsDir);
        Directory.CreateDirectory(userOpenRgbDir);
        Directory.CreateDirectory(nexusConfigDir);

        // Mirror Nexus.app's real layout: Contents/MacOS/openrgb -> ../Resources/openrgb.
        Directory.CreateSymbolicLink(Path.Combine(macOsDir, "openrgb"), Path.Combine("..", "Resources", "openrgb"));

        var nexusBinary = Path.Combine(resourcesOpenRgb, "OpenRGB-headless");
        var expectedSymlinkPath = Path.Combine(macOsDir, "openrgb", "OpenRGB-headless");
        var userBinary = Path.Combine(userOpenRgbDir, "OpenRGB-headless");
        File.Copy("/bin/sleep", nexusBinary);
        File.Copy("/bin/sleep", userBinary);

        // Copying an Apple platform binary invalidates its platform signature under AMFI;
        // ad-hoc re-sign the copies so macOS allows both test processes to run.
        foreach (var bin in new[] { nexusBinary, userBinary })
        {
            using var sign = Process.Start(new ProcessStartInfo("/usr/bin/codesign", new[] { "--force", "-s", "-", bin })
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            Assert.NotNull(sign);
            Assert.True(sign!.WaitForExit(5000) && sign.ExitCode == 0, $"codesign failed for {bin}");
        }

        Process? nexusOrphan = null;
        Process? userProcess = null;
        try
        {
            nexusOrphan = Process.Start(new ProcessStartInfo(expectedSymlinkPath, "30")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            userProcess = Process.Start(new ProcessStartInfo(userBinary, "30")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Assert.NotNull(nexusOrphan);
            Assert.NotNull(userProcess);

            // Confirm both processes started and stayed alive before running cleanup.
            Assert.NotNull(OpenRgbOrphanCleanup.TryReadMacProcessArgs(nexusOrphan!.Id));
            Assert.NotNull(OpenRgbOrphanCleanup.TryReadMacProcessArgs(userProcess!.Id));
            Assert.False(nexusOrphan.HasExited, "nexusOrphan exited before cleanup ran.");
            Assert.False(userProcess.HasExited, "userProcess exited before cleanup ran.");

            // The legacy name-only lookup returns BOTH Nexus's binary and the user's
            // separate OpenRGB-headless process, which would have killed the user's install.
            var legacyLookup = Process.GetProcessesByName("openrgb-headless");
            try
            {
                Assert.Contains(legacyLookup, p => p.Id == nexusOrphan.Id);
                Assert.Contains(legacyLookup, p => p.Id == userProcess.Id);
            }
            finally
            {
                foreach (var p in legacyLookup) p.Dispose();
            }

            // Cleanup targeting Nexus's symlinked mixed-case path must kill ONLY nexusOrphan.
            OpenRgbProcessManager.CleanupOrphans(expectedSymlinkPath, nexusConfigDir);

            Assert.True(nexusOrphan.WaitForExit(3000), "macOS CleanupOrphans must kill Nexus's OpenRGB-headless orphan.");
            Assert.False(userProcess.HasExited, "CleanupOrphans must NEVER stop a user's separate OpenRGB-headless process.");
        }
        finally
        {
            try { if (nexusOrphan is { HasExited: false }) nexusOrphan.Kill(); } catch { }
            try { if (userProcess is { HasExited: false }) userProcess.Kill(); } catch { }
            nexusOrphan?.Dispose();
            userProcess?.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
#endif

#if WINDOWS
    [Fact]
    public void WindowsCleanupOrphans_KillsAnOrphanUsingNexusConfigFromAnotherFolder_PreservesUserConfig()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), $"nexus-openrgb-win-{Guid.NewGuid():N}");
        var otherFolder = Path.Combine(root, "old-copy");
        var nexusConfigDir = Path.Combine(root, "nexus-openrgb-config");
        var userConfigDir = Path.Combine(root, "user-openrgb-config");
        Directory.CreateDirectory(otherFolder);
        var stray = Path.Combine(otherFolder, "OpenRGB-headless.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), stray);

        // cmd runs the quoted command and "rem" swallows the trailing --config pair, so each stand-in idles with that config in its command line.
        Process Start(string configDir) => Process.Start(new ProcessStartInfo(stray, $"/c \"ping -n 30 127.0.0.1 >nul & rem\" --config \"{configDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        Process? nexusOrphan = null;
        Process? userProcess = null;
        try
        {
            nexusOrphan = Start(nexusConfigDir);
            userProcess = Start(userConfigDir);
            Assert.False(nexusOrphan.WaitForExit(500), "nexusOrphan exited before cleanup ran.");
            Assert.False(userProcess.HasExited, "userProcess exited before cleanup ran.");

            OpenRgbProcessManager.CleanupOrphans(Path.Combine(root, "install", "openrgb", "OpenRGB-headless.exe"), nexusConfigDir);

            Assert.True(nexusOrphan.WaitForExit(3000), "CleanupOrphans must stop an OpenRGB-headless that uses Nexus's config folder, wherever it runs from.");
            Assert.False(userProcess.HasExited, "CleanupOrphans must NEVER stop an OpenRGB-headless that uses another config folder.");
        }
        finally
        {
            foreach (var p in new[] { nexusOrphan, userProcess })
            {
                try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
                p?.Dispose();
            }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
#endif
}
