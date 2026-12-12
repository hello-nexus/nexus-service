using System.Diagnostics;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>The bridge's stop of the daemon: output frozen, the daemon asked to finish its writes under a drain budget below the kill deadline, and the child gone either way.</summary>
public class RgbBridgeGracefulStopTests : IDisposable
{
    private sealed class FakeController : IRgbController
    {
        public readonly List<string> Calls = new();
        public TimeSpan DrainBudget;
        public bool LastRelease;
        public bool HangReconnect;
        public bool HangRequest;
        public Func<GracefulExitRequest>? Answer;
        public Action? OnRequest;
        public Action? OnDisconnect;
        public Action? OnTryConnect;

        public bool Connected = true;
        public bool ConnectSucceeds = true;
        public bool IsConnected => Connected;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public async Task<GracefulExitRequest> RequestGracefulExitAsync(Func<TimeSpan> drainBudget, CancellationToken ct = default, bool release = false)
        {
            lock (Calls) { Calls.Add("request"); }
            LastRelease = release;
            DrainBudget = drainBudget();
            // Like the real controller, nothing can be sent without a session.
            if (!Connected)
            {
                return GracefulExitRequest.NotSent;
            }
            if (HangRequest)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            OnRequest?.Invoke();
            return Answer?.Invoke() ?? GracefulExitRequest.Drained;
        }

        public Task<bool> TryConnectAsync(CancellationToken ct = default)
        {
            lock (Calls) { Calls.Add("announcing-connect"); }
            OnTryConnect?.Invoke();
            return Task.FromResult(true);
        }

        public async Task<bool> ReconnectForExitAsync(CancellationToken ct = default)
        {
            lock (Calls) { Calls.Add("connect"); }
            if (HangReconnect)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            Connected = ConnectSucceeds;
            return ConnectSucceeds;
        }
        public Task DisconnectAsync()
        {
            OnDisconnect?.Invoke();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RgbDevice>>(Array.Empty<RgbDevice>());
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-bridge-graceful-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeController _controller = new();
    private readonly OpenRgbProcessManager _manager;
    private readonly RgbBridge _bridge;
    private Process? _child;
    private int _pid;

    public RgbBridgeGracefulStopTests()
    {
        Directory.CreateDirectory(_dir);
        _manager = new OpenRgbProcessManager(Path.Combine(_dir, "missing-openrgb"));
        _bridge = new RgbBridge(_manager, _controller, new LightingEngine(),
            new TestableConfigStore(Path.Combine(_dir, "settings.json")), new StubUsbEnumerator());
    }

    public void Dispose()
    {
        _bridge.Dispose();
        if (_pid != 0) { try { using var p = Process.GetProcessById(_pid); if (!p.HasExited) { p.Kill(entireProcessTree: true); } } catch { } }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void AdoptChild(bool honorsFlag, int exitCode = 0)
    {
        var flag = Path.Combine(_dir, "exit");
        var script = Path.Combine(_dir, "daemon.sh");
        File.WriteAllText(script, honorsFlag
            ? $"#!/bin/sh\nwhile [ ! -e '{flag}' ]; do sleep 0.02; done\nexit {exitCode}\n"
            : "#!/bin/sh\nwhile true; do sleep 0.05; done\n");
        _child = Process.Start(new ProcessStartInfo("/bin/sh", script) { UseShellExecute = false, CreateNoWindow = true })!;
        _pid = _child.Id;
        _manager.AdoptForTest(_child);
        _controller.OnRequest = () => File.WriteAllText(flag, "");
    }

    [NonWindowsFact]
    public async Task Stop_asks_the_daemon_with_a_drain_budget_below_the_kill_deadline()
    {
        AdoptChild(honorsFlag: true);
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.Exited, outcome);
        Assert.Equal(new[] { "request" }, _controller.Calls);
        Assert.True(_controller.DrainBudget > TimeSpan.Zero);
        Assert.True(_controller.DrainBudget < RgbBridge.DaemonExitDeadline, $"drain budget {_controller.DrainBudget} is not under the deadline");
        Assert.True(sw.Elapsed < RgbBridge.DaemonExitDeadline, $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task Stop_kills_a_daemon_that_never_exits_after_the_deadline()
    {
        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledAtDeadline, outcome);
        Assert.True(sw.Elapsed >= RgbBridge.DaemonExitDeadline - TimeSpan.FromMilliseconds(100), $"killed early after {sw.Elapsed}");
        Assert.True(sw.Elapsed < RgbBridge.DaemonExitDeadline + TimeSpan.FromSeconds(2), $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task Stop_kills_an_older_daemon_at_once()
    {
        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        _controller.Answer = () => GracefulExitRequest.Unsupported;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledUnsupported, outcome);
        Assert.True(sw.Elapsed < RgbBridge.DaemonExitDeadline, $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task Stop_reconnects_a_dropped_session_so_the_request_can_be_sent()
    {
        AdoptChild(honorsFlag: true);
        _controller.Connected = false;

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.Exited, outcome);
        Assert.Equal(new[] { "connect", "request" }, _controller.Calls);
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task Stop_kills_when_the_session_cannot_be_restored()
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;
        _controller.ConnectSucceeds = false;

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledNotSent, outcome);
        Assert.Equal(new[] { "connect", "request" }, _controller.Calls);
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task A_hanging_reconnect_is_cut_short_so_a_wedged_daemon_is_killed_promptly()
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;
        _controller.HangReconnect = true;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledNotSent, outcome);
        Assert.True(sw.Elapsed < RgbBridge.ExitReconnectBound + TimeSpan.FromSeconds(1.5), $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task A_forced_stop_for_a_wedged_daemon_neither_reconnects_nor_asks()
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;

        var outcome = await _bridge.StopDaemonAsync(graceful: false);

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledWithoutRequest, outcome);
        Assert.Empty(_controller.Calls);
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task A_caller_cap_shortens_the_kill_deadline()
    {
        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        var cap = TimeSpan.FromMilliseconds(400);
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopDaemonAsync(deadline: cap);

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledAtDeadline, outcome);
        Assert.True(sw.Elapsed < cap + TimeSpan.FromMilliseconds(1500), $"stop took {sw.Elapsed}");
        Assert.True(_controller.DrainBudget <= cap);
    }

    [NonWindowsFact]
    public async Task A_release_asked_for_before_a_forced_bounce_waits_for_the_next_graceful_one()
    {
        AdoptChild(honorsFlag: false);
        _bridge.RequestReleaseForTest();

        await _bridge.StopForBounceAsync("watchdog");

        Assert.False(_controller.LastRelease);
        Assert.True(_bridge.PendingReleaseForTest);
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));

        AdoptChild(honorsFlag: true);
        await _bridge.StopForBounceAsync("user-rescan");

        Assert.True(_controller.LastRelease);
        Assert.False(_bridge.PendingReleaseForTest);
    }

