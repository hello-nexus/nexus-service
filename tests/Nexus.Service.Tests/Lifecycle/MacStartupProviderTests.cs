using System.Linq;
using System.Xml.Linq;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class MacStartupProviderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-mac-startup-" + Guid.NewGuid().ToString("N"));

    public MacStartupProviderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // The plist this provider wrote before the crash-only change.
    private const string LegacyPlist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key>
            <string>com.hellonexus.panel.service</string>
            <key>ProgramArguments</key>
            <array>
                <string>/Applications/Nexus.app/Contents/MacOS/Nexus</string>
                <string>--service</string>
            </array>
            <key>RunAtLoad</key>
            <true/>
            <key>KeepAlive</key>
            <true/>
            <key>StandardOutPath</key>
            <string>/tmp/out.log</string>
        </dict>
        </plist>
        """;

    private static XElement RootDict(string plist) => XDocument.Parse(plist).Root!.Element("dict")!;

    // plist dicts are flat key/value sibling pairs.
    private static XElement ValueOf(XElement dict, string key) =>
        dict.Elements("key").First(k => k.Value == key).NextNode is XElement v ? v : throw new InvalidOperationException(key);

    private static void AssertCrashOnlyKeepAlive(string plist)
    {
        var keepAlive = ValueOf(RootDict(plist), "KeepAlive");
        Assert.Equal("dict", keepAlive.Name.LocalName);
        Assert.Equal("SuccessfulExit", keepAlive.Element("key")!.Value);
        Assert.Equal("false", ((XElement)keepAlive.Element("key")!.NextNode!).Name.LocalName);
    }

    [Fact]
    public void Built_plist_relaunches_only_after_a_crash_and_still_runs_at_load()
    {
        var plist = MacStartupProvider.BuildPlist("/Applications/Nexus.app/Contents/MacOS/Nexus", "--service");

        AssertCrashOnlyKeepAlive(plist);
        Assert.Equal("true", ValueOf(RootDict(plist), "RunAtLoad").Name.LocalName);
        Assert.Equal(MacStartupProvider.PlistLabel, ValueOf(RootDict(plist), "Label").Value);
    }

    [Fact]
    public void Built_plist_restarts_after_five_seconds_like_the_windows_recovery_delay()
    {
        var plist = MacStartupProvider.BuildPlist("/Applications/Nexus.app/Contents/MacOS/Nexus", "--service");

        var throttle = ValueOf(RootDict(plist), "ThrottleInterval");
        Assert.Equal("integer", throttle.Name.LocalName);
        Assert.Equal("5", throttle.Value);
    }

    [Fact]
    public void Built_plist_escapes_the_executable_path()
    {
        var plist = MacStartupProvider.BuildPlist("/Apps/A&B <x>/Nexus", "");

        var args = ValueOf(RootDict(plist), "ProgramArguments").Elements("string").Select(e => e.Value).ToArray();
        Assert.Equal(new[] { "/Apps/A&B <x>/Nexus" }, args);
    }

    [Fact]
    public void Legacy_plist_is_rewritten_in_place_and_keeps_its_program_arguments()
    {
        var path = Path.Combine(_dir, "agent.plist");
        File.WriteAllText(path, LegacyPlist);

        Assert.True(MacStartupProvider.MigrateLegacyKeepAlive(path));

        var migrated = File.ReadAllText(path);
        AssertCrashOnlyKeepAlive(migrated);
        var dict = RootDict(migrated);
        Assert.Equal(
            new[] { "/Applications/Nexus.app/Contents/MacOS/Nexus", "--service" },
            ValueOf(dict, "ProgramArguments").Elements("string").Select(e => e.Value).ToArray());
        Assert.Equal("true", ValueOf(dict, "RunAtLoad").Name.LocalName);
        Assert.Equal("/tmp/out.log", ValueOf(dict, "StandardOutPath").Value);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Migration_runs_once_then_leaves_the_file_alone()
    {
        var path = Path.Combine(_dir, "agent.plist");
        File.WriteAllText(path, LegacyPlist);
        Assert.True(MacStartupProvider.MigrateLegacyKeepAlive(path));
        var once = File.ReadAllText(path);

        Assert.False(MacStartupProvider.MigrateLegacyKeepAlive(path));
        Assert.Equal(once, File.ReadAllText(path));
    }

    [Fact]
    public void A_freshly_built_plist_is_not_migrated()
    {
        var path = Path.Combine(_dir, "agent.plist");
        var plist = MacStartupProvider.BuildPlist("/Applications/Nexus.app/Contents/MacOS/Nexus", "--service");
        File.WriteAllText(path, plist);

        Assert.False(MacStartupProvider.MigrateLegacyKeepAlive(path));
        Assert.Equal(plist, File.ReadAllText(path));
    }

    [Fact]
    public void Missing_plist_is_not_created_by_the_migration()
    {
        var path = Path.Combine(_dir, "none.plist");

        Assert.False(MacStartupProvider.MigrateLegacyKeepAlive(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Legacy_plist_with_spaced_true_tag_is_migrated()
    {
        var path = Path.Combine(_dir, "agent.plist");
        var spaced = LegacyPlist.Replace("<key>KeepAlive</key>\n    <true/>", "<key>KeepAlive</key><true />");
        Assert.Contains("<true />", spaced);
        File.WriteAllText(path, spaced);

        Assert.True(MacStartupProvider.MigrateLegacyKeepAlive(path));
        AssertCrashOnlyKeepAlive(File.ReadAllText(path));
    }
}
