using Nexus.Service.Diagnostics;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics;

public class QSeriesLogcatExcerptTests
{
    [Fact]
    public void FilterLogcat_KeepsRelevantTagsAndDropsNoise()
    {
        var raw = string.Join("\n",
            "11-28 I/chromium( 1): [INFO:CONSOLE(3)] \"boom\"",
            "11-28 E/ReactNativeJS( 1): TypeError x",
            "11-28 E/AndroidRuntime( 1): FATAL EXCEPTION: main",
            "11-28 I/ActivityManager( 1): Start proc com.hellonexus.qshell",
            "11-28 I/WifiService( 1): scanning",
            "11-28 D/SurfaceFlinger( 1): vsync");
        var lines = QSeriesLogcatExcerpt.FilterLogcat(raw).Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("Wifi") || l.Contains("SurfaceFlinger"));
    }

    [Theory]
    [InlineData("I/chromium: GET http://127.0.0.1:9400/panel?token=abc123&x=1", "token=<redacted>&x=1", "abc123")]
    [InlineData("I/chromium: ws://h/ws?a=1&token=XYZ789", "token=<redacted>", "XYZ789")]
    public void FilterLogcat_RedactsTokenQueryValues(string line, string expected, string secret)
    {
        var result = QSeriesLogcatExcerpt.FilterLogcat(line);
        Assert.Contains(expected, result);
        Assert.DoesNotContain(secret, result);
    }

    [Theory]
    [InlineData("I/chromium: user bob@example.com signed in")]
    [InlineData("I/qshell: account manager sync")]
    [InlineData("I/chromium: Authorization: Bearer abcdef")]
    [InlineData("I/chromium: token expired")]
    public void FilterLogcat_DropsAccountAndCredentialLines(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public void FilterLogcat_CapsSizeKeepingNewestLines()
    {
        var raw = string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"I/chromium: line{i:D4} " + new string('x', 90)));
        var result = QSeriesLogcatExcerpt.FilterLogcat(raw, 10_000);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result) <= 10_000);
        Assert.Contains("line0999", result);
        Assert.DoesNotContain("line0000", result);
    }

    [Fact]
    public void FilterPackageDump_KeepsOnlyVersionFields()
    {
        var raw = "Packages:\n  versionCode=12 minSdk=1\n  versionName=1.2.3\n  lastUpdateTime=2026-11-01\n  userId=10\n";
        var result = QSeriesLogcatExcerpt.FilterPackageDump(raw);
        Assert.Equal(3, result.Split('\n').Length);
        Assert.DoesNotContain("userId", result);
    }

    [Fact]
    public void Compose_NotesFailedSectionsAndEntryNameIsSafe()
    {
        var text = QSeriesLogcatExcerpt.Compose("S1", new (string, string?, string?)[] { ("logcat", null, "timed out"), ("x", "ok", null) });
        Assert.Contains("skipped: timed out", text);
        Assert.Contains("ok", text);
        Assert.Equal("diagnostics/qseries-a_b-logcat.txt", QSeriesLogcatExcerpt.EntryName("a/b"));
    }

    [Fact]
    public void Build_WritesQSeriesLogcatEntry()
    {
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            QSeriesLogcats = new[] { ("SER1", "hello") },
        });
        using var zip = new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("diagnostics/qseries-SER1-logcat.txt"));
    }
}
