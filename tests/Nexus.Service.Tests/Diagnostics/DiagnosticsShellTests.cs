using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Tasks;
using Nexus.Service.Diagnostics;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics;

public class DiagnosticsShellTests
{
    [Fact]
    public void Run_KillsAChildThatWritesPastTheCap_AndReturnsTheCappedOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        var watch = Stopwatch.StartNew();

        // `yes` never exits on its own: only the cap can end the read before the timeout.
        var result = DiagnosticsShell.Run("yes", 30_000);

        Assert.NotEqual(-1, result.ExitCode);
        Assert.Equal(DiagnosticsShell.MaxOutputChars, result.Stdout.Length);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Run_ReturnsTheFullOutputOfAChildUnderTheCap()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = DiagnosticsShell.Run("sh", 10_000, "-c", "printf 'a\\nb'; printf err >&2");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("a\nb", result.Stdout);
        Assert.Equal("err", result.Stderr);
    }

    [Fact]
    public async Task Run_TimeoutKeepsThePartialOutput_AndLeavesNoUnobservedTask()
    {
        if (OperatingSystem.IsWindows()) return;
        var seen = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) => seen.Enqueue(e.Exception);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var result = await DiagnosticsShell.RunAsync("sh", 500, "-c", "while :; do echo x; sleep 0.01; done");

            Assert.Equal(-1, result.ExitCode);
            Assert.StartsWith("x\n", result.Stdout);
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.Empty(seen);
    }

    [Fact]
    public void Run_TimesOutASilentChild()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = DiagnosticsShell.Run("sleep", 200, "30");

        Assert.Equal(new ShellResult(-1, "", ""), result);
    }
}
