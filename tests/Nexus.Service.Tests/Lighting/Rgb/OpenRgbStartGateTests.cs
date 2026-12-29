using System.Diagnostics;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Platform;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class OpenRgbStartGateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-start-gate-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> _spawned = new();

    public OpenRgbStartGateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var p in _spawned)
        {
            try { if (!p.HasExited) { p.Kill(entireProcessTree: true); } } catch { }
            p.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Process SpawnDummyChild()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false, CreateNoWindow = true };
        var proc = Process.Start(psi)!;
        _spawned.Add(proc);
        return proc;
    }

    [Fact]
    public async Task Overlapping_Start_calls_serialize_and_second_does_not_sweep_or_respawn()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");

        using var inReclaim = new ManualResetEventSlim();
        using var releaseReclaim = new ManualResetEventSlim();

        var cleanupCalls = 0;
        var reclaimCalls = 0;
        var spawnCalls = 0;

        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => Interlocked.Increment(ref cleanupCalls),
            ReclaimBeforeSpawn: () =>
            {
                Interlocked.Increment(ref reclaimCalls);
                inReclaim.Set();
                Assert.True(releaseReclaim.Wait(TimeSpan.FromSeconds(5)));
            },
            Spawn: () =>
            {
                Interlocked.Increment(ref spawnCalls);
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy);

        var first = Task.Run(() => manager.Start());
        Assert.True(inReclaim.Wait(TimeSpan.FromSeconds(5)));

        // _lock must remain free while reclaim runs so Stop/Dispose/IsRunning do not stall.
        Assert.False(manager.IsRunning);

        var secondStarted = new ManualResetEventSlim();
        var second = Task.Run(() =>
        {
            secondStarted.Set();
            manager.Start();
        });
        Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(5)));

        // While the first Start holds _startGate in reclaim, the second must not sweep orphans.
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(50)));
        Assert.Equal(1, Volatile.Read(ref cleanupCalls));

        releaseReclaim.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref cleanupCalls));
        Assert.Equal(1, Volatile.Read(ref reclaimCalls));
        Assert.Equal(1, Volatile.Read(ref spawnCalls));
        Assert.True(manager.IsRunning);
    }

    [Fact]
    public async Task Stop_during_gated_Start_aborts_spawn_without_wedging_later_starts()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");

        using var inReclaim = new ManualResetEventSlim();
        using var releaseReclaim = new ManualResetEventSlim();

        var spawnCalls = 0;
        var gateReclaim = 1;

        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => { },
            ReclaimBeforeSpawn: () =>
            {
                if (Interlocked.Exchange(ref gateReclaim, 0) == 1)
                {
                    inReclaim.Set();
                    Assert.True(releaseReclaim.Wait(TimeSpan.FromSeconds(5)));
                }
            },
            Spawn: () =>
            {
                Interlocked.Increment(ref spawnCalls);
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy);

        var startTask = Task.Run(() => manager.Start());
        Assert.True(inReclaim.Wait(TimeSpan.FromSeconds(5)));

        // Stop must not block on _startGate, and must abort the in-flight Start before it spawns.
        manager.Stop();
        releaseReclaim.Set();
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, Volatile.Read(ref spawnCalls));
        Assert.False(manager.IsRunning);

        // A later Start with no intervening Stop proceeds normally.
        manager.Start();
        Assert.Equal(1, Volatile.Read(ref spawnCalls));
        Assert.True(manager.IsRunning);
    }

    [Fact]
    public async Task Stop_aborts_a_Start_queued_behind_another_Start()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");

        using var inReclaim = new ManualResetEventSlim();
        using var releaseReclaim = new ManualResetEventSlim();

        var spawnCalls = 0;
        var gateReclaim = 1;

        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => { },
            ReclaimBeforeSpawn: () =>
            {
                if (Interlocked.Exchange(ref gateReclaim, 0) == 1)
                {
                    inReclaim.Set();
                    Assert.True(releaseReclaim.Wait(TimeSpan.FromSeconds(5)));
                }
            },
            Spawn: () =>
            {
                Interlocked.Increment(ref spawnCalls);
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy);

        var first = Task.Run(() => manager.Start());
        Assert.True(inReclaim.Wait(TimeSpan.FromSeconds(5)));

        // The second Start queues on the start gate while the first is in reclaim.
        var second = Task.Run(() => manager.Start());
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(100)));

        // A Stop issued now covers both: neither Start may spawn the daemon afterwards.
        manager.Stop();
        releaseReclaim.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, Volatile.Read(ref spawnCalls));
        Assert.False(manager.IsRunning);
    }

    [Fact]
    public void Start_after_shutdown_latch_does_not_spawn()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");
        var spawnCalls = 0;
        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => { },
            ReclaimBeforeSpawn: () => { },
            Spawn: () =>
            {
                Interlocked.Increment(ref spawnCalls);
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy);
        manager.LatchShutdown();
        manager.Start();

        Assert.Equal(0, Volatile.Read(ref spawnCalls));
        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task Start_waits_for_active_smbus_kill_gate_before_reclaim_and_spawn()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");

        var gate = new SmbusKillGate();
        var events = new List<string>();
        var eventsLock = new object();
        void Record(string e) { lock (eventsLock) { events.Add(e); } }

        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => Record("cleanup"),
            ReclaimBeforeSpawn: () => Record("reclaim"),
            Spawn: () =>
            {
                Record("spawn");
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy)
        {
            KillGate = gate,
        };

        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.Blocking = () => blocking.TrySetResult();
        var scope = gate.Enter();
        var startTask = Task.Run(() => manager.Start());

        await blocking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (eventsLock)
        {
            Assert.Empty(events);
        }

        Record("kill-done");
        scope.Dispose();

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        lock (eventsLock)
        {
            Assert.Equal(new[] { "kill-done", "cleanup", "reclaim", "spawn" }, events);
        }
        Assert.True(manager.IsRunning);
    }

    [Fact]
    public void Start_with_idle_smbus_kill_gate_runs_cleanup_reclaim_spawn_in_order()
    {
        var fakeExe = Path.Combine(_dir, "openrgb-headless");
        File.WriteAllText(fakeExe, "");

        var gate = new SmbusKillGate();
        var events = new List<string>();
        var strategy = new OpenRgbProcessManager.StartStrategy(
            CleanupOrphans: () => events.Add("cleanup"),
            ReclaimBeforeSpawn: () => events.Add("reclaim"),
            Spawn: () =>
            {
                events.Add("spawn");
                return SpawnDummyChild();
            });

        using var manager = new OpenRgbProcessManager(fakeExe, store: null, gate: null, giveUpOnLoaderFailures: null, testStartStrategy: strategy)
        {
            KillGate = gate,
        };

        manager.Start();

        Assert.Equal(new[] { "cleanup", "reclaim", "spawn" }, events);
        Assert.True(manager.IsRunning);
    }
}
