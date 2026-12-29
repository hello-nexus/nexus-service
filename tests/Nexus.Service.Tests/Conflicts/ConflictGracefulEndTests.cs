using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Conflicts;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

public class ConflictGracefulEndTests
{
    private static readonly ConflictAppDefinition Graceful = new()
    {
        Id = "app",
        DisplayName = "App",
        ProcessNames = new[] { "App", "AppService" },
        GracefulProcessNames = new[] { "App" },
    };

    private static readonly ConflictAppDefinition Plain = new()
    {
        Id = "plain",
        DisplayName = "Plain",
        ProcessNames = new[] { "Plain" },
    };

    private sealed class Rig
    {
        public long Now;
        /// <summary>When the app's own process exits; null means it never does.</summary>
        public long? ExitsAt;
        /// <summary>A service or helper process that outlives the app until a kill.</summary>
        public bool Leftover;
        public bool BackOffRunning;
        /// <summary>How old the app already is when the end starts.</summary>
        public long AppAgeAtStartMs = 60_000;
        public SessionEndOutcome Outcome = SessionEndOutcome.Delivered;
        public long NoWindowsUntil;
        public readonly List<long> Sends = new();
        public readonly List<long> Kills = new();
        public readonly List<string> Log = new();
        public readonly ConflictGracefulEnd End;

        public Rig(long? exitsAt, bool canSend = true)
        {
            ExitsAt = exitsAt;
            End = new ConflictGracefulEnd(
                _ => ExitsAt is { } e && Now >= e ? Array.Empty<int>() : new[] { 4242 },
                _ => AppAgeAtStartMs + Now,
                (_, _) =>
                {
                    Sends.Add(Now);
                    return Now < NoWindowsUntil ? SessionEndOutcome.NoWindows : Outcome;
                },
                _ => (ExitsAt is not { } e || Now < e) || Leftover,
                _ => BackOffRunning,
                _ =>
                {
                    Kills.Add(Now);
                    ExitsAt = Now;
                    Leftover = false;
                },
                () => Now,
                ms => Now += ms,
                Log.Add,
                canSend);
        }
    }

    private static long Ms(TimeSpan t) => (long)t.TotalMilliseconds;

    [Fact]
    public void An_app_that_closes_on_the_request_is_never_killed()
    {
        var rig = new Rig(exitsAt: 3000);

        rig.End.End(Graceful);

        Assert.Single(rig.Sends);
        Assert.Empty(rig.Kills);
        Assert.Contains(rig.Log, l => l.Contains("closed after"));
    }

