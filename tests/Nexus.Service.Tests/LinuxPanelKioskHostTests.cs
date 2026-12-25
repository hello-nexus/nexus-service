using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;
using Xunit;

namespace Nexus.Service.Tests;

public class LinuxPanelKioskHostTests
{
    private static Dictionary<string, string> Running(params (string DisplayId, string DeviceId)[] entries)
    {
        var map = new Dictionary<string, string>();
        foreach (var (displayId, deviceId) in entries)
            map[displayId] = deviceId;
        return map;
    }

    [Fact]
    public void Diff_OpensDesiredNotRunning()
    {
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(
            Running(),
            new List<(string, string)> { ("DELA0B8-1", "dev1") });

        Assert.Empty(toClose);
        Assert.Equal(new[] { ("DELA0B8-1", "dev1") }, toOpen);
    }

    [Fact]
    public void Diff_ClosesRunningNotDesired()
    {
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(
            Running(("DELA0B8-1", "dev1")),
            new List<(string, string)>());

        Assert.Equal(new[] { "DELA0B8-1" }, toClose);
        Assert.Empty(toOpen);
    }

    [Fact]
    public void Diff_DeviceSwapClosesAndReopens()
    {
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(
            Running(("DELA0B8-1", "dev1")),
            new List<(string, string)> { ("DELA0B8-1", "dev2") });

        Assert.Equal(new[] { "DELA0B8-1" }, toClose);
        Assert.Equal(new[] { ("DELA0B8-1", "dev2") }, toOpen);
    }

    [Fact]
    public void Diff_UnchangedUntouched()
    {
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(
            Running(("DELA0B8-1", "dev1"), ("GSM5C1D-2", "dev2")),
            new List<(string, string)> { ("DELA0B8-1", "dev1"), ("GSM5C1D-2", "dev2") });

        Assert.Empty(toClose);
        Assert.Empty(toOpen);
    }

    [Fact]
    public void Diff_MixedAddRemoveKeep()
    {
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(
            Running(("keep", "dev1"), ("gone", "dev2")),
            new List<(string, string)> { ("keep", "dev1"), ("new", "dev3") });

        Assert.Equal(new[] { "gone" }, toClose);
        Assert.Equal(new[] { ("new", "dev3") }, toOpen);
    }

