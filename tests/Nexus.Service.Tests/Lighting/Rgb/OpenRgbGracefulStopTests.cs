using System.Diagnostics;
using Nexus.Service.Lighting.Rgb;
using static Nexus.Service.Lighting.Rgb.OpenRgbProcessManager;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>The stop sequence against real child processes standing in for the daemon: an honored request ends the child by itself, anything else ends it by the deadline's kill.</summary>
public class OpenRgbGracefulStopTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-graceful-stop-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> _spawned = new();

    public OpenRgbGracefulStopTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var p in _spawned)
        {
            try { if (!p.HasExited) { p.Kill(entireProcessTree: true); } } catch { }
            p.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>The manager disposes its process object when it stops, so liveness is asked of the OS by pid.</summary>
    internal static bool IsGone(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private string _kill = "works";

    private string ExitFlag => Path.Combine(_dir, "exit");

    /// <summary>A child that runs until the flag file appears, then exits 0 (an honoring daemon), or forever (one that ignores the request).</summary>
    private (OpenRgbProcessManager Manager, int Pid) Spawn(bool honorsFlag, int exitCode = 0)
    {
        var script = Path.Combine(_dir, "daemon.sh");
        File.WriteAllText(script, honorsFlag
            ? $"#!/bin/sh\nwhile [ ! -e '{ExitFlag}' ]; do sleep 0.02; done\nexit {exitCode}\n"
            : "#!/bin/sh\nwhile true; do sleep 0.05; done\n");
        var child = Process.Start(new ProcessStartInfo("/bin/sh", script) { UseShellExecute = false, CreateNoWindow = true })!;
        _spawned.Add(child);
        var manager = new OpenRgbProcessManager(Path.Combine(_dir, "unused"))
        {
            KillDaemon = p =>
            {
                if (_kill != "ignored" && _kill != "refused") { p.Kill(entireProcessTree: true); }
                if (_kill is "refused" or "throws after killing") { throw new System.ComponentModel.Win32Exception(5); }
            },
        };
        manager.AdoptForTest(child);
        return (manager, child.Id);
    }

    [NonWindowsFact]
    public async Task An_honored_request_lets_the_daemon_exit_by_itself_well_inside_the_deadline()
    {
        var (manager, pid) = Spawn(honorsFlag: true);
        var sw = Stopwatch.StartNew();

        var outcome = await manager.StopGracefulAsync(_ =>
        {
            File.WriteAllText(ExitFlag, "");
            return Task.FromResult(GracefulExitRequest.Drained);
        }, Deadline);

        Assert.Equal(GracefulStopOutcome.Exited, outcome);
        Assert.True(sw.Elapsed < Deadline, $"stop took {sw.Elapsed}");
        Assert.True(IsGone(pid));
    }

    [NonWindowsTheory]
    [InlineData(0, false, GracefulStopOutcome.Exited)]
    [InlineData(3, true, GracefulStopOutcome.Exited)]
    [InlineData(4, true, GracefulStopOutcome.ExitedReleaseIncomplete)]
    [InlineData(5, true, GracefulStopOutcome.ExitedReleaseIncomplete)]
    [InlineData(4, false, GracefulStopOutcome.ExitedReleaseIncomplete)]
    [InlineData(5, false, GracefulStopOutcome.ExitedReleaseIncomplete)]
    public async Task An_exit_code_reporting_an_unfinished_release_is_reported_on_both_full_and_drain_exits(int exitCode, bool release, GracefulStopOutcome expected)
    {
        var (manager, _) = Spawn(honorsFlag: true, exitCode: exitCode);

        var outcome = await manager.StopGracefulAsync(_ =>
        {
            File.WriteAllText(ExitFlag, "");
            return Task.FromResult(GracefulExitRequest.Drained);
        }, Deadline, release);

        Assert.Equal(expected, outcome);
    }

    [NonWindowsFact]
    public async Task A_daemon_that_ignores_the_request_is_killed_at_the_deadline()
    {
        var (manager, pid) = Spawn(honorsFlag: false);
        var deadline = TimeSpan.FromMilliseconds(600);
        var sw = Stopwatch.StartNew();

        var outcome = await manager.StopGracefulAsync(_ => Task.FromResult(GracefulExitRequest.Exiting), deadline);

        Assert.Equal(GracefulStopOutcome.KilledAtDeadline, outcome);
        Assert.True(sw.Elapsed >= deadline - TimeSpan.FromMilliseconds(50), $"killed early after {sw.Elapsed}");
        Assert.True(sw.Elapsed < deadline + Slack, $"stop took {sw.Elapsed}");
        Assert.True(IsGone(pid));
    }

    [NonWindowsFact]
    public async Task A_kill_that_throws_but_ends_the_daemon_confirms_the_exit()
    {
        var (manager, pid) = Spawn(honorsFlag: false);
        _kill = "throws after killing";

        await manager.StopGracefulAsync(_ => Task.FromResult(GracefulExitRequest.Exiting), TimeSpan.FromMilliseconds(300));

        Assert.True(manager.ExitConfirmed);
        Assert.True(IsGone(pid));
    }

    [NonWindowsTheory]
    [InlineData("refused")]
    [InlineData("ignored")]
    public async Task A_daemon_that_could_not_be_killed_leaves_the_exit_unconfirmed_until_it_is_gone(string kill)
    {
        var (manager, pid) = Spawn(honorsFlag: false);
        _kill = kill;

        await manager.StopGracefulAsync(_ => Task.FromResult(GracefulExitRequest.Exiting), TimeSpan.FromMilliseconds(300));

        Assert.False(IsGone(pid));
        Assert.False(manager.ExitConfirmed);

        using (var daemon = Process.GetProcessById(pid))
        {
            daemon.Kill();
            daemon.WaitForExit();
        }
        Assert.True(manager.ExitConfirmed);
    }

    [NonWindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_daemon_confirms_its_exit(bool honorsRequest)
    {
        var (manager, pid) = Spawn(honorsFlag: honorsRequest);

        await manager.StopGracefulAsync(_ =>
        {
            File.WriteAllText(ExitFlag, "");
            return Task.FromResult(GracefulExitRequest.Exiting);
        }, TimeSpan.FromMilliseconds(600));

        Assert.True(IsGone(pid));
        Assert.True(manager.ExitConfirmed);
    }

    [NonWindowsFact]
    public async Task An_old_daemon_without_the_request_is_killed_at_once()
    {
        var (manager, pid) = Spawn(honorsFlag: false);
        var sw = Stopwatch.StartNew();

        var outcome = await manager.StopGracefulAsync(_ => Task.FromResult(GracefulExitRequest.Unsupported), Deadline);

        Assert.Equal(GracefulStopOutcome.KilledUnsupported, outcome);
        Assert.True(sw.Elapsed < Deadline, $"stop took {sw.Elapsed}");
        Assert.True(IsGone(pid));
    }

    [NonWindowsFact]
    public async Task A_request_that_never_returns_is_cut_by_the_deadline_and_the_daemon_killed()
    {
        var (manager, pid) = Spawn(honorsFlag: false);
        var deadline = TimeSpan.FromMilliseconds(600);
        var sw = Stopwatch.StartNew();

        var outcome = await manager.StopGracefulAsync(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return GracefulExitRequest.Drained;
        }, deadline);

        Assert.Equal(GracefulStopOutcome.KilledNotSent, outcome);
        Assert.True(sw.Elapsed < deadline + Slack, $"stop took {sw.Elapsed}");
        Assert.True(IsGone(pid));
    }

    [NonWindowsFact]
    public async Task A_request_that_throws_still_ends_in_the_kill()
    {
        var (manager, pid) = Spawn(honorsFlag: false);

        var outcome = await manager.StopGracefulAsync(_ => throw new IOException("socket gone"), Deadline);

        Assert.Equal(GracefulStopOutcome.KilledNotSent, outcome);
        Assert.True(IsGone(pid));
    }

    [NonWindowsFact]
    public async Task The_exit_is_not_mistaken_for_a_crash_to_respawn()
    {
        var (manager, _) = Spawn(honorsFlag: true);
        Assert.True(manager.RespawnArmed);

        await manager.StopGracefulAsync(_ =>
        {
            File.WriteAllText(ExitFlag, "");
            return Task.FromResult(GracefulExitRequest.Drained);
        }, Deadline);

        Assert.False(manager.RespawnArmed);
    }

    [NonWindowsFact]
    public async Task A_plain_stop_without_a_request_kills_at_once()
    {
        var (manager, pid) = Spawn(honorsFlag: false);

        var outcome = await manager.StopGracefulAsync(null, Deadline);

        Assert.Equal(GracefulStopOutcome.KilledWithoutRequest, outcome);
        Assert.True(IsGone(pid));
    }

    [Fact]
    public async Task Nothing_running_returns_at_once_without_asking_the_daemon()
    {
        var manager = new OpenRgbProcessManager(Path.Combine(_dir, "missing"));
        var asked = false;

        var outcome = await manager.StopGracefulAsync(_ =>
        {
            asked = true;
            return Task.FromResult(GracefulExitRequest.Drained);
        }, Deadline);

        Assert.Equal(GracefulStopOutcome.NotRunning, outcome);
        Assert.False(asked);
    }
}
