using System;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests;

public class OverlaySupervisorTests
{
    private static readonly TimeSpan T0 = TimeSpan.FromHours(100);

    private static (OverlaySupervisor supervisor, FakeHost host, InMemoryConfigStore store) Build(bool y70 = false, bool streams = false)
    {
        var host = new FakeHost();
        var store = new InMemoryConfigStore();
        return (new OverlaySupervisor(host, store, () => y70, () => streams), host, store);
    }

    [Fact]
    public void Autolaunch_alone_does_not_start_the_host()
    {
        var (sup, host, _) = Build(y70: false);
        sup.Reconcile(T0);
        Assert.Equal(0, host.StartCalls);
    }

    [Fact]
    public void Autolaunch_with_a_detected_y70_starts_the_host_once()
    {
        var (sup, host, _) = Build(y70: true);
        sup.Reconcile(T0);
        sup.Reconcile(T0.AddSeconds(5));
        Assert.Equal(1, host.StartCalls);
    }

#if LINUX
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hiding_the_Y70_closes_it_even_when_another_panel_is_assigned(bool assigned)
    {
        var (sup, host, store) = Build(y70: true);
        if (assigned)
            store.Update(s => s.PanelDevices["m1"] = new() { Id = "m1", DisplayId = "d1" });
        sup.Reconcile(T0);
        Assert.True(host.Running);

        store.Update(s => s.Panel.AutoLaunch = false);
        sup.Reconcile(T0);
        Assert.False(host.Running);
        Assert.Equal(1, host.StartCalls);

        store.Update(s => s.Panel.AutoLaunch = true);
        sup.Reconcile(T0);
        sup.Reconcile(T0);
        Assert.True(host.Running);
        Assert.Equal(2, host.StartCalls);
    }
#endif

    [Fact]
    public void A_wanted_performance_overlay_alone_wants_the_host()
    {
        Assert.True(OverlaySupervisor.Desired(new NexusSettings(), false, false, false, perfOverlayWanted: true));
        Assert.False(OverlaySupervisor.Desired(new NexusSettings(), false, false, false, perfOverlayWanted: false));
    }

