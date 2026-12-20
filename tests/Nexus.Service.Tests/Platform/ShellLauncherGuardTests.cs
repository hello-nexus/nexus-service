using System.Diagnostics;
using System.Text.RegularExpressions;
using Nexus.Service.Platform;

namespace Nexus.Service.Tests.Platform;

public class ShellLauncherGuardTests
{
    private const string ProbeUrl = "https://" + NoRealShellLaunchConfig.GuardProbeHost + "/";

    [Fact]
    public void Real_launcher_refuses_and_reports_in_the_test_host()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ShellLauncher.Default.Start(new ProcessStartInfo(ProbeUrl) { UseShellExecute = true }));
        Assert.NotNull(NoRealShellLaunchConfig.TakeAttempt(a => a.Contains(ProbeUrl, StringComparison.Ordinal)));
    }

    [Fact]
    public void ShellExecutor_desktop_opener_is_reported_even_though_it_swallows_the_exception()
    {
        Assert.Equal(-1, ShellExecutor.RunExit("open", 1000, ProbeUrl));
        Assert.NotNull(NoRealShellLaunchConfig.TakeAttempt(a => a.Contains(ProbeUrl, StringComparison.Ordinal)));
    }

    private static readonly Regex LaunchMarker = new(
        """UseShellExecute\s*=\s*true|"(open|/usr/bin/open|xdg-open|explorer\.exe|gio)"|--app=|shell:appsFolder""");
    private static readonly Regex BareStart = new("""(?<![\w.])(System\.Diagnostics\.)?Process\.Start\(""");

    // A desktop launch that bypasses ShellLauncher cannot be blocked in tests; the scan follows a psi variable back to its declaration (plus the lines just above it, where a session wrap names xdg-open).
    [Fact]
    public void Src_has_no_desktop_launch_outside_ShellLauncher()
    {
        var src = SrcDir();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match call in BareStart.Matches(text))
            {
                var rest = text[(call.Index + call.Length)..];
                var variable = Regex.Match(rest, """^\s*(\w+)\s*\)""");
                string launch;
                if (variable.Success)
                {
                    var decl = Regex.Matches(text[..call.Index], $"""\b{variable.Groups[1].Value}\s*=\s*new\b""");
                    var from = decl.Count == 0 ? call.Index : Math.Max(0, text.LastIndexOf('\n', Math.Max(0, decl[^1].Index - 300)));
                    launch = text[from..call.Index];
                }
                else
                {
                    var end = rest.IndexOf(';');
                    launch = end < 0 ? rest : rest[..end];
                }
                if (LaunchMarker.IsMatch(launch))
                {
                    offenders.Add($"{Path.GetRelativePath(src, file)}:{text[..call.Index].Count(c => c == '\n') + 1}");
                }
            }
        }
        Assert.Empty(offenders);
    }

    private static string SrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Platform", "ShellLauncher.cs")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src");
    }
}