    [NonWindowsFact]
    public async Task A_release_is_kept_when_the_request_could_not_be_sent()
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;
        _controller.ConnectSucceeds = false;
        _bridge.RequestReleaseForTest();

        await _bridge.StopForBounceAsync("detector-exclusions");

        Assert.True(_bridge.PendingReleaseForTest);
    }

    [NonWindowsTheory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task A_release_the_daemon_reports_incomplete_stays_pending(int exitCode)
    {
        AdoptChild(honorsFlag: true, exitCode: exitCode);
        _bridge.RequestReleaseForTest();

        await _bridge.StopForBounceAsync("detector-exclusions");

        Assert.True(_controller.LastRelease);
        Assert.True(_bridge.PendingReleaseForTest);
    }

    [NonWindowsFact]
    public async Task A_release_whose_daemon_was_killed_at_the_deadline_stays_pending()
    {
        AdoptChild(honorsFlag: false);
        _bridge.RequestReleaseForTest();

        await _bridge.StopForBounceAsync("detector-exclusions");

        Assert.True(_controller.LastRelease);
        Assert.True(_bridge.PendingReleaseForTest);
    }

    [NonWindowsFact]
    public async Task A_bounce_without_a_pending_release_asks_for_none()
    {
        AdoptChild(honorsFlag: true);

        await _bridge.StopForBounceAsync("topology");

        Assert.False(_controller.LastRelease);
    }

    [NonWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_release_flag_reaches_the_request_only_when_asked_for(bool release)
    {
        AdoptChild(honorsFlag: true);

        await _bridge.StopDaemonAsync(release: release);

        Assert.Equal(release, _controller.LastRelease);
    }

    [Fact]
    public async Task Stop_with_no_daemon_does_not_touch_the_controller()
    {
        var outcome = await _bridge.StopDaemonAsync();

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.NotRunning, outcome);
        Assert.Empty(_controller.Calls);
    }

    [NonWindowsFact]
    public async Task System_resume_sends_drain_only_exit_request_and_responsive_daemon_exits_gracefully()
    {
        AdoptChild(honorsFlag: true);
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopForBounceAsync("system-resume");

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.Exited, outcome);
        Assert.Equal(new[] { "request" }, _controller.Calls);
        Assert.False(_controller.LastRelease);
        Assert.True(_controller.DrainBudget > TimeSpan.Zero);
        Assert.True(_controller.DrainBudget < RgbBridge.ResumeExitDeadline, $"drain budget {_controller.DrainBudget} is not under resume deadline");
        Assert.True(sw.Elapsed < RgbBridge.ResumeExitDeadline, $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task System_resume_keeps_release_false_even_with_a_pending_release()
    {
        AdoptChild(honorsFlag: true);
        _bridge.RequestReleaseForTest();

        var outcome = await _bridge.StopForBounceAsync("system-resume");

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.Exited, outcome);
        Assert.Equal(new[] { "request" }, _controller.Calls);
        Assert.False(_controller.LastRelease);
        Assert.True(_bridge.PendingReleaseForTest);
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task System_resume_kills_wedged_daemon_that_never_answers_exit_request_within_resume_deadline()
    {
        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        _controller.HangRequest = true;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopForBounceAsync("system-resume");

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledNotSent, outcome);
        Assert.Equal(new[] { "request" }, _controller.Calls);
        Assert.False(_controller.LastRelease);
        Assert.True(_controller.DrainBudget > TimeSpan.Zero && _controller.DrainBudget < RgbBridge.ResumeExitDeadline);
        Assert.True(sw.Elapsed >= RgbBridge.ResumeExitDeadline - TimeSpan.FromMilliseconds(100), $"killed early after {sw.Elapsed}");
        Assert.True(sw.Elapsed < RgbBridge.ResumeExitDeadline + TimeSpan.FromSeconds(2), $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task System_resume_kills_wedged_daemon_that_never_exits_after_request_within_resume_deadline()
    {
        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopForBounceAsync("system-resume");

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledAtDeadline, outcome);
        Assert.False(_controller.LastRelease);
        Assert.True(sw.Elapsed >= RgbBridge.ResumeExitDeadline - TimeSpan.FromMilliseconds(100), $"killed early after {sw.Elapsed}");
        Assert.True(sw.Elapsed < RgbBridge.ResumeExitDeadline + TimeSpan.FromSeconds(2), $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task System_resume_kills_daemon_promptly_when_sdk_is_unreachable()
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;
        _controller.ConnectSucceeds = false;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopForBounceAsync("system-resume");

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledNotSent, outcome);
        Assert.Equal(new[] { "connect", "request" }, _controller.Calls);
        Assert.False(_controller.LastRelease);
        Assert.True(sw.Elapsed < RgbBridge.ResumeExitDeadline, $"stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }

    [NonWindowsFact]
    public async Task System_resume_bounce_kills_wedged_daemon_and_continues_recovery()
    {
        var initialConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.Connected = false;
        _controller.OnTryConnect = () =>
        {
            _controller.Connected = true;
            initialConnected.TrySetResult();
        };
        _bridge.DaemonUptimeProbe = () => TimeSpan.FromSeconds(1);

        _bridge.Activate();
        await _bridge.PendingStart;
        await initialConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        AdoptChild(honorsFlag: false);
        _controller.OnRequest = null;
        _controller.HangRequest = true;
        _controller.OnDisconnect = () => _controller.Connected = false;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.OnTryConnect = () =>
        {
            _controller.Connected = true;
            reconnected.TrySetResult();
        };

        var sw = Stopwatch.StartNew();
        _bridge.OnSystemResume();

        await reconnected.Task.WaitAsync(RgbBridge.ResumeExitDeadline + TimeSpan.FromSeconds(4));

        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
        Assert.False(_controller.LastRelease);
        Assert.True(_controller.DrainBudget > TimeSpan.Zero && _controller.DrainBudget < RgbBridge.ResumeExitDeadline);
        Assert.Equal(1, _bridge.BounceCount);
        Assert.True(sw.Elapsed >= RgbBridge.ResumeExitDeadline - TimeSpan.FromMilliseconds(100), $"recovered early after {sw.Elapsed}");
        lock (_controller.Calls)
        {
            Assert.Contains("request", _controller.Calls);
            Assert.Contains("announcing-connect", _controller.Calls);
        }
    }

    [NonWindowsTheory]
    [InlineData("watchdog")]
    [InlineData("settle-stall")]
    [InlineData("lhm-stall")]
    public async Task Forced_bounce_reasons_still_kill_immediately_without_request(string reason)
    {
        AdoptChild(honorsFlag: false);
        _controller.Connected = false;
        var sw = Stopwatch.StartNew();

        var outcome = await _bridge.StopForBounceAsync(reason);

        Assert.Equal(OpenRgbProcessManager.GracefulStopOutcome.KilledWithoutRequest, outcome);
        Assert.Empty(_controller.Calls);
        Assert.True(sw.Elapsed < RgbBridge.ResumeExitDeadline, $"forced stop took {sw.Elapsed}");
        Assert.True(OpenRgbGracefulStopTests.IsGone(_pid));
    }
}
