using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;
using Xunit;
using static Nexus.Service.Platform.Linux.LinuxX11DesktopGate;

namespace Nexus.Service.Tests.Platform;

/// <summary>
/// When a kiosk may open after an X11 login. Runs on a fake clock that only the gate's
/// own delay and a slow look move, and never looks at the real desktop.
/// </summary>
[Collection("LinuxScreenInhibit")]
public class LinuxX11DesktopGateTests
{
    private static readonly Sample Greeter = new(true, "greeter", WindowManager.Missing);
    private static readonly Sample Ready = new(true, "user", WindowManager.Running);

    /// <summary>A desktop whose state changes at given times, in ms since the session began.</summary>
    private sealed class Desktop
    {
        private readonly (long AtMs, Sample Sample)[] _timeline;
        public long Now;
        public int Looks;
        /// <summary>How long a look started at this time takes; it reports what it saw at its start.</summary>
        public Func<long, int> LookTakesMs = _ => 0;
        public long? OpenedAt;
        public int Opened;
        public LinuxX11DesktopGate Gate { get; }

        /// <summary>The service starts at <paramref name="now"/> unless <paramref name="created"/> says otherwise.</summary>
        public Desktop(long now, long? sessionStart, bool x11, params (long AtMs, Sample Sample)[] timeline)
            : this(now, sessionStart, x11, now, timeline)
        {
        }

        public Desktop(long now, long? sessionStart, bool x11, long created, params (long AtMs, Sample Sample)[] timeline)
        {
            _timeline = timeline;
            Now = now;
            Gate = new LinuxX11DesktopGate(() => { OpenedAt = Now; Opened++; })
            {
                IsX11 = () => x11,
                SessionStartMs = () => sessionStart,
                NowMs = () => Now,
                CreatedMs = created,
                Look = () =>
                {
                    Looks++;
                    var seen = _timeline.Last(t => t.AtMs <= Now).Sample;
                    Now += LookTakesMs(Now);
                    return seen;
                },
                Delay = (ms, _) => { Now += ms; return Task.CompletedTask; },
            };
        }

        public async Task<long> OpenAsync()
        {
            Assert.False(Gate.IsOpen());
            // Stops a wait that never ends: on the fake clock it would spin for the rest of the run.
            try { await Gate.Waiting!.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { Gate.Dispose(); }
            Assert.True(Gate.IsOpen());
            Assert.Equal(1, Opened);
            return OpenedAt!.Value;
        }
    }

    /// <summary>The login that put the Y70 kiosk off-screen: adopted 0.12 s into the session, five mode changes from 0.96 s to 2.49 s.</summary>
    [Fact]
    public async Task Waits_out_the_layout_changes_of_a_measured_login()
    {
        var desktop = new Desktop(120, 0, true,
            (0, Greeter), (700, Greeter with { Manager = WindowManager.Running }),
            (960, Ready with { Layout = "1" }), (1300, Ready with { Layout = "2" }), (1700, Ready with { Layout = "3" }),
            (2100, Ready with { Layout = "4" }), (2490, Ready));

        Assert.InRange(await desktop.OpenAsync(), 2490 + QuietMs, 2490 + QuietMs + 2 * PollMs);
    }

    [Fact]
    public async Task A_login_screen_layout_that_is_stable_for_long_does_not_count_until_a_window_manager_runs()
    {
        var desktop = new Desktop(100, 0, true,
            (0, Greeter), (20_000, Greeter with { Manager = WindowManager.Running }), (21_000, Ready));

        Assert.InRange(await desktop.OpenAsync(), 21_000 + QuietMs, 21_000 + QuietMs + 2 * PollMs);
    }

    [Fact]
    public async Task A_look_that_stalls_during_a_mode_change_does_not_count_as_quiet_time()
    {
        var desktop = new Desktop(0, 0, true, (0, Ready with { Layout = "1" }), (700, Ready))
        {
            LookTakesMs = now => now == PollMs ? QuietMs : 0,
        };

        // The stalled look ends at 2.5 s, so the new layout is first seen at 3 s.
        Assert.Equal(PollMs + QuietMs + PollMs + QuietMs, await desktop.OpenAsync());
    }

    [Fact]
    public async Task A_first_look_that_stalls_does_not_count_as_quiet_time()
    {
        var desktop = new Desktop(0, 0, true, (0, Ready)) { LookTakesMs = now => now == 0 ? QuietMs : 0 };

        Assert.Equal(2 * QuietMs, await desktop.OpenAsync());
    }

    [Fact]
    public async Task Without_xprop_the_layout_has_to_stay_the_same_for_longer()
    {
        var desktop = new Desktop(0, 0, true,
            (0, new Sample(true, "greeter", WindowManager.Unknown)), (6_000, new Sample(true, "user", WindowManager.Unknown)));

        Assert.InRange(await desktop.OpenAsync(), 6_000 + QuietWithoutManagerMs, 6_000 + QuietWithoutManagerMs + 2 * PollMs);
    }

    [Fact]
    public async Task Without_xrandr_there_is_nothing_to_wait_for()
        => Assert.Equal(100, await new Desktop(100, 0, true, (0, new Sample(false, null, WindowManager.Unknown))).OpenAsync());