    [Fact]
    public void An_app_that_stays_is_killed_only_after_the_wait_from_the_delivery()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.Wait), Ms(ConflictGracefulEnd.Wait) + 1000);
    }

    [Fact]
    public void A_delivered_request_is_not_repeated_to_an_app_past_its_startup()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Graceful);

        Assert.Single(rig.Sends);
        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.Wait), Ms(ConflictGracefulEnd.Wait) + 1000);
    }

    [Fact]
    public void An_app_still_starting_up_is_asked_again_until_a_request_lands_past_the_startup_window()
    {
        var rig = new Rig(exitsAt: null) { AppAgeAtStartMs = 1000 };

        rig.End.End(Graceful);

        // Every Resend through the window, plus one past it, then the plain wait before the kill.
        Assert.True(rig.Sends.Count >= 8);
        Assert.True(rig.Sends.Last() + rig.AppAgeAtStartMs >= Ms(ConflictGracefulEnd.StartupWindow));
        Assert.All(rig.Sends.Zip(rig.Sends.Skip(1)), p => Assert.True(p.Second - p.First >= Ms(ConflictGracefulEnd.Resend)));
        Assert.True(Assert.Single(rig.Kills) >= Ms(ConflictGracefulEnd.StartupWindow) - rig.AppAgeAtStartMs + Ms(ConflictGracefulEnd.Wait));
    }

    [Fact]
    public void An_app_that_only_reacts_after_its_startup_is_not_killed()
    {
        var rig = new Rig(exitsAt: null) { AppAgeAtStartMs = 1000 };
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 1000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                // A request sent while the app is still starting is delivered but ignored.
                if (1000 + rig.Now >= Ms(ConflictGracefulEnd.StartupWindow)) rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void An_app_with_no_windows_yet_is_asked_again_and_not_killed_early()
    {
        var rig = new Rig(exitsAt: null) { NoWindowsUntil = 7000 };
        rig.Outcome = SessionEndOutcome.Delivered;
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                if (rig.Now < rig.NoWindowsUntil) return SessionEndOutcome.NoWindows;
                rig.ExitsAt ??= rig.Now + 2500;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
        Assert.True(rig.Sends.Count >= 3);
    }

    [Fact]
    public void A_helper_that_never_answers_gets_the_long_wait_before_the_kill()
    {
        var rig = new Rig(exitsAt: null) { Outcome = SessionEndOutcome.HelperUnavailable };

        rig.End.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.NotReachableWait), Ms(ConflictGracefulEnd.NotReachableWait) + 1000);
        Assert.Contains(rig.Log, l => l.Contains("HelperUnavailable"));
    }

    [Fact]
    public void A_helper_that_comes_up_late_still_gets_its_request_delivered()
    {
        var rig = new Rig(exitsAt: null);
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                if (rig.Now < 12_000) return SessionEndOutcome.HelperUnavailable;
                rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void A_refused_request_means_a_higher_integrity_app_and_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null) { Outcome = SessionEndOutcome.Refused };

        rig.End.End(Graceful);

        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void Leftover_services_are_ended_the_moment_the_app_itself_is_gone()
    {
        var rig = new Rig(exitsAt: 2000) { Leftover = true };

        rig.End.End(Graceful);

        // The app exits at 2000 ms; the leftover is ended right then, not after the wait.
        Assert.InRange(Assert.Single(rig.Kills), 2000, 2500);
    }

    [Fact]
    public void A_launcher_up_before_the_app_process_is_waited_for_not_killed()
    {
        // The app's own process appears 8 s in, then closes on the request.
        var rig = new Rig(exitsAt: null) { Leftover = true };
        long appUpAt = 8000;
        var end = new ConflictGracefulEnd(
            _ => rig.Now >= appUpAt && (rig.ExitsAt is not { } e || rig.Now < e) ? new[] { 7 } : Array.Empty<int>(),
            _ => 60_000,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => true,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.All(rig.Sends, t => Assert.True(t >= appUpAt));
        // The launcher left over is ended only once the app has closed.
        Assert.All(rig.Kills, t => Assert.True(t >= appUpAt));
    }

    [Fact]
    public void A_send_that_throws_counts_as_no_helper_and_the_hard_kill_still_follows()
    {
        var rig = new Rig(exitsAt: null);
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000,
            (_, _) => throw new System.IO.IOException("pipe closed"),
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms,
            rig.Log.Add);

        end.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.NotReachableWait), Ms(ConflictGracefulEnd.NotReachableWait) + 1000);
        Assert.Contains(rig.Log, l => l.Contains("pipe closed"));
    }

    [Fact]
    public void Each_send_is_given_no_more_than_what_is_left_of_the_deadline()
    {
        var rig = new Rig(exitsAt: null);
        var timeouts = new List<int>();
        var end = new ConflictGracefulEnd(
            _ => new[] { 7 },
            _ => 60_000,
            (_, timeoutMs) =>
            {
                timeouts.Add(timeoutMs);
                rig.Now += timeoutMs;
                return SessionEndOutcome.HelperUnavailable;
            },
            _ => true,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Equal((int)Ms(ConflictGracefulEnd.NotReachableWait), timeouts[0]);
        Assert.True(timeouts.Count >= 1);
        // Even when every send uses its whole allowance, the kill comes at the deadline, not a send later.
        Assert.True(Assert.Single(rig.Kills) <= Ms(ConflictGracefulEnd.NotReachableWait) + 2500);
    }

    [Fact]
    public void While_an_installer_runs_nothing_is_sent_and_nothing_is_ended()
    {
        var rig = new Rig(exitsAt: null) { BackOffRunning = true };

        rig.End.End(Graceful);
        rig.End.End(Plain);

        Assert.Empty(rig.Sends);
        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void Without_a_way_to_send_the_app_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null, canSend: false);

        rig.End.End(Graceful);

        Assert.Empty(rig.Sends);
        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void An_app_with_no_graceful_names_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Plain);

        Assert.Empty(rig.Sends);
        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void An_app_already_gone_is_left_alone()
    {
        var rig = new Rig(exitsAt: 0);

        rig.End.End(Graceful);

        Assert.Empty(rig.Sends);
        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void The_outcome_reports_running_before_and_after()
    {
        var rig = new Rig(exitsAt: 3000);

        var outcome = rig.End.EndWithOutcome(Graceful);

        Assert.True(outcome.RunningBefore);
        Assert.False(outcome.RunningAfter);
        Assert.True(outcome.Killed);
    }

    [Fact]
    public void The_catalog_ends_the_icue_main_process_gracefully()
    {
        var icue = ConflictAppCatalog.All.Single(a => a.Id == "icue");

        Assert.Contains("iCUE", icue.GracefulProcessNames);
        Assert.All(icue.GracefulProcessNames, n => Assert.Contains(n, icue.ProcessNames));
    }

    private static readonly ConflictAppDefinition SmbusApp = new()
    {
        Id = "smbus",
        DisplayName = "SMBus App",
        ProcessNames = new[] { "SmbusApp" },
        UsesSmbus = true,
    };

    private static ConflictGracefulEnd Recording(
        List<string> events,
        Action<ConflictAppDefinition>? kill = null,
        bool stopping = false) => new(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            kill ?? (def => events.Add($"kill:{def.Id}")),
            () => 0,
            _ => { },
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: (reason, _) => events.Add($"reclaim:{reason}"),
            enterSmbusKillGate: () =>
            {
                events.Add("gate:enter");
                return new ActionDisposable(() => events.Add("gate:exit"));
            },
            runUnderSmbusKillLock: (_, run) =>
            {
                events.Add("lock:enter");
                try { run(); }
                finally { events.Add("lock:exit"); }
            },
            stopping: () => stopping);

    [Fact]
    public void An_smbus_app_is_killed_under_the_lock_and_gate_then_the_mutex_is_reclaimed()
    {
        var events = new List<string>();

        Recording(events).End(SmbusApp);

        Assert.Equal(
            new[] { "pause", "wait", "gate:enter", "lock:enter", "kill:smbus", "lock:exit", "reclaim:after conflict kill (smbus)", "gate:exit", "unpause" },
            events);
    }

    [Fact]
    public void A_kill_that_throws_still_reclaims_and_releases()
    {
        var events = new List<string>();

        Assert.Throws<InvalidOperationException>(() => Recording(events, _ => throw new InvalidOperationException("boom")).End(SmbusApp));

        Assert.Equal(
            new[] { "pause", "wait", "gate:enter", "lock:enter", "lock:exit", "reclaim:after conflict kill (smbus)", "gate:exit", "unpause" },
            events);
    }

    [Fact]
    public void A_stopping_service_does_not_take_the_smbus_lock_to_kill()
    {
        var events = new List<string>();

        Recording(events, stopping: true).End(SmbusApp);

        Assert.Equal(new[] { "kill:smbus" }, events);
    }

    [Fact]
    public void An_app_that_does_not_use_the_smbus_is_only_killed()
    {
        var events = new List<string>();

        Recording(events).End(Plain);

        Assert.Equal(new[] { "kill:plain" }, events);
    }

    [Fact]
    public void An_smbus_app_that_closes_itself_has_the_mutex_reclaimed_with_no_kill()
    {
        var now = 0L;
        var events = new List<string>();
        var end = new ConflictGracefulEnd(
            _ => now >= 1000 ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000 + now,
            (_, _) => SessionEndOutcome.Delivered,
            _ => now < 1000,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => now,
            ms => now += ms,
            pauseSpd: () => new ActionDisposable(() => { }),
            waitOutsideSmbus: () => { },
            reclaimSmbus: (reason, _) => events.Add($"reclaim:{reason}"));

        end.End(new ConflictAppDefinition
        {
            Id = "app",
            DisplayName = "App",
            ProcessNames = new[] { "App" },
            GracefulProcessNames = new[] { "App" },
            UsesSmbus = true,
        });

        Assert.Equal(new[] { "reclaim:after conflict close (app)" }, events);
    }

    [Theory]
    [InlineData("msi-center", true)]
    [InlineData("msi-led-keeper", true)]
    [InlineData("msi-mystic-light", true)]
    [InlineData("icue", true)]
    [InlineData("windows-dynamic-lighting", false)]
    [InlineData("logitech-ghub", false)]
    [InlineData("elgato-stream-deck", false)]
    public void The_catalog_marks_the_apps_that_use_the_smbus(string id, bool usesSmbus)
    {
        Assert.Equal(usesSmbus, Assert.Single(ConflictAppCatalog.All, d => d.Id == id).UsesSmbus);
    }

    // The MSI processes that left RAM dark, as the confirmed build marked them: renaming one or dropping the mark loses the lock, pause and reclaim.
    [Theory]
    [InlineData("msi-center", "MSI.CentralServer", "MSI Center")]
    [InlineData("msi-led-keeper", "LedKeeper", "LEDKeeper2")]
    [InlineData("msi-mystic-light", "Mystic_Light", "MysticLight", "MysticLight_x64")]
    public void The_msi_lighting_processes_are_ended_as_smbus_users(string id, params string[] processes)
    {
        var def = Assert.Single(ConflictAppCatalog.All, d => d.Id == id);

        Assert.True(def.UsesSmbus);
        Assert.Equal(processes, def.ProcessNames);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
