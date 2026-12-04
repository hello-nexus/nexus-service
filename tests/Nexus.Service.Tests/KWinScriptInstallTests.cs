using System;
using System.IO;
using System.Linq;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests;

public class KWinScriptInstallTests
{
    [Fact]
    public void PackageDir_RootDaemon_UsesSystemRootAndIgnoresHome()
    {
        var dir = KWinScriptInstall.PackageDir("nexus-focus", "/var/lib/nexus", "/home/u");
        Assert.Equal(Path.Combine("/var/lib/nexus", "kwin-scripts", "nexus-focus"), dir);
    }

    [Fact]
    public void PackageDir_NonRoot_UsesUserKWinScriptsDir()
    {
        var dir = KWinScriptInstall.PackageDir("nexus-focus", null, "/home/u");
        Assert.Equal(Path.Combine("/home/u", ".local", "share", "kwin", "scripts", "nexus-focus"), dir);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void PackageDir_NonRootWithoutHome_IsNull(string? home)
        => Assert.Null(KWinScriptInstall.PackageDir("nexus-focus", null, home));

    [Fact]
    public void LegacyUserPackageDir_MatchesTheOldRootWritePath()
        => Assert.Equal("/home/u/.local/share/kwin/scripts/nexus-panel-y70",
            KWinScriptInstall.LegacyUserPackageDir("/home/u", "nexus-panel-y70").Replace('\\', '/'));

    [Fact]
    public void WritePackage_WritesMetadataAndMainAndNothingElseNearby()
    {
        var root = Directory.CreateTempSubdirectory("kwin-install").FullName;
        try
        {
            var pkg = Path.Combine(root, "kwin-scripts", "nexus-focus");
            var main = KWinScriptInstall.WritePackage(pkg, "{\"a\":1}", "var x;");
            Assert.Equal(Path.Combine(pkg, "contents", "code", "main.js"), main);
            Assert.Equal("var x;", File.ReadAllText(main));
            Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(pkg, "metadata.json")));
            Assert.False(File.Exists(main + ".tmp"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WritePackage_DoesNotTouchAUserHomeSymlinkTree()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("kwin-install").FullName;
        try
        {
            var victim = Path.Combine(root, "victim");
            Directory.CreateDirectory(victim);
            var legacyCode = Path.Combine(root, "home", ".local", "share", "kwin", "scripts", "nexus-focus", "contents", "code");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyCode)!);
            Directory.CreateSymbolicLink(legacyCode, victim);

            KWinScriptInstall.WritePackage(Path.Combine(root, "state", "kwin-scripts", "nexus-focus"), "{}", "var x;");

            Assert.Empty(Directory.GetFileSystemEntries(victim));
            Assert.Equal(victim, new DirectoryInfo(legacyCode).LinkTarget);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WritePackage_ReplacesAnExistingPackage()
    {
        var root = Directory.CreateTempSubdirectory("kwin-install").FullName;
        try
        {
            var pkg = Path.Combine(root, "p");
            KWinScriptInstall.WritePackage(pkg, "{}", "old");
            var main = KWinScriptInstall.WritePackage(pkg, "{}", "new");
            Assert.Equal("new", File.ReadAllText(main));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WritePackage_FilesAreWorldReadableForKWin()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("kwin-install").FullName;
        try
        {
            var pkg = Path.Combine(root, "p");
            var main = KWinScriptInstall.WritePackage(pkg, "{}", "x");
            Assert.True(File.GetUnixFileMode(main).HasFlag(UnixFileMode.OtherRead));
            Assert.True(File.GetUnixFileMode(Path.GetDirectoryName(main)!).HasFlag(UnixFileMode.OtherExecute));
        }
        finally { Directory.Delete(root, true); }
    }
}

public class KWinLegacyRepairTests
{
    [Theory]
    [InlineData((ushort)0x81A4, "Regular")]
    [InlineData((ushort)0x41ED, "Directory")]
    [InlineData((ushort)0xA1FF, "Other")]
    [InlineData((ushort)0x2180, "Other")]
    public void Classify_ReadsTheFileTypeBits(ushort mode, string expected)
        => Assert.Equal(expected, KWinLegacyRepair.Classify(mode).ToString());

    [Theory]
    [InlineData("Missing", "Skip")]
    [InlineData("Regular", "Unlink")]
    [InlineData("Directory", "Abort")]
    [InlineData("Other", "Abort")]
    public void StepForFile_DeletesOnlyRegularFiles(string kind, string expected)
        => Assert.Equal(expected, KWinLegacyRepair.StepForFile(Enum.Parse<KWinLegacyRepair.EntryKind>(kind)).ToString());

    [Theory]
    [InlineData(0u, true)]
    [InlineData(1000u, false)]
    public void NeedsChown_OnlyForRootOwned(uint owner, bool expected)
        => Assert.Equal(expected, KWinLegacyRepair.NeedsChown(owner));

    [Fact]
    public void OnlyKwinAndScriptsAreHandedBack()
    {
        Assert.Equal(new[] { ".local", "share", "kwin", "scripts" }, KWinLegacyRepair.HomeComponents);
        var handed = new System.Collections.Generic.List<string>();
        for (var i = 0; i < KWinLegacyRepair.HomeComponents.Length; i++)
            if (KWinLegacyRepair.IsUserDirComponent(i))
                handed.Add(KWinLegacyRepair.HomeComponents[i]);
        Assert.Equal(new[] { "kwin", "scripts" }, handed);
    }

    [Fact]
    public void LegacyRemoveCommand_DropsToTheSessionUserAndNamesOneTarget()
    {
        var (file, args) = KWinScriptInstall.LegacyRemoveCommand(1000, 1001, "/home/u", "nexus-focus");
        Assert.Equal("setpriv", file);
        Assert.Equal(
            new[] { "--reuid", "1000", "--regid", "1001", "--init-groups", "--", "rm", "-rf", "--",
                "/home/u/.local/share/kwin/scripts/nexus-focus" },
            args.Select(a => a.Replace('\\', '/')).ToArray());
    }
}