    [Theory]
    [InlineData("greeter", WindowManager.Missing)]
    [InlineData(null, WindowManager.Running)]
    public async Task Opens_anyway_a_minute_into_the_session(string? layout, object manager)
    {
        // Adopted late, by the slow poll: the limit still counts from the session's start.
        var desktop = new Desktop(30_000, 0, true, (0, new Sample(true, layout, (WindowManager)manager)));

        Assert.InRange(await desktop.OpenAsync(), LimitMs, LimitMs + PollMs);
    }

    [Fact]
    public async Task An_unknown_session_age_counts_from_the_start_of_the_service()
    {
        var desktop = new Desktop(510_000, null, true, 500_000, (0, Greeter));

        Assert.InRange(await desktop.OpenAsync(), 500_000 + LimitMs, 500_000 + LimitMs + PollMs);
        Assert.True(new Desktop(500_000 + LimitMs, null, true, 500_000, (0, Greeter)).Gate.IsOpen());
    }

    [Fact]
    public async Task Opens_when_looking_at_the_desktop_fails()
    {
        var opened = 0;
        using var gate = new LinuxX11DesktopGate(() => opened++)
        {
            IsX11 = () => true, SessionStartMs = () => 0, NowMs = () => 0, Look = () => throw new InvalidOperationException("test"),
        };
        Assert.False(gate.IsOpen());

        await gate.Waiting!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(gate.IsOpen());
        Assert.Equal(1, opened);
    }

    [Theory]
    [InlineData(null, ":0", null, true)]
    [InlineData(null, null, ":0", true)]
    [InlineData("wayland-0", ":0", ":0", false)]
    [InlineData("", null, "", false)]
    public void X11_needs_a_display_and_no_Wayland_session(string? wayland, string? session, string? display, bool expected)
        => Assert.Equal(expected, IsX11Session(wayland, session, display));

    [LinuxOnlyFact]
    public void A_missing_tool_is_told_apart_from_one_that_fails()
    {
        Assert.False(Run("nexus-test-no-such-tool").Found);
        Assert.Equal((true, null, "exit code 1 broken"), Run("sh", "-c", "echo broken >&2; exit 1"));
        Assert.Equal((true, "fine\n", null), Run("sh", "-c", "echo fine"));
    }

    [Theory]
    [InlineData(LimitMs, true)]
    [InlineData(100, false)]
    public void Does_not_hold_back_a_running_session_or_Wayland(long now, bool x11)
    {
        var desktop = new Desktop(now, 0, x11, (0, Greeter));

        Assert.True(desktop.Gate.IsOpen());
        Assert.Null(desktop.Gate.Waiting);
        Assert.Equal(0, desktop.Looks);
        Assert.Equal(0, desktop.Opened);
    }

    [Fact]
    public async Task Stopping_ends_the_wait_without_opening()
    {
        var opened = 0;
        var gate = new LinuxX11DesktopGate(() => opened++)
        {
            IsX11 = () => true, SessionStartMs = () => 0, NowMs = () => 0, Look = () => Greeter,
        };
        Assert.False(gate.IsOpen());

        gate.Dispose();

        await gate.Waiting!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(gate.IsOpen());
        Assert.Equal(0, opened);
    }

    [Theory]
    [InlineData("_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x3200006", "_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x3200006", WindowManager.Running)]
    [InlineData("_NET_SUPPORTING_WM_CHECK:  not found.", null, WindowManager.Missing)]
    // Left behind by a login screen: the window is gone, or its id belongs to another window now.
    [InlineData("_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x3200006", null, WindowManager.Missing)]
    [InlineData("_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x3200006", "_NET_SUPPORTING_WM_CHECK:  not found.", WindowManager.Missing)]
    [InlineData(null, null, WindowManager.Missing)]
    public void A_window_manager_runs_when_its_window_names_itself(string? root, string? window, object expected)
        => Assert.Equal((WindowManager)expected, FindWindowManager(args =>
        {
            if (args[0] == "-root")
                return (true, root);
            Assert.Equal("0x3200006", args[1]);
            return (true, window);
        }));

    [Fact]
    public void A_missing_xprop_is_not_a_missing_window_manager()
        => Assert.Equal(WindowManager.Unknown, FindWindowManager(_ => (false, null)));

    [Fact]
    public async Task The_kiosk_host_closes_while_waiting_and_opens_once_the_desktop_is_ready()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store);
        var deviceId = registry.AllocateForDisplay("DP-9", "Monitor", null).Record.Id;
        using var host = new LinuxPanelKioskHost(new TokenService(store), registry, store, TestHandlers.FakeTopology(), new DBusConnection());
        var spawned = new List<(string, string)>();
        host.Spawn = (display, device) => spawned.Add((display, device));
        var ready = new TaskCompletionSource();
        long now = 0;
        host.DesktopGate = new LinuxX11DesktopGate(host.Reconcile)
        {
            IsX11 = () => true, SessionStartMs = () => 0, NowMs = () => now, Look = () => Ready,
            Delay = async (ms, _) => { await ready.Task; now += ms; },
        };
        host.AddRunningForTest("gone", "old", Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!);

        await Task.Run(host.Reconcile);
        await Task.Run(host.Reconcile);

        Assert.False(host.IsRunning("gone"));
        // Only a finished close frees the slot.
        Assert.False(host.IsClosing("gone"));
        Assert.Empty(spawned);

        ready.SetResult();
        await host.DesktopGate.Waiting!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { ("DP-9", deviceId) }, spawned);
    }
}
