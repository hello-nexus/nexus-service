using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Auth;
using Nexus.Service.Models.Displays;
using Nexus.Service.Panel;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;
using Xunit;

namespace Nexus.Service.Tests.Platform;

/// <summary>
/// When the kiosk host floats the Y70 digitizer and gives it back. A digitizer still
/// floating with no kiosk is dead for the whole desktop. The respawn is off, so no test
/// opens a browser.
/// </summary>
[Collection("LinuxScreenInhibit")]
public class LinuxKioskX11TouchTests
{
    private const string Y70 = LinuxPanelKioskHost.Y70Slot;

    private static readonly RawDisplayInfo Y70Display = new() { Id = "y70-monitor", RawHardwareId = Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayProtocol.DdcPanelHardwareNames[0] };

    private static (LinuxPanelKioskHost Host, LinuxX11TouchMapTests.FakeX X, LinuxX11TouchMap Map) NewHost(bool y70Attached = true)
    {
        var x = new LinuxX11TouchMapTests.FakeX();
        var map = x.Map();
        var store = new InMemoryConfigStore();
        store.Update(s => s.Panel.AutoLaunch = true);
        var topology = TestHandlers.FakeTopology(y70Attached ? new List<RawDisplayInfo> { Y70Display } : null);
        Assert.Equal(y70Attached, topology.HasY70Display());
        var host = new LinuxPanelKioskHost(new TokenService(store), new PanelDeviceRegistry(store), store,
            topology, new DBusConnection(), map, LinuxX11TouchMapTests.Guard(map))
        {
            RespawnDelayMs = Timeout.Infinite,
            StartFocusGuard = () => { },
            RecheckDelay = _ => Task.CompletedTask,
        };
        return (host, x, map);
    }

    /// <summary>A host whose Y70 kiosk is up with the digitizer floating.</summary>
    private static async Task<(LinuxPanelKioskHost Host, LinuxX11TouchMapTests.FakeX X, Process Kiosk)> OpenKiosk(bool y70Attached = true)
    {
        var (host, x, map) = NewHost(y70Attached);
        map.KioskStarting(chromium: true);
        await LinuxX11TouchMapTests.Guard(map).RunPassAsync();
        Assert.All(x.Devices, d => Assert.True(d.Floating));
        var kiosk = Sleeper();
        host.AddRunningForTest(Y70, Y70, kiosk);
        return (host, x, kiosk);
    }