    // Snap confinement grants only non-hidden $HOME paths and the browser exits
    // on "Failed To Create Data Directory" anywhere else (bench-verified on
    // Ubuntu 24.04). Every segment below the home must therefore stay visible.
    [Fact]
    public void ProfileDir_PutsEverySegmentUnderHomeAndNoneHidden()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrEmpty(home), "test needs a resolvable home");

        var dir = LinuxPanelKioskHost.ProfileDir("dev1", flatpakApp: null);

        Assert.True(Path.IsPathRooted(dir));
        Assert.StartsWith(home + Path.DirectorySeparatorChar, dir);
        var segments = dir[(home.Length + 1)..].Split(Path.DirectorySeparatorChar);
        Assert.NotEmpty(segments);
        Assert.DoesNotContain(segments, s => s.StartsWith('.'));
    }

    // The root daemon adopts the session user's HOME after start, so a value
    // cached at type-init would send every kiosk profile to /root.
    [NonWindowsFact]
    public void ProfileDir_ReadsHomeAtCallTime()
    {
        var prev = Environment.GetEnvironmentVariable("HOME");
        Assert.False(string.IsNullOrEmpty(prev), "test needs HOME set");
        // Must exist: GetFolderPath verifies the directory and yields "" otherwise.
        var adopted = Directory.CreateTempSubdirectory("adopted-home").FullName;
        try
        {
            Environment.SetEnvironmentVariable("HOME", adopted);
            Assert.StartsWith(adopted + Path.DirectorySeparatorChar, LinuxPanelKioskHost.ProfileDir("dev1", flatpakApp: null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", prev);
            try { Directory.Delete(adopted, recursive: true); } catch { }
        }
    }

    // Flathub's Brave and Chrome get no --filesystem=home; a profile under ~/nexus-kiosk does not persist there.
    [Fact]
    public void ProfileDir_FlatpakChromiumLivesInTheAppsOwnDataDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appDir = Path.Combine(home, ".var", "app", "com.brave.Browser");

        Assert.StartsWith(appDir + Path.DirectorySeparatorChar,
            LinuxPanelKioskHost.ProfileDir("y70", "com.brave.Browser"));
    }

    [Fact]
    public void ProfileDir_IsPerDevice()
    {
        Assert.NotEqual(LinuxPanelKioskHost.ProfileDir("dev1", flatpakApp: null), LinuxPanelKioskHost.ProfileDir("dev2", flatpakApp: null));
    }

    // Ubuntu ships Chromium only as a snap with no /usr/bin symlink, so the
    // probe list must carry the snap path or FindChromium returns null there.
    [Fact]
    public void ChromiumFamily_ProbesSnapAfterNativePaths()
    {
        var family = LinuxBrowsers.ChromiumFamily();

        foreach (var native in new[] { "/usr/bin/chromium", "/usr/bin/brave-browser" })
        {
            var nativeIndex = Array.IndexOf(family, native);
            Assert.True(nativeIndex >= 0, $"{native} missing from the probe list");
            foreach (var snap in new[] { "/snap/bin/chromium", "/snap/bin/brave" })
            {
                var snapIndex = Array.IndexOf(family, snap);
                Assert.True(snapIndex >= 0, $"{snap} missing from the probe list");
                Assert.True(snapIndex > nativeIndex, $"{snap} must rank below {native}");
            }
        }
    }

    /// <summary>The Y70 slot self-registers: no device id in the URL, and the
    /// surface named, since the window first maps on the primary monitor.</summary>
    [Fact]
    public void KioskUrl_Y70SlotLoadsPanelRootAndMonitorsLoadTheirRecord()
    {
        Assert.Equal("http://localhost:9400/panel?surface=y70&token=t%20k",
            LinuxPanelKioskHost.KioskUrl(9400, LinuxPanelKioskHost.Y70Slot, "t k"));
        Assert.Equal("http://localhost:9400/panel/abc%2F1?token=tok",
            LinuxPanelKioskHost.KioskUrl(9400, "abc/1", "tok"));
    }

    [Fact]
    public void Diff_TreatsTheY70SlotLikeAnyOtherAssignment()
    {
        var running = new Dictionary<string, string>();
        var desired = new List<(string, string)> { (LinuxPanelKioskHost.Y70Slot, LinuxPanelKioskHost.Y70Slot) };
        var (toClose, toOpen) = LinuxPanelKioskHost.Diff(running, desired);
        Assert.Empty(toClose);
        Assert.Equal((LinuxPanelKioskHost.Y70Slot, LinuxPanelKioskHost.Y70Slot), Assert.Single(toOpen));

        running[LinuxPanelKioskHost.Y70Slot] = LinuxPanelKioskHost.Y70Slot;
        (toClose, toOpen) = LinuxPanelKioskHost.Diff(running, new List<(string, string)>());
        Assert.Equal(LinuxPanelKioskHost.Y70Slot, Assert.Single(toClose));
        Assert.Empty(toOpen);
    }

    // Same snap constraint as ProfileDir: Ubuntu's Firefox is a snap.
    [Fact]
    public void FirefoxProfileDir_PackageOrSnapStaysUnderHomeAndNoneHidden()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir = LinuxPanelKioskHost.FirefoxProfileDir("dev1", flatpakApp: null);

        Assert.StartsWith(home + Path.DirectorySeparatorChar, dir);
        Assert.DoesNotContain(dir[(home.Length + 1)..].Split(Path.DirectorySeparatorChar), s => s.StartsWith('.'));
        Assert.NotEqual(LinuxPanelKioskHost.ProfileDir("dev1", flatpakApp: null), dir);
    }

    // Flathub's Firefox gets no --filesystem=home; only its own ~/.var/app dir is visible inside the sandbox.
    [Fact]
    public void FirefoxProfileDir_FlatpakLivesInTheAppsOwnDataDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appDir = Path.Combine(home, ".var", "app", "org.mozilla.firefox");

        Assert.StartsWith(appDir + Path.DirectorySeparatorChar,
            LinuxPanelKioskHost.FirefoxProfileDir("y70", "org.mozilla.firefox"));
    }

    [Fact]
    public void FirefoxKioskArgs_Y70GetsTheClassTheKWinScriptMatches()
    {
        var args = LinuxPanelKioskHost.FirefoxKioskArgs("http://localhost:9400/panel?token=t", "/p", isY70: true);

        Assert.Equal(new[] { "--new-instance", "--profile", "/p" }, args.GetRange(0, 3));
        Assert.Contains($"--name={LinuxKWinPanelPlacement.PanelClass}", args);
        Assert.Contains($"--class={LinuxKWinPanelPlacement.PanelClass}", args);
        Assert.Equal("--kiosk", args[^2]);
        Assert.Equal("http://localhost:9400/panel?token=t", args[^1]);
    }

    // A promoted monitor's kiosk must not carry the Y70 class, or the script would move it onto the Y70.
    [Fact]
    public void FirefoxKioskArgs_MonitorKioskCarriesNoY70Class()
    {
        var args = LinuxPanelKioskHost.FirefoxKioskArgs("u", "/p", isY70: false);

        Assert.DoesNotContain(args, a => a.Contains(LinuxKWinPanelPlacement.PanelClass, StringComparison.Ordinal));
    }

    [Fact]
    public void ChromiumKioskArgs_Y70GetsTheClassTheKWinScriptAndHyprlandMatch()
    {
        var url = LinuxPanelKioskHost.KioskUrl(9400, "y70", "tok");
        var args = LinuxPanelKioskHost.ChromiumKioskArgs(url, "/p", "wayland", isY70: true, placeOnOutput: null);

        Assert.Contains($"--class={LinuxKWinPanelPlacement.PanelClass}", args);
        Assert.Contains("--ozone-platform=wayland", args);
        Assert.Contains("--app=http://localhost:9400/panel?surface=y70&token=tok", args);
        Assert.Contains("--user-data-dir=/p", args);
        Assert.True(args.IndexOf("--app=" + url) < args.IndexOf("--kiosk"));
    }

    [Fact]
    public void ChromiumKioskArgs_MonitorKioskCarriesNoY70Class()
    {
        var args = LinuxPanelKioskHost.ChromiumKioskArgs("u", "/p", null, isY70: false, placeOnOutput: a => a.Add("--window-position=0,0"));

        Assert.DoesNotContain(args, a => a.StartsWith("--class=", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.StartsWith("--ozone-platform", StringComparison.Ordinal));
        Assert.Contains("--window-position=0,0", args);
    }

    [Fact]
    public void PrepareFirefoxProfile_WritesUserJsVerbatimAndClearsTheStaleLock()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("ff-profile").FullName;
        try
        {
            var dir = Path.Combine(root, "nexus-kiosk", "firefox", "y70");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".parentlock"), "");
            File.CreateSymbolicLink(Path.Combine(dir, "lock"), "127.0.0.1:+4242");

            Assert.Equal(dir, LinuxPanelKioskHost.PrepareFirefoxProfile(dir));

            Assert.Equal(LinuxPanelKioskHost.FirefoxUserJs, File.ReadAllText(Path.Combine(dir, "user.js")));
            Assert.False(File.Exists(Path.Combine(dir, ".parentlock")));
            Assert.Null(new FileInfo(Path.Combine(dir, "lock")).LinkTarget);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // An orphaned kiosk still holds the profile: clearing its lock would start a second instance on it.
    [Fact]
    public void PrepareFirefoxProfile_KeepsTheLockWhileAProcessStillUsesTheProfile()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("ff-live").FullName;
        // "; :" stops sh exec-ing sleep in place, which would drop --profile from the argv.
        using var holder = System.Diagnostics.Process.Start("sh", new[] { "-c", "sleep 30; :", "sh", "--profile", dir })!;
        try
        {
            File.WriteAllText(Path.Combine(dir, ".parentlock"), "");

            LinuxPanelKioskHost.PrepareFirefoxProfile(dir);

            Assert.True(File.Exists(Path.Combine(dir, ".parentlock")));
            Assert.True(File.Exists(Path.Combine(dir, "user.js")));
        }
        finally
        {
            try { holder.Kill(); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void KWinScript_TargetsTheConnectorAndMatchesBothEngines()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");

        Assert.Contains("const TARGET_OUTPUT = \"DP-1\";", script);
        Assert.Contains($"const PANEL_CLASS = \"{LinuxKWinPanelPlacement.PanelClass}\";", script);
        Assert.Contains("const CHROMIUM_SUFFIX = \"-localhost__panel-Default\";", script);
        Assert.DoesNotContain("__", script.Replace("localhost__panel", "", StringComparison.Ordinal));
    }

    // Set for any window known to be the panel, also when no output matches.
    [Fact]
    public void KWinScript_KeepsThePanelOutOfTheTaskbarPagerAndSwitcher()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");
        // The last statement of the block that leaves every other window alone.
        var notOurs = script.IndexOf("return String(w.caption", StringComparison.Ordinal);
        var noOutput = script.IndexOf("if (!target) return", StringComparison.Ordinal);

        Assert.True(notOurs >= 0);
        foreach (var property in new[] { "skipTaskbar", "skipPager", "skipSwitcher" })
            Assert.InRange(script.IndexOf($"  w.{property} = true;", StringComparison.Ordinal), notOurs, noOutput);
    }

    // The connector lands inside a JS string literal.
    [Fact]
    public void KWinScript_StripsCharactersThatCouldEscapeTheLiteral()
    {
        Assert.Contains("const TARGET_OUTPUT = \"HDMI-A-1alert1\";",
            LinuxKWinPanelPlacement.Script("HDMI-A-1\";alert(1)//"));
        Assert.Contains("const TARGET_OUTPUT = \"\";", LinuxKWinPanelPlacement.Script(""));
    }

    [Fact]
    public void FlatpakAppId_RecognisesExportPathsOnly()
    {
        Assert.Equal("org.chromium.Chromium",
            LinuxBrowsers.FlatpakAppId("/home/u/.local/share/flatpak/exports/bin/org.chromium.Chromium"));
        Assert.Equal("com.brave.Browser",
            LinuxBrowsers.FlatpakAppId("/var/lib/flatpak/exports/bin/com.brave.Browser"));
        Assert.Null(LinuxBrowsers.FlatpakAppId("/usr/bin/chromium"));
        Assert.Null(LinuxBrowsers.FlatpakAppId("/snap/bin/chromium"));
    }

    [Theory]
    [InlineData("org.kde.KWin", "", ":1.42", true)]
    [InlineData("org.kde.KWin", ":1.5", ":1.42", true)]
    [InlineData("org.kde.KWin", ":1.5", "", false)]
    [InlineData("org.kde.Other", "", ":1.42", false)]
    public void KWinAppeared_OnlyWhenKWinGainsOwner(string name, string oldOwner, string newOwner, bool expected)
    {
        var w = new DBusWriter();
        w.WriteString(name);
        w.WriteString(oldOwner);
        w.WriteString(newOwner);
        Assert.Equal(expected, LinuxKWinPanelPlacement.KWinAppeared(w.ToArray()));
    }

    [Fact]
    public void KWinAppeared_MalformedBodyIsFalse()
    {
        Assert.False(LinuxKWinPanelPlacement.KWinAppeared(Array.Empty<byte>()));
    }

    [Theory]
    [InlineData(false, null, "DP-1", false, true)]
    [InlineData(true, "DP-1", "DP-1", false, false)]
    [InlineData(true, "DP-1", "DP-2", false, true)]
    [InlineData(true, "DP-1", "DP-1", true, true)]
    public void NeedsLoad_ReloadsOnFailureConnectorChangeOrForce(bool loaded, string? loadedConnector, string wanted, bool force, bool expected)
    {
        Assert.Equal(expected, LinuxKWinPanelPlacement.NeedsLoad(loaded, loadedConnector, wanted, force));
    }

    [Fact]
    public async System.Threading.Tasks.Task BusChangeGate_WakesWaiterAndNeverMissesEarlierChange()
    {
        var gate = new LinuxKWinPanelPlacement.BusChangeGate();
        var seen = gate.Version;
        gate.Signal(busChanged: true);
        Assert.True(gate.WaitAfterAsync(seen).IsCompletedSuccessfully);

        var current = gate.Version;
        var pending = gate.WaitAfterAsync(current);
        Assert.False(pending.IsCompleted);
        gate.Signal(busChanged: true);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void BusChangeGate_SpawnSignalWakesButKeepsGeneration()
    {
        var gate = new LinuxKWinPanelPlacement.BusChangeGate();
        var generation = gate.Generation;
        var seen = gate.Version;
        gate.Signal(busChanged: false);
        Assert.NotEqual(seen, gate.Version);
        Assert.Equal(generation, gate.Generation);
        gate.Signal(busChanged: true);
        Assert.NotEqual(generation, gate.Generation);
    }

    [Fact]
    public void ReadReport_ReturnsTheString_AndNullForAMalformedBody()
    {
        var w = new DBusWriter();
        w.WriteString("class=nexus-panel-y70 from=HDMI-A-1 target=DP-1");
        Assert.Equal("class=nexus-panel-y70 from=HDMI-A-1 target=DP-1", LinuxKWinPanelPlacement.ReadReport(w.ToArray()));
        Assert.Null(LinuxKWinPanelPlacement.ReadReport(Array.Empty<byte>()));
    }

    [Fact]
    public void Script_ReportsToTheServiceNameTheHostOwns()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");
        Assert.Contains("callDBus(\"org.nexus.PanelPlacement\", \"/PanelPlacement\", \"org.nexus.PanelPlacement\", \"Report\"", script);
        Assert.Contains("const TARGET_OUTPUT = \"DP-1\";", script);
    }

    [Fact]
    public void Metadata_ParsesAndIsEnabledByDefault_SoScriptingStartKeepsTheScriptLoaded()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(LinuxKWinPanelPlacement.MetadataJson);
        var plugin = doc.RootElement.GetProperty("KPlugin");
        Assert.True(plugin.GetProperty("EnabledByDefault").GetBoolean());
        Assert.Equal("nexus-panel-y70", plugin.GetProperty("Id").GetString());
    }

    [Fact]
    public void SanitizeReport_DropsControlCharactersAndCapsLength()
    {
        Assert.Equal("class=x from=A", LinuxKWinPanelPlacement.SanitizeReport("class=x\r\n from=A\u001b"));
        Assert.Equal(200, LinuxKWinPanelPlacement.SanitizeReport(new string('a', 5000)).Length);
        Assert.Equal("ab", LinuxKWinPanelPlacement.SanitizeReport("a\u202Eb\u200B"));
        var split = LinuxKWinPanelPlacement.SanitizeReport(new string('a', 199) + "\U0001F600");
        Assert.Equal(199, split.Length);
        Assert.False(char.IsHighSurrogate(split[^1]));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(7, true)]
    public void IsLoadedScriptId_RejectsKWinsFailureCode(int id, bool expected)
    {
        Assert.Equal(expected, LinuxKWinPanelPlacement.IsLoadedScriptId(id));
    }

    [Fact]
    public void Script_ReportsNoWindowTitleAndDedupesPerWindow()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");
        Assert.DoesNotContain("caption=", script);
        Assert.DoesNotContain("w.caption +", script);
        Assert.Contains("text !== last", script);
        Assert.Contains("\"unmatched \" + describe(w)", script);
    }
}
