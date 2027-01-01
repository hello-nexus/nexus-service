using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.FocusModes;
using Nexus.Service.Models.Displays;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>Show Panel and focus modes against a Y70 kiosk whose browser is a sleep process.</summary>
[Collection("LinuxScreenInhibit")]
public sealed class LinuxKioskShowPanelTests : IDisposable
{
    private const string Y70 = LinuxPanelKioskHost.Y70Slot;

    private readonly InMemoryConfigStore _store = new();
    private readonly FocusModeState _focus;
    private readonly LinuxPanelKioskHost _host;
    private readonly ConcurrentQueue<Process> _spawned = new();
    private readonly ManualResetEventSlim _spawnGate = new(initialState: true);

    public LinuxKioskShowPanelTests()
    {
        _store.Update(s =>
        {
            s.Panel.AutoLaunch = true;
            s.Focus.Modes.First(m => m.Id == FocusModeSettings.GameModeId).TurnPanelDisplaysOff = true;
        });
        _focus = new FocusModeState(_store);
        var topology = TestHandlers.FakeTopology(new List<RawDisplayInfo> { new() { Id = "y70-display", RawHardwareId = "RTD1100" } });
        _host = new LinuxPanelKioskHost(new TokenService(_store), new PanelDeviceRegistry(_store), _store, topology, new DBusConnection(), _focus)
        {
            SpawnForTest = _ =>
            {
                _spawnGate.Wait(TimeSpan.FromSeconds(10));
                var proc = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false, CreateNoWindow = true })!;
                _spawned.Enqueue(proc);
                return proc;
            },
        };
    }

    public void Dispose() => _host.Dispose();

    /// <summary>The production settings wiring, on an app that is never started.</summary>
    private WebApplication WireSettings()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IConfigStore>(_store);
        builder.Services.AddSingleton<PanelKioskLauncher>();
        builder.Services.AddSingleton(_host);
        builder.Services.AddSingleton<IOverlayHost>(new LinuxOverlayHost(_host));
        var app = builder.Build();
        OverlayHostBootstrap.Wire(app);
        return app;
    }

    private void ShowPanel(bool on) => _store.Update(s => s.Panel.AutoLaunch = on);

    private bool Settles(bool open)
        => SpinWait.SpinUntil(() => _host.IsRunning(Y70) == open && !_host.IsClosing(Y70), TimeSpan.FromSeconds(10));

    [LinuxOnlyFact]
    public void Turning_show_panel_off_closes_the_kiosk_and_on_reopens_it()
    {
        using var app = WireSettings();
        _host.Reconcile();
        Assert.True(_host.IsRunning(Y70));

        ShowPanel(false);
        Assert.True(Settles(open: false), "the kiosk stayed open");

        ShowPanel(true);
        Assert.True(Settles(open: true), "the kiosk did not reopen");
        Assert.Equal(2, _spawned.Count);
    }

    [LinuxOnlyFact]
    public void Quick_toggles_end_in_the_last_setting()
    {
        using var app = WireSettings();
        _host.Reconcile();

        foreach (var last in new[] { false, true, false })
        {
            for (var i = 0; i < 6; i++)
                ShowPanel(i % 2 == 0 ? !last : last);
            Assert.True(Settles(last), $"did not settle on {last}");
            // A reconcile left over from the burst must not change the result.
            Thread.Sleep(200);
            Assert.True(Settles(last), $"did not stay on {last}");
        }
    }

    [LinuxOnlyFact]
    public void A_settings_write_does_not_wait_for_the_kiosk_host()
    {
        ShowPanel(false);
        using var app = WireSettings();
        _spawnGate.Reset();

        ShowPanel(true);

        // A write that reconciled inline would have waited out the gate and opened the kiosk.
        Assert.Empty(_spawned);
        _spawnGate.Set();
        Assert.True(Settles(open: true), "the kiosk did not open");
    }

    [LinuxOnlyFact]
    public void Show_panel_off_and_on_seen_as_one_on_retries_a_capped_kiosk()
    {
        _host.Reconcile();
        // The browser dies, and the slot is already at the cap.
        _host.SetRapidFailuresForTest(Y70, 4);
        _spawned.Single().Kill();
        _spawned.Single().WaitForExit();
        _host.Reconcile();
        Assert.False(_host.IsRunning(Y70));

        // The setting is "on" throughout: what Reconcile sees when the toggles outrun it.
        _host.OnShowPanelChanged();

        Assert.True(Settles(open: true), "the kiosk stayed capped");
    }

    [LinuxOnlyFact]
    public void A_focus_mode_that_turns_panels_off_closes_the_kiosk_until_it_ends()
    {
        _host.Reconcile();

        _focus.ActivateManually(FocusModeSettings.GameModeId);
        Assert.True(Settles(open: false), "the kiosk stayed open");
        // The overlay supervisor and the display watcher both end up here while AutoLaunch is on.
        _host.Reconcile();
        Assert.False(_host.IsRunning(Y70));

        _focus.TurnOff();
        Assert.True(Settles(open: true), "the kiosk did not reopen");
    }

    [LinuxOnlyFact]
    public void A_focus_mode_that_leaves_panels_on_leaves_the_kiosk_alone()
    {
        _host.Reconcile();

        _focus.ActivateManually(FocusModeSettings.StreamingModeId);
        _host.Reconcile();

        Assert.True(_host.IsRunning(Y70));
        Assert.Single(_spawned);
    }

    [LinuxOnlyFact]
    public void Turned_on_again_while_the_old_browser_is_closing_reopens_once_it_is_gone()
    {
        _host.Reconcile();
        Assert.True(_host.DetachForTest(Y70, out var closing));

        _host.Reconcile();
        Assert.Single(_spawned);
        Assert.True(_host.ReconcileDeferred);

        _host.CloseDetachedForTest(closing!, Y70);
        Assert.True(_host.IsRunning(Y70));
        Assert.Equal(2, _spawned.Count);
    }
}