    private static Process Sleeper()
        => Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false, CreateNoWindow = true })!;

    private static void Crash(LinuxPanelKioskHost host, Process kiosk)
    {
        kiosk.Kill();
        kiosk.WaitForExit();
        host.OnKioskExited(Y70, kiosk);
    }

    private static void AssertReattached(LinuxX11TouchMapTests.FakeX x) => Assert.All(x.Devices, d => Assert.False(d.Floating));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Opening_floats_the_digitizer_and_guards_focus_for_chromium_only(bool chromium)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (host, x, _) = NewHost();
        using var _1 = host;
        var focusGuards = 0;
        host.StartFocusGuard = () => Interlocked.Increment(ref focusGuards);

        await host.OpenedForTest(Y70, Sleeper(), chromium);

        Assert.True(host.Y70Running);
        Assert.Equal(2, x.Writes.Count(w => w.StartsWith("map-to-output", StringComparison.Ordinal)));
        Assert.All(x.Devices, d => Assert.Equal(chromium, d.Floating));
        Assert.Equal(chromium ? 1 : 0, focusGuards);
    }

    [LinuxOnlyFact]
    public async Task Opening_a_promoted_monitor_leaves_the_digitizer_alone()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        await host.OpenedForTest("d1", Sleeper(), chromium: true);
        Assert.Equal(0, x.Calls);
    }

    /// <summary>Reconcile drops an exited kiosk and opens its replacement before it cleans up after the old one.</summary>
    [LinuxOnlyFact]
    public async Task A_late_cleanup_leaves_the_digitizer_to_the_replacement()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        await host.OpenedForTest(Y70, Sleeper(), chromium: true);
        Assert.True(host.DetachForTest(Y70, out var old, reserve: false));
        await host.OpenedForTest(Y70, Sleeper(), chromium: true);

        await Task.Run(() => host.CloseDetachedForTest(old!, Y70, reserved: false));

        Assert.All(x.Devices, d => Assert.True(d.Floating));
    }

    /// <summary>Wanted is not open: the browser may be gone, or the respawn capped. Here the slot is still closing.</summary>
    [LinuxOnlyFact]
    public async Task Reconciling_reattaches_a_leftover_when_the_wanted_kiosk_cannot_open()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        host.AddRunningForTest(Y70, Y70, Sleeper());
        Assert.True(host.DetachForTest(Y70, out var closing));
        x.Devices.ForEach(d => d.Floating = true);
        try
        {
            await Task.Run(host.Reconcile);

            Assert.False(host.Y70Running);
            AssertReattached(x);
        }
        finally
        {
            ((LinuxPanelKioskHost.Kiosk)closing!).Process.Kill();
        }
    }

    /// <summary>At login the kiosk opens on the login screen's layout, and the desktop then applies the user's own.</summary>
    [LinuxOnlyFact]
    public async Task Opening_remaps_when_the_desktop_changes_the_layout_afterwards()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        var (desktop, desktopMatrix) = (x.Xrandr, x.Mapped);
        x.Xrandr = """
Screen 0: minimum 8 x 8, current 8320 x 1440, maximum 32767 x 32767
DP-0 connected 3840x1100+2560+0 (normal left inverted right x axis y axis) 344mm x 99mm
DP-2 connected 1920x1080+6400+0 (normal left inverted right x axis y axis) 597mm x 336mm
DP-4 connected primary 2560x1440+0+0 (normal left inverted right x axis y axis) 598mm x 336mm
""";
        x.Mapped = "0.461538, 0.000000, 0.307692, 0.000000, 0.763889, 0.000000, 0.000000, 0.000000, 1.000000";
        var mappedAtLogin = false;
        host.RecheckDelay = _ =>
        {
            mappedAtLogin |= x.Devices.All(d => d.Floating && d.Matrix == x.Mapped && d.Matrix != desktopMatrix);
            (x.Xrandr, x.Mapped) = (desktop, desktopMatrix);
            return Task.CompletedTask;
        };

        await host.OpenedForTest(Y70, Sleeper(), chromium: true);

        Assert.True(mappedAtLogin);
        Assert.All(x.Devices, d => Assert.Equal((desktopMatrix, true), (d.Matrix, d.Floating)));
        // Two devices, mapped once per layout: the later rechecks write nothing.
        Assert.Equal(4, x.Writes.Count(w => w.StartsWith("map-to-output", StringComparison.Ordinal)));
    }

    [LinuxOnlyFact]
    public async Task Rechecks_end_with_the_kiosk()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        object? closing = null;
        var calls = 0;
        host.RecheckDelay = _ =>
        {
            Assert.True(host.DetachForTest(Y70, out closing));
            calls = x.Calls;
            return Task.CompletedTask;
        };
        try
        {
            await host.OpenedForTest(Y70, Sleeper(), chromium: true);
            Assert.NotEqual(0, calls);
            Assert.Equal(calls, x.Calls);
        }
        finally
        {
            ((LinuxPanelKioskHost.Kiosk)closing!).Process.Kill();
        }
    }

    [LinuxOnlyFact]
    public async Task A_kiosk_keeps_the_digitizer_until_it_dies_by_itself()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        var kiosk = Sleeper();
        await host.OpenedForTest(Y70, kiosk, chromium: true);
        await Task.Run(host.Reconcile);
        Assert.All(x.Devices, d => Assert.True(d.Floating));

        kiosk.Kill();

        SpinWait.SpinUntil(() => x.Devices.All(d => !d.Floating), TimeSpan.FromSeconds(10));
        AssertReattached(x);
    }

    [LinuxOnlyFact]
    public async Task Opening_on_wayland_runs_nothing()
    {
        var (host, x, _) = NewHost();
        using var _1 = host;
        x.X11 = false;
        host.StartFocusGuard = () => Assert.Fail("focus guard started on Wayland");
        await host.OpenedForTest(Y70, Sleeper(), chromium: true);
        Assert.Equal(0, x.Calls);
    }

    [LinuxOnlyFact]
    public async Task Closing_reattaches()
    {
        var (host, x, _) = await OpenKiosk();
        using var _1 = host;
        await Task.Run(host.CloseY70);
        AssertReattached(x);
    }

    [LinuxOnlyFact]
    public async Task Shutdown_reattaches()
    {
        var (host, x, _) = await OpenKiosk();
        using var _1 = host;
        await Task.Run(host.Shutdown);
        AssertReattached(x);
    }

    /// <summary>The respawn may never come: the panel can be turned off, the service stopped, the browser gone.</summary>
    [LinuxOnlyFact]
    public async Task A_crash_reattaches_without_waiting_for_the_respawn()
    {
        var (host, x, kiosk) = await OpenKiosk();
        using var _1 = host;
        Crash(host, kiosk);
        AssertReattached(x);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_after_a_crash_retries_a_reattach_that_failed(bool shutdown)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (host, x, kiosk) = await OpenKiosk();
        using var _1 = host;
        x.Failing.Add("reattach");
        Crash(host, kiosk);
        Assert.All(x.Devices, d => Assert.True(d.Floating));

        x.Failing.Clear();
        await Task.Run(shutdown ? host.Shutdown : host.CloseY70);
        AssertReattached(x);
    }

    [LinuxOnlyFact]
    public async Task Exiting_once_the_panel_is_gone_reattaches()
    {
        var (host, x, kiosk) = await OpenKiosk(y70Attached: false);
        using var _1 = host;
        Crash(host, kiosk);
        AssertReattached(x);
    }

    [LinuxOnlyFact]
    public async Task Closing_a_promoted_monitor_keeps_the_y70_digitizer_floating()
    {
        var (host, x, _) = await OpenKiosk();
        using var _1 = host;
        host.AddRunningForTest("d1", "dev1", Sleeper());
        Assert.True(host.DetachForTest("d1", out var monitor));
        await Task.Run(() => host.CloseDetachedForTest(monitor!, "d1"));
        Assert.All(x.Devices, d => Assert.True(d.Floating));
    }

    /// <summary>The start of a service whose predecessor was killed, with no kiosk to open.</summary>
    [LinuxOnlyFact]
    public async Task Reconciling_without_a_y70_kiosk_reattaches_a_leftover()
    {
        var (host, x, _) = NewHost(y70Attached: false);
        using var _1 = host;
        x.Devices.ForEach(d => d.Floating = true);
        await Task.Run(host.Reconcile);
        AssertReattached(x);
        var calls = x.Calls;
        await Task.Run(host.Reconcile);
        Assert.Equal(calls, x.Calls);
    }
}