    [Fact]
    public void An_enabled_performance_overlay_starts_the_host_on_windows()
    {
        var (sup, host, store) = Build();
        store.Update(s => s.PerfOverlay.Mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways);
        sup.Reconcile(T0);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, host.StartCalls);
    }

    [Fact]
    public void Shown_legacy_widgets_still_to_migrate_start_the_host()
    {
        var (sup, host, store) = Build();
        store.Update(s =>
        {
            s.Panel.AutoLaunch = false;
            s.Overlay.Enabled = true;
            s.Overlay.Layout = new() { new() };
        });
        sup.Reconcile(T0);
        Assert.Equal(1, host.StartCalls);
    }

    private static (OverlaySupervisor sup, FakeHost host, long[] clock) BuildMigration(Func<NexusSettings, bool> canAdvance)
    {
        var host = new FakeHost();
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Panel.AutoLaunch = false;
            s.Overlay.Enabled = true;
            s.Overlay.Layout = new() { new() };
        });
        var clock = new long[1];
        var sup = new OverlaySupervisor(host, store, () => false, () => false, null, canAdvance) { MonoMs = () => clock[0] };
        return (sup, host, clock);
    }

    [Fact]
    public void Pending_widgets_with_no_resolvable_target_do_not_start_the_host()
    {
        var (sup, host, _) = BuildMigration(_ => false);

        sup.Reconcile(T0);

        Assert.Equal(0, host.StartCalls);
    }

    [Fact]
    public void Pending_widgets_start_the_host_when_the_migration_can_still_advance()
    {
        var (sup, host, _) = BuildMigration(_ => true);

        sup.Reconcile(T0);

        Assert.Equal(1, host.StartCalls);
    }

    [Fact]
    public void The_pending_migration_term_lapses_after_the_migration_grace()
    {
        var (sup, host, clock) = BuildMigration(_ => true);
        sup.Reconcile(T0);
        Assert.Equal(1, host.StartCalls);
        host.Running = false;

        clock[0] = DesktopWidgetsMigration.MissingMonitorGraceMs;
        sup.Reconcile(T0.AddHours(25));

        Assert.Equal(1, host.StartCalls);
    }

    [Fact]
    public void Migrated_or_hidden_legacy_widgets_do_not_start_the_host()
    {
        var (sup, host, store) = Build();
        store.Update(s =>
        {
            s.Panel.AutoLaunch = false;
            s.Overlay.Enabled = false;
            s.Overlay.Layout = new() { new() };
        });
        sup.Reconcile(T0);
        store.Update(s =>
        {
            s.Overlay.Enabled = true;
            s.Overlay.MigratedToPanels = true;
        });
        sup.Reconcile(T0);
        Assert.Equal(0, host.StartCalls);
    }

    [Fact]
    public void Enabled_monitor_assignment_starts_the_host()
    {
        var (sup, host, store) = Build();
        store.Update(s => s.PanelDevices["m1"] = new Models.Panel.PanelDeviceRecord { Id = "m1", DisplayId = "d1" });
        sup.Reconcile(T0);
        Assert.Equal(1, host.StartCalls);
    }

    [Fact]
    public void Disabled_monitor_assignment_does_not()
    {
        var (sup, host, store) = Build();
        store.Update(s => s.PanelDevices["m1"] = new Models.Panel.PanelDeviceRecord { Id = "m1", DisplayId = "d1", Enabled = false });
        sup.Reconcile(T0);
        Assert.Equal(0, host.StartCalls);
    }

    [Fact]
    public void A_host_that_cannot_start_yet_is_retried_at_the_base_interval()
    {
        var (sup, host, _) = Build(y70: true);
        host.StartSucceeds = false;   // no console user yet
        var t = T0;
        for (var i = 0; i < 4; i++) { sup.Reconcile(t); t = t.AddSeconds(5); }
        Assert.Equal(4, host.StartCalls);
    }

    [Fact]
    public void A_host_that_starts_and_dies_backs_off()
    {
        var (sup, host, _) = Build(y70: true);
        sup.Reconcile(T0);
        host.Running = false;
        Assert.Equal(1, host.StartCalls);

        sup.Reconcile(T0.AddSeconds(4));
        Assert.Equal(1, host.StartCalls);
        sup.Reconcile(T0.AddSeconds(5));
        host.Running = false;
        Assert.Equal(2, host.StartCalls);

        sup.Reconcile(T0.AddSeconds(14));
        Assert.Equal(2, host.StartCalls);
        sup.Reconcile(T0.AddSeconds(15));
        Assert.Equal(3, host.StartCalls);
    }

    [Fact]
    public void A_host_that_ran_stably_is_restarted_at_the_base_interval()
    {
        var (sup, host, _) = Build(y70: true);
        // Four quick failures grow the backoff well past the base interval.
        var t = T0;
        for (var i = 0; i < 4; i++) { sup.Reconcile(t); host.Running = false; t = t.AddMinutes(10); }
        Assert.Equal(4, host.StartCalls);

        sup.Reconcile(t);
        Assert.Equal(5, host.StartCalls);
        for (var s = 5; s <= 65; s += 5) sup.Reconcile(t.AddSeconds(s));
        Assert.Equal(5, host.StartCalls);

        // The console user logs off: the host exits and the next user needs one at once.
        host.Running = false;
        sup.Reconcile(t.AddSeconds(70));
        Assert.Equal(6, host.StartCalls);
    }

    [Fact]
    public void A_spawn_in_flight_does_not_start_the_stability_clock()
    {
        var (sup, host, _) = Build(y70: true);
        var t = T0;
        for (var i = 0; i < 4; i++) { sup.Reconcile(t); host.Running = false; t = t.AddMinutes(10); }

        // The spawn stays in flight for over a minute, then fails.
        sup.Reconcile(t);
        Assert.Equal(5, host.StartCalls);
        host.Spawning = true;
        for (var s = 5; s <= 90; s += 5) sup.Reconcile(t.AddSeconds(s));
        host.Spawning = false;
        host.Running = false;
        sup.Reconcile(t.AddSeconds(95));
        Assert.Equal(6, host.StartCalls);

        // The in-flight minute did not clear the backoff, so the next retry is not at the base interval.
        host.Running = false;
        sup.Reconcile(t.AddSeconds(100));
        Assert.Equal(6, host.StartCalls);
    }

    [Fact]
    public void A_spawn_that_fails_after_start_returned_true_is_retried_promptly_then_backs_off()
    {
        var (sup, host, _) = Build(y70: true);
        host.StartLeavesNothingRunning = true;
        sup.Reconcile(T0);
        Assert.Equal(1, host.StartCalls);

        sup.Reconcile(T0.AddSeconds(4));
        Assert.Equal(1, host.StartCalls);
        sup.Reconcile(T0.AddSeconds(5));
        Assert.Equal(2, host.StartCalls);
        sup.Reconcile(T0.AddSeconds(14));
        Assert.Equal(2, host.StartCalls);
        sup.Reconcile(T0.AddSeconds(15));
        Assert.Equal(3, host.StartCalls);
    }

    [Fact]
    public void Backoff_never_exceeds_five_minutes()
    {
        var (sup, host, _) = Build(y70: true);
        var t = T0;
        for (var i = 0; i < 12; i++) { sup.Reconcile(t); host.Running = false; t = t.AddMinutes(10); }
        Assert.Equal(12, host.StartCalls);

        // Doubling is long past the cap, so the next attempt is five minutes
        // after the last one, not longer.
        var last = t.AddMinutes(-10);
        sup.Reconcile(last.AddMinutes(4));
        Assert.Equal(12, host.StartCalls);
        sup.Reconcile(last.AddMinutes(5));
        Assert.Equal(13, host.StartCalls);
    }

    [Fact]
    public void Something_newly_wanting_a_host_clears_the_backoff()
    {
        var (sup, host, store) = Build(y70: false);
        store.Update(s => s.Panel.AutoLaunch = false);
        sup.Reconcile(T0);
        Assert.Equal(0, host.StartCalls);

        store.Update(s => s.PanelDevices["a"] = new() { Id = "a", DisplayId = "D1" });
        sup.Reconcile(T0.AddSeconds(1));
        Assert.Equal(1, host.StartCalls);
    }

    [Fact]
    public void Nothing_desired_never_starts()
    {
        var (sup, host, store) = Build();
        store.Update(s => s.Panel.AutoLaunch = false);
        sup.Reconcile(T0);
        Assert.Equal(0, host.StartCalls);
    }

    [Fact]
    public void A_console_user_change_clears_the_backoff_so_the_next_user_starts_at_once()
    {
        var host = new FakeHost();
        var store = new InMemoryConfigStore();
        var source = new Profiles.Sessions.FakeSessionSource();
        var sup = new OverlaySupervisor(host, store, () => true, () => false, consoleUserChanged: source);

        sup.Reconcile(T0);
        host.Running = false;
        sup.Reconcile(T0.AddSeconds(6));
        host.Running = false;
        Assert.Equal(2, host.StartCalls);

        // Two failed starts have doubled the backoff, so this retry is still held back.
        sup.Reconcile(T0.AddSeconds(13));
        Assert.Equal(2, host.StartCalls);

        source.SignIn(Profiles.Sessions.FakeSessionSource.Std());
        sup.Reconcile(T0.AddSeconds(14));
        Assert.Equal(3, host.StartCalls);
    }

    [Fact]
    public void A_reset_during_start_wins_over_the_doubling()
    {
        var host = new FakeHost();
        var source = new Profiles.Sessions.FakeSessionSource();
        var sup = new OverlaySupervisor(host, new InMemoryConfigStore(), () => true, () => false, consoleUserChanged: source);
        host.OnStart = () => source.SignIn(Profiles.Sessions.FakeSessionSource.Std());

        sup.Reconcile(T0);
        host.OnStart = null;
        host.Running = false;
        sup.Reconcile(T0.AddSeconds(1));

        Assert.Equal(2, host.StartCalls);
    }

    private sealed class FakeHost : IOverlayHost
    {
        public bool Running;
        public bool StartSucceeds = true;
        public bool StartLeavesNothingRunning;
        public bool Spawning;
        public bool IsSpawning => Spawning;
        public int StartCalls;
        public Action? OnStart;
        public bool IsRunning => Running;
        public bool Start() { StartCalls++; OnStart?.Invoke(); if (StartSucceeds && !StartLeavesNothingRunning) Running = true; return StartSucceeds; }
        public void Stop() { Running = false; }
        public void NotifyDisplayAssignmentsChanged() { }
    }

    private sealed class InMemoryConfigStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }
}
